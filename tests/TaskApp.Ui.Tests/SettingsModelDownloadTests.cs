using TaskApp.Extraction;
using TaskApp.Ui.Settings;
using TaskApp.Ui.Sync;

namespace TaskApp.Ui.Tests;

/// <summary>The Download button in Settings' model section: one source of truth with the status line's download.</summary>
public sealed class SettingsModelDownloadTests
{
    private readonly FakeInstaller _installer = new();
    private readonly NoActions _actions = new();
    private readonly FakeTime _time = new();
    private readonly StatusViewModel _status;

    public SettingsModelDownloadTests() => _status = new StatusViewModel(_actions, _installer);

    private SettingsViewModel Open(StatusViewModel? status) =>
        new(new AppSettings(), "settings.json", new NoHotkeys(), _ => { }, _ => { }, _time,
            model: ModelCatalog.Default, findModel: ct => _installer.FindInstalledAsync(ct), modelInstall: status);

    /// <summary>Past the double-click guard.</summary>
    private void LetGuardPass() => _time.Now += ModelButtonCommand.PauseGuard + TimeSpan.FromMilliseconds(1);

    [Fact]
    public async Task Closing_Settings_detaches_the_button_from_the_status_lines_commands()
    {
        await _status.CheckModelAsync();
        var vm = Open(_status);
        var raised = 0;
        vm.ModelButton!.CanExecuteChanged += (_, _) => raised++;

        _status.DownloadCommand.RaiseCanExecuteChanged();
        _status.PauseCommand.RaiseCanExecuteChanged();
        Assert.Equal(2, raised); // listening while open

        vm.Dispose();
        _status.DownloadCommand.RaiseCanExecuteChanged();
        _status.PauseCommand.RaiseCanExecuteChanged();
        Assert.Equal(2, raised); // the status line's commands no longer reach the closed window's button
    }

    [Fact]
    public async Task Not_installed_offers_a_download_with_the_catalog_size()
    {
        await _status.CheckModelAsync();
        var vm = Open(_status);
        await vm.LoadAsync();

        Assert.Equal("Not installed", vm.ModelSummary);
        Assert.True(vm.ModelButtonVisible);
        Assert.Equal($"Download ({vm.ModelSize})", vm.ModelButtonText);
        Assert.True(vm.ModelButton!.CanExecute(null));
        Assert.False(vm.ModelAndDataHasProblem);
    }

    [Fact]
    public async Task Read_older_mail_notes_when_the_model_is_not_installed()
    {
        await _status.CheckModelAsync();
        var vm = Open(_status);
        await vm.LoadAsync();
        Assert.True(vm.ReadOlder.ModelMissing);
        // The note needs a mail source to read from; with one it shows.
        var withSync = new SettingsViewModel(new AppSettings(), "settings.json", new NoHotkeys(), _ => { }, _ => { }, _time,
            model: ModelCatalog.Default, findModel: ct => _installer.FindInstalledAsync(ct), modelInstall: _status,
            olderMail: new OlderMailReader((_, _, _) => Task.FromResult(new TaskApp.Pipeline.ReadBackResult(0, TaskApp.Pipeline.ReadBackEnd.Done, null))));
        await withSync.LoadAsync();
        Assert.Equal(ReadOlderMailViewModel.ModelMissingText, withSync.ReadOlder.ModelNote);
        Assert.Null(vm.ReadOlder.ModelNote); // sync off: its own line says why instead
    }

    [Fact]
    public async Task The_button_runs_the_status_lines_download_and_cancel_stops_it()
    {
        await _status.CheckModelAsync();
        var vm = Open(_status);
        await vm.LoadAsync();
        var progress = _installer.HoldDownload();

        var download = vm.ModelButton!.Execute_(null);
        Assert.Equal(1, _installer.Downloads);
        progress(new ModelDownloadProgress(1_248_640_560, 2_497_281_120));

        await WaitFor(() => vm.ModelSummary == "Downloading the model · 50%"); // Progress<T> reports a moment later
        Assert.True(vm.ModelInstalling);
        Assert.Equal(0.5, vm.ModelFraction, 2);
        Assert.Equal("Pause", vm.ModelButtonText);

        LetGuardPass();
        await vm.ModelButton!.Execute_(null);
        await download;

        Assert.False(vm.ModelInstalling);
        Assert.Equal("Not installed", vm.ModelSummary);
        Assert.Equal("Download paused. It picks up where it stopped.", vm.ModelError);
        Assert.True(vm.ModelButtonVisible);
        Assert.Equal($"Resume download ({vm.ModelSize})", vm.ModelButtonText);
        Assert.False(vm.ModelAndDataHasProblem);
    }

    [Fact]
    public async Task A_finished_download_shows_installed_and_hides_the_button()
    {
        await _status.CheckModelAsync();
        var vm = Open(_status);
        await vm.LoadAsync();

        await vm.ModelButton!.Execute_(null);

        Assert.True(vm.ModelInstalled);
        Assert.Equal($"Installed · {vm.ModelSize}", vm.ModelSummary);
        Assert.False(vm.ModelButtonVisible);
        Assert.False(vm.HasModelError);
        Assert.False(vm.ModelAndDataHasProblem);
    }

