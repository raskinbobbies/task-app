using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using TaskApp.Ui.Settings;
using TaskApp.Ui.Updates;

namespace TaskApp.Ui.Tests;

public sealed class AppUpdaterTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "taskapp-updater-tests-" + Guid.NewGuid().ToString("N"));
    private const string SetupUrl = "https://github.com/raskinbobbies/task-app/releases/download/v0.1.0-preview.14/TaskSetup-0.1.0.exe";
    private const string SumsUrl = "https://github.com/raskinbobbies/task-app/releases/download/v0.1.0-preview.14/SHA256SUMS.txt";

    [Fact]
    public void Releases_api_url_asks_for_100_releases_so_newer_ones_past_30_are_never_missed() =>
        Assert.EndsWith("releases?per_page=100", GitHubReleaseUpdater.ReleasesApiUrl);

    [Fact]
    public void ReleaseVersion_orders_prereleases_and_stable_versions_correctly()
    {
        var tags = new[] { "v0.1.0-preview.9", "v0.1.0-preview.10", "v0.1.0-preview.13", "v0.1.0-preview.14", "v0.1.0-preview.99", "v0.1.0", "v0.2.0-preview.1", "v0.2.0" };
        var parsed = tags.Select(t => { Assert.True(ReleaseVersion.TryParse(t, out var v), t); return v; }).ToArray();
        for (var i = 0; i < parsed.Length - 1; i++)
        {
            Assert.True(parsed[i] < parsed[i + 1], $"{parsed[i]} < {parsed[i + 1]}");
            Assert.True(parsed[i + 1] > parsed[i], $"{parsed[i + 1]} > {parsed[i]}");
        }
        Assert.True(ReleaseVersion.TryParse("0.1.0-preview.14+abc1234", out var withMeta));
        Assert.Equal(parsed[3], withMeta);
    }

    [Theory]
    [InlineData("v0.1.0-preview.14+abc123", "v0.1.0-preview.14")]
    [InlineData("0.1.0+deadbeef", "v0.1.0")]
    [InlineData("", null)]
    public void AppVersion_strips_build_metadata(string? raw, string? expected) =>
        Assert.Equal(expected, AppVersion.FromInformationalVersion(raw));

    [Theory]
    [InlineData(SetupUrl, true)]
    [InlineData("https://objects.githubusercontent.com/assets/TaskSetup-0.1.0.exe", true)]
    [InlineData("https://release-assets.githubusercontent.com/assets/TaskSetup-0.1.0.exe", true)]
    [InlineData("http://github.com/raskinbobbies/task-app/releases/download/v0.1.0/TaskSetup-0.1.0.exe", false)]
    [InlineData("https://github.com/other-org/task-app/releases/download/v0.1.0/TaskSetup-0.1.0.exe", false)]
    [InlineData("https://evil.example.test/TaskSetup-0.1.0.exe", false)]
    public void IsTrustedAssetUrl_enforces_https_and_allowed_hosts(string url, bool expected) =>
        Assert.Equal(expected, GitHubReleaseUpdater.IsTrustedAssetUrl(new Uri(url)));

    [Fact]
    public async Task Valid_download_with_matching_SHA256SUMS_succeeds()
    {
        var payload = Encoding.UTF8.GetBytes("fake-inno-setup-binary-payload");
        var sha = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        using var http = new HttpClient(new StubHandler(req =>
        {
            Assert.Contains("TaskApp", req.Headers.UserAgent.ToString());
            return req.RequestUri!.AbsoluteUri switch
            {
                GitHubReleaseUpdater.ReleasesApiUrl => Json(ReleaseJson("v0.1.0-preview.14", SetupUrl, SumsUrl)),
                SumsUrl => Text($"{sha}  TaskSetup-0.1.0.exe\n"),
                SetupUrl => Bytes(payload),
                _ => new(HttpStatusCode.NotFound),
            };
        }));
        using var updater = new GitHubReleaseUpdater(http, _tempRoot);
        Assert.True(ReleaseVersion.TryParse("v0.1.0-preview.13", out var current));

        var check = await updater.CheckLatestAsync(current);
        Assert.Equal(UpdateCheckStatus.UpdateAvailable, check.Status);
        var download = await updater.DownloadAndVerifyAsync(check.Release!);
        Assert.True(download.Success, download.Error);
        Assert.Equal(payload, await File.ReadAllBytesAsync(download.InstallerPath!));
    }

    [Fact]
    public async Task CheckLatestAsync_selects_highest_semver_release_and_skips_drafts()
    {
        static string Entry(string tag, bool draft = false) =>
            $"{{ \"tag_name\": \"{tag}\", \"draft\": {(draft ? "true" : "false")}, \"assets\": [{{ \"name\": \"TaskSetup-0.1.0.exe\", \"browser_download_url\": \"https://github.com/raskinbobbies/task-app/releases/download/{tag}/TaskSetup-0.1.0.exe\" }}, {{ \"name\": \"SHA256SUMS.txt\", \"browser_download_url\": \"https://github.com/raskinbobbies/task-app/releases/download/{tag}/SHA256SUMS.txt\" }}] }}";

        var body = "[" + string.Join(", ",
            Entry("v0.1.0-preview.9"),
            Entry("v0.1.0-preview.8"),
            Entry("not-a-semver"),
            Entry("v0.1.0-preview.10"),
            Entry("v0.1.0-preview.99", draft: true)) + "]";

        Uri? requestedUri = null;
        using var http = new HttpClient(new StubHandler(req =>
        {
            requestedUri = req.RequestUri;
            return req.RequestUri!.AbsoluteUri == GitHubReleaseUpdater.ReleasesApiUrl
                ? Json(body)
                : new(HttpStatusCode.NotFound);
        }));
        using var updater = new GitHubReleaseUpdater(http, _tempRoot);
        Assert.True(ReleaseVersion.TryParse("v0.1.0-preview.9", out var current));

        var check = await updater.CheckLatestAsync(current);

        Assert.Equal(GitHubReleaseUpdater.ReleasesApiUrl, requestedUri?.AbsoluteUri);
        Assert.Equal(UpdateCheckStatus.UpdateAvailable, check.Status);
        Assert.NotNull(check.Release);
        Assert.Equal("v0.1.0-preview.10", check.Release!.Tag);
        Assert.Equal(new ReleaseVersion(0, 1, 0, ["preview", "10"]), check.Release.Version);
        Assert.Equal(
            "https://github.com/raskinbobbies/task-app/releases/download/v0.1.0-preview.10/TaskSetup-0.1.0.exe",
            check.Release.SetupDownloadUrl.AbsoluteUri);
    }

    [Fact]
    public async Task Hash_mismatch_fails_closed_and_deletes_downloaded_file()
    {
        var payload = Encoding.UTF8.GetBytes("tampered-installer-bytes");
        using var http = new HttpClient(new StubHandler(req => req.RequestUri!.AbsoluteUri switch
        {
            SumsUrl => Text($"{new string('a', 64)}  TaskSetup-0.1.0.exe\n"),
            SetupUrl => Bytes(payload),
            _ => new(HttpStatusCode.NotFound),
        }));
        using var updater = new GitHubReleaseUpdater(http, _tempRoot);
        var release = new ReleaseInfo("v0.1.0-preview.14", new ReleaseVersion(0, 1, 0, ["preview", "14"]),
            "TaskSetup-0.1.0.exe", new Uri(SetupUrl), new Uri(SumsUrl));

        var download = await updater.DownloadAndVerifyAsync(release);
        Assert.False(download.Success);
        Assert.Contains("SHA-256", download.Error);
        Assert.True(!Directory.Exists(_tempRoot) || Directory.GetFiles(_tempRoot, "*.exe", SearchOption.AllDirectories).Length == 0);
    }

    [Fact]
    public async Task Missing_SHA256SUMS_fails_closed()
    {
        using var http = new HttpClient(new StubHandler(_ => Json(ReleaseJson("v0.1.0-preview.14", SetupUrl, null))));
        using var updater = new GitHubReleaseUpdater(http, _tempRoot);
        Assert.True(ReleaseVersion.TryParse("v0.1.0-preview.13", out var current));

        var check = await updater.CheckLatestAsync(current);
        Assert.Equal(UpdateCheckStatus.UpdateAvailable, check.Status);
        var download = await updater.DownloadAndVerifyAsync(check.Release!);
        Assert.False(download.Success);
        Assert.Contains("SHA256SUMS.txt", download.Error);
    }

    [Fact]
    public async Task Non_https_or_untrusted_asset_host_is_rejected()
    {
        using var http = new HttpClient(new StubHandler(_ => Json(ReleaseJson("v0.1.0-preview.14", "https://evil.example.test/TaskSetup-0.1.0.exe", SumsUrl))));
        using var updater = new GitHubReleaseUpdater(http, _tempRoot);
        Assert.True(ReleaseVersion.TryParse("v0.1.0-preview.13", out var current));

        var check = await updater.CheckLatestAsync(current);
        Assert.Equal(UpdateCheckStatus.Failed, check.Status);
        Assert.Contains("not trusted", check.Error);

        var direct = await updater.DownloadAndVerifyAsync(new ReleaseInfo("v0.1.0-preview.14", new ReleaseVersion(0, 1, 0, ["preview", "14"]),
            "TaskSetup-0.1.0.exe", new Uri("http://github.com/raskinbobbies/task-app/releases/download/v0.1.0/TaskSetup-0.1.0.exe"), new Uri(SumsUrl)));
        Assert.False(direct.Success);
        Assert.Contains("not trusted", direct.Error);
    }

    [Fact]
    public async Task Network_error_fails_gracefully_without_throwing()
    {
        using var http = new HttpClient(new StubHandler(_ => throw new HttpRequestException("offline")));
        using var updater = new GitHubReleaseUpdater(http, _tempRoot);
        Assert.True(ReleaseVersion.TryParse("v0.1.0-preview.13", out var current));

        var check = await updater.CheckLatestAsync(current);
        Assert.Equal(UpdateCheckStatus.Failed, check.Status);
        Assert.Equal("Couldn't check for updates", check.Error);
    }

    [Fact]
    public async Task UpdateViewModel_surfaces_update_and_launches_verified_installer()
    {
        var release = new ReleaseInfo("v0.1.0-preview.14", new ReleaseVersion(0, 1, 0, ["preview", "14"]),
            "TaskSetup-0.1.0.exe", new Uri(SetupUrl), new Uri(SumsUrl));
        string? launched = null, notified = null;
        var vm = new UpdateViewModel(new FakeClient(new(UpdateCheckStatus.UpdateAvailable, release), new(true, @"C:\Temp\TaskSetup-0.1.0.exe")),
            p => { launched = p; return true; }, currentTag: "v0.1.0-preview.13");
        vm.UpdateAvailableChanged += tag => notified = tag;

        await vm.CheckQuietlyAsync();
        Assert.True(vm.HasUpdate);
        Assert.Equal("Update available: v0.1.0-preview.14", vm.StatusText);
        Assert.Equal("v0.1.0-preview.14", notified);

        await vm.InstallAsync();
        Assert.Equal(@"C:\Temp\TaskSetup-0.1.0.exe", launched);
    }

    [Fact]
    public void CheckForUpdates_defaults_to_true_and_round_trips()
    {
        var store = new SettingsStore(Path.Combine(_tempRoot, "settings.json"));
        Assert.True(store.Load().Settings.CheckForUpdates);
        store.Save(new AppSettings { CheckForUpdates = false });
        Assert.False(store.Load().Settings.CheckForUpdates);
    }

    [Fact]
    public async Task DownloadAndVerifyAsync_follows_trusted_redirect_and_rejects_untrusted_redirect()
    {
        var payload = "trusted-installer-bytes"u8.ToArray();
        var hash = Convert.ToHexStringLower(SHA256.HashData(payload));
        var cdnUrl = "https://objects.githubusercontent.com/task-app/TaskSetup-0.1.0.exe";
        var release = new ReleaseInfo("v0.1.0-preview.14", new ReleaseVersion(0, 1, 0, ["preview", "14"]),
            "TaskSetup-0.1.0.exe", new Uri(SetupUrl), new Uri(SumsUrl));

        using var okHttp = new HttpClient(new StubHandler(req =>
        {
            var u = req.RequestUri!.AbsoluteUri;
            if (u == SumsUrl) return Text($"{hash}  TaskSetup-0.1.0.exe\n");
            if (u == SetupUrl) return new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri(cdnUrl) } };
            if (u == cdnUrl) return Bytes(payload);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));
        using var okUpdater = new GitHubReleaseUpdater(okHttp, _tempRoot);
        var ok = await okUpdater.DownloadAndVerifyAsync(release);
        Assert.True(ok.Success);
        Assert.True(File.Exists(ok.InstallerPath));

        var hitEvil = false;
        using var badHttp = new HttpClient(new StubHandler(req =>
        {
            var u = req.RequestUri!.AbsoluteUri;
            if (u == SumsUrl) return Text($"{hash}  TaskSetup-0.1.0.exe\n");
            if (u == SetupUrl) return new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri("https://evil.example.com/TaskSetup-0.1.0.exe") } };
            hitEvil = true;
            return Bytes(payload);
        }));
        using var badUpdater = new GitHubReleaseUpdater(badHttp, _tempRoot);
        var bad = await badUpdater.DownloadAndVerifyAsync(release);
        Assert.False(bad.Success);
        Assert.False(hitEvil);
    }

    [Fact]
    public void UpdateRelaunch_marker_overrides_background_start_once_and_deletes_itself()
    {
        var markerPath = UpdateRelaunch.MarkerPath(_tempRoot);

        // Without marker, background flag behaves normally.
        Assert.True(UpdateRelaunch.ShouldStartInTray(backgroundArg: true, _tempRoot));
        Assert.False(UpdateRelaunch.ShouldStartInTray(backgroundArg: false, _tempRoot));

        // With marker, background start is overridden to visible and marker is deleted.
        Assert.True(UpdateRelaunch.WriteMarker(_tempRoot));
        Assert.True(File.Exists(markerPath));
        Assert.False(UpdateRelaunch.ShouldStartInTray(backgroundArg: true, _tempRoot));
        Assert.False(File.Exists(markerPath));

        // One-shot: subsequent background start goes to tray again.
        Assert.True(UpdateRelaunch.ShouldStartInTray(backgroundArg: true, _tempRoot));

        // Even when relaunched visibly (without --background), the marker is still consumed.
        Assert.True(UpdateRelaunch.WriteMarker(_tempRoot));
        Assert.False(UpdateRelaunch.ShouldStartInTray(backgroundArg: false, _tempRoot));
        Assert.False(File.Exists(markerPath));
        Assert.True(UpdateRelaunch.ShouldStartInTray(backgroundArg: true, _tempRoot));

        // ClearMarker removes a marker written before a failed installer launch.
        Assert.True(UpdateRelaunch.WriteMarker(_tempRoot));
        UpdateRelaunch.ClearMarker(_tempRoot);
        Assert.False(File.Exists(markerPath));
    }

    private static string ReleaseJson(string tag, string setupUrl, string? sumsUrl) =>
        $"[{{ \"tag_name\": \"{tag}\", \"draft\": false, \"assets\": [{(sumsUrl is null ? $"{{ \"name\": \"TaskSetup-0.1.0.exe\", \"browser_download_url\": \"{setupUrl}\" }}" : $"{{ \"name\": \"TaskSetup-0.1.0.exe\", \"browser_download_url\": \"{setupUrl}\" }}, {{ \"name\": \"SHA256SUMS.txt\", \"browser_download_url\": \"{sumsUrl}\" }}")}] }}]";

    private static HttpResponseMessage Json(string s) => new(HttpStatusCode.OK) { Content = new StringContent(s, Encoding.UTF8, "application/json") };
    private static HttpResponseMessage Text(string s) => new(HttpStatusCode.OK) { Content = new StringContent(s, Encoding.UTF8, "text/plain") };
    private static HttpResponseMessage Bytes(byte[] b) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(b) };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var r = respond(request);
            r.RequestMessage ??= request;
            return Task.FromResult(r);
        }
    }

    private sealed class FakeClient(UpdateCheckResult check, UpdateDownloadResult download) : IUpdateClient
    {
        public Task<UpdateCheckResult> CheckLatestAsync(ReleaseVersion currentVersion, CancellationToken ct = default) => Task.FromResult(check);
        public Task<UpdateDownloadResult> DownloadAndVerifyAsync(ReleaseInfo release, IProgress<double>? progress = null, CancellationToken ct = default) => Task.FromResult(download);
    }

    public void Dispose() { if (Directory.Exists(_tempRoot)) try { Directory.Delete(_tempRoot, true); } catch (IOException) { } }
}
