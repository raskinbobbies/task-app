using TaskApp.Core;
using TaskApp.Ui.Now;
using TaskApp.Ui.Copilot;

namespace TaskApp.Ui.Tests;

public sealed class FakeClock(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;
    private readonly TimeZoneInfo _tz = TimeZoneInfo.CreateCustomTimeZone("Test", start.Offset, "Test", "Test");

    /// <summary>When set, reading the time throws, so any Core action fails (a stand-in for a store error).</summary>
    public bool Broken { get; set; }

    public override DateTimeOffset GetUtcNow() =>
        Broken ? throw new InvalidOperationException("Test: clock broken") : _now.ToUniversalTime();
    public override TimeZoneInfo LocalTimeZone => _tz;
    public void Advance(TimeSpan by) => _now += by;
}

/// <summary>An in-memory Core with fictional tasks.</summary>
public sealed class Harness : IDisposable
{
    /// <summary>Wednesday 10 Dec 2025, 10:00 local (UTC+1).</summary>
    public static readonly DateTimeOffset Wed10am = new(2025, 12, 10, 10, 0, 0, TimeSpan.FromHours(1));

    private readonly TaskStore _store = TaskStore.InMemory();

    public Harness(CoreOptions? options = null)
    {
        Clock = new FakeClock(Wed10am);
        Service = new TaskService(_store, options ?? new CoreOptions(), Clock);
        Core = new CoreGateway(Service);
    }

    public FakeClock Clock { get; }
    public TaskService Service { get; }
    public CoreGateway Core { get; }
    public TaskStore Store => _store;

    public TaskItem Add(string summary, TaskState state = TaskState.Active, DateTimeOffset? due = null,
        Effort effort = Effort.Medium, string requester = "Sam Rivers", int daysAgo = 0,
        SourceKind kind = SourceKind.Email, string? sourceId = null)
    {
        var at = Wed10am.AddDays(-daysAgo);
        var t = new TaskItem
        {
            Id = Guid.NewGuid(), Summary = summary, Requester = requester, SourceKind = kind,
            SourceIds = [sourceId ?? Guid.NewGuid().ToString("N")], CreatedAt = at, AskedAt = at, LastTouchedAt = at,
            DueAt = due, Effort = effort, State = state,
        };
        _store.Save(t);
        return t;
    }

    /// <summary>Holds the store lock on another thread until disposed, so Core calls queue behind it. Lets a test
    /// act while a refresh or an action is still in flight.</summary>
    public IDisposable HoldStore()
    {
        var held = new ManualResetEventSlim();
        var release = new ManualResetEventSlim();
        var holder = Task.Run(() => _store.Atomic(() => { held.Set(); release.Wait(); return 0; }));
        held.Wait();
        return new Release(() => { release.Set(); holder.Wait(); });
    }

    private sealed class Release(Action release) : IDisposable
    {
        public void Dispose() => release();
    }

    public void Dispose() => _store.Dispose();
}

public class NowViewModelTests : IDisposable
{
    private readonly Harness _h = new();
    private NowViewModel Vm() => new(_h.Core, _h.Clock);

    [Fact]
    public async Task Shows_the_top_task_the_next_two_and_the_triage_count()
    {
        _h.Add("Send the staffing numbers", due: Harness.Wed10am.AddDays(1));
        _h.Add("Review the onboarding checklist", due: Harness.Wed10am.AddDays(5));
        _h.Add("Book the room", daysAgo: 1);
        _h.Add("Fourth thing");
        _h.Add("New thing", TaskState.New);
        var vm = Vm();
        string? tooltip = null;
        vm.NowChanged += s => tooltip = s;

        await vm.RefreshAsync();

        Assert.Equal("Send the staffing numbers", vm.Summary);
        Assert.StartsWith("Due tomorrow · Sam Rivers", vm.Explanation);
        Assert.Equal(["Review the onboarding checklist", "Book the room"], vm.Next.Select(n => n.Summary));
        Assert.Equal("Due in 5 days", vm.Next[0].Hint);
        Assert.Equal("1 to triage", vm.TriageText);
        Assert.Equal("Send the staffing numbers", tooltip);
        Assert.True(vm.IsIdle);
    }

    [Fact]
    public async Task Only_a_card_swapped_by_itself_is_reported_not_one_the_owners_action_brought()
    {
        _h.Add("Send the staffing numbers", due: Harness.Wed10am.AddDays(1));
        _h.Add("Review the onboarding checklist", due: Harness.Wed10am.AddDays(5));
        _h.Add("Book the room", daysAgo: 1);
        var vm = Vm();
        var swaps = 0;
        vm.CardSwapped += () => swaps++;
        await vm.RefreshAsync(); // the first card replaces nothing
        await vm.DoneCommand.ExecuteAsync();
        await vm.UndoCommand.ExecuteAsync();
        await vm.NotMineCommand.ExecuteAsync();
        Assert.Equal(0, swaps);

        _h.Service.Done(vm.TopId!.Value); // closed elsewhere
        await vm.RefreshAsync();
        Assert.Equal(1, swaps);
        await vm.RefreshAsync(); // the same card again
        Assert.Equal(1, swaps);
    }

