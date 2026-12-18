using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace TaskApp.Ui.Updates;

/// <summary>SemVer 2.0.0 release version with optional prerelease tags (e.g. <c>v0.1.0-preview.14</c>).</summary>
public sealed class ReleaseVersion : IComparable<ReleaseVersion>, IEquatable<ReleaseVersion>
{
    public int Major { get; }
    public int Minor { get; }
    public int Patch { get; }
    public IReadOnlyList<string> Prerelease { get; }
    public bool IsPrerelease => Prerelease.Count > 0;

    public ReleaseVersion(int major, int minor, int patch, IReadOnlyList<string>? prerelease = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(major);
        ArgumentOutOfRangeException.ThrowIfNegative(minor);
        ArgumentOutOfRangeException.ThrowIfNegative(patch);
        (Major, Minor, Patch) = (major, minor, patch);
        Prerelease = prerelease is { Count: > 0 } ? prerelease.ToArray() : [];
    }

    public static bool TryParse(string? text, out ReleaseVersion version)
    {
        version = null!;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var s = text.Trim();
        if (s[0] is 'v' or 'V') s = s[1..];
        var plus = s.IndexOf('+');
        if (plus >= 0) s = s[..plus];

        var dash = s.IndexOf('-');
        var core = dash >= 0 ? s[..dash] : s;
        string[] prerelease = [];
        if (dash >= 0)
        {
            var pre = s[(dash + 1)..];
            if (pre.Length == 0) return false;
            prerelease = pre.Split('.');
            if (prerelease.Any(p => p.Length == 0 || !p.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or '-')))
                return false;
        }

        var nums = core.Split('.');
        if (nums.Length != 3
            || !int.TryParse(nums[0], NumberStyles.None, CultureInfo.InvariantCulture, out var major)
            || !int.TryParse(nums[1], NumberStyles.None, CultureInfo.InvariantCulture, out var minor)
            || !int.TryParse(nums[2], NumberStyles.None, CultureInfo.InvariantCulture, out var patch))
            return false;

        version = new ReleaseVersion(major, minor, patch, prerelease);
        return true;
    }

    public int CompareTo(ReleaseVersion? other)
    {
        if (other is null) return 1;
        var cmp = Major.CompareTo(other.Major);
        if (cmp != 0) return cmp;
        cmp = Minor.CompareTo(other.Minor);
        if (cmp != 0) return cmp;
        cmp = Patch.CompareTo(other.Patch);
        if (cmp != 0) return cmp;
        if (!IsPrerelease && !other.IsPrerelease) return 0;
        if (!IsPrerelease) return 1;
        if (!other.IsPrerelease) return -1;

        var count = Math.Min(Prerelease.Count, other.Prerelease.Count);
        for (var i = 0; i < count; i++)
        {
            cmp = ComparePart(Prerelease[i], other.Prerelease[i]);
            if (cmp != 0) return cmp;
        }
        return Prerelease.Count.CompareTo(other.Prerelease.Count);
    }

    private static int ComparePart(string a, string b)
    {
        var (aNum, bNum) = (IsDigits(a), IsDigits(b));
        if (aNum && bNum)
        {
            var (at, bt) = (a.TrimStart('0'), b.TrimStart('0'));
            var len = at.Length.CompareTo(bt.Length);
            return len != 0 ? len : string.CompareOrdinal(at, bt);
        }
        return aNum != bNum ? (aNum ? -1 : 1) : string.CompareOrdinal(a, b);
    }

    private static bool IsDigits(string s) => s.Length > 0 && s.All(c => c is >= '0' and <= '9');

    public bool Equals(ReleaseVersion? other) => other is not null && CompareTo(other) == 0;
    public override bool Equals(object? obj) => obj is ReleaseVersion other && Equals(other);
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Major); hash.Add(Minor); hash.Add(Patch);
        foreach (var p in Prerelease) hash.Add(IsDigits(p) ? p.TrimStart('0') : p, StringComparer.Ordinal);
        return hash.ToHashCode();
    }

    public static bool operator ==(ReleaseVersion? l, ReleaseVersion? r) => Equals(l, r);
    public static bool operator !=(ReleaseVersion? l, ReleaseVersion? r) => !Equals(l, r);
    public static bool operator <(ReleaseVersion l, ReleaseVersion r) => l.CompareTo(r) < 0;
    public static bool operator >(ReleaseVersion l, ReleaseVersion r) => l.CompareTo(r) > 0;
    public static bool operator <=(ReleaseVersion l, ReleaseVersion r) => l.CompareTo(r) <= 0;
    public static bool operator >=(ReleaseVersion l, ReleaseVersion r) => l.CompareTo(r) >= 0;
    public override string ToString() => IsPrerelease ? $"v{Major}.{Minor}.{Patch}-{string.Join('.', Prerelease)}" : $"v{Major}.{Minor}.{Patch}";
}

