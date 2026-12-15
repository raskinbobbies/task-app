using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace TaskApp.Extraction.Tests;

/// <summary>
/// The model installer against a real HTTP server on this machine: real sockets, the real <see cref="HttpClient"/> the app uses
/// (<see cref="ModelInstaller.CreateHttpClient"/>), a small fake model file. Never the internet. Part of the model tier
/// (WINDOWS-TEST-PLAN T6). They are fast and loopback-only, so they run in every check; the same paths are unit-tested with
/// a fake handler in <see cref="ModelInstallerTests"/>. The expected Range, If-Range and ETag handling is what Hugging Face's CDN does.
/// </summary>
public sealed class ModelDownloadServerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "task-model-" + Guid.NewGuid().ToString("N"));
    private readonly LocalModelServer _server = new();
    private readonly HttpClient _http = ModelInstaller.CreateHttpClient();

    public ModelDownloadServerTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        _http.Dispose();
        _server.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private ModelInstaller Installer(TimeSpan? stall = null) =>
        new(_http, new ModelInstallerOptions { StallTimeout = stall ?? TimeSpan.FromSeconds(20) });

    private ModelSpec SpecFor(byte[] payload) => new(
        "tiny", "tiny.gguf", _server.Url, Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant(), payload.Length, "MIT");

    private string Models => Path.Combine(_dir, "models");

    [Fact]
    public async Task A_download_over_http_is_verified_and_reports_progress()
    {
        _server.Serve(LocalModelServer.Bytes(1));
        var spec = SpecFor(_server.Payload);
        ModelDownloadProgress? last = null;

        var path = await Installer().InstallAsync(spec, Models, new SyncProgress(p => last = p));

        Assert.Equal(_server.Payload, await File.ReadAllBytesAsync(path));
        Assert.Equal(ModelInstaller.PathFor(spec, Models), path);
        Assert.False(File.Exists(path + ".part"));
        Assert.Equal(path, await ModelInstaller.FindInstalledAsync(spec, Models));
        Assert.Equal(spec.SizeBytes, last?.BytesTotal);
        Assert.Equal(spec.SizeBytes, last?.BytesDone);
    }

    /// <summary>Reports on the caller's thread, in order. <see cref="Progress{T}"/> posts to the thread pool, where the last two can swap.</summary>
    private sealed class SyncProgress(Action<ModelDownloadProgress> report) : IProgress<ModelDownloadProgress>
    {
        public void Report(ModelDownloadProgress value) => report(value);
    }

    [Fact]
    public async Task A_connection_cut_half_way_keeps_the_partial_file_and_the_next_try_asks_only_for_the_rest()
    {
        _server.Serve(LocalModelServer.Bytes(2));
        var spec = SpecFor(_server.Payload);
        var installer = Installer();

        _server.CutAfter = spec.SizeBytes / 2;
        await Assert.ThrowsAnyAsync<IOException>(() => installer.InstallAsync(spec, Models));
        var part = ModelInstaller.PathFor(spec, Models) + ".part";
        var kept = new FileInfo(part).Length;
        Assert.InRange(kept, 1, spec.SizeBytes - 1);

        _server.CutAfter = null;
        var path = await installer.InstallAsync(spec, Models);

        Assert.Equal(_server.Payload, await File.ReadAllBytesAsync(path));
        var resume = _server.Requests[^1];
        Assert.Equal($"bytes={kept}-", resume.Range);
        Assert.Equal(LocalModelServer.ETag, resume.IfRange); // the validator of the response that began the .part
        await _server.Settled();
        Assert.Equal(spec.SizeBytes - kept, _server.BytesSent[^1]);
    }

    [Fact]
    public async Task A_file_that_changed_on_the_server_starts_over_instead_of_gluing_two_versions_together()
    {
        var old = LocalModelServer.Bytes(3);
        var current = LocalModelServer.Bytes(4);
        var spec = SpecFor(current);
        var installer = Installer();

        _server.Serve(old, etag: "\"v1\"");
        _server.CutAfter = old.Length / 2;
        await Assert.ThrowsAnyAsync<IOException>(() => installer.InstallAsync(spec, Models));

        _server.Serve(current, etag: "\"v2\"");
        _server.CutAfter = null;
        var path = await installer.InstallAsync(spec, Models);

        Assert.Equal(current, await File.ReadAllBytesAsync(path));
        Assert.Equal("\"v1\"", _server.Requests[^1].IfRange);
        await _server.Settled();
        Assert.Equal(current.Length, _server.BytesSent[^1]); // the whole file again: If-Range failed, so a 200
    }

    [Fact]
    public async Task A_server_that_goes_quiet_stalls_the_download_and_the_next_try_resumes()
    {
        _server.Serve(LocalModelServer.Bytes(5));
        var spec = SpecFor(_server.Payload);

        _server.StallAfter = spec.SizeBytes / 3;
        await Assert.ThrowsAsync<ModelDownloadStalledException>(() => Installer(TimeSpan.FromSeconds(1)).InstallAsync(spec, Models));
        var part = ModelInstaller.PathFor(spec, Models) + ".part";
        Assert.True(File.Exists(part));

        _server.StallAfter = null;
        var path = await Installer().InstallAsync(spec, Models);
        Assert.Equal(_server.Payload, await File.ReadAllBytesAsync(path));
        Assert.StartsWith("bytes=", _server.Requests[^1].Range);
    }

    [Fact]
    public async Task Bytes_that_do_not_match_the_hash_are_discarded_and_nothing_is_installed()
    {
        var wanted = LocalModelServer.Bytes(6);
        _server.Serve(LocalModelServer.Bytes(7)); // same length, other content
        var spec = SpecFor(wanted);

        await Assert.ThrowsAsync<InvalidDataException>(() => Installer().InstallAsync(spec, Models));

        Assert.Empty(Directory.EnumerateFiles(Models, "tiny*"));
        Assert.Null(await ModelInstaller.FindInstalledAsync(spec, Models));
    }

    [Fact]
    public async Task Importing_a_file_installs_it_like_a_download_and_refuses_the_wrong_one()
    {
        var payload = LocalModelServer.Bytes(8);
        var spec = SpecFor(payload);
        var source = Path.Combine(_dir, "picked.gguf");
        await File.WriteAllBytesAsync(source, payload);

        var path = await Installer().ImportAsync(source, spec, Models);

        Assert.Equal(ModelInstaller.PathFor(spec, Models), path);
        Assert.Equal(payload, await File.ReadAllBytesAsync(path));
        Assert.Equal(path, await ModelInstaller.FindInstalledAsync(spec, Models));

        var other = SpecFor(LocalModelServer.Bytes(9));
        var wrongContent = Path.Combine(_dir, "wrong.gguf");
        await File.WriteAllBytesAsync(wrongContent, payload); // right size, other hash
        await Assert.ThrowsAsync<InvalidDataException>(() => Installer().ImportAsync(wrongContent, other, Path.Combine(_dir, "other")));
        var wrongSize = Path.Combine(_dir, "short.gguf");
        await File.WriteAllBytesAsync(wrongSize, payload[..1000]);
        await Assert.ThrowsAsync<InvalidDataException>(() => Installer().ImportAsync(wrongSize, spec, Path.Combine(_dir, "other")));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_dir, "other")));
    }

    /// <summary>One file at <c>/model.gguf</c> with an ETag, Range and If-Range, as the real host does. Faults are switches the
    /// test sets between requests.</summary>
    private sealed class LocalModelServer : IDisposable
    {
        public const string ETag = "\"v1\"";
        public sealed record Request(string? Range, string? IfRange);

        private readonly HttpListener _listener = new();
        private string _etag = ETag;
        private readonly CancellationTokenSource _stop = new();

        public LocalModelServer()
        {
            // A free port is found by binding port 0 and letting go; another process can take it in between, so try again.
            for (var attempt = 1; ; attempt++)
            {
                var probe = new TcpListener(IPAddress.Loopback, 0);
                probe.Start();
                var port = ((IPEndPoint)probe.LocalEndpoint).Port;
                probe.Stop();
                try
                {
                    _listener.Prefixes.Clear();
                    _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
                    _listener.Start();
                    Url = new Uri($"http://127.0.0.1:{port}/model.gguf");
                    break;
                }
                catch (HttpListenerException) when (attempt < 5) { }
            }
            _ = Task.Run(Loop);
        }

        public Uri Url { get; }
        public byte[] Payload { get; private set; } = [];
        public List<Request> Requests { get; } = [];
        public List<long> BytesSent { get; } = [];
        public long? CutAfter { get; set; }
        public long? StallAfter { get; set; }

        /// <summary>Deterministic fictional bytes: a seed gives the same "model" every time.</summary>
        public static byte[] Bytes(int seed)
        {
            var bytes = new byte[3 * 1024 * 1024 + 17];
            new Random(seed).NextBytes(bytes);
            return bytes;
        }

        /// <summary>Waits until every request seen has finished answering (its byte count is then final).</summary>
        public async Task Settled()
        {
            for (var i = 0; i < 100 && BytesSent.Count < Requests.Count; i++) await Task.Delay(50);
        }

        public void Serve(byte[] payload, string etag = ETag)
        {
            Payload = payload;
            _etag = etag;
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Close();
        }

        private async Task Loop()
        {
            while (!_stop.IsCancellationRequested)
            {
                HttpListenerContext context;
                try { context = await _listener.GetContextAsync(); }
                catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException) { return; }
                _ = Task.Run(() => Handle(context));
            }
        }

        private async Task Handle(HttpListenerContext context)
        {
            var request = context.Request;
            var response = context.Response;
            long sent = 0;
            try
            {
                var range = request.Headers["Range"];
                var ifRange = request.Headers["If-Range"];
                lock (Requests) Requests.Add(new Request(range, ifRange));

                long from = 0;
                var partial = range is not null && (ifRange is null || ifRange == _etag) &&
                    long.TryParse(range.Replace("bytes=", "").TrimEnd('-'), out from) && from > 0;
                if (!partial) from = 0;

                var body = Payload.AsMemory((int)from);
                response.StatusCode = partial ? 206 : 200;
                response.Headers["ETag"] = _etag;
                response.Headers["Accept-Ranges"] = "bytes";
                if (partial) response.Headers["Content-Range"] = $"bytes {from}-{Payload.Length - 1}/{Payload.Length}";
                response.ContentLength64 = body.Length;

                var cut = CutAfter - from;
                var stall = StallAfter - from;
                const int chunk = 64 * 1024;
                for (var offset = 0; offset < body.Length; offset += chunk)
                {
                    if (cut is { } c && offset >= c) { response.Abort(); return; }
                    if (stall is { } s && offset >= s) { await Task.Delay(Timeout.Infinite, _stop.Token); }
                    var piece = body.Slice(offset, Math.Min(chunk, body.Length - offset));
                    await response.OutputStream.WriteAsync(piece);
                    await response.OutputStream.FlushAsync();
                    sent += piece.Length;
                }
                response.Close();
            }
            catch (Exception e) when (e is HttpListenerException or IOException or OperationCanceledException or ObjectDisposedException)
            {
                // The client hung up (a cut or a stall it gave up on): nothing to answer.
            }
            finally
            {
                lock (BytesSent) BytesSent.Add(sent);
            }
        }
    }
}