    [Fact]
    public async Task A_task_arriving_on_the_empty_card_is_reported_but_not_the_first_card()
    {
        var vm = Vm();
        var swaps = 0;
        vm.CardSwapped += () => swaps++;
        await vm.RefreshAsync();
        Assert.True(vm.IsEmpty);
        Assert.Equal(0, swaps);

        _h.Add("Send the staffing numbers", due: Harness.Wed10am.AddDays(1)); // a sync brings it
        await vm.RefreshAsync();
        Assert.Equal(1, swaps);

        var first = Vm();
        first.CardSwapped += () => swaps++;
        await first.RefreshAsync(); // a card on start replaces nothing
        Assert.Equal(1, swaps);
    }

    [Fact]
    public async Task Empty_when_nothing_is_active()
    {
        var vm = Vm();
        await vm.RefreshAsync();
        Assert.True(vm.IsEmpty);
        Assert.False(vm.IsIdle);
        Assert.False(vm.DoneCommand.CanExecute(null));
        Assert.False(vm.HasTriage);
    }

    [Fact]
    public async Task A_failed_load_shows_the_error_not_the_empty_state()
    {
        _h.Add("Send the staffing numbers");
        var vm = new NowViewModel(_h.Core, new FakeClock(Harness.Wed10am)); // only Core's clock breaks
        Assert.False(vm.IsEmpty); // not loaded yet
        _h.Clock.Broken = true; // ranking reads the clock, so the load fails
        await vm.RefreshAsync();
        Assert.True(vm.HasLoadError);
        Assert.False(vm.IsEmpty);
        Assert.False(vm.ShowCard);
        Assert.False(vm.DoneCommand.CanExecute(null));
        Assert.False(vm.StartFocusCommand.CanExecute(null)); // nothing acts on the hidden, stale card
        Assert.True(vm.ShowLoadError);
        Assert.Equal(NowKey.Retry, vm.MapKey('r', windowActive: true, textHasFocus: false));
        Assert.Equal(NowKey.None, vm.MapKey('d', windowActive: true, textHasFocus: false));

        _h.Clock.Broken = false;
        await vm.RetryCommand.ExecuteAsync();
        Assert.False(vm.HasLoadError);
        Assert.True(vm.ShowCard);
        Assert.Equal("Send the staffing numbers", vm.Summary);
    }

    [Fact]
    public async Task Showing_a_task_marks_it_surfaced()
    {
        var t = _h.Add("Send the staffing numbers");
        await Vm().RefreshAsync();
        // The mark is fire-and-forget.
        await Patience.UntilAsync(() => _h.Service.Get(t.Id)!.LastSurfacedAt is not null, "the surfaced mark");
        Assert.NotNull(_h.Service.Get(t.Id)!.LastSurfacedAt);
    }

    [Fact]
    public async Task Done_closes_the_task_and_shows_the_next()
    {
        var first = _h.Add("First", due: Harness.Wed10am.AddDays(1));
        _h.Add("Second");
        var vm = Vm();
        var changed = 0;
        _h.Core.Changed += () => changed++;
        await vm.RefreshAsync();

        await vm.DoneCommand.ExecuteAsync();

        Assert.Equal(TaskState.Done, _h.Service.Get(first.Id)!.State);
        Assert.Equal("Second", vm.Summary);
        Assert.Equal(1, changed);
    }

    [Fact]
    public async Task Not_mine_drops_the_task()
    {
        var t = _h.Add("Not my thing");
        var vm = Vm();
        await vm.RefreshAsync();
        await vm.NotMineCommand.ExecuteAsync();
        var stored = _h.Service.Get(t.Id)!;
        Assert.True(stored.NotMine);
        Assert.True(vm.IsEmpty);
    }

    [Fact]
    public async Task Snooze_choices_later_today_and_tomorrow_morning()
    {
        var t = _h.Add("Snooze me");
        var vm = Vm();
        await vm.RefreshAsync();

        var choices = vm.SnoozeChoices();
        Assert.Equal(["Later today · 13:00", "Tomorrow morning", "Next week"], choices.Select(c => c.Label));
        Assert.Equal(new DateTimeOffset(2025, 12, 15, 9, 0, 0, TimeSpan.FromHours(1)), choices[2].Until);

        await vm.SnoozeCommand.ExecuteAsync(choices[1]);
        var stored = _h.Service.Get(t.Id)!;
        Assert.Equal(TaskState.Snoozed, stored.State);
        Assert.Equal(new DateTimeOffset(2025, 12, 11, 9, 0, 0, TimeSpan.FromHours(1)), stored.SnoozedUntil);
    }

    [Fact]
    public async Task Snooze_to_a_picked_day_wakes_at_the_morning_hour()
    {
        var t = _h.Add("Snooze me");
        var vm = Vm();
        await vm.RefreshAsync();
        Assert.Equal(new DateOnly(2025, 12, 11), vm.FirstPickableDay);

        await vm.SnoozeToDay(new DateOnly(2025, 12, 15));

        Assert.Equal(new DateTimeOffset(2025, 12, 15, 9, 0, 0, TimeSpan.FromHours(1)), _h.Service.Get(t.Id)!.SnoozedUntil);
    }