/// <summary>Reads the running app's release tag from <see cref="AssemblyInformationalVersionAttribute"/>.</summary>
public static class AppVersion
{
    public static string CurrentTag => Current();

    public static string Current(Assembly? assembly = null)
    {
        assembly ??= Assembly.GetEntryAssembly() ?? typeof(AppVersion).Assembly;
        var info = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (FromInformationalVersion(info) is { } parsed) return parsed;
        var v = assembly.GetName().Version;
        return v is not null ? $"v{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}" : "v0.1.0";
    }

    public static string? FromInformationalVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim();
        var plus = s.IndexOf('+');
        if (plus >= 0) s = s[..plus].Trim();
        if (s.Length == 0) return null;
        return ReleaseVersion.TryParse(s, out var parsed) ? parsed.ToString() : s;
    }
}

public sealed record ReleaseInfo(string Tag, ReleaseVersion Version, string SetupFileName, Uri SetupDownloadUrl, Uri? ChecksumsDownloadUrl, Uri? ReleasePageUrl = null);
public enum UpdateCheckStatus { UpToDate, UpdateAvailable, Failed }
public sealed record UpdateCheckResult(UpdateCheckStatus Status, ReleaseInfo? Release = null, string? Error = null);
public sealed record UpdateDownloadResult(bool Success, string? InstallerPath = null, string? Error = null);

public interface IUpdateClient
{
    Task<UpdateCheckResult> CheckLatestAsync(ReleaseVersion currentVersion, CancellationToken cancellationToken = default);
    Task<UpdateDownloadResult> DownloadAndVerifyAsync(ReleaseInfo release, IProgress<double>? progress = null, CancellationToken cancellationToken = default);
}

/// <summary>GitHub Releases client for <c>raskinbobbies/task-app</c> using Inno Setup + <c>SHA256SUMS.txt</c>.</summary>
public sealed class GitHubReleaseUpdater : IUpdateClient, IDisposable
{
    public const string ReleasesApiUrl = "https://api.github.com/repos/raskinbobbies/task-app/releases?per_page=100";
    public const string UserAgent = "TaskApp";
    public static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(5);

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly string _tempRoot;

    public GitHubReleaseUpdater(HttpClient? httpClient = null, string? tempRoot = null)
    {
        _ownsHttp = httpClient is null;
        _http = httpClient ?? new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        _tempRoot = tempRoot ?? Path.GetTempPath();
    }

