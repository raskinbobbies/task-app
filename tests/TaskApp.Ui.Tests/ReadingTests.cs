using System.Globalization;
using TaskApp.Core;
using TaskApp.Extraction;
using TaskApp.Pipeline;
using TaskApp.Ui.Settings;
using TaskApp.Ui.Sync;

namespace TaskApp.Ui.Tests;

public sealed class ReadingViewModelTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 12, 13, 0, 0, TimeSpan.Zero);
    private readonly FakeClock _clock = new(Start);
    private readonly List<bool> _applied = [];
    private readonly List<DateTimeOffset?> _saved = [];
    private readonly List<(TimeSpan Delay, Action Run, Handle Handle)> _scheduled = [];
    private readonly ReadingViewModel _vm;
    private long _sequence;
    private int _changes;

    private sealed class Handle : IDisposable
    {
        public bool Disposed;
        public void Dispose() => Disposed = true;
    }

    public ReadingViewModelTests()
    {
        _vm = new ReadingViewModel(_clock, _applied.Add, _saved.Add, (delay, run) =>
        {
            var h = new Handle();
            _scheduled.Add((delay, run, h));
            return h;
        }) { Culture = CultureInfo.InvariantCulture };
        _vm.Changed += () => _changes++;
    }

    private void Feed(int queued = 0, string? paused = null, bool polling = false) =>
        _vm.Update(new PipelineStatus([], queued, null, 0, true, paused, Polling: polling), ++_sequence);

    private void FireChecking() { var s = _scheduled[^1]; if (!s.Handle.Disposed) s.Run(); }

    [Fact]
    public void Queued_mail_the_worker_may_read_is_reading_with_a_count_that_ticks_down_to_idle()
    {
        Assert.Equal((ReadingPhase.Idle, null, null), (_vm.Phase, _vm.Text, _vm.TrayTooltip));

        Feed(queued: 3);
        Assert.Equal((ReadingPhase.Reading, "Reading mail… 3 left", "Task — reading mail (3 left)"), (_vm.Phase, _vm.Text, _vm.TrayTooltip));
        Assert.Equal(0, _vm.Progress); // 0 of 3 read
        Feed(queued: 2);
        Assert.Equal("Reading mail… 2 left", _vm.Text);
        Assert.Equal(1.0 / 3, _vm.Progress!.Value, 9);
        Feed(queued: 0);
        Assert.Equal((ReadingPhase.Idle, null, null), (_vm.Phase, _vm.Text, _vm.Progress));
    }

    [Fact]
    public void Mail_waiting_out_a_back_off_is_not_reading()
    {
        // Two queued, none due: nothing is running, so no "2 left" and no tray dot.
        _vm.Update(new PipelineStatus([], 2, null, 0, true, null, DueCount: 0), ++_sequence);
        Assert.Equal((ReadingPhase.Idle, 0), (_vm.Phase, _vm.Left));

        _vm.Update(new PipelineStatus([], 2, null, 0, true, null, DueCount: 1), ++_sequence);
        Assert.Equal((ReadingPhase.Reading, "Reading mail… 1 left"), (_vm.Phase, _vm.Text));
    }

    [Fact]
    public void A_pause_counts_all_the_waiting_mail_in_its_hint_due_or_not()
    {
        _vm.Update(new PipelineStatus([], 3, null, 0, true, null, DueCount: 1), ++_sequence);
        _vm.Pause(PauseLength.OneHour);
        Assert.Equal("3 messages are waiting. They're read after you resume.", _vm.Hint);
    }

    [Fact]
    public void The_resume_menu_text_says_until_when()
    {
        Assert.Equal("Resume reading mail", _vm.ResumeMenuText);
        _vm.Pause(PauseLength.OneHour);
        Assert.Equal("Resume reading mail (paused until 14:00)", _vm.ResumeMenuText);
        _vm.Pause(PauseLength.UntilResumed);
        Assert.Equal("Resume reading mail", _vm.ResumeMenuText);
    }

    [Fact]
    public void One_waiting_mail_shows_no_progress_bar()
    {
        Feed(queued: 1);
        Assert.Equal((ReadingPhase.Reading, null), (_vm.Phase, _vm.Progress));
    }

    [Fact]
    public void No_model_is_waiting_for_the_model_and_leaves_the_tooltip_alone()
    {
        Feed(queued: 3, paused: PipelineHost.WaitingForModel);
        Assert.Equal((ReadingPhase.WaitingForModel, "Waiting for the model · 3 left", null), (_vm.Phase, _vm.Text, _vm.TrayTooltip));
    }

    [Fact]
    public void Mail_held_for_battery_or_a_busy_model_is_not_reading()
    {
        Feed(queued: 4, paused: ConditionsRunPolicy.OnBattery);
        Assert.Equal(ReadingPhase.Idle, _vm.Phase);
        Feed(queued: 4, paused: IngestPipeline.ModelHold);
        Assert.Equal(ReadingPhase.Idle, _vm.Phase);
    }

    [Fact]
    public void A_quick_check_of_Outlook_never_shows_but_a_slow_one_does()
    {
        Feed(polling: true);
        Assert.Equal(ReadingPhase.Idle, _vm.Phase); // not yet
        Assert.Equal(ReadingViewModel.CheckingAfter, _scheduled[^1].Delay);
        Feed(polling: false); // finished in time
        Assert.True(_scheduled[^1].Handle.Disposed);
        FireChecking();
        Assert.Equal(ReadingPhase.Idle, _vm.Phase);

        Feed(polling: true);
        FireChecking(); // still reading after the delay
        Assert.Equal(("Checking Outlook…", "Task — checking Outlook"), (_vm.Text, _vm.TrayTooltip));
        Feed(polling: false);
        Assert.Equal(ReadingPhase.Idle, _vm.Phase);
    }

    [Fact]
    public void Queued_mail_wins_over_checking_so_the_count_shows()
    {
        Feed(queued: 2, polling: true);
        FireChecking();
        Assert.Equal(ReadingPhase.Reading, _vm.Phase);
    }

    [Fact]
    public void A_late_snapshot_is_ignored()
    {
        _vm.Update(new PipelineStatus([], 5, null, 0, true, null), 10);
        _vm.Update(new PipelineStatus([], 0, null, 0, true, null), 9);
        Assert.Equal(5, _vm.Left);
    }

    [Fact]
    public void Changed_is_raised_only_when_what_is_shown_changes()
    {
        Feed(queued: 3);
        var after = _changes;
        Feed(queued: 3); // a new snapshot, the same picture
        Assert.Equal(after, _changes);
        Feed(queued: 2);
        Assert.Equal(after + 1, _changes);
    }

    [Fact]
    public void Pausing_for_an_hour_holds_the_pipeline_saves_the_end_and_ends_by_itself()
    {
        Feed(queued: 2);
        _vm.Pause(PauseLength.OneHour);

        Assert.Equal([true], _applied);
        Assert.Equal([Start.AddHours(1)], _saved);
        Assert.Equal((ReadingPhase.Paused, "Mail reading paused until 14:00", "Task — mail reading paused until 14:00"),
            (_vm.Phase, _vm.Text, _vm.TrayTooltip));
        Assert.Equal("2 messages are waiting. They're read after you resume.", _vm.Hint);

        _clock.Advance(TimeSpan.FromMinutes(59));
        _vm.Tick();
        Assert.True(_vm.IsPaused);

        _clock.Advance(TimeSpan.FromMinutes(1));
        _vm.Tick();
        Assert.False(_vm.IsPaused);
        Assert.Equal([true, false], _applied);
        Assert.Equal([Start.AddHours(1), null], _saved);
        Assert.Equal(ReadingPhase.Reading, _vm.Phase); // what waited is read now
    }

    [Fact]
    public void Until_tomorrow_ends_at_the_next_six_in_the_morning()
    {
        _vm.Pause(PauseLength.UntilTomorrow);
        Assert.Equal(new DateTimeOffset(2026, 12, 13, 6, 0, 0, TimeSpan.Zero), _vm.PausedUntil);
        Assert.Equal("Mail reading paused until tomorrow 06:00", _vm.Text);
    }

    [Fact]
    public void Until_tomorrow_after_midnight_means_this_morning()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 13, 1, 30, 0, TimeSpan.Zero));
        var vm = new ReadingViewModel(clock, _ => { }, _ => { }, (_, _) => new Handle()) { Culture = CultureInfo.InvariantCulture };
        vm.Pause(PauseLength.UntilTomorrow);
        Assert.Equal(new DateTimeOffset(2026, 12, 13, 6, 0, 0, TimeSpan.Zero), vm.PausedUntil);
        Assert.Equal("Mail reading paused until 06:00", vm.Text);
    }

    [Fact]
    public void Until_tomorrow_is_the_owners_local_morning()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 12, 21, 0, 0, TimeSpan.FromHours(8)));
        var vm = new ReadingViewModel(clock, _ => { }, _ => { }, (_, _) => new Handle());
        vm.Pause(PauseLength.UntilTomorrow);
        Assert.Equal(new DateTimeOffset(2026, 12, 13, 6, 0, 0, TimeSpan.FromHours(8)), vm.PausedUntil);
    }

    [Fact]
    public void Until_I_resume_has_no_time_and_never_ends_by_itself()
    {
        _vm.Pause(PauseLength.UntilResumed);
        Assert.Equal(ReadingViewModel.UntilResumed, _vm.PausedUntil);
        Assert.Equal(("Mail reading paused", "Task — mail reading paused"), (_vm.Text, _vm.TrayTooltip));

        _clock.Advance(TimeSpan.FromDays(400));
        _vm.Tick();
        Assert.True(_vm.IsPaused);

        _vm.Resume();
        Assert.False(_vm.IsPaused);
        Assert.Equal([true, false], _applied);
        Assert.Equal([ReadingViewModel.UntilResumed, null], _saved);
    }

    [Fact]
    public void Resume_when_not_paused_does_nothing()
    {
        _vm.Resume();
        Assert.Empty(_applied);
        Assert.Empty(_saved);
    }

    [Fact]
    public void A_pause_from_the_settings_file_is_applied_without_saving_it_back()
    {
        _vm.Apply(Start.AddHours(2));
        Assert.Equal([true], _applied);
        Assert.Empty(_saved);
        Assert.Equal(ReadingPhase.Paused, _vm.Phase);
        _vm.Apply(Start.AddHours(2)); // the same again (the settings window echoing it)
        Assert.Single(_applied);
    }

    [Fact]
    public void A_pause_that_ran_out_while_Task_was_closed_is_cleared_in_the_file()
    {
        _vm.Apply(Start.AddMinutes(-5));
        Assert.False(_vm.IsPaused);
        Assert.Equal([false], _applied);
        Assert.Equal([null], _saved);
    }

    [Fact]
    public void An_edit_that_removes_the_pause_resumes()
    {
        _vm.Apply(Start.AddHours(2));
        _vm.Apply(null);
        Assert.Equal([true, false], _applied);
        Assert.Empty(_saved); // the file already says so
    }

    [Fact]
    public void A_save_that_fails_still_pauses()
    {
        var vm = new ReadingViewModel(_clock, _applied.Add, _ => throw new IOException("locked"), (_, _) => new Handle());
        vm.Pause(PauseLength.OneHour);
        Assert.True(vm.IsPaused);
        Assert.Equal([true], _applied);
    }

    [Fact]
    public void The_pause_is_logged()
    {
        var lines = new List<string>();
        UiLog.InfoSink = lines.Add;
        try
        {
            _vm.Pause(PauseLength.OneHour);
            _vm.Resume();
            _vm.Pause(PauseLength.UntilResumed);
        }
        finally { UiLog.InfoSink = null; }
        Assert.Equal(["sync: paused until 2026-12-12 14:00", "sync: resumed", "sync: paused until resumed"], lines);
    }

    [Fact]
    public async Task The_status_line_choices_pause_and_resume()
    {
        Assert.Equal(["1 hour", "Until tomorrow", "Until I resume"], _vm.PauseChoices.Select(c => c.Text));
        await ((AsyncCommand)_vm.PauseChoices[0].Command).ExecuteAsync();
        Assert.True(_vm.IsPaused);
        await _vm.ResumeCommand.ExecuteAsync();
        Assert.False(_vm.IsPaused);
    }
}