    [Fact]
    public async Task Tomorrow_snoozes_to_tomorrow_morning_in_one_command_and_says_when_the_task_changed()
    {
        var t = _h.Add("Snooze me");
        var vm = Vm();
        await vm.RefreshAsync();
        var changed = 0;
        vm.TaskChanged += () => changed++;
        Assert.True(vm.SnoozeTomorrowCommand.CanExecute(null));

        await vm.SnoozeTomorrowCommand.ExecuteAsync();

        var stored = _h.Service.Get(t.Id)!;
        Assert.Equal(TaskState.Snoozed, stored.State);
        Assert.Equal(new DateTimeOffset(2025, 12, 11, 9, 0, 0, TimeSpan.FromHours(1)), stored.SnoozedUntil);
        Assert.True(vm.HasUndo);
        Assert.Equal(1, changed);
        Assert.False(vm.SnoozeTomorrowCommand.CanExecute(null)); // nothing on the card now

        await vm.UndoCommand.ExecuteAsync();
        Assert.Equal(2, changed);
        Assert.Equal(TaskState.Active, _h.Service.Get(t.Id)!.State);
    }

    [Fact]
    public async Task Starting_focus_clears_asked_again_before_the_command_returns()
    {
        var t = _h.Add("Chased thing");
        _h.Clock.Advance(TimeSpan.FromHours(1));
        _h.Store.Save(t with { ChasedAt = t.LastTouchedAt.AddMinutes(30) }); // after the last action, before now
        Assert.True(_h.Service.Get(t.Id)!.AskedAgain);
        var vm = Vm();
        await vm.RefreshAsync();

        await vm.StartFocusCommand.ExecuteAsync();

        Assert.True(vm.IsRunning);
        Assert.False(_h.Service.Get(t.Id)!.AskedAgain);
    }
    [Fact]
    public async Task Focus_counts_down_then_asks_keep_going()
    {
        _h.Add("Focus on me");
        var vm = Vm();
        var ended = 0;
        vm.FocusEnded += () => ended++;
        await vm.RefreshAsync();

        await vm.StartFocusCommand.ExecuteAsync();
        Assert.True(vm.IsRunning);
        Assert.Equal("10:00", vm.FocusRemainingText);

        _h.Clock.Advance(TimeSpan.FromSeconds(258));
        vm.Tick();
        Assert.Equal("5:42", vm.FocusRemainingText);
        Assert.InRange(vm.FocusProgress, 0.42, 0.44);

        _h.Clock.Advance(TimeSpan.FromMinutes(6));
        vm.Tick();
        Assert.True(vm.IsEnded);
        Assert.Equal(1, ended);

        await vm.KeepGoingCommand.ExecuteAsync();
        Assert.True(vm.IsRunning);
        Assert.Equal("10:00", vm.FocusRemainingText);
    }

    [Fact]
    public async Task Focus_stays_on_its_task_when_the_ranking_changes()
    {
        _h.Add("Big job", effort: Effort.Large, due: Harness.Wed10am.AddDays(2));
        _h.Add("Quick win", effort: Effort.Quick, due: Harness.Wed10am.AddDays(2));
        var vm = Vm();
        await vm.RefreshAsync();
        var focused = vm.Summary;
        await vm.StartFocusCommand.ExecuteAsync();

        vm.EnergyLow = !vm.EnergyLow;
        await vm.RefreshAsync();

        Assert.True(vm.IsRunning);
        Assert.Equal(focused, vm.Summary);
    }

    [Fact]
    public async Task Energy_low_puts_quick_wins_first()
    {
        _h.Add("Big job", effort: Effort.Large);
        _h.Add("Quick win", effort: Effort.Quick);
        var vm = Vm();
        vm.EnergyLow = true;
        await vm.RefreshAsync();
        Assert.Equal("Quick win", vm.Summary);
        Assert.EndsWith("quick win", vm.Explanation);
    }

    [Fact]
    public async Task Starting_a_focus_during_a_refresh_keeps_the_timer()
    {
        _h.Add("Focus on me");
        var vm = Vm();
        await vm.RefreshAsync();
        _h.Add("Urgent arrival", due: Harness.Wed10am.AddHours(2)); // will outrank it on the next refresh

        Task refresh, start;
        using (_h.HoldStore())
        {
            refresh = vm.RefreshAsync(); // e.g. the window's activation refresh
            start = vm.StartFocusCommand.ExecuteAsync(); // its Touch waits for Core, so it finishes after the hold
            Assert.True(vm.IsRunning); // the timer itself starts at once
        }
        await start;
        await refresh;

        Assert.True(vm.IsRunning);
        Assert.Equal("Focus on me", vm.Summary);
        Assert.Equal(["Urgent arrival"], vm.Next.Select(n => n.Summary));
    }

    [Fact]
    public async Task An_action_error_stays_after_the_refresh_until_the_next_action()
    {
        _h.Add("Snooze me");
        _h.Add("Other");
        var vm = Vm();
        await vm.RefreshAsync();

        await vm.SnoozeCommand.ExecuteAsync(new SnoozeChoice("In the past", Harness.Wed10am.AddHours(-1)));
        Assert.True(vm.HasStatus);
        await vm.RefreshAsync();
        Assert.Equal("Couldn't save that. Try again.", vm.Status);
        Assert.False(vm.HasUndo); // the error takes the line

        await vm.DoneCommand.ExecuteAsync();
        Assert.False(vm.HasStatus);
    }

    [Fact]
    public async Task Refreshes_once_a_minute_when_nothing_wakes_sooner()
    {
        _h.Add("Something");
        var vm = Vm();
        var scheduled = 0;
        vm.RefreshScheduled += () => scheduled++;
        await vm.RefreshAsync();

        Assert.Equal(1, scheduled);
        Assert.Equal(Harness.Wed10am + NowViewModel.RefreshEvery, vm.NextRefreshAt);
        Assert.Equal(NowViewModel.RefreshEvery, vm.RefreshDelay());
    }

