using TaskApp.Core;
using TaskApp.Ui.Rituals;

namespace TaskApp.Ui.Tests;

public class TriageViewModelTests : IDisposable
{
    private readonly Harness _h = new();
    private TriageViewModel Vm() => new(_h.Core);

    private sealed class Marker : IMailReadMarker
    {
        public MailReadStatus Status = MailReadStatus.Ok;
        public IReadOnlyList<string> Read = [];
        public IReadOnlyList<string>? Unread;
        public MailReadResult? Result;
        public TaskCompletionSource? Gate;

        public Task MarkReadAsync(IReadOnlyList<string> ids, CancellationToken ct) => throw new NotSupportedException();

        public async Task<MailReadResult> MarkReadWithResultAsync(IReadOnlyList<string> ids, CancellationToken ct)
        {
            Read = ids;
            if (Gate is not null) await Gate.Task;
            return Result ?? (Status == MailReadStatus.Ok
                ? new(Status, ids.Where(id => id == "a").ToArray(), ids.Where(id => id != "a").ToArray(), [], [])
                : new(Status, [], [], [], ids));
        }

        public Task<MailReadResult> MarkUnreadAsync(IReadOnlyList<string> ids, CancellationToken ct)
        {
            Unread = ids;
            return Task.FromResult(Result ?? (Status == MailReadStatus.Ok
                ? new MailReadResult(Status, ids, [], [], []) : new(Status, [], [], [], ids)));
        }
    }

    [Fact]
    public async Task Mixed_results_resolve_missing_keep_failures_and_finish_missing_undo()
    {
        SeedChecked();
        using var vm = Vm();
        var marker = new Marker { Result = new(MailReadStatus.Unavailable, ["a"], [], ["b"], ["c"]) };
        vm.UseMailReadMarker(marker);
        await vm.StartAsync();
        await vm.MarkCheckedReadAsync(vm.NoTaskEmails.Concat(vm.FilteredEmails));
        Assert.True(vm.CanUndoChecked);
        Assert.Equal("1 couldn't be found. 1 couldn't be reached.", vm.CheckedNotice);
        Assert.Equal("c", Assert.Single(_h.Service.ListCheckedEmails()).MailId);
        marker.Result = new(MailReadStatus.Ok, [], [], ["a"], []);
        await vm.UndoCheckedReadAsync();
        Assert.False(vm.CanUndoChecked);
        Assert.Equal("c", Assert.Single(_h.Service.ListCheckedEmails()).MailId);
    }