public sealed class ReadingStatusLineTests
{
    private sealed class Actions : IStatusActions
    {
        public void OpenOutlook() { }
        public Task TryOutlookAgainAsync() => Task.CompletedTask;
        public string? PickModelFile() => null;
        public Task UseModelAsync(string path) => Task.CompletedTask;
        public Task RetrySkippedAsync() => Task.CompletedTask;
        public void ReadNow() { }
        public Task ClearSkippedAsync() => Task.CompletedTask;
    }

    private sealed class Model : IModelSetup
    {
        public string? Installed = "/models/m.gguf";
        public long SizeBytes => 2_497_281_120;
        public void Dispose() { }
        public Task<string?> FindInstalledAsync(CancellationToken ct) => Task.FromResult(Installed);
        public Task<string> DownloadAsync(IProgress<ModelDownloadProgress> progress, CancellationToken ct) => Task.FromResult("/models/m.gguf");
        public Task<string> ImportAsync(string file, IProgress<ModelDownloadProgress> progress, CancellationToken ct) => Task.FromResult("/models/m.gguf");
    }

    private readonly FakeClock _clock = new(new DateTimeOffset(2026, 12, 12, 13, 0, 0, TimeSpan.Zero));
    private readonly Model _model = new();
    private readonly StatusViewModel _status;
    private readonly ReadingViewModel _reading;
    private long _sequence;

