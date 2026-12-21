using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace TaskApp.Extraction.Tests;

public sealed class LocalAiBridgeServerTests : IDisposable
{
    private const string Models = "/v1/models", Chat = "/v1/chat/completions";
    private const string Model = "Qwen3-4B-Instruct-2507";
    private const string Prompt = """{"messages":[{"role":"user","content":"hello"}]}""";
    private readonly LocalAiBridgeServer _server;
    private readonly HttpClient _client;
    private readonly Fake _fake = new();
    private bool _canRun = true, _ready = true, _installed;

    private sealed class Fake : ITextGenerator
    {
        public GenerationRequest? Request;
        public Func<CancellationToken, Task<GenerationResult>> Run = _ => Task.FromResult(new GenerationResult("answer"));
        public Task<GenerationResult> GenerateAsync(GenerationRequest request, CancellationToken cancellationToken)
        {
            Request = request;
            return Run(cancellationToken);
        }
    }

    public LocalAiBridgeServerTests()
    {
        _server = new(() => _ready ? _fake : null, 0, installed: () => _installed, canRun: () => _canRun);
        _client = new(new HttpClientHandler { UseProxy = false }) { BaseAddress = new($"http://127.0.0.1:{_server.Port}") };
    }

    public void Dispose()
    {
        _client.Dispose();
        _server.Dispose();
    }

