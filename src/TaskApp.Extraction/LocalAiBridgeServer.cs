using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace TaskApp.Extraction;

/// <summary>One bounded HTTP/1.1 request per loopback connection. Never provisions a model.</summary>
public sealed class LocalAiBridgeServer : IDisposable
{
    public const string FreeTextGrammar = "root ::= [^\\x00]*\n";
    private const string Model = "Qwen3-4B-Instruct-2507";
    private const string Models = "/v1/models", Chat = "/v1/chat/completions";
    private const string Cors = "Access-Control-Allow-Origin: null\r\n" +
        "Access-Control-Allow-Methods: GET, POST, OPTIONS\r\n" +
        "Access-Control-Allow-Headers: Content-Type, X-ProductHub-LocalAI\r\n" +
        "Access-Control-Max-Age: 600\r\n";
    private readonly Func<ITextGenerator?> _generator;
    private readonly Func<bool> _installed;
    private readonly Action<string>? _log;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _slots = new(16);
    private readonly SemaphoreSlim _chats = new(2, 2);
    private readonly Func<bool>? _canRun;
    private int _disposed;
    public bool IsListening { get; private set; }
    internal TimeSpan GenerationTimeout { get; init; } = TimeSpan.FromSeconds(120);
    public int Port { get; }

    public LocalAiBridgeServer(Func<ITextGenerator?> generator, int port = 18432,
        Action<string>? log = null, Func<bool>? installed = null, Func<bool>? canRun = null)
    {
        _generator = generator;
        _canRun = canRun;
        _installed = installed ?? (() => File.Exists(ModelInstaller.PathFor(ModelCatalog.Default)));
        _log = log;
        _listener = new TcpListener(IPAddress.Loopback, port);
        try
        {
            _listener.ExclusiveAddressUse = true;
            _listener.Start(16);
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            IsListening = true;
            _ = AcceptAsync(_stop.Token);
        }
        catch (SocketException ex)
        {
            _listener.Stop();
            Log(ex);
        }
    }