    [Fact]
    public async Task A_failed_download_shows_a_quiet_error_the_button_back_and_the_tab_dot()
    {
        await _status.CheckModelAsync();
        var vm = Open(_status);
        await vm.LoadAsync();
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        _installer.DownloadError = new HttpRequestException("offline");

        await vm.ModelButton!.Execute_(null);

        Assert.False(vm.ModelInstalled);
        Assert.Equal("Not installed", vm.ModelSummary);
        Assert.Equal("Couldn't reach the download site.", vm.ModelError); // no "import the file": Settings has no Import
        Assert.True(vm.ModelButtonVisible);
        Assert.Equal($"Resume download ({vm.ModelSize})", vm.ModelButtonText); // the partial file is kept
        Assert.True(vm.ModelAndDataHasProblem);
        Assert.Contains(nameof(SettingsViewModel.ModelAndDataHasProblem), raised);
    }

    [Fact]
    public async Task A_download_started_from_the_status_line_shows_here_while_Settings_is_open()
    {
        await _status.CheckModelAsync();
        var vm = Open(_status);
        await vm.LoadAsync();
        var progress = _installer.HoldDownload();

        var download = _status.DownloadCommand.ExecuteAsync();
        progress(new ModelDownloadProgress(249_728_112, 2_497_281_120));

        await WaitFor(() => vm.ModelSummary == "Downloading the model · 10%");
        Assert.True(vm.ModelInstalling);
        Assert.Equal("Pause", vm.ModelButtonText);

        _installer.Finish();
        await download;

        Assert.Equal($"Installed · {vm.ModelSize}", vm.ModelSummary);
        Assert.False(vm.ModelButtonVisible);
    }

    [Fact]
    public async Task Settings_opened_while_a_download_runs_picks_it_up()
    {
        await _status.CheckModelAsync();
        var progress = _installer.HoldDownload();
        var download = _status.DownloadCommand.ExecuteAsync();
        progress(new ModelDownloadProgress(1_248_640_560, 2_497_281_120));

        await WaitFor(() => _status.ModelProgress > 0.4);
        var vm = Open(_status);
        await vm.LoadAsync();

        Assert.True(vm.ModelInstalling);
        Assert.Equal("Downloading the model · 50%", vm.ModelSummary);
        _installer.Finish();
        await download;
        Assert.True(vm.ModelInstalled);
    }

    [Fact]
    public async Task An_installed_model_has_no_button()
    {
        _installer.Installed = "/models/model.gguf";
        await _status.CheckModelAsync();
        var vm = Open(_status);
        await vm.LoadAsync();

        Assert.Equal($"Installed · {vm.ModelSize}", vm.ModelSummary);
        Assert.False(vm.ModelButtonVisible);
    }

    [Fact]
    public async Task A_double_click_starts_the_download_and_does_not_pause_it()
    {
        await _status.CheckModelAsync();
        var vm = Open(_status);
        await vm.LoadAsync();
        _installer.HoldDownload();

        var download = vm.ModelButton!.Execute_(null);
        await vm.ModelButton!.Execute_(null); // the second click, a moment later

        Assert.Equal(1, _installer.Downloads);
        Assert.True(vm.ModelInstalling);
        Assert.False(download.IsCompleted);

        LetGuardPass();
        await vm.ModelButton!.Execute_(null); // a deliberate click pauses
        await download;
        Assert.False(vm.ModelInstalling);
    }

    [Fact]
    public async Task Pausing_from_Settings_then_resuming_finishes_the_download()
    {
        await _status.CheckModelAsync();
        var vm = Open(_status);
        await vm.LoadAsync();
        _installer.HoldDownload();
        var first = vm.ModelButton!.Execute_(null);
        LetGuardPass();
        await vm.ModelButton!.Execute_(null);
        await first;
        Assert.Equal($"Resume download ({vm.ModelSize})", vm.ModelButtonText);

        _installer.HoldDownload();
        var second = vm.ModelButton!.Execute_(null);
        Assert.Equal(2, _installer.Downloads);
        Assert.Equal("Pause", vm.ModelButtonText);
        _installer.Finish();
        await second;

        Assert.Equal($"Installed · {vm.ModelSize}", vm.ModelSummary);
        Assert.False(vm.ModelButtonVisible);
    }

    [Fact]
    public async Task An_installed_model_that_cant_start_shows_Installed_the_error_and_the_dot_but_no_button()
    {
        _installer.Installed = "/models/model.gguf";
        _actions.UseError = new InvalidOperationException("bad model");
        await _status.CheckModelAsync();
        var vm = Open(_status);
        await vm.LoadAsync();

        Assert.True(vm.ModelInstalled);
        Assert.Equal($"Installed · {vm.ModelSize}", vm.ModelSummary);
        Assert.Equal("The model is installed but couldn't start. Details are in the log.", vm.ModelError);
        Assert.True(vm.ModelAndDataHasProblem);
        Assert.False(vm.ModelButtonVisible);
    }