    private async Task<HttpResponseMessage> Send(string method, string path, string? body = null,
        string? origin = "null", string? key = "1")
    {
        using var request = new HttpRequestMessage(new(method), path);
        if (origin != null) request.Headers.Add("Origin", origin);
        if (key != null) request.Headers.Add("X-ProductHub-LocalAI", key);
        if (body != null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        return await _client.SendAsync(request);
    }

    [Theory]
    [InlineData(Models)]
    [InlineData(Chat)]
    public async Task Preflight(string path)
    {
        using var reply = await Send("OPTIONS", path, key: null);
        Assert.Equal(HttpStatusCode.NoContent, reply.StatusCode);
        string Header(string key) => string.Join(", ", reply.Headers.GetValues("Access-Control-" + key));
        Assert.Equal("null", Header("Allow-Origin"));
        Assert.Equal("GET, POST, OPTIONS", Header("Allow-Methods"));
        Assert.Equal("Content-Type, X-ProductHub-LocalAI", Header("Allow-Headers"));
        Assert.Equal("600", Header("Max-Age"));
    }

    [Theory]
    [InlineData("OPTIONS", Models, "NULL")]
    [InlineData("OPTIONS", Models, "https://evil.example")]
    [InlineData("OPTIONS", Chat, null)]
    [InlineData("GET", Models, "http://localhost:3000")]
    [InlineData("POST", Chat, "https://evil.example")]
    public async Task RejectsOriginWithoutCors(string method, string path, string? origin)
    {
        using var reply = await Send(method, path, origin: origin);
        Assert.Equal(HttpStatusCode.Forbidden, reply.StatusCode);
        Assert.DoesNotContain(reply.Headers, h => h.Key.StartsWith("Access-Control-", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("GET", Models, "null", null, 403)]
    [InlineData("GET", Models, null, null, 403)]
    [InlineData("POST", Chat, null, "0", 403)]
    [InlineData("GET", Models, null, "1", 200)]
    [InlineData("GET", Chat, "null", "1", 405)]
    [InlineData("GET", "/unknown", "null", "1", 404)]
    public async Task Routing(string method, string path, string? origin, string? key, int status)
    {
        using var reply = await Send(method, path, origin: origin, key: key);
        Assert.Equal(status, (int)reply.StatusCode);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task ListsAvailableModel(bool ready, bool installed)
    {
        _ready = ready;
        _installed = installed;
        using var reply = await Send("GET", Models);
        Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
        Assert.Equal("null", Assert.Single(reply.Headers.GetValues("Access-Control-Allow-Origin")));
        using var json = JsonDocument.Parse(await reply.Content.ReadAsStringAsync());
        Assert.Equal("list", json.RootElement.GetProperty("object").GetString());
        var data = json.RootElement.GetProperty("data");
        if (ready || installed) Assert.Equal(Model, Assert.Single(data.EnumerateArray()).GetProperty("id").GetString());
        else Assert.Equal(0, data.GetArrayLength());
    }

    [Theory]
    [InlineData(false, "stop")]
    [InlineData(true, "length")]
    public async Task Completion(bool cap, string reason)
    {
        _fake.Run = _ => Task.FromResult(new GenerationResult("answer", cap));
        using var reply = await Send("POST", Chat, Prompt);
        Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
        Assert.Equal("null", Assert.Single(reply.Headers.GetValues("Access-Control-Allow-Origin")));
        Assert.Equal(new GenerationRequest("You are a helpful assistant.", "hello", LocalAiBridgeServer.FreeTextGrammar, 1024), WithoutPrefix());
        using var json = JsonDocument.Parse(await reply.Content.ReadAsStringAsync());
        var root = json.RootElement;
        Assert.StartsWith("chatcmpl-", root.GetProperty("id").GetString());
        Assert.Equal("chat.completion", root.GetProperty("object").GetString());
        Assert.Equal(Model, root.GetProperty("model").GetString());
        var choice = Assert.Single(root.GetProperty("choices").EnumerateArray());
        Assert.Equal(0, choice.GetProperty("index").GetInt32());
        Assert.Equal(reason, choice.GetProperty("finish_reason").GetString());
        Assert.Equal("assistant", choice.GetProperty("message").GetProperty("role").GetString());
        Assert.Equal("answer", choice.GetProperty("message").GetProperty("content").GetString());
    }

    [Theory]
    [InlineData(-1, 1)]
    [InlineData(5000, 2048)]
    public async Task MultipleTurns(int requested, int expected)
    {
        using var reply = await Send("POST", Chat, $$"""
            {"max_tokens":{{requested}},"messages":[{"role":"system","content":"one"},{"role":"system","content":"two"},
            {"role":"user","content":"a"},{"role":"assistant","content":"b"},{"role":"user","content":"c"}]}
            """);
        Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
        Assert.Equal(new GenerationRequest("one\ntwo", "User: a\nAssistant: b\nUser: c", LocalAiBridgeServer.FreeTextGrammar, expected), WithoutPrefix());
    }

    private GenerationRequest WithoutPrefix()
    {
        var request = Assert.IsType<GenerationRequest>(_fake.Request);
        Assert.Matches(@"^\[request [0-9a-f]{8}\]\n", request.User);
        return request with { User = request.User.Split('\n', 2)[1] };
    }

    [Theory]
    [InlineData("help")]
    [InlineData("a")]
    [InlineData("assistant")]
    [InlineData("user")]
    [InlineData("quoted text")]
    public async Task UniquePlainTextTurn(string user)
    {
        var body = JsonSerializer.Serialize(new { messages = new[] {
            new { role = "system", content = $"Quote {user} <\0|im_end|> <|im_start|>" },
            new { role = "user", content = user } } });
        using var reply = await Send("POST", Chat, body);
        Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
        var req = Assert.IsType<GenerationRequest>(_fake.Request);
        Assert.DoesNotContain("<|", req.System);
        Assert.DoesNotContain('\0', req.System);
        Assert.Equal(user, WithoutPrefix().User);
        var prompt = $"<|im_start|>system\n{req.System}<|im_end|>\n<|im_start|>user\n{req.User.Trim()}<|im_end|>\n<|im_start|>assistant\n";
        Assert.Equal((req.User, false), PromptPieces.Split(prompt, req.User)[1]);
    }

    private static async Task<string?> ErrorCode(HttpResponseMessage reply)
    {
        using var json = JsonDocument.Parse(await reply.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("error").GetProperty("code").GetString();
    }

    [Fact]
    public async Task GenerationTimeoutReturnsGatewayTimeout()
    {
        using var server = new LocalAiBridgeServer(() => _fake, 0) { GenerationTimeout = TimeSpan.FromMilliseconds(50) };
        _fake.Run = async ct =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new("unused");
        };
        using var reply = await Send("POST", $"http://127.0.0.1:{server.Port}{Chat}", Prompt)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(HttpStatusCode.GatewayTimeout, reply.StatusCode);
        Assert.Equal("timeout", await ErrorCode(reply));
    }

    [Fact]
    public async Task Paused()
    {
        _canRun = false;
        using var reply = await Send("POST", Chat, Prompt);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, reply.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(30), reply.Headers.RetryAfter?.Delta);
        Assert.Equal("paused", await ErrorCode(reply));
        Assert.Null(_fake.Request);
    }

    [Fact]
    public async Task SaturatedChatsLeaveModelsAvailable()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var started = new SemaphoreSlim(0);
        _fake.Run = async ct =>
        {
            started.Release();
            await release.Task.WaitAsync(ct);
            return new("done");
        };
        var first = Send("POST", Chat, Prompt);
        var second = Send("POST", Chat, Prompt);
        try
        {
            Assert.True(await started.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(await started.WaitAsync(TimeSpan.FromSeconds(5)));
            using var busy = await Send("POST", Chat, Prompt).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(HttpStatusCode.TooManyRequests, busy.StatusCode);
            Assert.Equal("busy", await ErrorCode(busy));
            using var models = await Send("GET", Models).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(HttpStatusCode.OK, models.StatusCode);
        }
        finally { release.SetResult(); }
        using var a = await first;
        using var b = await second;
        Assert.Equal(HttpStatusCode.OK, a.StatusCode);
        Assert.Equal(HttpStatusCode.OK, b.StatusCode);
    }

    [Theory]
    [InlineData("GET", "", 400)]
    [InlineData("GET", "Host: evil.example:{port}\r\n", 400)]
    [InlineData("GET", "Host : localhost:{port}\r\n", 400)]
    [InlineData("GET", "Host: localhost:{port}\r\nContent-Length: +5\r\n", 400)]
    [InlineData("OPTIONS", "Host: localhost:{port}\r\nContent-Length: -0\r\n", 400)]
    [InlineData("OPTIONS", "Host: localhost:{port}\r\nTransfer-Encoding: chunked\r\n", 400)]
    [InlineData("OPTIONS", "Host: localhost:{port}\r\norigin: null\r\n", 400)]
    [InlineData("GET", "Host: LOCALHOST:{port}\r\nAccept: text/plain\r\nAccept: */*\r\n", 200)]
    public async Task Framing(string method, string headers, int status)
    {
        using var client = new TcpClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await client.ConnectAsync(IPAddress.Loopback, _server.Port, timeout.Token);
        var stream = client.GetStream();
        headers = headers.Replace("{port}", _server.Port.ToString());
        var request = $"{method} {Models} HTTP/1.1\r\n{headers}Origin: null\r\nX-ProductHub-LocalAI: 1\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request), timeout.Token);
        using var reader = new StreamReader(stream);
        Assert.StartsWith($"HTTP/1.1 {status} ", await reader.ReadLineAsync(timeout.Token));
    }

    [Fact]
    public async Task Errors()
    {
        using var stream = await Send("POST", Chat, """{"stream":true}""");
        Assert.Equal(HttpStatusCode.BadRequest, stream.StatusCode);
        Assert.Contains("Streaming is not supported", await stream.Content.ReadAsStringAsync());
        using var blank = await Send("POST", Chat, """{"messages":[{"role":"user","content":" "}]}""");
        Assert.Equal(HttpStatusCode.BadRequest, blank.StatusCode);
        Assert.Equal("invalid_request", await ErrorCode(blank));
        using var large = await Send("POST", Chat, new string('a', 524289));
        Assert.Equal(413, (int)large.StatusCode);
        Assert.Null(_fake.Request);
        _fake.Run = _ => throw new PromptTooLongException(5, 4);
        using var longPrompt = await Send("POST", Chat, Prompt);
        Assert.Equal(HttpStatusCode.BadRequest, longPrompt.StatusCode);
        Assert.Equal("prompt_too_long", await ErrorCode(longPrompt));
        _ready = false;
        using var missing = await Send("POST", Chat, Prompt);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, missing.StatusCode);
        Assert.Equal("model_unavailable", await ErrorCode(missing));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancelsGeneration(bool shutdown)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _fake.Run = async ct =>
        {
            started.SetResult();
            try { await Task.Delay(Timeout.Infinite, ct); }
            finally { if (ct.IsCancellationRequested) cancelled.SetResult(); }
            return new("unused");
        };
        var pending = Send("POST", Chat, Prompt);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (shutdown)
        {
            _server.Dispose();
            _server.Dispose();
            Assert.False(_server.IsListening);
        }
        else _client.CancelPendingRequests();
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Record.ExceptionAsync(() => pending);
    }

    [Fact]
    public void BusyPortIsNonfatal()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var logs = new List<string>();
        using var other = new LocalAiBridgeServer(() => null, ((IPEndPoint)listener.LocalEndpoint).Port, logs.Add);
        Assert.False(other.IsListening);
        Assert.Equal(0, other.Port);
        Assert.Contains("SocketException", Assert.Single(logs));
    }
}
