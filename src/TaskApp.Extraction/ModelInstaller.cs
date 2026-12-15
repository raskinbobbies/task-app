using TaskApp.Core;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace TaskApp.Extraction;

public sealed record ModelDownloadProgress(long BytesDone, long BytesTotal);

/// <summary>
/// Downloads a model file. This is the only network call in the product: a fixed, commit-pinned URL, verified with
/// SHA-256. Interrupted downloads resume from the ".part" file with an HTTP Range request guarded by If-Range.
/// </summary>
public sealed class ModelInstaller(HttpClient http, ModelInstallerOptions? options = null)
{
    private readonly ModelInstallerOptions _options = options ?? new ModelInstallerOptions();

    public static string DefaultDirectory { get; } =
        Path.Combine(AppPaths.DataDir, "models");

    /// <summary>
    /// The installed path. It includes the start of the SHA-256 (<c>name.&lt;hash12&gt;.gguf</c>), so a new model version
    /// never replaces a file the generator may have open.
    /// </summary>
    public static string PathFor(ModelSpec spec, string? directory = null) =>
        Path.Combine(directory ?? DefaultDirectory,
            $"{Path.GetFileNameWithoutExtension(spec.FileName)}.{spec.Sha256[..12].ToLowerInvariant()}{Path.GetExtension(spec.FileName)}");

    /// <returns>The path of the verified model file.</returns>
    /// <exception cref="InvalidDataException">The download finished but its hash or size didn't match; the bad file is deleted.</exception>
    /// <exception cref="InsufficientDiskSpaceException">Not enough free space for the rest of the download.</exception>
    /// <exception cref="ModelDownloadStalledException">No data for <see cref="ModelInstallerOptions.StallTimeout"/>; retry to resume.</exception>
    public async Task<string> InstallAsync(
        ModelSpec spec, string? directory = null, IProgress<ModelDownloadProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var final = PathFor(spec, directory);
        Directory.CreateDirectory(Path.GetDirectoryName(final)!);

        if (File.Exists(final))
        {
            if (await IsVerifiedAsync(final, spec, cancellationToken).ConfigureAwait(false))
                return final;
            DeleteIfExists(final);
            DeleteIfExists(final + VerifiedSuffix);
        }

        var part = final + ".part";
        await DownloadAsync(spec, part, progress, cancellationToken).ConfigureAwait(false);

        if (!await HashMatchesAsync(part, spec.Sha256, cancellationToken).ConfigureAwait(false))
        {
            Discard(part);
            throw new InvalidDataException($"SHA-256 mismatch for {spec.FileName}; the download was discarded.");
        }

        File.Move(part, final);
        DeleteIfExists(part + MetaSuffix);
        WriteVerified(final, spec);
        return final;
    }

    /// <summary>
    /// The installed, verified model file, or null when it isn't installed. Never goes online; hashes the file only
    /// when its <c>.verified</c> record is missing or stale (first start after a manual copy).
    /// </summary>
    public static async Task<string?> FindInstalledAsync(ModelSpec spec, string? directory = null, CancellationToken cancellationToken = default)
    {
        var path = PathFor(spec, directory);
        return File.Exists(path) && await IsVerifiedAsync(path, spec, cancellationToken).ConfigureAwait(false) ? path : null;
    }

    /// <summary>
    /// An <see cref="HttpClient"/> for the real download. It goes through the system proxy (<see cref="HttpClient.DefaultProxy"/>:
    /// the Windows/IE settings, including PAC and auto-detect) and answers a proxy login challenge with the signed-in
    /// Windows account. Those credentials go to the proxy only, never to the model host. It follows HTTPS redirects from
    /// huggingface.co to its CDN (*.hf.co); see docs/MODEL.md. Stalls are handled by <see cref="ModelInstallerOptions.StallTimeout"/>,
    /// so the client has no overall timeout.
    /// </summary>
    public static HttpClient CreateHttpClient() => new(CreateHandler()) { Timeout = Timeout.InfiniteTimeSpan };