    public ReadingStatusLineTests()
    {
        _status = new StatusViewModel(new Actions(), _model);
        _reading = new ReadingViewModel(_clock, _ => { }, _ => { }, (_, run) =>
        {
            _scheduled.Add((run, null!));
            return new NoHandle();
        }) { Culture = CultureInfo.InvariantCulture };
        _status.UseReading(_reading);
    }

    private readonly List<(Action Run, object? _)> _scheduled = [];

    private sealed class NoHandle : IDisposable { public void Dispose() { } }

    private void Feed(int queued, string? paused = null, SourceState? mail = null)
    {
        var status = new PipelineStatus([new SourceStatus("mail", mail ?? SourceState.Ok, null, null)], queued, null, 0, true, paused);
        _status.Update(status, ++_sequence);
        _reading.Update(status, _sequence);
    }

    [Fact]
    public void Reading_shows_a_quiet_line_with_progress_and_a_pause_menu_and_goes_when_done()
    {
        Feed(3);
        Feed(2);
        var line = Assert.Single(_status.Lines);
        Assert.Equal(("reading", "Reading mail… 2 left", "Pause", true), (line.Id, line.Text, line.ChoicesText, line.Silent));
        Assert.Equal(3, line.Choices!.Count);
        Assert.NotNull(line.Progress);
        Assert.True(line.HasButtons);

        var same = line;
        Feed(1);
        Assert.Same(same, Assert.Single(_status.Lines)); // changed in place, so the Pause button keeps focus
        Assert.Equal("Reading mail… 1 left", same.Text);

        Feed(0);
        Assert.Empty(_status.Lines);
    }