    [Fact]
    public async Task Bad_checked_data_does_not_break_the_card()
    {
        var path = Path.GetTempFileName();
        try
        {
            using var store = TaskStore.Open(path);
            var service = new TaskService(store, new CoreOptions(), _h.Clock);
            store.Save(_h.Add("Ask", TaskState.New));
            using var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False");
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "DROP TABLE checked_emails";
            cmd.ExecuteNonQuery();
            using var vm = new TriageViewModel(new CoreGateway(service));
            await vm.StartAsync();
            Assert.True(vm.HasCurrent);
            Assert.False(vm.HasStatus);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Partial_undo_retries_only_failed_ids_and_a_new_sitting_clears_undo()
    {
        SeedChecked();
        using var vm = Vm();
        Assert.False(vm.CheckedExpanded);
        var marker = new Marker { Result = new(MailReadStatus.Ok, ["a", "b", "c"], [], [], []) };
        vm.UseMailReadMarker(marker);
        await vm.StartAsync();
        await vm.MarkCheckedReadAsync(vm.NoTaskEmails.Concat(vm.FilteredEmails));
        marker.Result = new(MailReadStatus.Unavailable, ["a"], [], ["b"], ["c"]);
        await vm.UndoCheckedReadAsync();
        Assert.Equal(["a", "c"], _h.Service.ListCheckedEmails().Select(row => row.MailId));
        marker.Result = new(MailReadStatus.NotRunning, [], [], [], ["c"]);
        await vm.UndoCheckedReadAsync();
        Assert.Equal(["c"], marker.Unread);
        Assert.True(vm.CanUndoChecked);
        await vm.StartAsync();
        Assert.False(vm.CanUndoChecked);
        Assert.Null(vm.CheckedReadNotice);
    }

    [Fact]
    public async Task Checked_addresses_only_show_distinct_values()
    {
        void Add(string id, string? address) => _h.Service.RecordCheckedEmail(id, "Sam@example.test", address,
            "FYI", Harness.Wed10am, CheckedEmailKind.NoTask, false);
        Add("same", "sam@EXAMPLE.test");
        Add("other", "other@example.test");
        Add("blank", null);
        using var vm = Vm();
        await vm.StartAsync();
        Assert.Equal("other", Assert.Single(vm.NoTaskEmails, r => r.ShowAddress).Email.MailId);
    }

    [Fact]
    public async Task Local_days_only_show_headers_when_needed_and_read_just_the_selected_day()
    {
        var zone = _h.Clock.LocalTimeZone;
        var day = TimeZoneInfo.ConvertTime(Harness.Wed10am, zone).Date.AddHours(12);
        var noon = new DateTimeOffset(day, zone.GetUtcOffset(day));
        _h.Clock.Advance(noon - Harness.Wed10am);
        void Add(string id, DateTimeOffset time) => _h.Service.RecordCheckedEmail(id, "Sam", null,
            "FYI", time.ToUniversalTime(), CheckedEmailKind.NoTask, false);
        Add("today", noon.AddMinutes(-14));
        using var vm = Vm();
        var marker = new Marker();
        vm.UseMailReadMarker(marker, () => false);
        await vm.StartAsync();
        Assert.False(Assert.Single(vm.NoTaskDayGroups).ShowHeader);
        Add("late", noon.AddHours(-12).AddMinutes(-1));
        Add("early", noon.AddDays(-1));
        Add("old", noon.AddDays(-2).AddHours(1));
        await vm.RefreshAsync();
        Assert.All(vm.NoTaskDayGroups, g => Assert.True(g.ShowHeader));
        Assert.Equal(["Today", "Yesterday", noon.AddDays(-2).ToString("ddd d MMM")], vm.NoTaskDayGroups.Select(g => g.Label));
        Assert.Equal(["14m", "23:59", "12:00", "13:00"], vm.NoTaskEmails.Select(r => r.TimeLabel));
        await vm.MarkCheckedReadAsync(vm.NoTaskDayGroups[1].Rows);
        Assert.Equal(["late", "early"], marker.Read);
        Assert.Equal(["today", "old"], vm.NoTaskEmails.Select(r => r.Email.MailId));
    }

    [Fact]
    public async Task Filtered_sender_disclosures_follow_recent_mail_and_remember_expansion_for_one_session()
    {
        void Add(string id, string name, string? address, int minutes) => _h.Service.RecordCheckedEmail(id, name,
            address, "News", Harness.Wed10am.AddMinutes(-minutes), CheckedEmailKind.Filtered, false);
        Add("one", "News", "one@example.test", 4);
        Add("two", "Daily", "ONE@example.test", 1);
        Add("three", " News ", null, 2);
        Add("four", "news", "", 5);
        Add("solo", "News", "other@example.test", 3);
        using var vm = Vm();
        await vm.StartAsync();
        var groups = vm.FilteredSenderGroups;
        Assert.Equal([true, true, false], groups.Select(g => g.Repeated));
        Assert.Equal(["two", "one"], groups[0].Rows.Select(r => r.Email.MailId));
        Assert.Equal(["three", "four"], groups[1].Rows.Select(r => r.Email.MailId));
        Assert.Equal("solo", Assert.Single(groups[2].Rows).Email.MailId);
        Assert.All(groups, g => Assert.False(g.Expanded));
        groups[0].Expanded = true;
        Add("new", "news", null, 0);
        await vm.RefreshAsync();
        Assert.False(vm.FilteredSenderGroups[0].Expanded);
        Assert.True(vm.FilteredSenderGroups[1].Expanded);
        await vm.StartAsync();
        Assert.All(vm.FilteredSenderGroups, g => Assert.False(g.Expanded));
    }

    private void SeedChecked()
    {
        _h.Service.RecordCheckedEmail("a", "A", "a@example.test", "FYI", Harness.Wed10am.AddMinutes(-14), CheckedEmailKind.NoTask, false);
        _h.Service.RecordCheckedEmail("b", "B", null, "Note", Harness.Wed10am.AddHours(-2), CheckedEmailKind.NoTask, false);
        _h.Service.RecordCheckedEmail("c", "C", "", "News", Harness.Wed10am.AddDays(-2), CheckedEmailKind.Filtered, false);
    }

    [Fact]
    public async Task Checked_mail_appears_on_refresh_when_already_caught_up()
    {
        using var vm = Vm();
        await vm.StartAsync();
        Assert.False(vm.HasCheckedEmails);
        SeedChecked();
        await vm.RefreshAsync();
        Assert.Equal(0, vm.RemainingCount);
        Assert.True(vm.CheckedExpanded);
        Assert.Equal(3, vm.CheckedCount);
    }

    [Fact]
    public async Task Checked_groups_refresh_without_adding_to_remaining_or_resetting_a_manual_toggle()
    {
        _h.Add("Ask", TaskState.New);
        using var vm = Vm();
        await vm.StartAsync();
        Assert.False(vm.HasCheckedEmails);
        SeedChecked();
        await vm.RefreshAsync();
        Assert.Equal(1, vm.RemainingCount);
        Assert.False(vm.CheckedExpanded);
        Assert.False(vm.FilteredExpanded);
        Assert.Equal(["14m", "2h"], vm.NoTaskEmails.Select(r => r.Age));
        Assert.True(vm.NoTaskEmails[0].HasAddress);
        Assert.False(vm.NoTaskEmails[1].HasAddress);
        Assert.Equal("2d", Assert.Single(vm.FilteredEmails).Age);
        vm.CheckedExpanded = true;
        await vm.RefreshAsync();
        Assert.True(vm.CheckedExpanded);
        vm.CheckedExpanded = false;
        await vm.KeepCommand.ExecuteAsync();
        Assert.True(vm.CheckedExpanded);
        Assert.Equal(0, vm.RemainingCount);
        vm.CheckedExpanded = false;
        vm.FilteredExpanded = true;
        await vm.RefreshAsync();
        Assert.False(vm.CheckedExpanded);
        await vm.StartAsync();
        Assert.True(vm.CheckedExpanded);
        Assert.False(vm.FilteredExpanded);
    }

    [Theory]
    [InlineData("a")]
    [InlineData("ab")]
    [InlineData("c")]
    [InlineData("abc")]
    public async Task Explicit_read_ignores_automatic_setting_and_undo_only_changes_Outlook_where_needed(string selection)
    {
        SeedChecked();
        using var vm = Vm();
        var marker = new Marker();
        vm.UseMailReadMarker(marker, () => false);
        await vm.StartAsync();
        await vm.MarkCheckedReadAsync(selection switch
        {
            "a" => [vm.NoTaskEmails[0]],
            "ab" => vm.NoTaskEmails,
            "c" => vm.FilteredEmails,
            _ => vm.NoTaskEmails.Concat(vm.FilteredEmails)
        });
        Assert.Equal(selection, string.Concat(marker.Read));
        Assert.Equal(3 - selection.Length, vm.CheckedCount);
        Assert.Equal(selection.Length < 3, vm.HasCheckedEmails);
        Assert.True(vm.CanUndoChecked);
        Assert.Equal(selection.Length == 1 ? "Marked read in Outlook" : $"Marked {selection.Length} emails read in Outlook", vm.CheckedReadNotice);
        await vm.UndoCheckedReadAsync();
        Assert.Equal(3, vm.CheckedCount);
        Assert.False(vm.HasCheckedNotice);
        if (selection == "c") Assert.Null(marker.Unread);
        else Assert.Equal("a", Assert.Single(marker.Unread!));
    }

    [Fact]
    public async Task Undo_restores_local_rows_even_if_Outlook_closes_and_allows_retry()
    {
        SeedChecked();
        using var vm = Vm();
        var marker = new Marker();
        vm.UseMailReadMarker(marker);
        await vm.StartAsync();
        await vm.MarkCheckedReadAsync(vm.NoTaskEmails);
        await vm.PromoteCheckedAsync(Assert.Single(vm.FilteredEmails));
        Assert.Equal("Added to your tasks", vm.CheckedNotice);
        Assert.Equal("Marked 2 emails read in Outlook", vm.CheckedReadNotice);
        marker.Status = MailReadStatus.NotRunning;
        await vm.UndoCheckedReadAsync();
        Assert.Equal(2, vm.CheckedCount);
        Assert.True(vm.CanUndoChecked);
        Assert.Equal("Restored here. Couldn't mark unread in Outlook.", vm.CheckedNotice);
        marker.Status = MailReadStatus.Ok;
        await vm.UndoCheckedReadAsync();
        Assert.False(vm.CanUndoChecked);
        Assert.Null(vm.CheckedReadNotice);
    }

    [Theory]
    [InlineData(MailReadStatus.NotRunning, "Open Classic Outlook to mark emails as read.")]
    [InlineData(MailReadStatus.Unavailable, "Couldn't reach Outlook right now.")]
    public async Task Failed_or_overlapping_reads_leave_the_list_alone(MailReadStatus status, string notice)
    {
        SeedChecked();
        using var vm = Vm();
        var marker = new Marker { Status = status, Gate = new() };
        vm.UseMailReadMarker(marker);
        await vm.StartAsync();
        var pending = vm.MarkCheckedReadAsync(vm.FilteredEmails);
        Assert.False(vm.CheckedActionsEnabled);
        await vm.MarkCheckedReadAsync(vm.NoTaskEmails);
        marker.Gate.SetResult();
        await pending;
        Assert.Equal("c", Assert.Single(marker.Read));
        Assert.Equal(notice, vm.CheckedNotice);
        Assert.False(vm.CanUndoChecked);
        Assert.Equal(3, _h.Service.ListCheckedEmails().Count);
    }

    [Fact]
    public async Task Opening_is_explicit_and_promotion_refreshes_tasks_without_adding_to_triage()
    {
        SeedChecked();
        using var vm = Vm();
        var opener = new FakeMailOpener { Result = MailOpenResult.NotRunning };
        vm.UseMail(null, opener);
        await vm.StartAsync();
        Assert.Empty(opener.Opened);
        var row = vm.NoTaskEmails[0];
        await vm.OpenCheckedAsync(row);
        Assert.Equal("a", Assert.Single(opener.Opened));
        Assert.Equal("Outlook isn't running.", vm.CheckedNotice);
        Assert.Equal(3, vm.CheckedCount);
        var changed = 0;
        _h.Core.Changed += () => changed++;
        await vm.PromoteCheckedAsync(row);
        Assert.Equal(1, changed);
        Assert.Equal(2, vm.CheckedCount);
        Assert.Equal(0, vm.RemainingCount);
        Assert.Equal("FYI", Assert.Single(_h.Service.RankActive(false)).Item.Summary);
        Assert.Equal("Added to your tasks", vm.CheckedNotice);
    }

    [Fact]
    public async Task Shows_oldest_ask_first_with_progress_and_meta()
    {
        _h.Add("Newest", TaskState.New);
        _h.Add("Oldest", TaskState.New, daysAgo: 2, requester: "Jordan Lee");
        _h.Add("Middle", TaskState.New, daysAgo: 1);
        _h.Add("Already active");
        var vm = Vm();

        await vm.StartAsync();

        Assert.Equal("Oldest", vm.Summary);
        Assert.Equal("1 of 3", vm.ProgressText);
        Assert.Equal("Jordan Lee · asked 2d ago", vm.Meta);
    }

    [Fact]
    public async Task RemainingCount_raises_PropertyChanged_on_start_decide_and_undo()
    {
        _h.Add("First", TaskState.New, daysAgo: 2);
        _h.Add("Second", TaskState.New, daysAgo: 1);
        var vm = Vm();
        var observed = new List<int>();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(TriageViewModel.RemainingCount))
                observed.Add(vm.RemainingCount);
        };

        await vm.StartAsync();
        await vm.KeepCommand.ExecuteAsync();
        await vm.UndoCommand.ExecuteAsync();

        Assert.Equal([2, 1, 2], observed);
    }

