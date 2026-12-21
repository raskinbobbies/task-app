using System.Collections.Concurrent;
using System.IO;
using TaskApp.Core;
using TaskApp.Ui.Now;
using TaskApp.Ui.Settings;

namespace TaskApp.Ui.Tests;

public sealed class FocusBridgeTests : IDisposable
{
    private readonly Harness _h = new();

    private NowViewModel Vm() => new(_h.Core, _h.Clock);

    private sealed class FakeOpener : IWorkspaceOpener
    {
        public bool IsAvailable { get; set; } = true;
        public ConcurrentQueue<(Guid Id, string Title, string? MailId)> Calls { get; } = new();
        public ConcurrentQueue<TaskStateUpdate> States { get; } = new();
        public ConcurrentQueue<(string Op, Guid Id)> Lifecycle { get; } = new();
        public ConcurrentQueue<ThemeMode> Themes { get; } = new();
        private readonly Func<int, Task<WorkspaceOpenResult>> _reply;
        private int _count;

        public FakeOpener(WorkspaceOpenResult result) : this(_ => Task.FromResult(result)) { }

        public FakeOpener(Func<int, Task<WorkspaceOpenResult>> reply) => _reply = reply;

        public Task<WorkspaceOpenResult> OpenTaskAsync(Guid taskId, string title, string? mailId, CancellationToken cancellationToken)
        {
            var n = Interlocked.Increment(ref _count);
            Calls.Enqueue((taskId, title, mailId));
            return _reply(n);
        }

        public Task SendTaskStateAsync(TaskStateUpdate update, CancellationToken cancellationToken)
        {
            States.Enqueue(update);
            return Task.CompletedTask;
        }

        public Task SendTaskDoneAsync(Guid taskId, CancellationToken cancellationToken)
        {
            Lifecycle.Enqueue(("task-done", taskId));
            return Task.CompletedTask;
        }

        public Task SendTaskReopenedAsync(Guid taskId, CancellationToken cancellationToken)
        {
            Lifecycle.Enqueue(("task-reopened", taskId));
            return Task.CompletedTask;
        }

        public Task SendThemeAsync(ThemeMode theme, CancellationToken cancellationToken)
        {
            Themes.Enqueue(theme);
            return Task.CompletedTask;
        }
    }