    [Fact]
    public void Checking_Outlook_never_adds_a_line_so_the_card_does_not_jump()
    {
        var status = new PipelineStatus([new SourceStatus("mail", SourceState.Ok, null, null)], 0, null, 0, true, null, Polling: true);
        _status.Update(status, ++_sequence);
        _reading.Update(status, _sequence);
        _scheduled.Single().Run(); // the 1.5 s are up
        Assert.Equal(ReadingPhase.Checking, _reading.Phase);
        Assert.Empty(_status.Lines);
    }

    [Fact]
    public void The_paused_line_has_a_pause_glyph_and_PascalCase_automation_ids()
    {
        Feed(1);
        Assert.Equal(("Status.Reading.Action", false), (_status.Lines[0].ActionAutomationId, _status.Lines[0].IsPaused));
        _reading.Pause(PauseLength.OneHour);
        Assert.Equal(("Status.Reading.Action", true), (_status.Lines[0].ActionAutomationId, _status.Lines[0].IsPaused));
    }

    [Fact]
    public void Try_again_for_skipped_mail_is_off_while_paused()
    {
        Assert.True(_status.RetrySkippedCommand.CanExecute(null));
        _reading.Pause(PauseLength.OneHour);
        Assert.False(_status.RetrySkippedCommand.CanExecute(null));
        _reading.Resume();
        Assert.True(_status.RetrySkippedCommand.CanExecute(null));
    }