    [Fact]
    public async Task Keep_snooze_not_for_me_apply_in_order_and_finish()
    {
        var a = _h.Add("A", TaskState.New, daysAgo: 3);
        var b = _h.Add("B", TaskState.New, daysAgo: 2);
        var c = _h.Add("C", TaskState.New, daysAgo: 1);
        var vm = Vm();
        var closed = false;
        vm.Closed += () => closed = true;
        await vm.StartAsync();

        await vm.KeepCommand.ExecuteAsync();
        Assert.Equal("B", vm.Summary);
        Assert.Equal("2 of 3", vm.ProgressText);
        await vm.SnoozeCommand.ExecuteAsync();
        await vm.NotForMeCommand.ExecuteAsync();

        Assert.True(vm.IsFinished);
        Assert.False(vm.HasCurrent);
        Assert.Equal("All sorted.", vm.FinishedText);
        Assert.False(vm.ShowsStopHint);
        Assert.True(vm.CanUndo); // the finished screen stays, so the last decision can still be undone
        Assert.Equal(TaskState.Active, _h.Service.Get(a.Id)!.State);
        var later = _h.Service.Get(b.Id)!;
        Assert.Equal(TaskState.Snoozed, later.State);
        Assert.Equal(new DateTimeOffset(2025, 12, 11, 9, 0, 0, TimeSpan.FromHours(1)), later.SnoozedUntil);
        Assert.True(_h.Service.Get(c.Id)!.NotMine);
        Assert.False(closed);
        await vm.CloseCommand.ExecuteAsync();
        Assert.True(closed);
    }