    private static async Task WaitUntilAsync(Func<bool> ready, int timeoutMs = 3000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!ready())
        {
            if (Environment.TickCount64 >= deadline) throw new TimeoutException("Condition was not met in time.");
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task Setting_off_starts_timer_without_calling_Focus()
    {
        _h.Add("Send the Q3 numbers", sourceId: "mail-1");
        var vm = Vm();
        await vm.RefreshAsync();

        await vm.StartFocusCommand.ExecuteAsync();

        Assert.True(vm.IsRunning);
        Assert.Null(vm.FocusMessage);
        Assert.False(vm.HasFocusMessage);
    }

    [Fact]
    public async Task Start_calls_opener_once_with_sanitized_truncated_title_and_mail_id()
    {
        var longSummary = "Line one\r\nLine two\t\u0007 " + new string('x', 120);
        var task = _h.Add(longSummary, kind: SourceKind.Email, sourceId: "entry-abc#2");
        var opener = new FakeOpener(WorkspaceOpenResult.Opened);
        var vm = Vm();
        vm.UseWorkspaceOpener(opener);
        await vm.RefreshAsync();

        await vm.StartFocusCommand.ExecuteAsync();
        await WaitUntilAsync(() => opener.Calls.Count == 1);

        var call = Assert.Single(opener.Calls);
        Assert.Equal(task.Id, call.Id);
        Assert.Equal("entry-abc", call.MailId);
        Assert.True(call.Title.Length <= WorkspaceOpen.MaxTitleLength);
        Assert.StartsWith("Line one Line two ", call.Title);
        Assert.DoesNotContain('\r', call.Title);
        Assert.DoesNotContain('\n', call.Title);
        Assert.DoesNotContain('\u0007', call.Title);
    }

    [Fact]
    public async Task Start_omits_mail_id_for_non_mail_task()
    {
        var task = _h.Add("Call vendor about badge", kind: SourceKind.ManualCapture, sourceId: "cap-1");
        var opener = new FakeOpener(WorkspaceOpenResult.Opened);
        var vm = Vm();
        vm.UseWorkspaceOpener(opener);
        await vm.RefreshAsync();

        await vm.StartFocusCommand.ExecuteAsync();
        await WaitUntilAsync(() => opener.Calls.Count == 1);

        var call = Assert.Single(opener.Calls);
        Assert.Equal(task.Id, call.Id);
        Assert.Null(call.MailId);
    }

    [Fact]
    public async Task Keep_going_does_not_call_Focus()
    {
        _h.Add("Send the Q3 numbers");
        var opener = new FakeOpener(WorkspaceOpenResult.Opened);
        var vm = Vm();
        vm.UseWorkspaceOpener(opener);
        await vm.RefreshAsync();

        await vm.StartFocusCommand.ExecuteAsync();
        await WaitUntilAsync(() => opener.Calls.Count == 1);

        _h.Clock.Advance(NowViewModel.FocusLength);
        vm.Tick();
        Assert.True(vm.IsEnded);

        await vm.KeepGoingCommand.ExecuteAsync();
        await Task.Delay(50);

        Assert.True(vm.IsRunning);
        Assert.Single(opener.Calls);
    }

    [Theory]
    [InlineData(WorkspaceOpenResult.Opened, null)]
    [InlineData(WorkspaceOpenResult.Busy, null)]
    [InlineData(WorkspaceOpenResult.NotRunning, "Focus isn't running.")]
    [InlineData(WorkspaceOpenResult.NoAnswer, "Focus didn't answer.")]
    [InlineData(WorkspaceOpenResult.VersionMismatch, "Update Task or Focus to open views.")]
    public async Task Result_maps_to_expected_running_card_message(WorkspaceOpenResult result, string? expected)
    {
        _h.Add("Send the Q3 numbers");
        var gate = new TaskCompletionSource<WorkspaceOpenResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var opener = new FakeOpener(_ => gate.Task);
        var vm = Vm();
        vm.UseWorkspaceOpener(opener);
        await vm.RefreshAsync();

        // Start returns immediately without waiting for Focus.
        await vm.StartFocusCommand.ExecuteAsync();
        Assert.True(vm.IsRunning);
        Assert.Null(vm.FocusMessage);

        gate.SetResult(result);
        if (expected is not null)
            await WaitUntilAsync(() => vm.FocusMessage == expected);
        else
            await Task.Delay(50);

        Assert.Equal(expected, vm.FocusMessage);
        Assert.Equal(expected is not null, vm.HasFocusMessage);
    }

    [Fact]
    public async Task Late_reply_after_Stop_is_dropped()
    {
        _h.Add("Send the Q3 numbers");
        var gate = new TaskCompletionSource<WorkspaceOpenResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var opener = new FakeOpener(_ => gate.Task);
        var vm = Vm();
        vm.UseWorkspaceOpener(opener);
        await vm.RefreshAsync();

        await vm.StartFocusCommand.ExecuteAsync();
        await WaitUntilAsync(() => opener.Calls.Count == 1);
        await vm.StopFocusCommand.ExecuteAsync();

        gate.SetResult(WorkspaceOpenResult.NotRunning);
        await Task.Delay(50);

        Assert.True(vm.IsIdle);
        Assert.Null(vm.FocusMessage);
    }

    [Fact]
    public async Task Late_reply_from_first_attempt_after_Start_Stop_Start_is_dropped()
    {
        _h.Add("Send the Q3 numbers");
        var first = new TaskCompletionSource<WorkspaceOpenResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<WorkspaceOpenResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var opener = new FakeOpener(n => n == 1 ? first.Task : second.Task);
        var vm = Vm();
        vm.UseWorkspaceOpener(opener);
        await vm.RefreshAsync();

        await vm.StartFocusCommand.ExecuteAsync();
        await WaitUntilAsync(() => opener.Calls.Count == 1);
        await vm.StopFocusCommand.ExecuteAsync();
        await vm.StartFocusCommand.ExecuteAsync();
        await WaitUntilAsync(() => opener.Calls.Count == 2);

        second.SetResult(WorkspaceOpenResult.Opened);
        await Task.Delay(30);
        first.SetResult(WorkspaceOpenResult.NotRunning);
        await Task.Delay(50);

        Assert.True(vm.IsRunning);
        Assert.Null(vm.FocusMessage);
    }

    [Fact]
    public void Settings_persists_OpenFocusOnStart_and_merges_hand_edits()
    {
        var dir = Path.Combine(Path.GetTempPath(), "task-focus-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "settings.json");
            var store = new SettingsStore(path);
            var loaded = store.Load().Settings;
            Assert.False(loaded.OpenFocusOnStart);

            var timers = new ManualTimers();
            var applied = new List<AppSettings>();
            using var vm = new SettingsViewModel(loaded, path, new DummyRegistrar(), store.Save, _ => { }, timers,
                findModel: _ => Task.FromResult<string?>(null));
            vm.Applied += applied.Add;

            Assert.False(vm.OpenFocusOnStart);
            vm.OpenFocusOnStart = true;

            Assert.True(vm.OpenFocusOnStart);
            Assert.True(Assert.Single(applied).OpenFocusOnStart);
            vm.Flush();

            var reloaded = store.Load().Settings;
            Assert.True(reloaded.OpenFocusOnStart);

            // External hand edit turns it back off.
            vm.Reload(reloaded with { OpenFocusOnStart = false });
            Assert.False(vm.OpenFocusOnStart);
            Assert.Equal("Connect with Focus", SettingsViewModel.OpenFocusOnStartLabel);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Task_state_pushes_running_ended_keep_going_and_stop_with_latest_comment()
    {
        var task = _h.Add("Send the Q3 numbers");
        _h.Service.AddComment(task.Id, "First note");
        _h.Service.AddComment(task.Id, "Line 1\r\nLine 2 " + new string('z', 220));
        var opener = new FakeOpener(WorkspaceOpenResult.Opened);
        var vm = Vm();
        vm.UseWorkspaceOpener(opener);
        await vm.RefreshAsync();

        var expectedEndsAt = _h.Clock.GetUtcNow() + NowViewModel.FocusLength;
        await vm.StartFocusCommand.ExecuteAsync();
        await WaitUntilAsync(() => opener.States.Count == 1);

        var running = Assert.Single(opener.States);
        Assert.Equal(TaskStateKind.Running, running.State);
        Assert.Equal(task.Id, running.TaskId);
        Assert.Equal("Send the Q3 numbers", running.Title);
        Assert.Equal(expectedEndsAt, running.EndsAt);
        Assert.NotNull(running.NextStep);
        Assert.True(running.NextStep!.Length <= WorkspaceOpen.MaxNextStepLength);
        Assert.StartsWith("Line 1 Line 2 ", running.NextStep);

        _h.Clock.Advance(NowViewModel.FocusLength);
        vm.Tick();
        await WaitUntilAsync(() => opener.States.Count == 2);

        var ended = opener.States.ElementAt(1);
        Assert.Equal(TaskStateKind.Ended, ended.State);
        Assert.Equal(task.Id, ended.TaskId);
        Assert.Null(ended.EndsAt);
        Assert.Equal(running.NextStep, ended.NextStep);

        var nextEndsAt = _h.Clock.GetUtcNow() + NowViewModel.FocusLength;
        await vm.KeepGoingCommand.ExecuteAsync();
        await WaitUntilAsync(() => opener.States.Count == 3);

        var kept = opener.States.ElementAt(2);
        Assert.Equal(TaskStateKind.Running, kept.State);
        Assert.Equal(nextEndsAt, kept.EndsAt);
        Assert.Single(opener.Calls); // KeepGoing never calls open-task again

        await vm.StopFocusCommand.ExecuteAsync();
        await WaitUntilAsync(() => opener.States.Count == 4);

        var idle = opener.States.ElementAt(3);
        Assert.Equal(TaskStateKind.Idle, idle.State);
        Assert.Equal(task.Id, idle.TaskId);
    }

    [Fact]
    public async Task Task_state_pushes_idle_on_Done_and_Snooze()
    {
        var first = _h.Add("First task");
        var second = _h.Add("Second task");
        var opener = new FakeOpener(WorkspaceOpenResult.Opened);
        var vm = Vm();
        vm.UseWorkspaceOpener(opener);
        await vm.RefreshAsync();

        var activeId = vm.TopId!.Value;
        await vm.StartFocusCommand.ExecuteAsync();
        await WaitUntilAsync(() => opener.States.Count == 1);
        Assert.Null(opener.States.ElementAt(0).NextStep);

        await vm.DoneCommand.ExecuteAsync();
        await WaitUntilAsync(() => opener.States.Count == 2);
        Assert.Equal(TaskStateKind.Idle, opener.States.ElementAt(1).State);
        Assert.Equal(activeId, opener.States.ElementAt(1).TaskId);

        var secondId = vm.TopId!.Value;
        Assert.True(secondId == first.Id || secondId == second.Id);
        await vm.StartFocusCommand.ExecuteAsync();
        await WaitUntilAsync(() => opener.States.Count == 3);

        var choice = vm.SnoozeChoices()[0];
        Assert.False(vm.SnoozeCommand.CanExecute(choice));
        await vm.SnoozeCommand.ExecuteAsync(choice);
        Assert.True(vm.IsRunning);

        _h.Clock.Advance(NowViewModel.FocusLength);
        vm.Tick();
        await WaitUntilAsync(() => opener.States.Count == 4);
        Assert.Equal(TaskStateKind.Ended, opener.States.ElementAt(3).State);

        await vm.SnoozeCommand.ExecuteAsync(vm.SnoozeChoices()[0]);
        await WaitUntilAsync(() => opener.States.Count == 5);
        Assert.Equal(TaskStateKind.Idle, opener.States.ElementAt(4).State);
        Assert.Equal(secondId, opener.States.ElementAt(4).TaskId);
    }

    [Fact]
    public async Task Task_state_pushes_idle_when_focused_task_is_completed_externally()
    {
        var task = _h.Add("Finish report");
        var opener = new FakeOpener(WorkspaceOpenResult.Opened);
        var vm = Vm();
        vm.UseWorkspaceOpener(opener);
        await vm.RefreshAsync();

        await vm.StartFocusCommand.ExecuteAsync();
        await WaitUntilAsync(() => opener.States.Count == 1);

        _h.Service.Done(task.Id);
        await vm.RefreshAsync();
        await WaitUntilAsync(() => opener.States.Count == 2);

        Assert.True(vm.IsIdle || vm.IsEmpty);
        Assert.Equal(TaskStateKind.Idle, opener.States.ElementAt(1).State);
        Assert.Equal(task.Id, opener.States.ElementAt(1).TaskId);
    }

    [Fact]
    public async Task CoreGateway_sends_task_done_on_Done_and_task_reopened_on_Undo_and_Reopen()
    {
        var task = _h.Add("Send Q3 numbers", kind: SourceKind.Email, sourceId: "mail-reopen-1");
        var dropped = _h.Add("Not mine task");
        var opener = new FakeOpener(WorkspaceOpenResult.Opened);
        _h.Core.UseWorkspaceOpener(opener);
        var vm = Vm();
        vm.UseWorkspaceOpener(opener);
        await vm.RefreshAsync();

        // Done from Now sends task-done.
        var topId = vm.TopId!.Value;
        await vm.DoneCommand.ExecuteAsync();
        await WaitUntilAsync(() => opener.Lifecycle.Count == 1);
        Assert.Equal(("task-done", topId), opener.Lifecycle.ElementAt(0));

        // Undo from Now sends task-reopened in order.
        await vm.UndoCommand.ExecuteAsync();
        await WaitUntilAsync(() => opener.Lifecycle.Count == 2);
        Assert.Equal(("task-reopened", topId), opener.Lifecycle.ElementAt(1));

        // Drop does not send task-done.
        await _h.Core.ActAsync(s => s.Drop(dropped.Id));
        await Task.Delay(50);
        Assert.Equal(2, opener.Lifecycle.Count);

        // Done then flagged-mail Reopen sends task-done then task-reopened.
        await _h.Core.ActAsync(s => s.Done(task.Id));
        await WaitUntilAsync(() => opener.Lifecycle.Count == 3);
        Assert.Equal(("task-done", task.Id), opener.Lifecycle.ElementAt(2));

        var msg = new SourceMessage(
            "mail-reopen-1", SourceKind.Email, "Alex", null, [], [], "Send Q3 numbers", "Please send",
            _h.Clock.GetUtcNow(), null);
        var ask = new ExtractedAsk("mail-reopen-1", true, "Send Q3 numbers", "Alex", null, Effort.Quick, 1.0);
        await _h.Core.ActAsync(s => s.Ingest(msg, new ExtractionResult("mail-reopen-1", ExtractionStatus.Completed, [ask]), ownerFlagged: true));
        await WaitUntilAsync(() => opener.Lifecycle.Count == 4);
        Assert.Equal(("task-reopened", task.Id), opener.Lifecycle.ElementAt(3));

        // Setting off (null opener) sends nothing.
        _h.Core.UseWorkspaceOpener(null);
        await _h.Core.ActAsync(s => s.Done(task.Id));
        await Task.Delay(50);
        Assert.Equal(4, opener.Lifecycle.Count);
    }

    [Fact]
    public async Task NotifyNoteAdded_pushes_updated_nextStep_only_when_task_is_running()
    {
        var task = _h.Add("Send Q3 numbers");
        var opener = new FakeOpener(WorkspaceOpenResult.Opened);
        var vm = Vm();
        vm.UseWorkspaceOpener(opener);
        await vm.RefreshAsync();

        // Idle: no push.
        vm.NotifyNoteAdded(task.Id, "Waiting on Samira");
        await Task.Delay(50);
        Assert.Empty(opener.States);

        // Running: pushes updated nextStep with current endsAt.
        var expectedEndsAt = _h.Clock.GetUtcNow() + NowViewModel.FocusLength;
        await vm.StartFocusCommand.ExecuteAsync();
        await WaitUntilAsync(() => opener.States.Count == 1);

        vm.NotifyNoteAdded(task.Id, "Waiting on\r\nSamira's Q3 numbers");
        await WaitUntilAsync(() => opener.States.Count == 2);
        var updated = opener.States.ElementAt(1);
        Assert.Equal(TaskStateKind.Running, updated.State);
        Assert.Equal(task.Id, updated.TaskId);
        Assert.Equal(expectedEndsAt, updated.EndsAt);
        Assert.Equal("Waiting on Samira's Q3 numbers", updated.NextStep);

        // Different task id: no push.
        vm.NotifyNoteAdded(Guid.NewGuid(), "Other task note");
        await Task.Delay(50);
        Assert.Equal(2, opener.States.Count);
    }

    [Fact]
    public async Task CreateFromFocus_direct_creates_deduplicates_and_reopens_by_mail()
    {
        var opener = new FakeOpener(WorkspaceOpenResult.Opened);
        _h.Core.UseWorkspaceOpener(opener);

        // Non-mail task: created directly into Active as ManualCapture.
        var web = _h.Service.CreateFromFocus("Review vendor portal");
        Assert.Equal(FocusCreateOutcome.Created, web.Outcome);
        Assert.Equal(TaskState.Active, web.Task.State);
        Assert.Equal(TaskDirection.Owed, web.Task.Direction);
        Assert.Equal(SourceKind.ManualCapture, web.Task.SourceKind);
        Assert.Equal("Review vendor portal", web.Task.Summary);
        Assert.Null(TaskMail.IdOf(web.Task));

        // Email task: created directly into Active as Email with mail EntryId for Open in Outlook.
        const string entryId = "00000000112233445566778899AABBCC";
        var email = _h.Service.CreateFromFocus("Re: Q3 vendor quotes approved", entryId);
        Assert.Equal(FocusCreateOutcome.Created, email.Outcome);
        Assert.Equal(TaskState.Active, email.Task.State);
        Assert.Equal(SourceKind.Email, email.Task.SourceKind);
        Assert.Equal(entryId, TaskMail.IdOf(email.Task));
        Assert.Contains(entryId, email.Task.SourceIds);

        // Same mail while open -> Existing, same task id, no duplicate.
        var dup = _h.Service.CreateFromFocus("Re: Q3 vendor quotes approved", entryId);
        Assert.Equal(FocusCreateOutcome.Existing, dup.Outcome);
        Assert.Equal(email.Task.Id, dup.Task.Id);
        Assert.Equal(2, _h.Service.AllTasks().Count);

        // Mark Done, then CreateFromFocus with same mail -> Reopened to Active, Reopened event, task-reopened push.
        _h.Clock.Advance(TimeSpan.FromMinutes(1));
        _h.Service.Done(email.Task.Id);
        await WaitUntilAsync(() => opener.Lifecycle.Count == 1);
        Assert.Equal(("task-done", email.Task.Id), opener.Lifecycle.ElementAt(0));

        _h.Clock.Advance(TimeSpan.FromMinutes(1));
        var reopened = _h.Service.CreateFromFocus("Re: Q3 vendor quotes approved", entryId);
        Assert.Equal(FocusCreateOutcome.Reopened, reopened.Outcome);
        Assert.Equal(email.Task.Id, reopened.Task.Id);
        Assert.Equal(TaskState.Active, reopened.Task.State);
        Assert.Null(reopened.Task.ClosedAt);
        Assert.Null(reopened.Task.SnoozedUntil);
        Assert.Contains(_h.Service.History(email.Task.Id), e => e.Kind == TaskEventKind.Reopened);
        await WaitUntilAsync(() => opener.Lifecycle.Count == 2);
        Assert.Equal(("task-reopened", email.Task.Id), opener.Lifecycle.ElementAt(1));

        // Dropped task with mail also reopens to Active.
        _h.Clock.Advance(TimeSpan.FromMinutes(1));
        _h.Service.Drop(email.Task.Id);
        _h.Clock.Advance(TimeSpan.FromMinutes(1));
        var reopenedDropped = _h.Service.CreateFromFocus("Re: Q3 vendor quotes approved", entryId);
        Assert.Equal(FocusCreateOutcome.Reopened, reopenedDropped.Outcome);
        Assert.Equal(email.Task.Id, reopenedDropped.Task.Id);
        Assert.Equal(TaskState.Active, reopenedDropped.Task.State);
    }

    [Fact]
    public async Task Settings_theme_change_pushes_set_theme_only_on_explicit_user_edit_when_bridge_is_on()
    {
        var dir = Path.Combine(Path.GetTempPath(), "task-focus-theme-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "settings.json");
            var store = new SettingsStore(path);
            var opener = new FakeOpener(WorkspaceOpenResult.Opened);
            var timers = new ManualTimers();

            // Bridge off by default: opening Settings or changing Theme sends nothing.
            var initial = store.Load().Settings;
            using var vm = new SettingsViewModel(initial, path, new DummyRegistrar(), store.Save, _ => { }, timers,
                findModel: _ => Task.FromResult<string?>(null), workspaceOpener: opener);

            await Task.Delay(50);
            Assert.Empty(opener.Themes);

            vm.Theme = ThemeMode.Dark;
            await Task.Delay(50);
            Assert.Empty(opener.Themes);

            // Turn bridge on: explicit user Theme change pushes set-theme.
            vm.OpenFocusOnStart = true;
            vm.Theme = ThemeMode.Light;
            await WaitUntilAsync(() => opener.Themes.Count == 1);
            Assert.Equal(ThemeMode.Light, Assert.Single(opener.Themes));

            vm.Theme = ThemeMode.Dark;
            await WaitUntilAsync(() => opener.Themes.Count == 2);
            Assert.Equal(ThemeMode.Dark, opener.Themes.ElementAt(1));

            vm.Theme = ThemeMode.System;
            await WaitUntilAsync(() => opener.Themes.Count == 3);
            Assert.Equal(ThemeMode.System, opener.Themes.ElementAt(2));

            // Flush, then Reload (simulating hand edit or inbound set-theme from Focus): never echoes.
            vm.Flush();
            vm.Reload(vm.Current with { Theme = ThemeMode.Dark });
            Assert.Equal(ThemeMode.Dark, vm.Theme);
            await Task.Delay(50);
            Assert.Equal(3, opener.Themes.Count);

            // Turning bridge back off suppresses subsequent Theme pushes.
            vm.OpenFocusOnStart = false;
            vm.Theme = ThemeMode.Light;
            await Task.Delay(50);
            Assert.Equal(3, opener.Themes.Count);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Start_button_shows_Launch_in_Focus_when_available_and_calls_opener()
    {
        _h.Add("Prepare quarterly review");
        var opener = new FakeOpener(WorkspaceOpenResult.Opened) { IsAvailable = true };
        var vm = Vm();
        vm.UseWorkspaceOpener(opener);
        await vm.RefreshAsync();

        Assert.Equal("Launch in Focus", vm.StartButtonText);
        Assert.Equal("Launch in Focus (F)", vm.StartButtonToolTip);

        await vm.StartFocusCommand.ExecuteAsync();
        await WaitUntilAsync(() => opener.Calls.Count == 1);
        Assert.True(vm.IsRunning);
        Assert.Single(opener.Calls);
    }

    [Fact]
    public async Task Start_button_shows_Start_when_Focus_unavailable_and_starts_without_calling_opener()
    {
        _h.Add("Prepare quarterly review");
        var opener = new FakeOpener(WorkspaceOpenResult.NotRunning) { IsAvailable = false };
        var vm = Vm();
        vm.UseWorkspaceOpener(opener);
        await vm.RefreshAsync();

        Assert.Equal("Start", vm.StartButtonText);
        Assert.Equal("Start working (F)", vm.StartButtonToolTip);

        await vm.StartFocusCommand.ExecuteAsync();
        await Task.Delay(50);

        Assert.True(vm.IsRunning);
        Assert.Empty(opener.Calls);
        Assert.Null(vm.FocusMessage);
        Assert.False(vm.HasFocusMessage);
    }

    [Fact]
    public async Task Start_button_shows_Start_when_opener_is_null_and_updates_on_refresh()
    {
        _h.Add("Prepare quarterly review");
        var vm = Vm();
        Assert.Equal("Start", vm.StartButtonText);
        Assert.Equal("Start working (F)", vm.StartButtonToolTip);

        var opener = new FakeOpener(WorkspaceOpenResult.Opened) { IsAvailable = false };
        vm.UseWorkspaceOpener(opener);
        Assert.Equal("Start", vm.StartButtonText);

        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        opener.IsAvailable = true;
        await vm.RefreshAsync();
        Assert.Equal("Launch in Focus", vm.StartButtonText);
        Assert.Equal("Launch in Focus (F)", vm.StartButtonToolTip);
        Assert.Contains(nameof(NowViewModel.StartButtonText), changed);
        Assert.Contains(nameof(NowViewModel.StartButtonToolTip), changed);

        changed.Clear();
        opener.IsAvailable = false;
        await vm.RefreshAsync();
        Assert.Equal("Start", vm.StartButtonText);
        Assert.Equal("Start working (F)", vm.StartButtonToolTip);
        Assert.Contains(nameof(NowViewModel.StartButtonText), changed);
        Assert.Contains(nameof(NowViewModel.StartButtonToolTip), changed);
    }

    [Fact]
    public async Task Detail_start_button_tracks_Focus_availability_on_wire_and_refresh()
    {
        var task = _h.Add("Prepare quarterly review");
        var detail = new TaskDetailViewModel(_h.Core, _h.Clock);
        Assert.Equal("Start", detail.StartButtonText);
        Assert.Equal("Start working", detail.StartButtonToolTip);

        var opener = new FakeOpener(WorkspaceOpenResult.Opened) { IsAvailable = true };
        detail.UseWorkspaceOpener(opener);
        Assert.Equal("Launch in Focus", detail.StartButtonText);
        Assert.Equal("Launch in Focus", detail.StartButtonToolTip);

        await detail.OpenAsync(task.Id);
        Assert.Equal("Launch in Focus", detail.StartButtonText);

        opener.IsAvailable = false;
        await detail.RefreshAsync();
        Assert.Equal("Start", detail.StartButtonText);
        Assert.Equal("Start working", detail.StartButtonToolTip);

        opener.IsAvailable = true;
        await detail.RefreshAsync();
        Assert.Equal("Launch in Focus", detail.StartButtonText);
        Assert.Equal("Launch in Focus", detail.StartButtonToolTip);
    }

    private sealed class DummyRegistrar : IHotkeyRegistrar
    {
        public HotkeyRefusal? TryApply(HotkeySlot slot, string hotkey) => null;
        public string? ProblemWith(HotkeySlot slot) => null;
    }

    public void Dispose() => _h.Dispose();
}