    [Fact]
    public async Task An_import_started_from_the_status_line_shows_as_copying_with_Pause()
    {
        await _status.CheckModelAsync();
        var vm = Open(_status);
        await vm.LoadAsync();
        _actions.Picked = "/downloads/model.gguf";
        var progress = _installer.HoldDownload();

        var import = _status.ImportCommand.ExecuteAsync();
        progress(new ModelDownloadProgress(1_248_640_560, 2_497_281_120));

        await WaitFor(() => vm.ModelSummary == "Copying the model · 50%");
        Assert.True(vm.ModelInstalling);
        Assert.Equal("Pause", vm.ModelButtonText);
        _installer.Finish();
        await import;

        Assert.Equal($"Installed · {vm.ModelSize}", vm.ModelSummary);
        Assert.False(vm.ModelButtonVisible);
    }

    [Fact]
    public async Task No_offer_while_the_task_list_or_mail_sync_is_off()
    {
        await _status.CheckModelAsync();
        _status.StoreFailed = true;
        var vm = Open(_status);
        await vm.LoadAsync();

        Assert.False(vm.ModelButtonVisible);
        Assert.False(vm.HasModelError);
    }

    [Fact]
    public async Task The_button_waits_for_the_status_lines_check_instead_of_showing_disabled()
    {
        var vm = Open(_status); // the status line hasn't looked yet
        await vm.LoadAsync();

        Assert.Equal("Not installed", vm.ModelSummary);
        Assert.False(vm.ModelButtonVisible);

        await _status.CheckModelAsync();

        Assert.True(vm.ModelButtonVisible);
        Assert.True(vm.ModelButton!.CanExecute(null));
    }

    [Fact]
    public async Task Without_a_status_line_there_is_no_button()
    {
        var vm = Open(null);
        await vm.LoadAsync();

        Assert.Equal("Not installed", vm.ModelSummary);
        Assert.False(vm.ModelButtonVisible);
        Assert.Null(vm.ModelButton);
    }

    [Fact]
    public async Task Closing_Settings_stops_listening_to_the_status_line()
    {
        await _status.CheckModelAsync();
        var vm = Open(_status);
        await vm.LoadAsync();
        vm.Dispose();
        var raised = 0;
        vm.PropertyChanged += (_, _) => raised++;

        await vm.ModelButton!.Execute_(null);

        Assert.Equal(0, raised);
    }

    private static Task WaitFor(Func<bool> condition) => Patience.UntilAsync(condition);

    private sealed class FakeTime : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 13, 9, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class NoHotkeys : IHotkeyRegistrar
    {
        public HotkeyRefusal? TryApply(HotkeySlot slot, string hotkey) => null;
        public string? ProblemWith(HotkeySlot slot) => null;
    }

    private sealed class NoActions : IStatusActions
    {
        public void OpenOutlook() { }
        public Task TryOutlookAgainAsync() => Task.CompletedTask;
        public string? Picked;
        public Exception? UseError;
        public string? PickModelFile() => Picked;
        public Task UseModelAsync(string path) => UseError is null ? Task.CompletedTask : Task.FromException(UseError);
        public Task RetrySkippedAsync() => Task.CompletedTask;
        public void ReadNow() { }
        public Task ClearSkippedAsync() => Task.CompletedTask;
    }

    private sealed class FakeInstaller : IModelSetup
    {
        private TaskCompletionSource<string>? _hold;
        private IProgress<ModelDownloadProgress>? _progress;
        public string? Installed;
        public int Downloads;
        public Exception? DownloadError;

        public long SizeBytes => ModelCatalog.Default.SizeBytes;
        public void Dispose() { }
        public Task<string?> FindInstalledAsync(CancellationToken ct) => Task.FromResult(Installed);
        public Task<string> ImportAsync(string file, IProgress<ModelDownloadProgress> progress, CancellationToken ct) => DownloadAsync(progress, ct);

        /// <summary>The next download waits for <see cref="Finish"/> (or a cancel); the result reports progress.</summary>
        public Action<ModelDownloadProgress> HoldDownload()
        {
            _hold = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            return p => _progress!.Report(p);
        }

        public void Finish() => _hold!.SetResult("/models/model.gguf");

        public async Task<string> DownloadAsync(IProgress<ModelDownloadProgress> progress, CancellationToken ct)
        {
            Downloads++;
            if (DownloadError is not null) throw DownloadError;
            if (_hold is null) return "/models/model.gguf";
            _progress = progress;
            using var _ = ct.Register(() => _hold.TrySetCanceled(ct));
            return await _hold.Task;
        }
    }
}

internal static class CommandExtensions
{
    /// <summary>Runs the command and returns its task (the command classes' own ExecuteAsync).</summary>
    public static Task Execute_(this System.Windows.Input.ICommand command, object? parameter) => command switch
    {
        ModelButtonCommand m => m.ExecuteAsync(parameter),
        AsyncCommand a => a.ExecuteAsync(parameter),
        _ => Task.Run(() => command.Execute(parameter)),
    };
}