    [Fact]
    public void The_reading_line_is_not_read_out_but_a_pause_is()
    {
        Feed(3);
        Assert.Null(_status.Announcement);
        _reading.Pause(PauseLength.UntilResumed);
        Assert.Equal("Mail reading paused", _status.Announcement);
    }

    [Fact]
    public void Paused_shows_Resume_and_what_waits_and_comes_before_other_lines()
    {
        Feed(2, mail: SourceState.NotRunning);
        _reading.Pause(PauseLength.OneHour);

        Assert.Equal(["reading", "outlook"], _status.Lines.Select(l => l.Id));
        var line = _status.Lines[0];
        Assert.Equal(("Mail reading paused until 14:00", "Resume", null), (line.Text, line.ActionText, line.Choices));
        Assert.Same(_reading.ResumeCommand, line.Action);
        Assert.Equal("2 messages are waiting. They're read after you resume.", line.Hint);
    }

    [Fact]
    public void Resuming_takes_the_line_away_and_reading_picks_up()
    {
        Feed(2);
        _reading.Pause(PauseLength.OneHour);
        _reading.Resume();
        Assert.Equal("Reading mail… 2 left", Assert.Single(_status.Lines).Text);
    }

    [Fact]
    public async Task Waiting_for_the_model_shows_only_when_the_model_line_does_not_already_say_so()
    {
        // The model is missing: its line says so; no second line.
        _model.Installed = null;
        await _status.CheckModelAsync();
        Feed(3, paused: PipelineHost.WaitingForModel);
        Assert.Equal(["model"], _status.Lines.Select(l => l.Id));
    }

    [Fact]
    public async Task Waiting_for_a_model_that_is_being_reloaded_shows_the_line()
    {
        await _status.CheckModelAsync(); // installed and loaded: no model line
        Feed(3, paused: PipelineHost.WaitingForModel);
        Assert.Equal("Waiting for the model · 3 left", Assert.Single(_status.Lines).Text);
    }

    [Fact]
    public void Nothing_shows_when_sync_is_off()
    {
        _status.SyncOff = true;
        _reading.Pause(PauseLength.OneHour);
        Assert.DoesNotContain(_status.Lines, l => l.Id == "reading");
    }
}

public sealed class ReadingSettingsTests
{
    [Fact]
    public void The_pause_survives_a_save_and_load_including_until_I_resume()
    {
        var path = Path.Combine(Path.GetTempPath(), "taskapp-pause-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var store = new SettingsStore(path);
            var until = new DateTimeOffset(2026, 12, 12, 14, 0, 0, TimeSpan.FromHours(8));
            store.Save(new AppSettings { ReadingPausedUntil = until });
            Assert.Equal(until, store.Load().Settings.ReadingPausedUntil);

            store.Save(new AppSettings { ReadingPausedUntil = ReadingViewModel.UntilResumed });
            Assert.Equal(ReadingViewModel.UntilResumed, store.Load().Settings.ReadingPausedUntil);

            store.Save(new AppSettings());
            Assert.Null(store.Load().Settings.ReadingPausedUntil);
        }
        finally { File.Delete(path); }
    }
}