    public static SocketsHttpHandler CreateHandler() => new()
    {
        UseProxy = true,
        Proxy = null, // null = HttpClient.DefaultProxy, the system proxy.
        DefaultProxyCredentials = CredentialCache.DefaultCredentials,
        AllowAutoRedirect = true, // HTTPS to HTTPS only; SocketsHttpHandler never follows a redirect down to HTTP.
        MaxAutomaticRedirections = 5,
        UseCookies = false,
    };

    /// <summary>
    /// Installs a GGUF file the owner downloaded elsewhere (for when the download is blocked). The file is copied into the
    /// models folder and hashed on the way, then installed under the same versioned name and sidecar as a download.
    /// </summary>
    /// <param name="expected">The model it must be; null accepts any model in <see cref="ModelCatalog"/>.</param>
    /// <returns>The path of the verified model file.</returns>
    /// <exception cref="FileNotFoundException">The source file doesn't exist.</exception>
    /// <exception cref="InvalidDataException">Its size or SHA-256 doesn't match; nothing is installed.</exception>
    /// <exception cref="InsufficientDiskSpaceException">Not enough free space for the copy.</exception>
    public async Task<string> ImportAsync(
        string sourcePath, ModelSpec? expected = null, string? directory = null,
        IProgress<ModelDownloadProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(sourcePath))
            throw new FileNotFoundException($"The model file to import doesn't exist: {sourcePath}", sourcePath);

        IReadOnlyList<ModelSpec> candidates = expected is null ? ModelCatalog.All : [expected];
        var name = Path.GetFileName(sourcePath);
        var length = new FileInfo(sourcePath).Length;
        var sized = candidates.Where(c => c.SizeBytes == length).ToList();
        if (sized.Count == 0)
            throw new InvalidDataException(
                $"{name} is {length:N0} bytes, which isn't {Describe(candidates)}. Nothing was installed; see docs/MODEL.md for the exact file.");

        var folder = directory ?? DefaultDirectory;
        Directory.CreateDirectory(folder);
        EnsureFreeSpace(name, folder, length);