    public static bool IsTrustedAssetUrl(Uri? uri)
    {
        if (uri is null || !uri.IsAbsoluteUri || !uri.IsDefaultPort || !string.IsNullOrEmpty(uri.UserInfo)) return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
        if (uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
            return uri.AbsolutePath.StartsWith("/raskinbobbies/task-app/", StringComparison.OrdinalIgnoreCase);
        return uri.Host.Equals("objects.githubusercontent.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.Equals("release-assets.githubusercontent.com", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsSafeSetupFileName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && Path.GetFileName(name) == name && !name.Contains("..", StringComparison.Ordinal)
        && name.StartsWith("TaskSetup-", StringComparison.OrdinalIgnoreCase)
        && !name.StartsWith("TaskSetup-Test-", StringComparison.OrdinalIgnoreCase)
        && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);

    public async Task<UpdateCheckResult> CheckLatestAsync(ReleaseVersion currentVersion, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(currentVersion);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(CheckTimeout);
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, ReleasesApiUrl);
            req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            req.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return new(UpdateCheckStatus.Failed, Error: "Couldn't check for updates");

            await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cts.Token).ConfigureAwait(false);
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
                return new(UpdateCheckStatus.UpToDate);

            JsonElement? bestRelease = null;
            string? bestTag = null;
            ReleaseVersion? bestVersion = null;
            foreach (var candidate in doc.RootElement.EnumerateArray())
            {
                if (candidate.ValueKind != JsonValueKind.Object) continue;
                if (candidate.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True) continue;
                var candidateTag = candidate.TryGetProperty("tag_name", out var tagProp) && tagProp.ValueKind == JsonValueKind.String ? tagProp.GetString() : null;
                if (!ReleaseVersion.TryParse(candidateTag, out var candidateVersion)) continue;
                if (bestVersion is null || candidateVersion > bestVersion)
                {
                    bestRelease = candidate;
                    bestTag = candidateTag;
                    bestVersion = candidateVersion;
                }
            }

            if (bestRelease is null || bestVersion is null || bestVersion <= currentVersion)
                return new(UpdateCheckStatus.UpToDate);

            var release = bestRelease.Value;
            var tag = bestTag!;
            var latest = bestVersion;

            string? setupName = null;
            Uri? setupUrl = null, sumsUrl = null;
            if (release.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in assets.EnumerateArray())
                {
                    var name = a.TryGetProperty("name", out var n) ? n.GetString() : null;
                    var rawUrl = a.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
                    if (string.IsNullOrWhiteSpace(name) || !Uri.TryCreate(rawUrl, UriKind.Absolute, out var assetUri)) continue;
                    if (setupUrl is null && IsSafeSetupFileName(name)) (setupName, setupUrl) = (name, assetUri);
                    else if (sumsUrl is null && name.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase)) sumsUrl = assetUri;
                }
            }

            if (setupName is null || setupUrl is null) return new(UpdateCheckStatus.Failed, Error: "Couldn't find an installer in the latest release.");
            if (!IsTrustedAssetUrl(setupUrl)) return new(UpdateCheckStatus.Failed, Error: "Update download URL is not trusted.");
            if (sumsUrl is not null && !IsTrustedAssetUrl(sumsUrl)) return new(UpdateCheckStatus.Failed, Error: "Update checksums URL is not trusted.");

            Uri? pageUrl = release.TryGetProperty("html_url", out var html) && Uri.TryCreate(html.GetString(), UriKind.Absolute, out var p) && IsTrustedAssetUrl(p) ? p : null;
            return new(UpdateCheckStatus.UpdateAvailable, new ReleaseInfo(tag!, latest, setupName, setupUrl, sumsUrl, pageUrl));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or IOException)
        {
            return new(UpdateCheckStatus.Failed, Error: "Couldn't check for updates");
        }
    }

    public async Task<UpdateDownloadResult> DownloadAndVerifyAsync(ReleaseInfo release, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(release);
        if (!IsSafeSetupFileName(release.SetupFileName)) return new(false, Error: "Update installer filename is invalid.");
        if (!IsTrustedAssetUrl(release.SetupDownloadUrl)) return new(false, Error: "Update download URL is not trusted.");
        if (release.ChecksumsDownloadUrl is null) return new(false, Error: "Update is missing SHA256SUMS.txt and cannot be verified.");
        if (!IsTrustedAssetUrl(release.ChecksumsDownloadUrl)) return new(false, Error: "Update checksums URL is not trusted.");

        var dir = Path.Combine(_tempRoot, $"TaskUpdate-{Guid.NewGuid():N}");
        var exePath = Path.Combine(dir, release.SetupFileName);
        var sumsPath = Path.Combine(dir, "SHA256SUMS.txt");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(DownloadTimeout);

        try
        {
            Directory.CreateDirectory(dir);
            if (!await DownloadFileAsync(release.ChecksumsDownloadUrl, sumsPath, null, cts.Token).ConfigureAwait(false))
                return FailAndCleanup(dir, exePath, "Couldn't download SHA256SUMS.txt.");
            var sumsText = await File.ReadAllTextAsync(sumsPath, cts.Token).ConfigureAwait(false);
            if (!TryParseExpectedSha256(sumsText, release.SetupFileName, out var expected))
                return FailAndCleanup(dir, exePath, "SHA256SUMS.txt is missing a checksum for the installer.");
            if (!await DownloadFileAsync(release.SetupDownloadUrl, exePath, progress, cts.Token).ConfigureAwait(false))
                return FailAndCleanup(dir, exePath, "Couldn't download the update installer.");

            byte[] actual;
            await using (var fs = File.OpenRead(exePath))
                actual = await SHA256.HashDataAsync(fs, cts.Token).ConfigureAwait(false);
            if (!CryptographicOperations.FixedTimeEquals(expected, actual))
                return FailAndCleanup(dir, exePath, "Downloaded installer failed SHA-256 verification.");
            return new(true, exePath);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Cleanup(dir, exePath);
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or UnauthorizedAccessException)
        {
            return FailAndCleanup(dir, exePath, "Couldn't download the update installer.");
        }
    }

    private const int MaxRedirects = 5;

    private async Task<bool> DownloadFileAsync(Uri url, string destPath, IProgress<double>? progress, CancellationToken ct)
    {
        var current = url;
        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            if (!IsTrustedAssetUrl(current)) return false;
            using var req = new HttpRequestMessage(HttpMethod.Get, current);
            req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            var code = (int)resp.StatusCode;
            if (code is 301 or 302 or 303 or 307 or 308)
            {
                if (hop == MaxRedirects || resp.Headers.Location is not { } loc) return false;
                var next = loc.IsAbsoluteUri ? loc : new Uri(current, loc);
                if (!IsTrustedAssetUrl(next)) return false;
                current = next;
                continue;
            }
            if (!resp.IsSuccessStatusCode) return false;
            if (resp.RequestMessage?.RequestUri is not { } finalUri || !IsTrustedAssetUrl(finalUri)) return false;

            var total = resp.Content.Headers.ContentLength;
            await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using var dst = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            var buf = new byte[81920];
            long done = 0;
            int n;
            while ((n = await src.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
            {
                await dst.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                done += n;
                if (progress is not null && total is > 0) progress.Report(Math.Clamp((double)done / total.Value, 0, 1));
            }
            return true;
        }
        return false;
    }

    public static bool TryParseExpectedSha256(string checksumsText, string fileName, out byte[] hash)
    {
        hash = [];
        if (string.IsNullOrWhiteSpace(checksumsText) || string.IsNullOrWhiteSpace(fileName)) return false;
        using var reader = new StringReader(checksumsText);
        while (reader.ReadLine() is { } line)
        {
            var t = line.Trim();
            if (t.Length < 66 || t[0] == '#' || t.IndexOfAny([' ', '\t']) != 64) continue;
            var rest = t[64..].TrimStart(' ', '\t');
            if (rest.StartsWith('*')) rest = rest[1..];
            if (!rest.Equals(fileName, StringComparison.OrdinalIgnoreCase)) continue;
            try { hash = Convert.FromHexString(t[..64]); return hash.Length == 32; }
            catch (FormatException) { return false; }
        }
        return false;
    }

    private static UpdateDownloadResult FailAndCleanup(string dir, string exePath, string error)
    {
        Cleanup(dir, exePath);
        return new(false, Error: error);
    }

    private static void Cleanup(string dir, string exePath)
    {
        try { if (File.Exists(exePath)) File.Delete(exePath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    public void Dispose() { if (_ownsHttp) _http.Dispose(); }
}