    [Fact]
    public async Task The_bottom_hint_names_the_keys_on_a_card_and_only_Esc_otherwise()
    {
        _h.Add("A", TaskState.New);
        var vm = Vm();
        await vm.StartAsync();
        Assert.Equal("K keep · S snooze · D done · N dismiss · Esc stop", vm.KeyHint);

        await vm.KeepCommand.ExecuteAsync();

        Assert.Equal("Esc to stop", vm.KeyHint);
    }

    [Fact]
    public async Task Undo_puts_decisions_back_one_at_a_time()
    {
        var a = _h.Add("A", TaskState.New, daysAgo: 2);
        var b = _h.Add("B", TaskState.New, daysAgo: 1);
        var vm = Vm();
        await vm.StartAsync();
        Assert.False(vm.CanUndo);

        await vm.KeepCommand.ExecuteAsync();
        await vm.NotForMeCommand.ExecuteAsync();
        Assert.True(vm.IsFinished);

        await vm.UndoCommand.ExecuteAsync();
        Assert.Equal("B", vm.Summary);
        Assert.False(vm.IsFinished);
        var restored = _h.Service.Get(b.Id)!;
        Assert.Equal(TaskState.New, restored.State);
        Assert.Null(restored.ClosedAt);
        Assert.False(restored.NotMine);

        await vm.UndoCommand.ExecuteAsync();
        Assert.Equal("A", vm.Summary);
        Assert.Equal(TaskState.New, _h.Service.Get(a.Id)!.State);
        Assert.False(vm.CanUndo);
    }

    [Fact]
    public async Task A_sitting_stops_after_five_and_can_keep_going()
    {
        for (var i = 0; i < 7; i++) _h.Add($"Item {i}", TaskState.New, daysAgo: 10 - i);
        var vm = Vm();
        await vm.StartAsync();

        for (var i = 0; i < 5; i++) await vm.KeepCommand.ExecuteAsync();

        Assert.True(vm.IsPaused);
        Assert.False(vm.HasCurrent);
        Assert.False(vm.IsFinished);
        Assert.Equal("5 sorted — 2 more tomorrow.", vm.PausedText);
        Assert.False(vm.KeepCommand.CanExecute(null));

        await vm.KeepGoingCommand.ExecuteAsync();
        Assert.Equal("Item 5", vm.Summary);
        Assert.Equal("6 of 7", vm.ProgressText);
        await vm.KeepCommand.ExecuteAsync();
        await vm.KeepCommand.ExecuteAsync();
        Assert.True(vm.IsFinished);
    }

    [Fact]
    public async Task Items_arriving_mid_triage_are_appended_not_lost()
    {
        _h.Add("A", TaskState.New, daysAgo: 2);
        var vm = Vm();
        await vm.StartAsync();
        await vm.KeepCommand.ExecuteAsync();
        Assert.True(vm.IsFinished);

        _h.Add("Earlier ask that arrived late", TaskState.New, daysAgo: 5);
        await vm.RefreshAsync();

        Assert.False(vm.IsFinished);
        Assert.Equal("Earlier ask that arrived late", vm.Summary);
        Assert.Equal("2 of 2", vm.ProgressText);

        await vm.RefreshAsync(); // no duplicates
        Assert.Equal("2 of 2", vm.ProgressText);
    }

    [Fact]
    public async Task A_failed_action_shows_an_error_and_retry_repeats_it()
    {
        var a = _h.Add("A", TaskState.New);
        var vm = Vm();
        await vm.StartAsync();
        _h.Clock.Broken = true;

        await vm.KeepCommand.ExecuteAsync();
        Assert.Equal("That didn't work.", vm.Status);
        Assert.True(vm.CanRetry);
        Assert.Equal("A", vm.Summary);

        _h.Clock.Broken = false;
        await vm.RetryCommand.ExecuteAsync();
        Assert.False(vm.HasStatus);
        Assert.False(vm.CanRetry);
        Assert.True(vm.IsFinished);
        Assert.Equal(TaskState.Active, _h.Service.Get(a.Id)!.State);
    }

