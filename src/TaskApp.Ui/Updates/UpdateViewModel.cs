namespace TaskApp.Ui.Updates;

/// <summary>Shared update state for Settings and the quiet startup check.</summary>
public sealed class UpdateViewModel : Observable
{
    private readonly IUpdateClient _client;
    private readonly Func<string, bool> _launchInstaller;
    private readonly Action<Action> _post;
    private readonly ReleaseVersion _currentVersion;
    private bool _checking, _downloading;
    private string _statusText = "";
    private ReleaseInfo? _availableRelease;

    public UpdateViewModel(IUpdateClient client, Func<string, bool> launchInstaller, string? currentTag = null, Action<Action>? post = null)
    {
        (_client, _launchInstaller, _post) = (client, launchInstaller, post ?? (a => a()));
        CurrentVersionText = string.IsNullOrWhiteSpace(currentTag) ? AppVersion.CurrentTag : currentTag;
        _currentVersion = ReleaseVersion.TryParse(CurrentVersionText, out var parsed) ? parsed : new ReleaseVersion(0, 1, 0);
        CheckCommand = new AsyncCommand(() => CheckAsync(quiet: false), () => !IsBusy);
        InstallCommand = new AsyncCommand(() => InstallAsync(), () => CanInstall);
    }

    public string CurrentVersionText { get; }
    public string CurrentVersionLabel => $"Current version: {CurrentVersionText}";
    public bool IsBusy => _checking || _downloading;
    public bool HasUpdate => _availableRelease is not null;
    public bool CanInstall => _availableRelease is not null && !IsBusy;
    public string StatusText { get => _statusText; private set => Set(ref _statusText, value); }
    public AsyncCommand CheckCommand { get; }
    public AsyncCommand InstallCommand { get; }

    /// <summary>Raised when a newer release becomes available (tag) or clears (null).</summary>
    public event Action<string?>? UpdateAvailableChanged;

    public Task CheckQuietlyAsync(CancellationToken cancellationToken = default) => CheckAsync(quiet: true, cancellationToken);

    public async Task CheckAsync(bool quiet = false, CancellationToken cancellationToken = default)
    {
        if (IsBusy) return;
        SetBusy(checking: true);
        if (!quiet) StatusText = "Checking…";
        try
        {
            var result = await _client.CheckLatestAsync(_currentVersion, cancellationToken).ConfigureAwait(false);
            _post(() => ApplyCheckResult(result, quiet));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            UiLog.Error("updates: check", ex);
            if (!quiet) _post(() => StatusText = "Couldn't check for updates");
        }
        finally { _post(() => SetBusy(checking: false)); }
    }

    private void ApplyCheckResult(UpdateCheckResult result, bool quiet)
    {
        if (result.Status == UpdateCheckStatus.UpdateAvailable && result.Release is { } release)
        {
            SetAvailable(release);
            StatusText = $"Update available: {release.Tag}";
        }
        else if (result.Status == UpdateCheckStatus.UpToDate)
        {
            SetAvailable(null);
            if (!quiet) StatusText = "Up to date";
        }
        else if (!quiet) StatusText = result.Error ?? "Couldn't check for updates";
    }

    public async Task InstallAsync(CancellationToken cancellationToken = default)
    {
        if (_availableRelease is not { } release || IsBusy) return;
        SetBusy(downloading: true);
        StatusText = "Downloading…";
        try
        {
            var download = await _client.DownloadAndVerifyAsync(release, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!download.Success || string.IsNullOrWhiteSpace(download.InstallerPath))
                _post(() => StatusText = download.Error ?? "Couldn't download the update.");
            else if (!_launchInstaller(download.InstallerPath))
                _post(() => StatusText = "Couldn't start the installer.");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            UiLog.Error("updates: install", ex);
            _post(() => StatusText = "Couldn't install the update.");
        }
        finally { _post(() => SetBusy(downloading: false)); }
    }

    private void SetAvailable(ReleaseInfo? release)
    {
        if (!Set(ref _availableRelease, release, nameof(HasUpdate))) return;
        Raise(nameof(CanInstall));
        InstallCommand.RaiseCanExecuteChanged();
        UpdateAvailableChanged?.Invoke(release?.Tag);
    }

    private void SetBusy(bool? checking = null, bool? downloading = null)
    {
        if (checking is { } c) _checking = c;
        if (downloading is { } d) _downloading = d;
        Raise(nameof(IsBusy));
        Raise(nameof(CanInstall));
        CheckCommand.RaiseCanExecuteChanged();
        InstallCommand.RaiseCanExecuteChanged();
    }
}

/// <summary>Fallback update client for tests where no updater is wired; never hits the network.</summary>
internal sealed class NoOpUpdateClient : IUpdateClient
{
    public Task<UpdateCheckResult> CheckLatestAsync(ReleaseVersion currentVersion, CancellationToken cancellationToken = default) =>
        Task.FromResult(new UpdateCheckResult(UpdateCheckStatus.UpToDate));
    public Task<UpdateDownloadResult> DownloadAndVerifyAsync(ReleaseInfo release, IProgress<double>? progress = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(new UpdateDownloadResult(false, Error: "Updater is not configured."));
}
