using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace TaskApp.Extraction.Tests;

public sealed class ModelInstallerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "task-installer-" + Guid.NewGuid().ToString("N"));
    private static readonly byte[] Payload = RandomNumberGenerator.GetBytes(300_000);
    private static readonly ModelSpec Spec = new("test", "test.gguf", new Uri("https://models.example/test.gguf"),
        Convert.ToHexString(SHA256.HashData(Payload)).ToLowerInvariant(), Payload.Length, "MIT");
    private const string ETag = "\"v1\"";

    private string Final => ModelInstaller.PathFor(Spec, _dir);
    private string Part => Final + ".part";

    private static ModelInstaller Installer(FakeServer server, ModelInstallerOptions? options = null) =>
        new(new HttpClient(server), options ?? new ModelInstallerOptions { FreeSpaceProbe = _ => null });

    private async Task WritePartAsync(byte[] bytes, string? etag = ETag)
    {
        Directory.CreateDirectory(_dir);
        await File.WriteAllBytesAsync(Part, bytes);
        if (etag is not null)
            await File.WriteAllTextAsync(Part + ".meta", $$"""{"ETag":{{System.Text.Json.JsonSerializer.Serialize(etag)}},"LastModified":null}""");
    }

    [Fact]
    public async Task Downloads_and_verifies()
    {
        var server = new FakeServer();
        var path = await Installer(server).InstallAsync(Spec, _dir);
        Assert.Equal(Payload, await File.ReadAllBytesAsync(path));
        Assert.Equal(new[] { Path.GetFileName(path), Path.GetFileName(path) + ".verified" },
            Directory.GetFiles(_dir).Select(Path.GetFileName).Order());
        Assert.Equal(1, server.Requests);
    }

    [Fact]
    public void Installs_to_a_versioned_file_name() =>
        Assert.Equal($"test.{Spec.Sha256[..12]}.gguf", Path.GetFileName(ModelInstaller.PathFor(Spec, _dir)));

    [Fact]
    public async Task Resumes_with_matching_content_range_and_if_range()
    {
        await WritePartAsync(Payload[..100_000]);
        var server = new FakeServer();
        var path = await Installer(server).InstallAsync(Spec, _dir);
        Assert.Equal(1, server.Requests);
        Assert.Equal(100_000, server.RangeFrom[0]);
        Assert.Equal(ETag, server.IfRange[0]);
        Assert.Equal(Payload, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task Resume_sends_last_modified_when_there_is_no_etag()
    {
        await WritePartAsync(Payload[..100_000], etag: null);
        await File.WriteAllTextAsync(Part + ".meta", """{"ETag":null,"LastModified":"2026-01-02T03:04:05+00:00"}""");
        var server = new FakeServer();
        await Installer(server).InstallAsync(Spec, _dir);
        Assert.Equal(new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero), server.IfRangeDate[0]);
    }

    [Fact]
    public async Task A_wrong_content_range_keeps_the_part_file_once_and_restarts_the_second_time()
    {
        var have = new byte[100_000];
        await WritePartAsync(have);
        var server = new FakeServer { RangeOffset = 4_096 };

        var ex = await Assert.ThrowsAsync<IOException>(() => Installer(server).InstallAsync(Spec, _dir));
        Assert.Contains("were kept", ex.Message);
        Assert.Equal(have, await File.ReadAllBytesAsync(Part));

        var path = await Installer(server).InstallAsync(Spec, _dir);
        Assert.Equal(3, server.Requests);
        Assert.Null(server.RangeFrom[2]);
        Assert.Equal(Payload, await File.ReadAllBytesAsync(path));
        Assert.DoesNotContain(Directory.GetFiles(_dir), f => f.Contains(".part"));
    }

    [Fact]
    public async Task Restarts_when_server_ignores_range()
    {
        await WritePartAsync(new byte[100_000]);
        var server = new FakeServer { SupportsRange = false };
        var path = await Installer(server).InstallAsync(Spec, _dir);
        Assert.Equal(1, server.Requests);
        Assert.Equal(Payload, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task Restarts_when_if_range_says_the_file_changed()
    {
        await WritePartAsync(new byte[100_000], etag: "\"old\"");
        var server = new FakeServer();
        var path = await Installer(server).InstallAsync(Spec, _dir);
        Assert.Equal(1, server.Requests);
        Assert.Equal(Payload, await File.ReadAllBytesAsync(path));
    }

    [Theory]
    [InlineData(false)] // no Content-Range
    [InlineData(true)] // "bytes */<the expected size>"
    public async Task Keeps_the_part_file_on_416(bool saysLength)
    {
        await WritePartAsync(Payload[..100_000]);
        var server = new FakeServer
        {
            RangeStatus = HttpStatusCode.RequestedRangeNotSatisfiable,
            UnsatisfiedLength = saysLength ? Payload.Length : null,
        };

        for (var i = 1; i <= 2; i++)
        {
            await Assert.ThrowsAsync<IOException>(() => Installer(server).InstallAsync(Spec, _dir));
            Assert.Equal(i, server.Requests);
            Assert.Equal(Payload[..100_000], await File.ReadAllBytesAsync(Part));
        }

        var resumed = new FakeServer();
        var path = await Installer(resumed).InstallAsync(Spec, _dir);
        Assert.Equal(100_000, resumed.RangeFrom[0]);
        Assert.Equal(Payload, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task Restarts_when_a_416_says_the_file_has_another_length()
    {
        await WritePartAsync(new byte[100_000]);
        var server = new FakeServer { RangeStatus = HttpStatusCode.RequestedRangeNotSatisfiable, UnsatisfiedLength = 90_000 };
        var path = await Installer(server).InstallAsync(Spec, _dir);
        Assert.Equal([100_000L, null], server.RangeFrom);
        Assert.Equal(Payload, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task A_complete_part_file_is_verified_without_asking_the_server()
    {
        await WritePartAsync(Payload);
        var server = new FakeServer { RangeStatus = HttpStatusCode.RequestedRangeNotSatisfiable };
        var path = await Installer(server).InstallAsync(Spec, _dir);
        Assert.Equal(0, server.Requests);
        Assert.Equal(Payload, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task Stall_throws_a_retryable_error_and_keeps_the_part_file()
    {
        var server = new FakeServer { StallAfter = 50_000 };
        var options = new ModelInstallerOptions { StallTimeout = TimeSpan.FromMilliseconds(200), FreeSpaceProbe = _ => null };
        await Assert.ThrowsAsync<ModelDownloadStalledException>(() => Installer(server, options).InstallAsync(Spec, _dir));
        Assert.Equal(50_000, new FileInfo(Part).Length);

        var resumed = new FakeServer();
        var path = await Installer(resumed, options).InstallAsync(Spec, _dir);
        Assert.Equal(50_000, resumed.RangeFrom[0]);
        Assert.Equal(Payload, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task Stall_while_waiting_for_headers_is_retryable()
    {
        var server = new FakeServer { StallHeaders = true };
        var options = new ModelInstallerOptions { StallTimeout = TimeSpan.FromMilliseconds(200), FreeSpaceProbe = _ => null };
        await Assert.ThrowsAsync<ModelDownloadStalledException>(() => Installer(server, options).InstallAsync(Spec, _dir));
    }

    [Fact]
    public async Task Caller_cancellation_is_not_a_stall()
    {
        var server = new FakeServer { StallAfter = 50_000 };
        var options = new ModelInstallerOptions { StallTimeout = TimeSpan.FromMinutes(5), FreeSpaceProbe = _ => null };
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        var e = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Installer(server, options).InstallAsync(Spec, _dir, cancellationToken: cts.Token));
        Assert.IsNotType<ModelDownloadStalledException>(e);
    }

    [Fact]
    public async Task Hash_mismatch_throws_and_deletes_the_download()
    {
        var bad = Spec with { Sha256 = new string('0', 64) };
        await Assert.ThrowsAsync<InvalidDataException>(() => Installer(new FakeServer()).InstallAsync(bad, _dir));
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task A_200_with_no_length_on_a_resume_keeps_the_partial_download()
    {
        // A proxy's block page: 200, no Content-Length, not the file.
        var have = Payload[..100_000];
        await WritePartAsync(have);
        var server = new FakeServer { SupportsRange = false, OmitContentLength = true };

        var ex = await Assert.ThrowsAsync<InvalidDataException>(() => Installer(server).InstallAsync(Spec, _dir));

        Assert.Contains("were kept", ex.Message);
        Assert.Equal(1, server.Requests);
        Assert.Equal(have, await File.ReadAllBytesAsync(Part));
        Assert.False(File.Exists(Final));
        // The next try, against a server that answers properly, resumes from the same bytes.
        var resumed = new FakeServer();
        Assert.Equal(Payload, await File.ReadAllBytesAsync(await Installer(resumed).InstallAsync(Spec, _dir)));
        Assert.Equal([100_000L], resumed.RangeFrom);
        Assert.DoesNotContain(Directory.GetFiles(_dir), f => f.Contains(".part")); // no marker left behind
    }

    [Fact]
    public async Task A_network_that_never_resumes_starts_over_on_the_second_try()
    {
        // A proxy that strips Range and sends the file chunked: resuming can never work there.
        await WritePartAsync(Payload[..100_000]);
        var server = new FakeServer { SupportsRange = false, OmitContentLength = true };
        await Assert.ThrowsAsync<InvalidDataException>(() => Installer(server).InstallAsync(Spec, _dir));

        var path = await Installer(server).InstallAsync(Spec, _dir);

        Assert.Equal(2, server.Requests);
        Assert.Equal(Payload, await File.ReadAllBytesAsync(path));
        Assert.DoesNotContain(Directory.GetFiles(_dir), f => f.Contains(".part"));
    }

    [Fact]
    public async Task Oversized_body_is_discarded()
    {
        var server = new FakeServer { ExtraBytes = 10, OmitContentLength = true };
        await Assert.ThrowsAsync<InvalidDataException>(() => Installer(server).InstallAsync(Spec, _dir));
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task Not_enough_disk_space_fails_before_any_request()
    {
        var server = new FakeServer();
        var options = new ModelInstallerOptions { FreeSpaceMarginBytes = 1_000, FreeSpaceProbe = _ => Payload.Length };
        var e = await Assert.ThrowsAsync<InsufficientDiskSpaceException>(() => Installer(server, options).InstallAsync(Spec, _dir));
        Assert.Equal(Payload.Length + 1_000, e.RequiredBytes);
        Assert.Contains("disk space", e.Message);
        Assert.Equal(0, server.Requests);
    }

    [Fact]
    public async Task Disk_space_check_counts_only_the_remaining_bytes()
    {
        await WritePartAsync(Payload[..100_000]);
        var options = new ModelInstallerOptions { FreeSpaceMarginBytes = 1_000, FreeSpaceProbe = _ => Payload.Length - 100_000 + 1_000 };
        var path = await Installer(new FakeServer(), options).InstallAsync(Spec, _dir);
        Assert.Equal(Payload, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task Installed_file_needs_no_network()
    {
        Directory.CreateDirectory(_dir);
        await File.WriteAllBytesAsync(Final, Payload);
        var server = new FakeServer();
        await Installer(server).InstallAsync(Spec, _dir);
        Assert.Equal(0, server.Requests);
        Assert.True(File.Exists(Final + ".verified"));
    }

    [Fact]
    public async Task Verified_sidecar_skips_rehashing_until_the_file_changes()
    {
        var path = await Installer(new FakeServer()).InstallAsync(Spec, _dir);

        // Same size and mtime: trusted without hashing, so a same-length edit goes unnoticed.
        var mtime = File.GetLastWriteTimeUtc(path);
        await File.WriteAllBytesAsync(path, new byte[Payload.Length]);
        File.SetLastWriteTimeUtc(path, mtime);
        var server = new FakeServer();
        await Installer(server).InstallAsync(Spec, _dir);
        Assert.Equal(0, server.Requests);

        // A changed mtime forces a re-hash, which fails, so the file is downloaded again.
        File.SetLastWriteTimeUtc(path, mtime.AddMinutes(1));
        await Installer(server).InstallAsync(Spec, _dir);
        Assert.Equal(1, server.Requests);
        Assert.Equal(Payload, await File.ReadAllBytesAsync(path));
    }

    private async Task<string> WriteSourceAsync(byte[] bytes)
    {
        var src = Path.Combine(_dir, "downloads", "from-another-machine.gguf");
        Directory.CreateDirectory(Path.GetDirectoryName(src)!);
        await File.WriteAllBytesAsync(src, bytes);
        return src;
    }

    private string[] ModelFolderFiles() => Directory.GetFiles(_dir).Select(f => Path.GetFileName(f)!).Order().ToArray();

    [Fact]
    public async Task Import_with_good_hash_installs_like_a_download()
    {
        var src = await WriteSourceAsync(Payload);
        var server = new FakeServer();
        var path = await Installer(server).ImportAsync(src, Spec, _dir);
        Assert.Equal(Final, path);
        Assert.Equal(Payload, await File.ReadAllBytesAsync(path));
        Assert.Equal(new[] { Path.GetFileName(Final), Path.GetFileName(Final) + ".verified" }, ModelFolderFiles());
        Assert.True(File.Exists(src)); // Copied, not moved.
        Assert.Equal(0, server.Requests);

        // Installing afterwards needs no network and no re-import.
        await Installer(server).InstallAsync(Spec, _dir);
        Assert.Equal(0, server.Requests);
    }

    [Fact]
    public async Task Import_with_bad_hash_says_why_and_installs_nothing()
    {
        var src = await WriteSourceAsync(new byte[Payload.Length]);
        var e = await Assert.ThrowsAsync<InvalidDataException>(() => Installer(new FakeServer()).ImportAsync(src, Spec, _dir));
        Assert.Contains("SHA-256", e.Message);
        Assert.Contains(Spec.Sha256, e.Message);
        Assert.Empty(ModelFolderFiles());
    }

    [Fact]
    public async Task Import_with_wrong_size_fails_before_copying()
    {
        var src = await WriteSourceAsync(Payload[..1_000]);
        var e = await Assert.ThrowsAsync<InvalidDataException>(() => Installer(new FakeServer()).ImportAsync(src, Spec, _dir));
        Assert.Contains("1,000 bytes", e.Message);
        Assert.Empty(ModelFolderFiles());
    }

    [Fact]
    public async Task Import_without_a_spec_rejects_files_that_are_not_in_the_catalog()
    {
        var src = await WriteSourceAsync(Payload);
        var e = await Assert.ThrowsAsync<InvalidDataException>(() => Installer(new FakeServer()).ImportAsync(src, directory: _dir));
        Assert.Contains(ModelCatalog.Default.FileName, e.Message);
    }

    [Fact]
    public async Task Import_of_a_missing_file_throws_file_not_found()
    {
        var missing = Path.Combine(_dir, "nope.gguf");
        var e = await Assert.ThrowsAsync<FileNotFoundException>(() => Installer(new FakeServer()).ImportAsync(missing, Spec, _dir));
        Assert.Equal(missing, e.FileName);
    }

    [Fact]
    public async Task Import_checks_disk_space()
    {
        var src = await WriteSourceAsync(Payload);
        var options = new ModelInstallerOptions { FreeSpaceMarginBytes = 0, FreeSpaceProbe = _ => Payload.Length - 1 };
        await Assert.ThrowsAsync<InsufficientDiskSpaceException>(() => Installer(new FakeServer(), options).ImportAsync(src, Spec, _dir));
        Assert.Empty(ModelFolderFiles());
    }

    [Fact]
    public void Real_client_uses_the_system_proxy_with_windows_credentials_for_the_proxy_only()
    {
        using var handler = ModelInstaller.CreateHandler();
        Assert.True(handler.UseProxy);
        Assert.Null(handler.Proxy); // Falls back to HttpClient.DefaultProxy.
        Assert.Same(System.Net.CredentialCache.DefaultCredentials, handler.DefaultProxyCredentials);
        Assert.Null(handler.Credentials); // Never sent to the model host.
        Assert.True(handler.AllowAutoRedirect);
        using var client = ModelInstaller.CreateHttpClient();
        Assert.Equal(Timeout.InfiniteTimeSpan, client.Timeout);
    }

    [Fact]
    public void Default_directory_is_models_under_the_data_dir() =>
        // The data folder is %LOCALAPPDATA%\Task, or TASK_DATA_DIR when set (the Windows script sets it).
        Assert.Equal(Path.Combine(TaskApp.Core.AppPaths.DataDir, "models"), ModelInstaller.DefaultDirectory);

    [Fact]
    public void Default_free_space_probe_reads_the_disk() =>
        Assert.True(new ModelInstallerOptions().FreeSpaceProbe(Path.GetTempPath()) > 0);

    [Fact]
    public void Catalog_models_are_pinned_and_permissive()
    {
        Assert.Contains(ModelCatalog.Default, ModelCatalog.All);
        foreach (var m in ModelCatalog.All)
        {
            Assert.Equal("https", m.Url.Scheme);
            Assert.Matches("/resolve/[0-9a-f]{40}/", m.Url.AbsolutePath);
            Assert.Matches("^[0-9a-f]{64}$", m.Sha256);
            Assert.Contains(m.Licence, new[] { "MIT", "Apache-2.0" });
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    /// <summary>An in-process stand-in for the model host: honours Range and If-Range, with knobs for misbehaviour.</summary>
    private sealed class FakeServer : HttpMessageHandler
    {
        public bool SupportsRange { get; init; } = true;
        public long RangeOffset { get; init; }
        public HttpStatusCode? RangeStatus { get; init; }
        public long? UnsatisfiedLength { get; init; }
        public int? StallAfter { get; init; }
        public bool StallHeaders { get; init; }
        public int ExtraBytes { get; init; }
        public bool OmitContentLength { get; init; }

        public int Requests { get; private set; }
        public List<long?> RangeFrom { get; } = [];
        public List<string?> IfRange { get; } = [];
        public List<DateTimeOffset?> IfRangeDate { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            var requested = request.Headers.Range?.Ranges.First().From;
            RangeFrom.Add(requested);
            IfRange.Add(request.Headers.IfRange?.EntityTag?.Tag);
            IfRangeDate.Add(request.Headers.IfRange?.Date);

            if (StallHeaders)
                await Task.Delay(Timeout.Infinite, cancellationToken);

            if (requested is > 0 && RangeStatus is { } status)
            {
                var refusal = new HttpResponseMessage(status) { Content = new ByteArrayContent([]) };
                if (UnsatisfiedLength is { } length)
                    refusal.Content.Headers.ContentRange = new ContentRangeHeaderValue(length);
                return refusal;
            }

            var ifRangeOk = request.Headers.IfRange is not { } ir || ir.EntityTag?.Tag == ETag || ir.Date is not null;
            var from = SupportsRange && ifRangeOk ? requested ?? 0 : 0;
            var body = Payload[(int)from..].Concat(new byte[ExtraBytes]).ToArray();
            var response = new HttpResponseMessage(from > 0 ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
            {
                Content = new StreamContent(new FakeStream(body, StallAfter is { } s ? Math.Max(0, s - (int)from) : null)),
            };
            response.Headers.ETag = new EntityTagHeaderValue(ETag);
            if (!OmitContentLength)
                response.Content.Headers.ContentLength = body.Length;
            if (from > 0)
                response.Content.Headers.ContentRange = new ContentRangeHeaderValue(from + RangeOffset, Payload.Length - 1, Payload.Length);
            return response;
        }
    }

    /// <summary>Serves bytes in small chunks; with <c>stallAfter</c>, hangs (until cancelled) after that many bytes.</summary>
    private sealed class FakeStream(byte[] data, int? stallAfter) : Stream
    {
        private int _position;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (stallAfter is { } limit && _position >= limit)
                await Task.Delay(Timeout.Infinite, cancellationToken);
            var end = stallAfter is { } l && _position < l ? Math.Min(l, data.Length) : data.Length;
            var count = Math.Min(Math.Min(buffer.Length, 8_192), end - _position);
            data.AsMemory(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