    [Fact]
    public async Task The_same_failure_again_empties_the_error_line_first()
    {
        _h.Add("A", TaskState.New);
        var vm = Vm();
        await vm.StartAsync();
        _h.Clock.Broken = true;
        await vm.KeepCommand.ExecuteAsync();
        var seen = new List<string?>();
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(vm.Status)) seen.Add(vm.Status); };

        await vm.KeepCommand.ExecuteAsync(); // the card's button, not only "Try again"

        Assert.Equal(["", "That didn't work."], seen);
    }

    [Fact]
    public async Task Two_decisions_at_once_apply_only_the_first()
    {
        var a = _h.Add("A", TaskState.New, daysAgo: 3);
        var b = _h.Add("B", TaskState.New, daysAgo: 2);
        _h.Add("C", TaskState.New, daysAgo: 1);
        var vm = Vm();
        await vm.StartAsync();

        // K then S before Core answers the first: S must not act on A (or on B, which the owner hasn't seen yet).
        var keep = vm.KeepCommand.ExecuteAsync();
        var snooze = vm.SnoozeCommand.ExecuteAsync();
        await Task.WhenAll(keep, snooze);

        Assert.Equal(TaskState.Active, _h.Service.Get(a.Id)!.State);
        Assert.Equal(TaskState.New, _h.Service.Get(b.Id)!.State);
        Assert.Equal("2 of 3", vm.ProgressText);
        Assert.True(vm.SnoozeCommand.CanExecute(null));
    }

    [Fact]
    public async Task A_failed_load_shows_the_error_not_the_empty_state()
    {
        var vm = Vm();
        _h.Dispose(); // the store is gone: every read fails
        await vm.StartAsync();
        Assert.Equal("Couldn't load triage.", vm.Status);
        Assert.True(vm.CanRetry);
        Assert.False(vm.IsEmpty);
        Assert.False(vm.ShowsStopHint);
    }

    [Fact]
    public async Task Empty_queue_is_neither_current_nor_finished()
    {
        var vm = Vm();
        await vm.StartAsync();
        Assert.True(vm.IsEmpty);
        Assert.False(vm.IsFinished);
        Assert.True(vm.ShowEmptyState);
        Assert.True(vm.ShowCenteredEmpty);
        Assert.False(vm.ShowCenteredPaused);
        Assert.True(vm.IsCenteredState);
        Assert.False(vm.ShowPair);
        Assert.Equal("All caught up", vm.EmptyStateTitle);
        Assert.False(vm.ShowsStopHint);
        Assert.False(vm.KeepCommand.CanExecute(null));
    }

    [Fact]
    public async Task Finishing_last_item_shows_centered_empty_state_with_refreshed_counts_and_undo()
    {
        _h.Add("First", TaskState.New, daysAgo: 2);
        _h.Add("Second", TaskState.New, daysAgo: 1);
        var vm = Vm();
        await vm.StartAsync();
        Assert.Equal(0, vm.OpenTaskCount);
        Assert.False(vm.IsCenteredState);
        Assert.True(vm.ShowPair);

        await vm.KeepCommand.ExecuteAsync();
        await vm.KeepCommand.ExecuteAsync();

        Assert.True(vm.IsFinished);
        Assert.False(vm.ShowEmptyState);
        Assert.True(vm.ShowCenteredEmpty);
        Assert.False(vm.ShowCenteredPaused);
        Assert.True(vm.IsCenteredState);
        Assert.False(vm.ShowPair);
        Assert.Equal("All sorted", vm.EmptyStateTitle);
        Assert.Equal(2, vm.OpenTaskCount);
        Assert.Equal("2 open tasks ready in Now", vm.EmptyStatusText);
        Assert.True(vm.CanUndo);

        await vm.UndoCommand.ExecuteAsync();
        Assert.False(vm.IsFinished);
        Assert.False(vm.ShowCenteredEmpty);
        Assert.False(vm.IsCenteredState);
        Assert.True(vm.ShowPair);
        Assert.True(vm.HasCurrent);
        Assert.Equal("Second", vm.Summary);
    }

    [Fact]
    public async Task Sitting_cap_shows_centered_paused_state_until_keep_going()
    {
        for (var i = 0; i < 6; i++) _h.Add($"Item {i}", TaskState.New, daysAgo: 10 - i);
        var vm = Vm();
        await vm.StartAsync();

        for (var i = 0; i < 5; i++) await vm.KeepCommand.ExecuteAsync();

        Assert.True(vm.IsPaused);
        Assert.True(vm.ShowCenteredPaused);
        Assert.False(vm.ShowCenteredEmpty);
        Assert.True(vm.IsCenteredState);
        Assert.False(vm.ShowPair);

        await vm.KeepGoingCommand.ExecuteAsync();

        Assert.False(vm.IsPaused);
        Assert.False(vm.ShowCenteredPaused);
        Assert.False(vm.IsCenteredState);
        Assert.True(vm.ShowPair);
        Assert.True(vm.HasCurrent);
    }

    public void Dispose() => _h.Dispose();
}

public class TriageBackKeyTests : IDisposable
{
    private readonly Harness _h = new();

    [Fact]
    public async Task Back_to_now_is_offered_only_once_loaded_with_nothing_left()
    {
        var vm = new TriageViewModel(_h.Core);
        Assert.False(vm.CanGoBack); // still loading
        await vm.StartAsync();
        Assert.True(vm.CanGoBack); // loaded and empty

        _h.Add("New thing", TaskState.New);
        await vm.StartAsync();
        Assert.True(vm.HasCurrent);
        Assert.False(vm.CanGoBack);
    }

    public void Dispose() => _h.Dispose();
}

public class EndOfDayViewModelTests : IDisposable
{
    private readonly Harness _h = new();

    [Fact]
    public async Task Opening_only_reads_then_carry_over_moves_what_is_open()
    {
        var old = _h.Add("Done yesterday");
        _h.Service.Done(old.Id);
        _h.Clock.Advance(TimeSpan.FromDays(1));
        foreach (var s in new[] { "Book the room", "Reply to Alex", "Send the pack" }) _h.Service.Done(_h.Add(s).Id);
        var a = _h.Add("Send the staffing numbers");
        _h.Add("Review the checklist");
        var fresh = _h.Add("Still new", TaskState.New);
        var vm = new EndOfDayViewModel(_h.Core);

        await vm.LoadAsync();

        Assert.Equal("3 done today. 2 still open.", vm.Summary);
        Assert.Equal(3, vm.Done.Count);
        Assert.True(vm.CanCarryOver);
        Assert.Equal("Carry over 2 to tomorrow", vm.CarryOverText);
        Assert.False(vm.CanUndo);
        Assert.Equal(TaskState.Active, _h.Service.Get(a.Id)!.State);

        await vm.CarryOverCommand.ExecuteAsync();
        Assert.Equal("3 done today. 2 carry over to tomorrow at 9.", vm.Summary);
        Assert.False(vm.CanCarryOver);
        Assert.True(vm.CanUndo);
        Assert.Equal(TaskState.Snoozed, _h.Service.Get(a.Id)!.State);
        Assert.Equal(TaskState.New, _h.Service.Get(fresh.Id)!.State);

        await vm.LoadAsync(); // reopening counts what already moved, and offers no stale undo
        Assert.Equal("3 done today. 2 carry over to tomorrow at 9.", vm.Summary);
        Assert.False(vm.CanUndo);
    }