    [Fact]
    public async Task Refreshes_when_a_snoozed_task_wakes_and_shows_it()
    {
        var t = _h.Add("Wake me", due: Harness.Wed10am.AddDays(1));
        _h.Add("Meanwhile");
        _h.Service.Snooze(t.Id, Harness.Wed10am.AddSeconds(30));
        var vm = Vm();
        string? tooltip = null;
        vm.NowChanged += s => tooltip = s;
        await vm.RefreshAsync();
        Assert.Equal("Meanwhile", vm.Summary);
        Assert.Equal(Harness.Wed10am.AddSeconds(30), vm.NextRefreshAt);
        Assert.Equal(TimeSpan.FromSeconds(30), vm.RefreshDelay());

        _h.Clock.Advance(TimeSpan.FromSeconds(30));
        await vm.RefreshAsync(); // what the app's timer does at NextRefreshAt

        Assert.Equal("Wake me", vm.Summary);
        Assert.Equal("Wake me", tooltip);
        Assert.Equal(TaskState.Active, _h.Service.Get(t.Id)!.State);
        Assert.Equal(Harness.Wed10am.AddSeconds(30) + NowViewModel.RefreshEvery, vm.NextRefreshAt);
    }

    [Fact]
    public async Task Refreshes_during_a_refresh_fold_into_one_and_the_latest_wins()
    {
        _h.Add("Big job", effort: Effort.Large);
        _h.Add("Quick win", effort: Effort.Quick);
        var vm = Vm();
        var shown = new List<string?>();
        vm.NowChanged += s => { lock (shown) shown.Add(s); };

        Task first, second;
        using (_h.HoldStore())
        {
            first = vm.RefreshAsync();
            vm.EnergyLow = true;
            second = vm.RefreshAsync();
            Assert.Same(first, second);
        }
        await first;

        // The first (stale, energy-high) result was dropped rather than shown and then replaced.
        Assert.Equal(["Quick win"], shown);
        Assert.Equal("Quick win", vm.Summary);
    }

    [Fact]
    public async Task Exit_can_wait_for_a_capture_still_being_saved()
    {
        var message = CaptureMessageFactory.Create("Call the printer company", CaptureOrigin.Typed, Harness.Wed10am)!;
        Task save;
        using (_h.HoldStore())
        {
            save = new TaskCaptureSink(_h.Core).SaveAsync(message, CaptureOrigin.Typed, CancellationToken.None);
            Assert.False(_h.Core.WaitForPendingWork(TimeSpan.FromMilliseconds(50)));
        }
        Assert.True(_h.Core.WaitForPendingWork(Patience.HangGuard));
        Assert.Single(_h.Service.TriageQueue());
        await save;
    }

    [Fact]
    public async Task Done_while_focusing_ends_the_focus()
    {
        _h.Add("Focus on me", due: Harness.Wed10am.AddDays(1));
        _h.Add("Then me");
        var vm = Vm();
        await vm.RefreshAsync();
        await vm.StartFocusCommand.ExecuteAsync();
        await vm.DoneCommand.ExecuteAsync();
        Assert.True(vm.IsIdle);
        Assert.Equal("Then me", vm.Summary);
    }

    [Fact]
    public async Task The_effort_choices_tick_the_current_one_and_a_pick_can_be_undone()
    {
        var t = _h.Add("Send the staffing numbers");
        var vm = Vm();
        await vm.RefreshAsync();
        Assert.Equal(["Quick", "Medium", "Large"], vm.EffortChoices().Select(c => c.Label));
        Assert.Equal("Medium", Assert.Single(vm.EffortChoices(), c => c.IsCurrent).Label);

        await vm.SetEffortCommand.ExecuteAsync(vm.EffortChoices()[0]);

        Assert.Equal(Effort.Quick, _h.Service.Get(t.Id)!.Effort);
        Assert.Equal("Quick", Assert.Single(vm.EffortChoices(), c => c.IsCurrent).Label);
        Assert.Equal("Effort: Quick", vm.UndoLabel);

        await vm.UndoCommand.ExecuteAsync();
        Assert.Equal(Effort.Medium, _h.Service.Get(t.Id)!.Effort);
        Assert.Null(_h.Service.Get(t.Id)!.ModelEffort);
    }

    [Fact]
    public async Task Picking_the_current_effort_changes_nothing()
    {
        var t = _h.Add("Send the staffing numbers");
        var vm = Vm();
        await vm.RefreshAsync();

        await vm.SetEffortCommand.ExecuteAsync(vm.EffortChoices()[1]);

        Assert.False(vm.HasUndo);
        Assert.Null(_h.Service.Get(t.Id)!.ModelEffort);
    }

    [Fact]
    public async Task Changing_the_effort_after_a_focus_keeps_asking_to_keep_going()
    {
        _h.Add("Send the staffing numbers");
        var vm = Vm();
        await vm.RefreshAsync();
        await vm.StartFocusCommand.ExecuteAsync();
        _h.Clock.Advance(NowViewModel.FocusLength);
        vm.Tick();

        await vm.SetEffortCommand.ExecuteAsync(vm.EffortChoices()[2]);

        Assert.True(vm.IsEnded);
    }