        var temp = Path.Combine(folder, $"import-{Guid.NewGuid():N}.tmp");
        try
        {
            string actual;
            using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                await using var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true);
                await using var target = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true);
                var buffer = new byte[1 << 20];
                long done = 0;
                int read;
                while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    hash.AppendData(buffer, 0, read);
                    await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    done += read;
                    progress?.Report(new ModelDownloadProgress(done, length));
                }
                actual = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            }

            var spec = sized.FirstOrDefault(c => string.Equals(c.Sha256, actual, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidDataException(
                    $"{name} has SHA-256 {actual}, which doesn't match {Describe(sized)} (expected {string.Join(" or ", sized.Select(c => c.Sha256))}). " +
                    "The file is damaged or a different build; nothing was installed.");

            var final = PathFor(spec, directory);
            if (File.Exists(final))
            {
                if (await IsVerifiedAsync(final, spec, cancellationToken).ConfigureAwait(false))
                    return final;
                DeleteIfExists(final);
                DeleteIfExists(final + VerifiedSuffix);
            }
            File.Move(temp, final);
            WriteVerified(final, spec);
            return final;
        }
        finally
        {
            DeleteIfExists(temp);
        }
    }

    private static string Describe(IEnumerable<ModelSpec> specs) =>
        string.Join(" or ", specs.Select(c => $"{c.FileName} ({c.SizeBytes:N0} bytes)"));

    // ---- Verified-file sidecar: skips re-hashing 2.5 GB when size, mtime and hash are already on record. ----

    private const string VerifiedSuffix = ".verified";

    private sealed record VerifiedRecord(long Size, long LastWriteUtcTicks, string Sha256);

    private static async Task<bool> IsVerifiedAsync(string path, ModelSpec spec, CancellationToken ct)
    {
        var info = new FileInfo(path);
        if (info.Length != spec.SizeBytes)
            return false;

        var record = ReadJson<VerifiedRecord>(path + VerifiedSuffix);
        if (record is not null && record.Size == info.Length && record.LastWriteUtcTicks == info.LastWriteTimeUtc.Ticks &&
            string.Equals(record.Sha256, spec.Sha256, StringComparison.OrdinalIgnoreCase))
            return true;

        if (!await HashMatchesAsync(path, spec.Sha256, ct).ConfigureAwait(false))
            return false;
        WriteVerified(path, spec);
        return true;
    }

    private static void WriteVerified(string path, ModelSpec spec)
    {
        var info = new FileInfo(path);
        WriteJson(path + VerifiedSuffix, new VerifiedRecord(info.Length, info.LastWriteTimeUtc.Ticks, spec.Sha256.ToLowerInvariant()));
    }

    // ---- Download with resume. ----

    private const string MetaSuffix = ".meta";

    /// <summary>Validators from the response that started the .part file, replayed as If-Range on resume.</summary>
    private sealed record PartRecord(string? ETag, DateTimeOffset? LastModified);

    private enum Attempt { Done, Restart }

    private async Task DownloadAsync(ModelSpec spec, string part, IProgress<ModelDownloadProgress>? progress, CancellationToken ct)
    {
        for (var restarts = 0; ; restarts++)
        {
            var existing = File.Exists(part) ? new FileInfo(part).Length : 0;
            if (existing > spec.SizeBytes)
            {
                Discard(part);
                existing = 0;
            }
            if (existing == spec.SizeBytes)
                return; // The hash check decides.

            EnsureFreeSpace(spec.FileName, Path.GetDirectoryName(part)!, spec.SizeBytes - existing);

            if (await DownloadOnceAsync(spec, part, existing, progress, ct).ConfigureAwait(false) == Attempt.Done)
                return;
            if (restarts > 0)
                throw new IOException($"The server's answer for {spec.FileName} didn't match the partial download twice; try again later.");
            Discard(part);
        }
    }

    private async Task<Attempt> DownloadOnceAsync(
        ModelSpec spec, string part, long existing, IProgress<ModelDownloadProgress>? progress, CancellationToken ct)
    {
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stall.CancelAfter(_options.StallTimeout);
        var done = existing;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, spec.Url);
            var stored = existing > 0 ? ReadJson<PartRecord>(part + MetaSuffix) : null;
            if (existing > 0)
            {
                request.Headers.Range = new RangeHeaderValue(existing, null);
                if (stored?.ETag is { } etag)
                    request.Headers.IfRange = new RangeConditionHeaderValue(etag);
                else if (stored?.LastModified is { } lastModified)
                    request.Headers.IfRange = new RangeConditionHeaderValue(lastModified);
            }

            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stall.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && existing > 0)
            {
                // "bytes */<length>" with another length: the file on the server isn't the one this .part began.
                if (response.Content.Headers.ContentRange is { Unit: "bytes", Length: { } remote } && remote != spec.SizeBytes)
                    return Attempt.Restart;
                // Otherwise: a complete .part is never asked for and a longer one is already discarded, so this one is
                // shorter than the file, and neither its size nor a hash says it is bad. Keep it.
                throw new IOException(
                    $"The server wouldn't continue the download of {spec.FileName}. The {existing:N0} bytes already downloaded were kept; try again, or import the file instead.");
            }
            response.EnsureSuccessStatusCode();

            bool append;
            if (response.StatusCode == HttpStatusCode.PartialContent)
            {
                // Only continue if the server is sending exactly the bytes after ours, of the file we expect.
                var range = response.Content.Headers.ContentRange;
                if (range is not { HasRange: true } || range.Unit != "bytes" || range.From != existing ||
                    (range.HasLength && range.Length != spec.SizeBytes))
                {
                    if (RefusedBefore(part))
                        return Attempt.Restart;
                    throw new IOException(
                        $"The server sent a different part of {spec.FileName} than was asked for. The {existing:N0} bytes already downloaded were kept; try again (a second refusal starts the download over).");
                }
                DeleteIfExists(part + RefusedSuffix);
                append = existing > 0;
                if (stored is null)
                    WriteJson(part + MetaSuffix, ValidatorsOf(response));
            }
            else
            {
                // 200: the server ignored Range, or If-Range said the file changed. Start over, but when that means
                // overwriting a partial download, only for a body that says it is the whole file: a 200 with no
                // length can be a proxy's block or sign-in page, and must not cost the bytes already here.
                var length = response.Content.Headers.ContentLength;
                if (length is not null && length != spec.SizeBytes)
                    throw new InvalidDataException($"The server sent {length:N0} bytes for {spec.FileName}; expected {spec.SizeBytes:N0}.");
                // Twice in a row means a network that never resumes (a proxy that strips Range and sends no
                // length): then starting over is the only way to ever finish, and the size and hash checks still
                // guard what arrives.
                if (existing > 0 && length is null && !RefusedBefore(part))
                    throw new InvalidDataException(
                        $"The server didn't continue the download of {spec.FileName} and didn't say how much it was sending instead " +
                        $"(a proxy or sign-in page?). The {existing:N0} bytes already downloaded were kept; try again (a second refusal starts the download over).");
                DeleteIfExists(part + RefusedSuffix);
                append = false;
                done = 0;
                WriteJson(part + MetaSuffix, ValidatorsOf(response));
            }

            await using var source = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
            await using var target = new FileStream(part, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);

            var buffer = new byte[1 << 16];
            while (true)
            {
                stall.CancelAfter(_options.StallTimeout);
                var read = await source.ReadAsync(buffer, stall.Token).ConfigureAwait(false);
                if (read == 0)
                    break;
                if (done + read > spec.SizeBytes)
                {
                    await target.DisposeAsync().ConfigureAwait(false);
                    Discard(part);
                    throw new InvalidDataException($"The server sent more than {spec.SizeBytes:N0} bytes for {spec.FileName}; the download was discarded.");
                }
                await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                done += read;
                progress?.Report(new ModelDownloadProgress(done, spec.SizeBytes));
            }
            return Attempt.Done;
        }
        catch (Exception e) when (stall.IsCancellationRequested && !ct.IsCancellationRequested &&
                                  e is OperationCanceledException or HttpRequestException or IOException)
        {
            // Only the stall timer fired; the caller's own cancellation propagates as OperationCanceledException.
            throw new ModelDownloadStalledException(
                $"The download of {spec.FileName} stalled (no data for {_options.StallTimeout.TotalSeconds:0} s) at {done:N0} of {spec.SizeBytes:N0} bytes. Try again to resume.", e);
        }
    }

    private static PartRecord ValidatorsOf(HttpResponseMessage response) =>
        new(response.Headers.ETag is { IsWeak: false } etag ? etag.Tag : null, response.Content.Headers.LastModified);

    private void EnsureFreeSpace(string fileName, string directory, long remaining)
    {
        if (_options.FreeSpaceProbe(directory) is not { } available)
            return;
        var required = remaining + _options.FreeSpaceMarginBytes;
        if (available < required)
            throw new InsufficientDiskSpaceException(
                $"Not enough disk space for {fileName}: it needs {Gb(required)} free in {directory} " +
                $"(including {Gb(_options.FreeSpaceMarginBytes)} to spare) but only {Gb(available)} is free. Free up space and try again.",
                required, available);
    }

    private static string Gb(long bytes) => (bytes / 1e9).ToString("0.0#", CultureInfo.InvariantCulture) + " GB";

    // ---- Helpers. ----

    private static async Task<bool> HashMatchesAsync(string path, string expectedHex, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true);
        var hash = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
        return string.Equals(Convert.ToHexString(hash), expectedHex, StringComparison.OrdinalIgnoreCase);
    }

    private const string RefusedSuffix = ".refused";

    /// <summary>True when the last try to resume this partial download was refused too (a marker file next to it,
    /// removed here, by a resume that works, and with the partial file). The first refusal leaves the marker.</summary>
    private static bool RefusedBefore(string part)
    {
        var marker = part + RefusedSuffix;
        if (File.Exists(marker))
        {
            File.Delete(marker);
            return true;
        }
        File.WriteAllBytes(marker, []);
        return false;
    }

    private static void Discard(string part)
    {
        DeleteIfExists(part);
        DeleteIfExists(part + RefusedSuffix);
        DeleteIfExists(part + MetaSuffix);
    }

    private static void DeleteIfExists(string path)
    {
        if (File.Exists(path))
            File.Delete(path);
    }

    private static T? ReadJson<T>(string path) where T : class
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path)) : null;
        }
        catch (Exception e) when (e is JsonException or IOException or NotSupportedException)
        {
            return null; // A damaged sidecar only costs a re-hash or a restart.
        }
    }

    private static void WriteJson<T>(string path, T value) => File.WriteAllText(path, JsonSerializer.Serialize(value));
}