    [Fact]
    public async Task Carry_over_counts_only_what_it_carried_not_tasks_already_snoozed_to_the_morning()
    {
        var already = _h.Add("Already snoozed to the morning");
        _h.Service.SnoozeUntilNextMorning(already.Id);
        _h.Add("Send the staffing numbers");
        var vm = new EndOfDayViewModel(_h.Core, _h.Clock);
        await vm.LoadAsync();
        Assert.Equal("Nothing ticked off today — 1 still open.", vm.Summary);

        await vm.CarryOverCommand.ExecuteAsync();
        Assert.Equal("Nothing ticked off today — 1 carries over to tomorrow at 9.", vm.Summary);
        await vm.LoadAsync();
        Assert.Equal("Nothing ticked off today — 1 carries over to tomorrow at 9.", vm.Summary);
    }

    [Fact]
    public async Task After_a_restart_end_of_day_counts_only_what_carry_over_moved()
    {
        _h.Service.SnoozeUntilNextMorning(_h.Add("Owner snoozed it").Id);
        _h.Add("Send the staffing numbers");
        _h.Add("Review the checklist");
        var first = new EndOfDayViewModel(_h.Core, _h.Clock);
        await first.LoadAsync();
        await first.CarryOverCommand.ExecuteAsync();
        Assert.Equal("Nothing ticked off today — 2 carry over to tomorrow at 9.", first.Summary);

        var restarted = new EndOfDayViewModel(_h.Core, _h.Clock);
        await restarted.LoadAsync();
        Assert.Equal("Nothing ticked off today — 2 carry over to tomorrow at 9.", restarted.Summary);
    }

    [Fact]
    public async Task First_open_of_the_day_does_not_count_tasks_the_owner_snoozed_to_the_morning()
    {
        _h.Service.SnoozeUntilNextMorning(_h.Add("Snoozed one").Id);
        _h.Service.SnoozeUntilNextMorning(_h.Add("Snoozed two").Id);
        var vm = new EndOfDayViewModel(_h.Core, _h.Clock);
        await vm.LoadAsync();
        Assert.Equal("Nothing ticked off today — nothing carries over.", vm.Summary);
    }

    [Fact]
    public async Task Undo_after_carrying_one_does_not_count_owner_snoozes()
    {
        _h.Service.SnoozeUntilNextMorning(_h.Add("Snoozed one").Id);
        _h.Service.SnoozeUntilNextMorning(_h.Add("Snoozed two").Id);
        _h.Add("Send the staffing numbers");
        var vm = new EndOfDayViewModel(_h.Core, _h.Clock);
        await vm.LoadAsync();
        await vm.CarryOverCommand.ExecuteAsync();
        Assert.Equal("Nothing ticked off today — 1 carries over to tomorrow at 9.", vm.Summary);

        await vm.UndoCommand.ExecuteAsync();
        Assert.Equal("Nothing ticked off today — 1 still open.", vm.Summary);
        _h.Service.Done(_h.Service.EndOfDay()[0].Item.Id); // nothing open now: only owner snoozes wait
        await vm.LoadAsync();
        Assert.Equal("1 done today. Nothing carries over.", vm.Summary);
    }

    [Fact]
    public async Task After_midnight_the_morning_is_this_morning()
    {
        _h.Clock.Advance(TimeSpan.FromHours(15)); // Thursday 01:00
        _h.Add("Send the staffing numbers");
        var vm = new EndOfDayViewModel(_h.Core, _h.Clock);
        await vm.LoadAsync();
        Assert.Equal("Carry over 1 to this morning", vm.CarryOverText);
        await vm.CarryOverCommand.ExecuteAsync();
        Assert.Equal("Nothing ticked off today — 1 carries over to this morning at 9.", vm.Summary);
    }

    [Fact]
    public async Task Opening_end_of_day_changes_nothing()
    {
        var t = _h.Add("Open task");
        var before = _h.Service.Get(t.Id)!;
        var changed = 0;
        _h.Core.Changed += () => changed++;
        var vm = new EndOfDayViewModel(_h.Core);

        await vm.LoadAsync();
        await vm.LoadAsync();

        var after = _h.Service.Get(t.Id)!;
        Assert.Equal(before.State, after.State);
        Assert.Equal(before.SnoozedUntil, after.SnoozedUntil);
        Assert.Equal(before.LastTouchedAt, after.LastTouchedAt);
        Assert.Equal(0, changed);
    }

    [Fact]
    public async Task Undo_puts_carried_tasks_back()
    {
        var t = _h.Add("Open task");
        var vm = new EndOfDayViewModel(_h.Core);
        await vm.LoadAsync();
        await vm.CarryOverCommand.ExecuteAsync();

        await vm.UndoCommand.ExecuteAsync();

        Assert.Equal(TaskState.Active, _h.Service.Get(t.Id)!.State);
        Assert.Null(_h.Service.Get(t.Id)!.SnoozedUntil);
        Assert.Equal("Nothing ticked off today — 1 still open.", vm.Summary);
        Assert.True(vm.CanCarryOver);
        Assert.False(vm.CanUndo);
    }