    [Theory]
    [InlineData(TaskState.Done, "Done")]
    [InlineData(TaskState.Snoozed, "Snoozed")]
    [InlineData(TaskState.Dropped, "Not for me")]
    public async Task Undo_shows_for_six_seconds_and_puts_the_task_back(TaskState action, string label)
    {
        var t = _h.Add("Send the staffing numbers", due: Harness.Wed10am.AddDays(1));
        _h.Add("Other");
        var vm = Vm();
        await vm.RefreshAsync();

        await (action switch
        {
            TaskState.Done => vm.DoneCommand.ExecuteAsync(),
            TaskState.Snoozed => vm.SnoozeCommand.ExecuteAsync(vm.SnoozeChoices()[0]),
            _ => vm.NotMineCommand.ExecuteAsync(),
        });
        Assert.Equal(action, _h.Service.Get(t.Id)!.State);
        Assert.True(vm.HasUndo);
        Assert.Equal(label, vm.UndoLabel);
        Assert.Equal("Other", vm.Summary);

        _h.Clock.Advance(TimeSpan.FromSeconds(5));
        vm.Tick();
        Assert.True(vm.HasUndo);
        Assert.Equal(NowKey.Undo, vm.MapKey('u', windowActive: true, textHasFocus: false));
        await vm.UndoCommand.ExecuteAsync();

        Assert.False(vm.HasUndo);
        Assert.Equal(TaskState.Active, _h.Service.Get(t.Id)!.State);
        Assert.Equal("Send the staffing numbers", vm.Summary);
    }

    [Fact]
    public async Task A_failed_refresh_during_a_focus_keeps_the_timer_card_and_shows_the_error_inline()
    {
        _h.Add("Send the staffing numbers");
        var vm = new NowViewModel(_h.Core, new FakeClock(Harness.Wed10am)); // only Core's clock breaks
        await vm.RefreshAsync();
        await vm.StartFocusCommand.ExecuteAsync();
        _h.Clock.Broken = true;
        await vm.RefreshAsync();

        Assert.True(vm.IsRunning);
        Assert.True(vm.ShowCard);
        Assert.False(vm.ShowLoadError);
        Assert.Equal(NowViewModel.LoadErrorText, vm.Status);
        Assert.True(vm.DoneCommand.CanExecute(null));
        Assert.Equal(NowKey.Done, vm.MapKey('d', true, false));

        await vm.StopFocusCommand.ExecuteAsync(); // back to the plain card: the error card replaces it
        Assert.False(vm.ShowCard);
        Assert.True(vm.ShowLoadError);
    }

    [Fact]
    public async Task U_still_undoes_when_a_refresh_failed_after_the_action()
    {
        _h.Add("Send the staffing numbers");
        _h.Add("Other");
        var vm = new NowViewModel(_h.Core, new FakeClock(Harness.Wed10am)); // only Core's clock breaks
        await vm.RefreshAsync();
        await vm.DoneCommand.ExecuteAsync();
        _h.Clock.Broken = true;
        await vm.RefreshAsync();
        Assert.True(vm.HasUndo);
        Assert.Equal(NowKey.Undo, vm.MapKey('u', true, false));
        Assert.Equal(NowKey.None, vm.MapKey('d', true, false));
    }

    [Fact]
    public async Task A_returning_user_with_nothing_today_gets_all_clear_not_first_run()
    {
        _h.Service.Done(_h.Add("Done last week", daysAgo: 7).Id);
        _h.Clock.Advance(TimeSpan.FromDays(1));
        var vm = Vm();
        await vm.RefreshAsync();
        Assert.Equal(EmptyKind.AllDone, vm.EmptyKind);
        Assert.Equal("All clear.", vm.EmptyTitle);
        Assert.False(vm.HasEmptyDetail);
    }

    [Fact]
    public async Task Undo_goes_away_after_six_seconds()
    {
        _h.Add("Send the staffing numbers");
        var vm = Vm();
        await vm.RefreshAsync();
        await vm.DoneCommand.ExecuteAsync();
        Assert.True(vm.HasUndo);

        _h.Clock.Advance(NowViewModel.UndoFor);
        vm.Tick();
        Assert.False(vm.HasUndo);
        Assert.False(vm.UndoCommand.CanExecute(null));
    }

    [Fact]
    public async Task Letter_keys_only_act_in_the_active_window_with_no_text_box_focused()
    {
        _h.Add("Send the staffing numbers");
        _h.Add("New thing", TaskState.New);
        var vm = Vm();
        await vm.RefreshAsync();

        Assert.Equal(NowKey.Done, vm.MapKey('d', windowActive: true, textHasFocus: false));
        Assert.Equal(NowKey.None, vm.MapKey('d', windowActive: false, textHasFocus: false));
        Assert.Equal(NowKey.None, vm.MapKey('d', windowActive: true, textHasFocus: true));
        Assert.Equal(NowKey.Start, vm.MapKey('F', true, false));
        Assert.Equal(NowKey.More, vm.MapKey('m', true, false));
        Assert.Equal(NowKey.Defer, vm.MapKey('s', true, false));
        Assert.Equal(NowKey.NotForMe, vm.MapKey('n', true, false));
        Assert.Equal(NowKey.QuickWins, vm.MapKey('q', true, false));
        Assert.Equal(NowKey.Triage, vm.MapKey('t', true, false));
        Assert.Equal(NowKey.None, vm.MapKey('u', true, false)); // nothing to undo
        Assert.Equal(NowKey.None, vm.MapKey('e', true, false)); // the old "energy" key is gone

        await vm.StartFocusCommand.ExecuteAsync(); // the focus screen hides the switch and triage
        Assert.False(vm.ShowChrome);
        Assert.False(vm.ShowTriageLink);
        Assert.False(vm.HasNext);
        Assert.Equal(NowKey.None, vm.MapKey('f', true, false));
        Assert.Equal(NowKey.None, vm.MapKey('q', true, false));
        Assert.Equal(NowKey.None, vm.MapKey('t', true, false));
        Assert.Equal(NowKey.Done, vm.MapKey('d', true, false));
    }