    private void Log(Exception ex) => _log?.Invoke($"Local AI: {ex.GetType().Name} 0x{ex.HResult:X8}");

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        IsListening = false;
        // In-flight requests can still register cancellation callbacks during shutdown.
        _stop.Cancel();
        _listener.Stop();
    }

    private async Task AcceptAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                await _slots.WaitAsync(ct).ConfigureAwait(false);
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false); }
                catch (SocketException ex)
                {
                    _slots.Release();
                    if (ct.IsCancellationRequested) return;
                    Log(ex);
                    await Task.Delay(50, ct).ConfigureAwait(false);
                    continue;
                }
                catch
                {
                    _slots.Release();
                    throw;
                }
                // A buffered request can enter synchronous model work before the first await yields.
                _ = Task.Run(() => ServeAsync(client, ct));
            }
        }
        catch (Exception ex) { if (!ct.IsCancellationRequested) Log(ex); }
        finally { IsListening = false; }
    }

    private static object Error(string code, string message) => new { error = new { code, message } };

    private async Task ServeAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var stream = client.GetStream();
            var cors = false;
            async Task Reply(string status, object? json = null, string extra = "")
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                var body = json is null ? [] : JsonSerializer.SerializeToUtf8Bytes(json);
                var content = json is null ? (status.StartsWith("204") ? "" : "Content-Length: 0\r\n") : $"Content-Type: application/json\r\nContent-Length: {body.Length}\r\n";
                var header = $"HTTP/1.1 {status}\r\nConnection: close\r\n{(cors ? Cors : "")}{extra}{content}\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(header), timeout.Token);
                if (body.Length > 0) await stream.WriteAsync(body, timeout.Token);
            }

            var buffer = new byte[16384];
            async Task Reject(string status, object? error = null)
            {
                await Reply(status, error ?? Error("invalid_request", "Invalid request"));
                // Unread uploads can reset the socket on Windows and lose the response.
                client.Client.Shutdown(SocketShutdown.Send);
                timeout.CancelAfter(TimeSpan.FromSeconds(1));
                while (await stream.ReadAsync(buffer, timeout.Token) > 0) { }
            }

            int count = 0, end;
            do
            {
                int start = Math.Max(0, count - 3);
                int read = await stream.ReadAsync(buffer.AsMemory(count), timeout.Token);
                if (read == 0) return;
                count += read;
                end = buffer.AsSpan(start, count - start).IndexOf("\r\n\r\n"u8);
                if (end >= 0) { end += start; break; }
                if (count == buffer.Length) { await Reject("431 Request Header Fields Too Large"); return; }
            } while (true);

            var lines = Encoding.ASCII.GetString(buffer, 0, end).Split("\r\n");
            if (lines[0].Split(' ') is not [var method, var path, "HTTP/1.1"])
            { await Reject("400 Bad Request"); return; }
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in lines.Skip(1))
            {
                int i = line.IndexOf(':');
                if (i <= 0 || line[..i].Any(c => !char.IsAsciiLetterOrDigit(c) && !"!#$%&'*+-.^_`|~".Contains(c)))
                { await Reject("400 Bad Request"); return; }
                var name = line[..i];
                var value = line[(i + 1)..].Trim(' ', '\t');
                if (!headers.TryAdd(name, value))
                {
                    if (name.ToLowerInvariant() is "origin" or "host" or "content-length" or
                        "transfer-encoding" or "x-producthub-localai")
                    { await Reject("400 Bad Request"); return; }
                    headers[name] += ", " + value;
                }
            }

            if (headers.TryGetValue("Origin", out var origin))
            {
                if (!origin.Equals("null", StringComparison.Ordinal))
                { await Reject("403 Forbidden"); return; }
                cors = true;
            }
            if (!headers.TryGetValue("Host", out var host) ||
                (host != $"127.0.0.1:{Port}" && !host.Equals($"localhost:{Port}", StringComparison.OrdinalIgnoreCase)) ||
                headers.ContainsKey("Transfer-Encoding") ||
                !long.TryParse(headers.GetValueOrDefault("Content-Length", "0"), NumberStyles.None,
                    CultureInfo.InvariantCulture, out var size))
            { await Reject("400 Bad Request"); return; }
            if (size > 512 * 1024) { await Reject("413 Payload Too Large"); return; }
            if (path is not (Models or Chat)) { await Reject("404 Not Found"); return; }
            if (method == "OPTIONS")
            {
                if (cors) await Reply("204 No Content");
                else await Reject("403 Forbidden");
                return;
            }
            if (method != (path == Models ? "GET" : "POST")) { await Reject("405 Method Not Allowed"); return; }
            if (headers.GetValueOrDefault("X-ProductHub-LocalAI") != "1")
            { await Reject("403 Forbidden"); return; }

            if (path == Models)
            {
                object[] data = _generator() != null || _installed() ? [new { id = Model, @object = "model" }] : [];
                await Reply("200 OK", new { @object = "list", data });
                return;
            }

            if (!_chats.Wait(0))
            {
                await Reject("429 Too Many Requests", Error("busy", "Local AI is busy"));
                return;
            }
            try
            {
                var payload = new byte[(int)size];
                int copied = Math.Min(count - end - 4, payload.Length);
                buffer.AsMemory(end + 4, copied).CopyTo(payload);
                await stream.ReadExactlyAsync(payload.AsMemory(copied), timeout.Token);
                timeout.CancelAfter(Timeout.Infinite);

                var chat = JsonSerializer.Deserialize<ChatRequest>(payload);
                if (chat?.stream == true)
                {
                    await Reply("400 Bad Request", Error("invalid_request", "Streaming is not supported"));
                    return;
                }
                if (chat?.Build() is not { } request)
                {
                    await Reply("400 Bad Request", Error("invalid_request", "Invalid request"));
                    return;
                }
                if (_canRun?.Invoke() == false)
                {
                    await Reply("503 Service Unavailable", Error("paused", "Local AI is paused"), "Retry-After: 30\r\n");
                    return;
                }
                var generator = _generator();
                if (generator is null)
                {
                    await Reply("503 Service Unavailable", Error("model_unavailable", "Model unavailable"));
                    return;
                }
                using var inference = CancellationTokenSource.CreateLinkedTokenSource(ct);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(inference.Token);
                deadline.CancelAfter(GenerationTimeout);
                var watch = WatchDisconnectAsync(stream, inference);
                try
                {
                    var result = await generator.GenerateAsync(request, deadline.Token);
                    deadline.Token.ThrowIfCancellationRequested();
                    var choice = new { index = 0, message = new { role = "assistant", content = result.Text },
                        finish_reason = result.HitCap ? "length" : "stop" };
                    await Reply("200 OK", new { id = $"chatcmpl-{Guid.NewGuid()}", @object = "chat.completion",
                        model = Model, choices = new[] { choice } });
                }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested)
                {
                    if (!inference.IsCancellationRequested)
                        await Reply("504 Gateway Timeout", Error("timeout", "Generation timed out"));
                }
                finally { inference.Cancel(); await watch; }
            }
            catch (PromptTooLongException)
            { await Reply("400 Bad Request", Error("prompt_too_long", "Prompt too long")); }
            catch (Exception ex) when (ex is JsonException or UserTurnNotFoundException)
            { await Reply("400 Bad Request", Error("invalid_request", "Invalid request")); }
            catch (Exception ex) when (ex is not (IOException or OperationCanceledException))
            {
                Log(ex);
                await Reply("503 Service Unavailable", Error("model_unavailable", "Model unavailable"));
            }
            finally { _chats.Release(); }
        }
        catch (Exception ex) { if (ex is not OperationCanceledException) Log(ex); }
        finally { _slots.Release(); }
    }

    // There is no second request. EOF, a reset or pipelining ends this inference.
    private static async Task WatchDisconnectAsync(NetworkStream stream, CancellationTokenSource inference)
    {
        try { await stream.ReadExactlyAsync(new byte[1], inference.Token); }
        catch (OperationCanceledException) { return; }
        catch (IOException) { }
        catch (ObjectDisposedException) { return; }
        inference.Cancel();
    }

    private sealed record Message(string role, string content);
    private sealed record ChatRequest(Message[]? messages, bool stream, int? max_tokens)
    {
        public GenerationRequest? Build()
        {
            if (messages is null || messages.Any(m => m?.content is null ||
                m.role is not ("system" or "user" or "assistant"))) return null;
            var systems = messages.Where(m => m.role == "system").Select(m => m.content);
            var turns = messages.Where(m => m.role != "system").ToArray();
            if (turns.All(m => string.IsNullOrWhiteSpace(m.content))) return null;
            var user = turns is [{ role: "user" } single] ? single.content :
                string.Join("\n", turns.Select(m => (m.role == "user" ? "User: " : "Assistant: ") + m.content));
            var system = ExtractionPrompt.Neutralize(string.Join("\n", systems.DefaultIfEmpty("You are a helpful assistant.")));
            user = user.Replace("\0", "").Trim();
            if (user.Length == 0) return null;

            // PromptPieces requires a unique plain-text turn even for template words like "user".
            string prefix;
            do { prefix = $"[request {Guid.NewGuid().ToString("N")[..8]}]\n"; }
            while (system.Contains(prefix, StringComparison.Ordinal) || user.Contains(prefix, StringComparison.Ordinal));
            return new(system, prefix + user, FreeTextGrammar,
                Math.Clamp(max_tokens ?? 1024, 1, 2048));
        }
    }
}