    [Fact]
    public async Task Zero_done_is_said_kindly_and_the_done_list_is_capped()
    {
        _h.Add("One open thing");
        var vm = new EndOfDayViewModel(_h.Core);
        await vm.LoadAsync();
        Assert.Equal("Nothing ticked off today — 1 still open.", vm.Summary);
        Assert.False(vm.HasDone);
        await vm.CarryOverCommand.ExecuteAsync();
        Assert.Equal("Nothing ticked off today — 1 carries over to tomorrow at 9.", vm.Summary);

        for (var i = 0; i < 7; i++) _h.Service.Done(_h.Add($"Done {i}").Id);
        await vm.LoadAsync();
        Assert.Equal(EndOfDayViewModel.DoneShown, vm.Done.Count);
        Assert.Equal("and 2 more", vm.MoreDoneText);
        Assert.Equal("7 done today. 1 carries over to tomorrow at 9.", vm.Summary);
    }

    [Fact]
    public async Task Nothing_open_and_nothing_done()
    {
        var vm = new EndOfDayViewModel(_h.Core);
        await vm.LoadAsync();
        Assert.Equal("Nothing ticked off today — nothing carries over.", vm.Summary);
        Assert.True(vm.HasSummary);
        Assert.False(vm.CanCarryOver);
    }

    [Fact]
    public async Task A_carry_over_that_fails_the_same_way_empties_the_error_line_first()
    {
        _h.Add("Open task");
        var vm = new EndOfDayViewModel(_h.Core);
        await vm.LoadAsync();
        _h.Clock.Broken = true;
        await vm.CarryOverCommand.ExecuteAsync();
        var seen = new List<string?>();
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(vm.Status)) seen.Add(vm.Status); };

        await vm.RetryCommand.ExecuteAsync();

        Assert.Equal("", seen[0]);
        Assert.Equal("Couldn't move them to tomorrow.", seen[^1]);
    }

    [Fact]
    public async Task Try_again_on_an_Undo_that_ran_out_shows_the_day_again()
    {
        _h.Add("Open task");
        var clock = new FakeClock(Harness.Wed10am); // its own: only Core's breaks
        var vm = new EndOfDayViewModel(_h.Core, clock);
        await vm.LoadAsync();
        await vm.CarryOverCommand.ExecuteAsync();
        _h.Clock.Broken = true;
        await vm.UndoCommand.ExecuteAsync();
        Assert.Equal("Couldn't undo.", vm.Status);
        _h.Clock.Broken = false;
        clock.Advance(EndOfDayViewModel.UndoWindow + TimeSpan.FromMinutes(1));

        await vm.RetryCommand.ExecuteAsync();

        Assert.False(vm.HasStatus);
        Assert.True(vm.HasSummary);
        Assert.False(vm.CanUndo);
    }

    [Fact]
    public async Task A_failed_carry_over_shows_an_error_and_retry_repeats_it()
    {
        var t = _h.Add("Open task");
        var vm = new EndOfDayViewModel(_h.Core);
        await vm.LoadAsync();
        _h.Clock.Broken = true;

        await vm.CarryOverCommand.ExecuteAsync();
        Assert.Equal("Couldn't move them to tomorrow.", vm.Status);
        Assert.False(vm.HasSummary);

        _h.Clock.Broken = false;
        await vm.RetryCommand.ExecuteAsync();
        Assert.False(vm.HasStatus);
        Assert.Equal(TaskState.Snoozed, _h.Service.Get(t.Id)!.State);
        Assert.True(vm.CanUndo);
    }

    public void Dispose() => _h.Dispose();
}