    [Fact]
    public async Task Empty_states_say_why_now_is_empty()
    {
        var vm = Vm();
        await vm.RefreshAsync();
        Assert.Equal(EmptyKind.FirstRun, vm.EmptyKind);
        Assert.Equal("Nothing yet.", vm.EmptyTitle);
        Assert.False(vm.HasEmptyDetail); // the card's "Add a task" button and the header menu say how

        var done = _h.Add("Book the room");
        _h.Service.Done(done.Id);
        await vm.RefreshAsync();
        Assert.Equal(EmptyKind.AllDone, vm.EmptyKind);
        Assert.Equal("All clear. 1 done today.", $"{vm.EmptyTitle} {vm.EmptyDetail}");

        var later = _h.Add("Call the printer company");
        _h.Service.Snooze(later.Id, Harness.Wed10am.AddHours(4.5));
        await vm.RefreshAsync();
        Assert.Equal(EmptyKind.Snoozed, vm.EmptyKind);
        Assert.Equal("Next up at 14:30.", vm.EmptyTitle);

        _h.Add("New one", TaskState.New);
        _h.Add("New two", TaskState.New);
        await vm.RefreshAsync();
        Assert.True(vm.CanSortTriage);
        Assert.Equal("Sort 2 new things", vm.SortTriageText);
        var asked = 0;
        vm.TriageRequested += () => asked++;
        await vm.OpenTriageCommand.ExecuteAsync();
        Assert.Equal(1, asked);
    }

    [Fact]
    public async Task Triage_button_is_always_available_and_Ask_Copilot_copies_the_top_task_prompt_in_place()
    {
        var task = _h.Add("Send the staffing numbers");
        var vm = Vm();
        await vm.RefreshAsync();

        Assert.True(vm.ShowTriageLink);
        Assert.False(vm.ShowTriageBanner);
        Assert.Equal("Triage", vm.TriageText);
        Assert.Equal("Open triage", vm.TriageSpoken);
        Assert.Equal(NowKey.Triage, vm.MapKey('t', true, false));

        Assert.False(vm.OpenAskCopilotCommand.CanExecute(null)); // no clipboard wired: nothing to copy with
        var host = new FakeCopilotHost();
        vm.UseAskCopilot(host);
        _h.Service.AddComment(task.Id, "Sam wants the regional split too");
        var detailAsked = 0;
        vm.DetailRequested += _ => detailAsked++;

        await vm.OpenAskCopilotCommand.ExecuteAsync();

        Assert.StartsWith("Help me complete this task: \"Send the staffing numbers\"", host.Copied);
        Assert.Contains("- Asked by: \"Sam Rivers\"", host.Copied);
        Assert.Contains("  - Sam wants the regional split too", host.Copied);
        Assert.Equal((TaskHelpPrompt.CopiedText, 0, task.Id), (vm.FocusMessage, detailAsked, vm.TopId));

        host.CopyWorks = false;
        await vm.OpenAskCopilotCommand.ExecuteAsync();
        Assert.Equal(TaskHelpPrompt.CopyFailedText, vm.FocusMessage);
    }

    [Fact]
    public async Task Triage_banner_shows_count_and_distinct_sender_preview_and_replaces_header_link()
    {
        _h.Add("Active task");
        var vm = Vm();
        await vm.RefreshAsync();
        Assert.False(vm.ShowTriageBanner);
        Assert.True(vm.ShowTriageLink);
        Assert.False(vm.HasTriageBannerSenders);

        _h.Add("Ask 1", TaskState.New, requester: "Sam Patel", daysAgo: 5);
        await vm.RefreshAsync();
        Assert.True(vm.ShowTriageBanner);
        Assert.False(vm.ShowTriageLink);
        Assert.Equal("1 new ask to triage", vm.TriageBannerTitle);
        Assert.Equal("from Sam Patel", vm.TriageBannerSenders);
        Assert.True(vm.HasTriageBannerSenders);

        // Duplicate requester is deduplicated; second distinct requester joins the list.
        _h.Add("Ask 2", TaskState.New, requester: "sam patel", daysAgo: 4);
        _h.Add("Ask 3", TaskState.New, requester: "Jordan Lee", daysAgo: 3);
        await vm.RefreshAsync();
        Assert.Equal("3 new asks to triage", vm.TriageBannerTitle);
        Assert.Equal("from Sam Patel, Jordan Lee", vm.TriageBannerSenders);

        // More than two distinct requesters cap at 2 names + "+N".
        _h.Add("Ask 4", TaskState.New, requester: "Priya Nair", daysAgo: 2);
        _h.Add("Ask 5", TaskState.New, requester: "Maya Lin", daysAgo: 1);
        await vm.RefreshAsync();
        Assert.Equal("5 new asks to triage", vm.TriageBannerTitle);
        Assert.Equal("from Sam Patel, Jordan Lee, +2", vm.TriageBannerSenders);

        // Focus hides the banner along with the rest of the chrome.
        await vm.StartFocusCommand.ExecuteAsync();
        Assert.False(vm.ShowTriageBanner);
        Assert.False(vm.ShowTriageLink);
    }