public sealed class ReadingSessionTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 3, 4, 9, 0, 0, TimeSpan.Zero);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "taskapp-pause-" + Guid.NewGuid().ToString("N"));
    private readonly TaskStore _store = TaskStore.InMemory();
    private CoreGateway _core = null!;

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        _core = new CoreGateway(new TaskService(_store, new CoreOptions(), new FakeClock(Now)));
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        _store.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, recursive: true);
        return Task.CompletedTask;
    }

    private sealed class CountingSource : IMessageSource
    {
        public int Reads;
        public async IAsyncEnumerable<SourceMessage> ReadSinceAsync(DateTimeOffset since,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            Interlocked.Increment(ref Reads);
            await Task.Yield();
            yield break;
        }
    }

    private sealed class Allow : IRunPolicy
    {
        public RunDecision Evaluate() => RunDecision.Yes("test");
    }

    [Fact]
    public async Task A_pause_set_before_start_reads_nothing_until_resume_and_try_again_waits_too()
    {
        var source = new CountingSource();
        await using var session = new SyncSession(false, () => new PipelineHost(_core,
                InboxStore.Open(Path.Combine(_dir, "pipeline.db")),
                [new PipelineSource("mail", source, TimeSpan.FromHours(1))], new Allow(), clock: new FakeClock(Now)),
            null, _ => throw new InvalidOperationException());
        session.ReadingPaused = true; // as the app does from settings.json, before StartAsync
        await session.StartAsync();

        await Task.Delay(300);
        Assert.Equal(0, source.Reads);
        Assert.True(session.Host!.Pipeline.ReadingPaused);
        Assert.Equal(0, await session.PollNowAsync("mail")); // "Try again" and the like wait for Resume
        Assert.Equal(0, source.Reads);

        Assert.Equal(0, await session.RetrySkippedAsync()); // nothing is marked "looking in Outlook" while nothing looks

        session.ReadingPaused = false;
        await Patience.UntilAsync(() => source.Reads != 0, "the first read");
        Assert.True(source.Reads >= 1); // the loop reads at once, not after its hour
    }
}

public sealed class ReadOlderMailPausedTests
{
    private static Task<ReadBackResult> Read(TimeSpan lookback, IProgress<int> progress, CancellationToken ct) =>
        Task.FromResult(new ReadBackResult(2, ReadBackEnd.Done, null));

    [Fact]
    public void Read_now_is_off_while_reading_is_paused_and_says_why()
    {
        var vm = new ReadOlderMailViewModel(Read);
        Assert.True(vm.ReadNow.CanExecute(null));
        Assert.Null(vm.ReadNowHelp);

        vm.Paused = true;
        Assert.False(vm.ReadNow.CanExecute(null));
        Assert.Equal(ReadOlderMailViewModel.PausedText, vm.ReadNowHelp);
        Assert.Equal(ReadOlderMailViewModel.PausedText, vm.Status);

        vm.Paused = false;
        Assert.True(vm.ReadNow.CanExecute(null));
        Assert.Equal(("", null), (vm.Status, vm.ReadNowHelp));
    }

    [Fact]
    public async Task A_result_stays_on_the_line_through_a_pause()
    {
        var vm = new ReadOlderMailViewModel(Read);
        await ((AsyncCommand)vm.ReadNow).ExecuteAsync();
        var done = vm.Status;
        vm.Paused = true;
        vm.Paused = false;
        Assert.Equal(done, vm.Status);
    }

    [Fact]
    public async Task A_read_that_meets_a_pause_says_paused()
    {
        var vm = new ReadOlderMailViewModel((_, _, _) => Task.FromResult(new ReadBackResult(0, ReadBackEnd.Paused, null)));
        await ((AsyncCommand)vm.ReadNow).ExecuteAsync();
        Assert.Equal(ReadOlderMailViewModel.PausedText, vm.Status);
    }

    [Fact]
    public void Sync_off_keeps_its_own_line_when_paused()
    {
        var vm = new ReadOlderMailViewModel((OlderMailReader.ReadBack?)null);
        var line = vm.Status;
        vm.Paused = true;
        Assert.Equal((line, null), (vm.Status, vm.ReadNowHelp));
    }
}