public class RitualScheduleTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "task-tests-" + Guid.NewGuid().ToString("N"));
    private readonly FakeClock _clock = new(Harness.Wed10am);
    private string StatePath => Path.Combine(_dir, "state.json");
    private RitualSchedule Schedule(RitualSettings? s = null) => new(new RitualStateStore(StatePath), s ?? new(), _clock);

    [Fact]
    public void Triage_is_offered_once_a_day_and_again_after_midnight()
    {
        var schedule = Schedule();
        Assert.False(schedule.TryClaimTriageOffer(0));
        Assert.True(schedule.TryClaimTriageOffer(3));
        Assert.False(schedule.TryClaimTriageOffer(3));
        Assert.False(Schedule().TryClaimTriageOffer(3)); // survives a restart

        _clock.Advance(TimeSpan.FromHours(14.5)); // 00:30 Thursday: too early to start the morning
        Assert.False(Schedule().TryClaimTriageOffer(1));
        _clock.Advance(TimeSpan.FromHours(5.5)); // 06:00
        Assert.True(Schedule().TryClaimTriageOffer(1));
    }

    [Fact]
    public void Triage_offer_respects_the_setting()
    {
        Assert.False(Schedule(new() { OfferTriageOnFirstOpen = false }).TryClaimTriageOffer(5));
    }

    [Fact]
    public void End_of_day_appears_once_from_the_set_time_within_the_window()
    {
        var schedule = Schedule();
        _clock.Advance(TimeSpan.FromHours(7.5) - TimeSpan.FromMinutes(1)); // 17:29
        Assert.False(schedule.TryClaimEndOfDay());
        _clock.Advance(TimeSpan.FromMinutes(1)); // 17:30
        Assert.True(schedule.TryClaimEndOfDay());
        Assert.False(schedule.TryClaimEndOfDay());

        _clock.Advance(TimeSpan.FromDays(1) + TimeSpan.FromHours(4)); // Thursday 21:30, window closed
        Assert.False(schedule.TryClaimEndOfDay());
    }

    [Fact]
    public void End_of_day_window_that_crosses_midnight_counts_for_the_day_it_started()
    {
        var settings = new RitualSettings { EndOfDayAt = new TimeOnly(22, 30) };
        _clock.Advance(TimeSpan.FromHours(15)); // Thursday 01:00, inside Wednesday's 22:30–01:30 window
        Assert.True(Schedule(settings).TryClaimEndOfDay());
        Assert.Equal(new DateOnly(2025, 12, 10), new RitualStateStore(StatePath).Load().EndOfDayShownOn);

        _clock.Advance(TimeSpan.FromHours(1)); // Thursday 02:00: window closed
        Assert.False(Schedule(settings).TryClaimEndOfDay());
        _clock.Advance(TimeSpan.FromHours(20.5)); // Thursday 22:30: Thursday's own window
        Assert.True(Schedule(settings).TryClaimEndOfDay());
        Assert.False(Schedule(settings).TryClaimEndOfDay());
    }

    [Fact]
    public void End_of_day_time_is_configurable()
    {
        var schedule = Schedule(new() { EndOfDayAt = new TimeOnly(10, 0) });
        Assert.True(schedule.TryClaimEndOfDay());
    }

    // Wed10am is Wednesday 2025-12-10; the clock moves from there.
    private static readonly TimeSpan ToSaturday10 = TimeSpan.FromDays(3);

    [Fact]
    public void End_of_day_is_not_offered_when_the_reminder_is_off()
    {
        _clock.Advance(TimeSpan.FromHours(7.5)); // 17:30
        Assert.False(Schedule(new() { EndOfDayEnabled = false }).TryClaimEndOfDay());
        Assert.Null(new RitualStateStore(StatePath).Load().EndOfDayShownOn); // nothing was claimed
        Assert.True(Schedule().TryClaimEndOfDay());
    }

    [Fact]
    public void End_of_day_and_triage_are_not_offered_on_a_day_that_is_not_a_workday()
    {
        _clock.Advance(ToSaturday10 + TimeSpan.FromHours(7.5)); // Saturday 17:30
        Assert.False(Schedule().TryClaimEndOfDay());
        _clock.Advance(TimeSpan.FromHours(-7.5));
        Assert.False(Schedule().TryClaimTriageOffer(4));
        Assert.Null(new RitualStateStore(StatePath).Load().TriageOfferedOn);
    }

    [Fact]
    public void Workdays_decide_the_days_not_the_weekend()
    {
        var wednesdayOnly = new RitualSettings { Workdays = Workweek.Parse(["Wed"]) };
        _clock.Advance(TimeSpan.FromHours(7.5));
        Assert.True(Schedule(wednesdayOnly).TryClaimEndOfDay());

        var weekend = new RitualSettings { Workdays = Workweek.Parse(["Sat", "Sun"]) };
        _clock.Advance(ToSaturday10 - TimeSpan.FromHours(7.5)); // Wednesday 17:30 + this = Saturday 10:00
        Assert.True(Schedule(weekend).TryClaimTriageOffer(2));
        _clock.Advance(TimeSpan.FromHours(7.5)); // Saturday 17:30
        Assert.True(Schedule(weekend).TryClaimEndOfDay());
    }

    [Fact]
    public void No_workdays_means_neither_is_offered()
    {
        var none = new RitualSettings { Workdays = Workweek.Parse([]) };
        _clock.Advance(TimeSpan.FromHours(7.5));
        Assert.False(Schedule(none).TryClaimEndOfDay());
        Assert.False(Schedule(none).TryClaimTriageOffer(3));
    }

    [Fact]
    public void A_window_that_crosses_midnight_follows_the_day_it_started_on()
    {
        // Friday 22:30 to 01:30: the part on Saturday is Friday's, so it fires; Saturday's own window doesn't.
        var settings = new RitualSettings { EndOfDayAt = new TimeOnly(22, 30) };
        _clock.Advance(TimeSpan.FromDays(2) + TimeSpan.FromHours(15)); // Saturday 01:00
        Assert.True(Schedule(settings).TryClaimEndOfDay());
        Assert.Equal(new DateOnly(2025, 12, 12), new RitualStateStore(StatePath).Load().EndOfDayShownOn);

        _clock.Advance(TimeSpan.FromHours(21.5)); // Saturday 22:30
        Assert.False(Schedule(settings).TryClaimEndOfDay());
        // Sunday 01:00 belongs to Saturday: still no.
        _clock.Advance(TimeSpan.FromHours(2.5));
        Assert.False(Schedule(settings).TryClaimEndOfDay());
    }

    [Theory]
    [InlineData("Mon", DayOfWeek.Monday)]
    [InlineData("monday", DayOfWeek.Monday)]
    [InlineData(" SUN ", DayOfWeek.Sunday)]
    public void Day_names_are_read_in_short_or_full_form_in_any_case(string name, DayOfWeek day) =>
        Assert.Equal([day], Workweek.Parse([name]));

    [Fact]
    public void Unknown_day_names_are_ignored_and_a_missing_list_is_Monday_to_Friday()
    {
        Assert.Equal([DayOfWeek.Friday], Workweek.Parse(["Fri", "Someday", ""]));
        Assert.Equal(5, Workweek.Parse(null).Count);
        Assert.DoesNotContain(DayOfWeek.Saturday, Workweek.Parse(null));
        Assert.Equal(["Mon", "Wed", "Sun"], Workweek.Names([DayOfWeek.Sunday, DayOfWeek.Wednesday, DayOfWeek.Monday]));
        Assert.True(Workweek.Same(["Mon", "Tue"], ["tuesday", "Monday"]));
    }

    [Fact]
    public void Corrupt_state_file_is_treated_as_fresh_and_rewritten()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(StatePath, "{ not json");
        Assert.True(Schedule().TryClaimTriageOffer(1));
        Assert.Equal(DateOnly.FromDateTime(Harness.Wed10am.DateTime), new RitualStateStore(StatePath).Load().TriageOfferedOn);
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }
}