    [Fact]
    public async Task Quick_wins_with_none_left_falls_back_to_the_usual_order_with_a_note()
    {
        _h.Add("Plan the offsite", effort: Effort.Large, due: Harness.Wed10am.AddDays(3));
        _h.Add("Write the report", effort: Effort.Medium);
        var vm = Vm();
        vm.EnergyLow = true;
        await vm.RefreshAsync();
        Assert.True(vm.HasQuickWinsNote);
        Assert.Equal("Plan the offsite", vm.Summary); // usual order, not large-last

        _h.Add("Reply to Alex", effort: Effort.Quick);
        await vm.RefreshAsync();
        Assert.False(vm.HasQuickWinsNote);
        Assert.Equal("Reply to Alex", vm.Summary);
    }

    [Fact]
    public async Task Focus_tooltip_shows_the_time_left()
    {
        _h.Add("Send the staffing numbers");
        var vm = Vm();
        await vm.RefreshAsync();
        string? tip = null;
        vm.TrayTooltipChanged += t => tip = t;
        await vm.StartFocusCommand.ExecuteAsync();
        _h.Clock.Advance(TimeSpan.FromSeconds(18));
        vm.Tick();
        Assert.Equal("9:42 left: Send the staffing numbers", tip);
        await vm.StopFocusCommand.ExecuteAsync();
        Assert.Equal("Now: Send the staffing numbers", tip);
    }

    [Fact]
    public void Then_hints_are_the_due_date_or_how_long_it_has_waited()
    {
        Assert.Equal("Due in 5 days", NowViewModel.ThenHint("Due in 5 days · from Sam Rivers · asked today"));
        Assert.Equal("Waiting 2 days", NowViewModel.ThenHint("from Sam Rivers (×2) · waiting 2 days · quick win"));
        Assert.Equal("Asked today", NowViewModel.ThenHint("asked today"));
    }

    [Fact]
    public async Task The_why_line_drops_the_weight_when_the_nudge_pill_shows()
    {
        var store = TaskStore.InMemory();
        var service = new TaskService(store, new CoreOptions(), _h.Clock);
        var sam = new Contact
        {
            Id = Guid.NewGuid(), DisplayName = "Sam Rivers", Weight = 2,
            CreatedAt = Harness.Wed10am, UpdatedAt = Harness.Wed10am,
        };
        new ContactStore(store).Add(sam);
        var t = new TaskItem
        {
            Id = Guid.NewGuid(), Summary = "Send the deck", Requester = "Sam Rivers", ContactId = sam.Id, SourceKind = SourceKind.Email,
            CreatedAt = Harness.Wed10am.AddDays(-5), AskedAt = Harness.Wed10am.AddDays(-5),
            LastTouchedAt = Harness.Wed10am.AddDays(-5), State = TaskState.Active,
        };
        store.Save(t);
        var vm = new NowViewModel(new CoreGateway(service), _h.Clock);
        await vm.RefreshAsync();
        Assert.True(vm.HasNudge);
        Assert.Equal("Sam Rivers · asked 5d ago", vm.Explanation);
        store.Dispose();
    }

    [Fact]
    public async Task Store_banner_stays_once_set()
    {
        var vm = Vm();
        Assert.False(vm.StoreTemporary);
        vm.MarkStoreTemporary();
        await vm.RefreshAsync();
        Assert.True(vm.StoreTemporary);
    }

    public void Dispose() => _h.Dispose();
}

public class SnoozeTimesTests
{
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.CreateCustomTimeZone("T", TimeSpan.FromHours(1), "T", "T");

    [Theory]
    [InlineData(10, 0, 13, 0)]
    [InlineData(15, 47, 19, 0)]
    [InlineData(15, 30, 18, 30)]
    public void Later_today_is_three_hours_rounded_up_to_the_half_hour(int h, int m, int eh, int em)
    {
        var now = new DateTimeOffset(2025, 12, 10, h, m, 0, TimeSpan.FromHours(1));
        Assert.Equal(new DateTimeOffset(2025, 12, 10, eh, em, 0, TimeSpan.FromHours(1)), SnoozeTimes.LaterToday(now, Zone));
    }

    [Fact]
    public void No_later_today_late_in_the_evening() =>
        Assert.Null(SnoozeTimes.LaterToday(new DateTimeOffset(2025, 12, 10, 21, 10, 0, TimeSpan.FromHours(1)), Zone));

    [Fact]
    public async Task Friday_snooze_choices_offer_each_time_once_in_Now_and_TaskDetail()
    {
        using var h = new Harness();
        h.Clock.Advance(TimeSpan.FromDays(2)); // Friday
        var task = h.Add("Friday task");
        var now = new NowViewModel(h.Core, h.Clock);
        await now.RefreshAsync();
        var detail = new TaskDetailViewModel(h.Core, h.Clock);
        await detail.OpenAsync(task.Id);

        foreach (var choices in new[] { now.SnoozeChoices(), detail.SnoozeChoices })
        {
            Assert.Distinct(choices.Select(c => c.Until));
            Assert.DoesNotContain(choices, c => c.Label == "Next week");
        }
    }

    [Fact]
    public async Task Friday_tomorrow_lands_on_Monday_across_Now_Triage_and_TaskDetail()
    {
        using var h = new Harness();
        h.Clock.Advance(TimeSpan.FromDays(2)); // Wed 2025-12-10 10:00 +01 -> Fri 2025-12-12 10:00 +01
        var mondayMorning = new DateTimeOffset(2025, 12, 15, 9, 0, 0, TimeSpan.FromHours(1));

        // Now: SnoozeTomorrowCommand
        var nowTask = h.Add("Now tomorrow");
        var nowVm = new NowViewModel(h.Core, h.Clock);
        await nowVm.RefreshAsync();
        await nowVm.SnoozeTomorrowCommand.ExecuteAsync();
        Assert.Equal(mondayMorning, h.Service.Get(nowTask.Id)!.SnoozedUntil);

        // Now: SnoozeChoices() "Tomorrow morning"
        var nowChoiceTask = h.Add("Now choice tomorrow");
        await nowVm.RefreshAsync();
        var tomorrowChoice = Assert.Single(nowVm.SnoozeChoices(), c => c.Label == "Tomorrow morning");
        await nowVm.SnoozeCommand.ExecuteAsync(tomorrowChoice);
        Assert.Equal(mondayMorning, h.Service.Get(nowChoiceTask.Id)!.SnoozedUntil);

        // Triage: SnoozeCommand (S)
        var triageTask = h.Add("Triage tomorrow", TaskState.New);
        var triageVm = new TaskApp.Ui.Rituals.TriageViewModel(h.Core, h.Clock);
        await triageVm.StartAsync();
        await triageVm.SnoozeCommand.ExecuteAsync();
        Assert.Equal(mondayMorning, h.Service.Get(triageTask.Id)!.SnoozedUntil);

        // Task Detail: SnoozeChoices "Tomorrow"
        var detailTask = h.Add("Detail tomorrow");
        var detailVm = new TaskDetailViewModel(h.Core, h.Clock);
        await detailVm.OpenAsync(detailTask.Id);
        var detailTomorrow = Assert.Single(detailVm.SnoozeChoices, c => c.Label == "Tomorrow");
        await detailVm.SnoozeCommand.ExecuteAsync(detailTomorrow);
        Assert.Equal(mondayMorning, h.Service.Get(detailTask.Id)!.SnoozedUntil);
    }
}

public class TaskCaptureSinkTests : IDisposable
{
    private readonly Harness _h = new();

    [Fact]
    public async Task A_capture_becomes_a_new_task_from_me()
    {
        var message = CaptureMessageFactory.Create("Call the printer company\nabout the toner", CaptureOrigin.Teams,
            Harness.Wed10am)!;
        var changed = 0;
        _h.Core.Changed += () => changed++;

        await new TaskCaptureSink(_h.Core).SaveAsync(message, CaptureOrigin.Teams, CancellationToken.None);

        var task = Assert.Single(_h.Service.TriageQueue());
        Assert.Equal("Call the printer company", task.Summary);
        Assert.Equal("Me", task.Requester);
        Assert.Equal(SourceKind.ManualCapture, task.SourceKind);
        Assert.Equal(1, changed);
    }

    [Fact]
    public async Task OpenMorningCopilotPasteCommand_triggers_immediate_clipboard_paste_while_open_alone_does_not()
    {
        var host = new FakeCopilotHost
        {
            Clipboard = "TASK | none | Avery Quinn | teams | 2025-12-08 | Send the deck to the finance team | none\nEND TASKS 1",
        };
        var copilot = new TaskApp.Ui.Copilot.CopilotImportViewModel(_h.Core, host, _h.Clock);
        var now = new NowViewModel(_h.Core, _h.Clock);
        now.UseMorningCopilot(host, () => true, () => null, _ => { });

        // Normal Ask Copilot navigation opens without reading the clipboard.
        await copilot.OpenAsync();
        Assert.Equal(0, host.Reads);
        Assert.True(copilot.ShowImport);
        Assert.False(copilot.ShowCard);

        // Clicking Now's "Paste reply" raises CopilotRequested -> OpenAsync + PasteFromClipboardAsync.
        Task? pasted = null;
        now.CopilotRequested += () => pasted = Task.Run(async () =>
        {
            await copilot.OpenAsync();
            await copilot.PasteFromClipboardAsync();
        });

        await now.OpenMorningCopilotPasteCommand.ExecuteAsync();
        Assert.NotNull(pasted);
        await pasted!;

        Assert.Equal(1, host.Reads);
        Assert.True(copilot.ShowCard);
        Assert.Equal("1 of 1", copilot.ProgressText);
        Assert.Equal("Send the deck to the finance team", copilot.Current!.Summary);
    }

    public void Dispose() => _h.Dispose();
}

public class TrayTextTests
{
    [Fact]
    public void Tooltip_puts_the_time_left_first_while_focusing() =>
        Assert.Equal("9:05 left: Send the deck", TrayText.Tooltip("Send the deck", TimeSpan.FromSeconds(545)));

    [Fact]
    public void Tooltip_names_the_now_task() => Assert.Equal("Now: Send the deck", TrayText.Tooltip(" Send the deck "));

    [Fact]
    public void Tooltip_when_nothing_is_up() => Assert.Equal("Task · nothing right now", TrayText.Tooltip(null));

    [Fact]
    public void Tooltip_fits_the_windows_limit()
    {
        var text = TrayText.Tooltip(new string('x', 300));
        Assert.Equal(TrayText.MaxLength, text.Length);
        Assert.EndsWith("…", text);
    }
}
