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
        public bool AllChange; // every ID was unread in Outlook, not just "a"
        public readonly List<string> EveryRead = [];
        public readonly HashSet<string> Failing = [];
        public readonly List<string> EveryUnread = [];
        public TaskCompletionSource? UnreadGate;
        public int Unreading, MostUnreading;

        public Task MarkReadAsync(IReadOnlyList<string> ids, CancellationToken ct) => throw new NotSupportedException();

        public async Task<MailReadResult> MarkReadWithResultAsync(IReadOnlyList<string> ids, CancellationToken ct)
        {
            Read = ids;
            EveryRead.AddRange(ids);
            var status = Status;
            if (Gate is not null) await Gate.Task;
            if (ids.Any(Failing.Contains)) return new(MailReadStatus.Unavailable, ids.Where(id => !Failing.Contains(id)).ToArray(), [], [], ids.Where(Failing.Contains).ToArray());
            return Result ?? (status == MailReadStatus.Ok
                ? new(status, ids.Where(id => AllChange || id == "a").ToArray(), ids.Where(id => !AllChange && id != "a").ToArray(), [], [])
                : new(status, [], [], [], ids));
        }

        public async Task<MailReadResult> MarkUnreadAsync(IReadOnlyList<string> ids, CancellationToken ct)
        {
            Unread = ids;
            EveryUnread.AddRange(ids);
            MostUnreading = Math.Max(MostUnreading, ++Unreading);
            if (UnreadGate is not null) await UnreadGate.Task;
            Unreading--;
            return Result ?? (Status == MailReadStatus.Ok
                ? new MailReadResult(Status, ids, [], [], []) : new(Status, [], [], [], ids));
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
    public async Task Local_days_always_have_a_header_and_read_just_the_selected_day()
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
        Assert.Equal(["Today", "today"], Items(vm));
        Add("late", noon.AddHours(-12).AddMinutes(-1));
        Add("early", noon.AddDays(-1));
        Add("old", noon.AddDays(-2).AddHours(1));
        await vm.RefreshAsync();
        Assert.Equal(["Today", "today", "Yesterday", "late", "early", noon.AddDays(-2).ToString("ddd d MMM"), "old"], Items(vm));
        Assert.Equal(["Today", "Yesterday", noon.AddDays(-2).ToString("ddd d MMM")], vm.NoTaskDayGroups.Select(g => g.Label));
        Assert.Equal(["14m", "23:59", "12:00", "13:00"], vm.NoTaskEmails.Select(r => r.TimeLabel));
        await vm.MarkCheckedReadAsync(vm.NoTaskDayGroups[1].Rows);
        Assert.Equal(["late", "early"], marker.Read);
        Assert.Equal(["today", "old"], vm.NoTaskEmails.Select(r => r.Email.MailId));
    }

    /// <summary>The flat list as shown: headers by label, emails by ID.</summary>
    private static string[] Items(TriageViewModel vm) => vm.CheckedItems.Select(i => i switch
    {
        TriageViewModel.CheckedRow row => row.Email.MailId,
        TriageViewModel.CheckedHeader header => header.Label,
        _ => "?",
    }).ToArray();

    private sealed class SnippetPreview : IMailPreview
    {
        public readonly List<string> Calls = [];
        public MailPreview? Result = new("", null, ["Hi John, please review"]);
        public readonly HashSet<string> Restricted = [];
        public TaskCompletionSource<MailPreview?>? Gate;
        public CancellationToken LastToken;

        public Task<MailPreview?> GetAsync(string entryId, CancellationToken cancellationToken)
        {
            Calls.Add(entryId);
            LastToken = cancellationToken;
            return Gate?.Task ?? Task.FromResult(Restricted.Contains(entryId) ? null : Result);
        }
    }

    [Fact]
    public async Task Snippets_follow_expansion_and_update_existing_rows_for_one_visit()
    {
        SeedRun(2, CheckedEmailKind.Filtered);
        _h.Service.RecordCheckedEmail("plain", "Jo", null, "FYI", Harness.Wed10am, CheckedEmailKind.NoTask, false);
        var preview = new SnippetPreview();
        var vm = Vm();
        await vm.StartAsync();
        vm.CheckedExpanded = false;
        vm.UsePreview(preview);
        var row = Assert.Single(vm.NoTaskEmails);
        Assert.Empty(preview.Calls);
        vm.CheckedExpanded = true;
        Assert.Equal(["plain"], preview.Calls);
        Assert.Same(row, Assert.Single(vm.CheckedItems.OfType<TriageViewModel.CheckedRow>()));
        Assert.Equal("Please review", row.Snippet);
        vm.FilteredExpanded = true;
        Assert.Single(preview.Calls);
        Assert.Single(vm.FilteredSenderGroups).Expanded = true;
        Assert.Equal(["plain", "m0", "m1"], preview.Calls);
        await vm.RefreshAsync();
        Assert.Equal(3, preview.Calls.Count);
        preview.Result = new("", null, ["Fresh"]);
        await vm.StartAsync();
        Assert.Equal("Fresh", row.Snippet);
        Assert.Equal(4, preview.Calls.Count);
        vm.Dispose();
        Assert.Empty(row.Snippet);
    }

    [Fact]
    public async Task Read_pauses_fetching_and_resumes_after_it()
    {
        SeedRun(28);
        using var vm = Vm();
        var marker = new Marker { AllChange = true, Gate = new() };
        vm.UseMailReadMarker(marker);
        await vm.StartAsync();
        var read = vm.ReadCheckedRowAsync(vm.NoTaskEmails[0]);
        var preview = new SnippetPreview();
        vm.UsePreview(preview);
        await vm.RefreshAsync();
        Assert.Empty(preview.Calls);
        marker.Gate.SetResult();
        await read;
        Assert.Equal(27, preview.Calls.Distinct().Count());
        Assert.Equal(27, preview.Calls.Count);
        await vm.UndoCheckedReadAsync();
        Assert.Equal(28, preview.Calls.Count); // the removed row was pruned
    }

    [Fact]
    public async Task More_than_one_batch_loads_without_any_action()
    {
        SeedRun(60);
        using var vm = Vm();
        var preview = new SnippetPreview();
        vm.UsePreview(preview);
        await vm.StartAsync();
        Assert.Equal(Enumerable.Range(0, 60).Select(i => $"m{i}"), preview.Calls);
        Assert.All(vm.NoTaskEmails, row => Assert.Equal("Please review", row.Snippet));
    }

    [Fact]
    public async Task Restricted_emails_do_not_hold_up_the_rows_below_them_after_a_refresh()
    {
        SeedRun(6);
        using var vm = Vm();
        var preview = new SnippetPreview { Restricted = { "m0", "m1", "m2" } };
        vm.UsePreview(preview);
        await vm.StartAsync();
        Assert.Equal(["m0", "m1", "m2"], preview.Calls);
        await vm.RefreshAsync();
        Assert.Equal(["m3", "m4", "m5", "m0", "m1", "m2"], preview.Calls.Skip(3));
        Assert.All(vm.NoTaskEmails.Skip(3), row => Assert.Equal("Please review", row.Snippet));
    }

    [Fact]
    public async Task Leaving_cancels_and_clears_previews_and_blocks_new_ones_until_the_next_start()
    {
        SeedRun(3);
        using var vm = Vm();
        var preview = new SnippetPreview();
        vm.UsePreview(preview);
        await vm.StartAsync();
        var rows = vm.NoTaskEmails;
        Assert.All(rows, row => Assert.NotEmpty(row.Snippet));
        vm.Leave();
        Assert.All(rows, row => Assert.Empty(row.Snippet));
        await vm.RefreshAsync();
        vm.CheckedExpanded = false;
        vm.CheckedExpanded = true;
        Assert.Equal(3, preview.Calls.Count);

        preview.Gate = new();
        await vm.StartAsync();
        Assert.Equal(4, preview.Calls.Count);
        vm.Leave();
        Assert.True(preview.LastToken.IsCancellationRequested);
        preview.Gate.SetResult(preview.Result);
        await Task.Delay(50);
        Assert.Equal(4, preview.Calls.Count);
        Assert.All(vm.NoTaskEmails, row => Assert.Empty(row.Snippet));
    }

    [Fact]
    public async Task An_action_cancels_the_preview_in_flight()
    {
        SeedRun(3);
        using var vm = Vm();
        vm.UseMailReadMarker(new Marker { Gate = new() });
        var preview = new SnippetPreview { Gate = new() };
        vm.UsePreview(preview);
        await vm.StartAsync();
        Assert.False(preview.LastToken.IsCancellationRequested);
        _ = vm.MarkCheckedReadAsync(vm.NoTaskEmails);
        Assert.True(preview.LastToken.IsCancellationRequested);
    }

    [Fact]
    public async Task Rapid_undos_each_take_back_one_read_one_at_a_time()
    {
        SeedRun(4);
        using var vm = Vm();
        var marker = new Marker { AllChange = true };
        vm.UseMailReadMarker(marker);
        await vm.StartAsync();
        for (var i = 0; i < 3; i++) await vm.ReadCheckedRowAsync(vm.NoTaskEmails[0]);
        marker.UnreadGate = new();
        var undos = Enumerable.Range(0, 4).Select(_ => vm.UndoCheckedReadAsync()).ToArray(); // one more than there is to undo
        marker.UnreadGate.SetResult();
        await Task.WhenAll(undos);
        Assert.Equal(["m2", "m1", "m0"], marker.EveryUnread);
        Assert.Equal(1, marker.MostUnreading);
        Assert.Equal(["Today", "m0", "m1", "m2", "m3"], Items(vm));
        Assert.False(vm.CanUndoChecked);
    }

    [Fact]
    public async Task Undo_during_a_read_that_fails_leaves_the_earlier_read_alone()
    {
        SeedRun(3);
        using var vm = Vm();
        var marker = new Marker { AllChange = true };
        vm.UseMailReadMarker(marker);
        await vm.StartAsync();
        await vm.ReadCheckedRowAsync(vm.NoTaskEmails[0]);
        marker.Gate = new();
        marker.Failing.Add("m1");
        var read = vm.ReadCheckedRowAsync(vm.NoTaskEmails[0]);
        var undo = vm.UndoCheckedReadAsync();
        marker.Gate.SetResult();
        await Task.WhenAll(read, undo);
        Assert.Null(marker.Unread);
        Assert.Equal(["Today", "m1", "m2"], Items(vm));
        Assert.Equal("Marked read in Outlook", vm.CheckedReadNotice);
        Assert.Equal("Couldn't reach Outlook right now.", vm.CheckedNotice);
        await vm.UndoCheckedReadAsync();
        Assert.Equal(["m0"], marker.Unread);
    }

    [Fact]
    public async Task Undo_during_a_read_that_works_takes_that_one_back()
    {
        SeedRun(3);
        using var vm = Vm();
        var marker = new Marker { AllChange = true, Gate = new() };
        vm.UseMailReadMarker(marker);
        await vm.StartAsync();
        var read = vm.ReadCheckedRowAsync(vm.NoTaskEmails[0]);
        Assert.True(vm.CanUndoChecked); // one click, Outlook still at it
        Assert.Null(vm.CheckedReadNotice); // but nothing is said to be read yet
        var undo = vm.UndoCheckedReadAsync();
        marker.Gate.SetResult();
        await Task.WhenAll(read, undo);
        Assert.Equal(["m0"], marker.Unread);
        Assert.Equal(["Today", "m0", "m1", "m2"], Items(vm));
        Assert.False(vm.CanUndoChecked);
    }

    [Fact]
    public async Task A_batch_that_fails_in_part_restores_only_that_and_goes_on_with_the_clicks_behind_it()
    {
        SeedRun(6);
        using var vm = Vm();
        var first = new TaskCompletionSource();
        var marker = new Marker { AllChange = true, Gate = first, Failing = { "m2" } };
        vm.UseMailReadMarker(marker);
        await vm.StartAsync();
        var clicks = new List<Task> { vm.ReadCheckedRowAsync(vm.NoTaskEmails[0]) };
        for (var i = 0; i < 2; i++) clicks.Add(vm.ReadCheckedRowAsync(vm.NoTaskEmails[0])); // m1 and m2 go together
        var second = marker.Gate = new();
        first.SetResult();
        await WaitFor(() => marker.EveryRead.Count == 3);
        clicks.Add(vm.ReadCheckedRowAsync(vm.NoTaskEmails[0])); // m3, behind the batch that fails in part
        second.SetResult();
        await Task.WhenAll(clicks);
        Assert.Equal(["m0", "m1", "m2", "m3"], marker.EveryRead);
        Assert.Equal(["Today", "m2", "m4", "m5"], Items(vm));
        Assert.Equal("3 marked read", vm.CheckedReadNotice);
    }

    [Fact]
    public async Task Reads_of_an_earlier_visit_stay_out_of_the_new_ones_undo_and_notice()
    {
        SeedRun(5);
        using var vm = Vm();
        var marker = new Marker { AllChange = true, Gate = new(), Failing = { "m1" } };
        vm.UseMailReadMarker(marker);
        await vm.StartAsync();
        var clicks = Enumerable.Range(0, 3).Select(_ => vm.ReadCheckedRowAsync(vm.NoTaskEmails[0])).ToList();
        vm.Leave();
        await vm.StartAsync();
        Assert.False(vm.CanUndoChecked);
        Assert.Equal(["Today", "m3", "m4"], Items(vm));
        clicks.Add(vm.ReadCheckedRowAsync(vm.NoTaskEmails[0]));
        marker.Gate.SetResult();
        await Task.WhenAll(clicks);
        Assert.Equal(["m0", "m1", "m2", "m3"], marker.EveryRead);
        Assert.Equal(["Today", "m1", "m4"], Items(vm));
        Assert.Equal(("Marked read in Outlook", "Undo", null), (vm.CheckedReadNotice, vm.UndoCheckedLabel, vm.CheckedNotice));
        await vm.UndoCheckedReadAsync();
        Assert.Equal(["m3"], marker.EveryUnread);
        Assert.False(vm.CanUndoChecked);
    }

    [Fact]
    public async Task One_failing_email_does_not_drop_the_clicks_queued_behind_it()
    {
        SeedRun(4);
        using var vm = Vm();
        var marker = new Marker { AllChange = true, Gate = new(), Failing = { "m0" } };
        vm.UseMailReadMarker(marker);
        await vm.StartAsync();
        var first = vm.ReadCheckedRowAsync(vm.NoTaskEmails[0]); // m0 goes alone and returns Unavailable
        var second = vm.ReadCheckedRowAsync(vm.NoTaskEmails[0]); // m1 queued behind m0
        var third = vm.ReadCheckedRowAsync(vm.NoTaskEmails[0]); // m2 queued behind m0
        marker.Gate.SetResult();
        await Task.WhenAll(first, second, third);
        Assert.Equal(["m0", "m1", "m2"], marker.EveryRead);
        Assert.Equal(["Today", "m0", "m3"], Items(vm));
        Assert.Equal("2 marked read", vm.CheckedReadNotice);
    }

    [Fact]
    public async Task Earlier_visit_failure_does_not_drop_new_visit_clicks()
    {
        SeedRun(4);
        using var vm = Vm();
        var first = new TaskCompletionSource();
        var marker = new Marker { AllChange = true, Gate = first, Status = MailReadStatus.NotRunning };
        vm.UseMailReadMarker(marker);
        await vm.StartAsync();
        var oldClick = vm.ReadCheckedRowAsync(vm.NoTaskEmails[0]); // m0 in visit 1
        vm.Leave();
        await vm.StartAsync();
        marker.Status = MailReadStatus.Ok;
        marker.Gate = null;
        var newClick = vm.ReadCheckedRowAsync(vm.NoTaskEmails[0]); // m1 in visit 2
        first.SetResult();
        await Task.WhenAll(oldClick, newClick);
        Assert.Equal(["m0", "m1"], marker.EveryRead);
        Assert.Equal(["Today", "m0", "m2", "m3"], Items(vm));
        Assert.Equal(("Marked read in Outlook", "Undo", null), (vm.CheckedReadNotice, vm.UndoCheckedLabel, vm.CheckedNotice));
    }

    [Fact]
    public async Task Senders_keep_their_order_while_their_newest_mail_is_read()
    {
        for (var i = 0; i < 4; i++)
            _h.Service.RecordCheckedEmail($"n{i}", i % 2 == 0 ? "A" : "B", null, "News", Harness.Wed10am.AddMinutes(-i), CheckedEmailKind.Filtered, false);
        using var vm = Vm();
        vm.UseMailReadMarker(new Marker { AllChange = true });
        await vm.StartAsync();
        vm.FilteredExpanded = true;
        foreach (var sender in vm.FilteredSenderGroups) sender.Expanded = true;
        Assert.Equal(["Filtered", "A", "n0", "n2", "B", "n1", "n3"], Items(vm));
        await vm.ReadCheckedRowAsync(vm.FilteredSenderGroups[0].Rows[0]);
        Assert.Equal(["Filtered", "A", "n2", "B", "n1", "n3"], Items(vm));
        await vm.StartAsync(); // a new visit starts from the newest again
        Assert.Equal(["B", "A"], vm.FilteredSenderGroups.Select(g => g.Label));
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        for (var i = 0; i < 1000 && !condition(); i++) await Task.Delay(5);
        Assert.True(condition());
    }

    [Fact]
    public async Task Three_misses_stop_even_on_reopen_until_a_refresh()
    {
        SeedRun(6);
        using var vm = Vm();
        var preview = new SnippetPreview { Result = null };
        vm.UsePreview(preview);
        await vm.StartAsync();
        vm.CheckedExpanded = false;
        vm.CheckedExpanded = true;
        Assert.Equal(3, preview.Calls.Count);
        preview.Result = new("", null, ["Back"]);
        await vm.RefreshAsync();
        Assert.Equal(9, preview.Calls.Count);
        Assert.All(vm.NoTaskEmails, row => Assert.Equal("Back", row.Snippet));
    }

    [Fact]
    public async Task Collapse_cancels_the_only_inflight_fetch_and_ignores_its_late_answer()
    {
        SeedRun(3);
        using var vm = Vm();
        var preview = new SnippetPreview { Gate = new() };
        vm.UsePreview(preview);
        await vm.StartAsync();
        Assert.Single(preview.Calls);
        vm.CheckedExpanded = false;
        Assert.True(preview.LastToken.IsCancellationRequested);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.NoTaskEmails[^1].PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(TriageViewModel.CheckedRow.Snippet)) finished.TrySetResult();
        };
        preview.Gate.SetResult(preview.Result);
        vm.CheckedExpanded = true;
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(4, preview.Calls.Count);
    }

    private void SeedRun(int count, CheckedEmailKind kind = CheckedEmailKind.NoTask)
    {
        for (var i = 0; i < count; i++)
            _h.Service.RecordCheckedEmail($"m{i}", "Sam", "sam@example.test", "FYI", Harness.Wed10am.AddMinutes(-i), kind, false);
    }

    [Fact]
    public async Task Ten_quick_reads_all_reach_a_slow_Outlook_and_undo_one_by_one()
    {
        SeedRun(12);
        using var vm = Vm();
        var marker = new Marker { AllChange = true, Gate = new() };
        vm.UseMailReadMarker(marker);
        await vm.StartAsync();
        var clicks = new List<Task>();
        for (var i = 0; i < 10; i++)
        {
            clicks.Add(vm.ReadCheckedRowAsync(vm.NoTaskEmails[0]));
            Assert.Equal(11 - i, vm.CheckedCount); // gone at once, before Outlook answers
        }
        await vm.RefreshAsync();
        Assert.Equal(["Today", "m10", "m11"], Items(vm)); // and a refresh doesn't bring them back
        Assert.True(vm.CanUndoChecked);
        marker.Gate.SetResult();
        await Task.WhenAll(clicks);
        Assert.Equal(Enumerable.Range(0, 10).Select(i => $"m{i}"), marker.EveryRead);
        Assert.Equal(["m10", "m11"], _h.Service.ListCheckedEmails().Select(e => e.MailId));
        Assert.Equal(("10 marked read", "Undo last"), (vm.CheckedReadNotice, vm.UndoCheckedLabel));

        for (var i = 9; i >= 0; i--)
        {
            Assert.True(vm.CanUndoChecked);
            await vm.UndoCheckedReadAsync();
            Assert.Equal([$"m{i}"], marker.Unread);
            Assert.Equal($"m{i}", vm.NoTaskEmails[0].Email.MailId);
        }
        Assert.False(vm.CanUndoChecked);
        Assert.Equal(12, vm.CheckedCount);
        Assert.True(vm.ShowCheckedBar); // stays for the visit
    }

    [Fact]
    public async Task A_group_read_is_one_undo_step_on_top_of_single_ones()
    {
        SeedRun(4);
        using var vm = Vm();
        vm.UseMailReadMarker(new Marker { AllChange = true });
        await vm.StartAsync();
        await vm.ReadCheckedRowAsync(vm.NoTaskEmails[0]);
        Assert.Equal(("Marked read in Outlook", "Undo"), (vm.CheckedReadNotice, vm.UndoCheckedLabel));
        await vm.MarkCheckedReadAsync(vm.NoTaskEmails);
        Assert.Equal("4 marked read", vm.CheckedReadNotice);
        Assert.False(vm.HasCheckedEmails);
        await vm.UndoCheckedReadAsync();
        Assert.Equal(["Today", "m1", "m2", "m3"], Items(vm));
        await vm.UndoCheckedReadAsync();
        Assert.Equal(["Today", "m0", "m1", "m2", "m3"], Items(vm));
    }

    [Fact]
    public async Task Undo_takes_back_a_click_still_waiting_for_Outlook()
    {
        SeedRun(4);
        using var vm = Vm();
        var marker = new Marker { AllChange = true };
        vm.UseMailReadMarker(marker);
        await vm.StartAsync();
        await vm.ReadCheckedRowAsync(vm.NoTaskEmails[0]);
        marker.Gate = new();
        var sent = vm.ReadCheckedRowAsync(vm.NoTaskEmails[0]);
        var waiting = vm.ReadCheckedRowAsync(vm.NoTaskEmails[0]);
        await vm.UndoCheckedReadAsync();
        Assert.Equal(["Today", "m2", "m3"], Items(vm));
        marker.Gate.SetResult();
        await Task.WhenAll(sent, waiting);
        Assert.Equal(["m0", "m1"], marker.EveryRead);
        Assert.Null(marker.Unread);
        Assert.Equal(["Today", "m2", "m3"], Items(vm));
    }

    [Theory]
    [InlineData(MailReadStatus.NotRunning, "Open Classic Outlook to mark emails as read.")]
    [InlineData(MailReadStatus.Unavailable, "Couldn't reach Outlook right now.")]
    public async Task A_failed_read_puts_its_row_and_the_clicks_behind_it_back(MailReadStatus status, string notice)
    {
        SeedRun(5);
        using var vm = Vm();
        var marker = new Marker { Status = status, Gate = new() };
        vm.UseMailReadMarker(marker);
        await vm.StartAsync();
        var clicks = Enumerable.Range(0, 3).Select(_ => vm.ReadCheckedRowAsync(vm.NoTaskEmails[0])).ToArray();
        Assert.Equal(["Today", "m3", "m4"], Items(vm));
        marker.Gate.SetResult();
        await Task.WhenAll(clicks);
        Assert.Equal(status == MailReadStatus.NotRunning ? ["m0"] : ["m0", "m1", "m2"], marker.EveryRead);
        Assert.Equal(["Today", "m0", "m1", "m2", "m3", "m4"], Items(vm));
        Assert.Equal(notice, vm.CheckedNotice);
        Assert.False(vm.CanUndoChecked);

        marker.Result = new(MailReadStatus.Unavailable, ["m0"], [], ["m1"], ["m2"]);
        await vm.MarkCheckedReadAsync(vm.NoTaskEmails.Take(3));
        Assert.Equal(["Today", "m2", "m3", "m4"], Items(vm)); // some of them: only the failed one stays
    }

    [Fact]
    public async Task Opening_updates_the_same_row_in_place()
    {
        SeedRun(3);
        using var vm = Vm();
        vm.UseMail(null, new FakeMailOpener());
        await vm.StartAsync();
        var before = vm.CheckedItems.ToArray();
        var row = vm.NoTaskEmails[1];
        var raised = new List<string?>();
        row.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        vm.CheckedItems.CollectionChanged += (_, _) => Assert.Fail("The list was changed.");
        await vm.OpenCheckedAsync(row);
        Assert.True(row.IsOpened);
        Assert.Contains(nameof(row.IsOpened), raised);
        Assert.Equal(before, vm.CheckedItems);
    }

    [Fact]
    public async Task A_sender_keeps_its_header_while_its_last_email_is_left()
    {
        SeedRun(2, CheckedEmailKind.Filtered);
        using var vm = Vm();
        vm.UseMailReadMarker(new Marker());
        await vm.StartAsync();
        Assert.Equal(["Filtered"], Items(vm));
        vm.FilteredExpanded = true;
        Assert.Equal(["Filtered", "Sam"], Items(vm));
        vm.FilteredSenderGroups[0].Expanded = true;
        Assert.Equal(["Filtered", "Sam", "m0", "m1"], Items(vm));
        await vm.ReadCheckedRowAsync(vm.FilteredEmails[0]);
        Assert.Equal(["Filtered", "Sam", "m1"], Items(vm));
        await vm.ReadCheckedRowAsync(vm.FilteredEmails[0]);
        Assert.Empty(vm.CheckedItems);
    }

    [Fact]
    public async Task Filtered_sender_disclosures_keep_their_place_and_remember_expansion_for_one_session()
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
        Assert.Equal(groups, vm.FilteredSenderGroups);
        Assert.True(vm.FilteredSenderGroups[0].Expanded);
        Assert.Equal("new", vm.FilteredSenderGroups[1].Rows[0].Email.MailId);
        await vm.StartAsync();
        Assert.All(vm.FilteredSenderGroups, g => Assert.False(g.Expanded));
    }

    [Theory]
    [InlineData(MailOpenResult.Opened, true)]
    [InlineData(MailOpenResult.NotRunning, false)]
    [InlineData(MailOpenResult.Unavailable, false)]
    [InlineData(MailOpenResult.NotFound, false)]
    public async Task Only_successful_opens_change_checked_rows(MailOpenResult result, bool opened)
    {
        SeedChecked();
        using var vm = Vm();
        vm.UseMail(null, new FakeMailOpener { Result = result });
        await vm.StartAsync();
        Assert.False(vm.HasOpenedCheckedEmails);
        await vm.OpenCheckedAsync(vm.NoTaskEmails[0]);
        Assert.Equal(opened, vm.NoTaskEmails[0].IsOpened);
        Assert.Equal(opened, vm.HasOpenedCheckedEmails);
        Assert.Equal(opened, _h.Service.ListCheckedEmails()[0].OpenedAt.HasValue);
        Assert.Equal(3, vm.CheckedCount);
    }

    [Fact]
    public async Task Opened_action_spans_both_groups_and_undo_preserves_opened_rows()
    {
        SeedChecked();
        using var vm = Vm();
        var marker = new Marker();
        vm.UseMail(null, new FakeMailOpener());
        vm.UseMailReadMarker(marker, () => false);
        await vm.StartAsync();
        await vm.OpenCheckedAsync(vm.NoTaskEmails[0]);
        Assert.Equal("Mark 1 opened email as read in Outlook", vm.MarkOpenedAutomationName);
        await vm.OpenCheckedAsync(Assert.Single(vm.FilteredEmails));
        Assert.Equal("Mark 2 opened read", vm.MarkOpenedLabel);
        Assert.True(vm.HasOpenedCheckedEmails);
        await vm.MarkCheckedReadAsync(vm.OpenedEmails);
        Assert.Equal(["a", "c"], marker.Read);
        Assert.Equal("b", Assert.Single(vm.NoTaskEmails).Email.MailId);
        Assert.Empty(vm.FilteredEmails);
        Assert.False(vm.HasOpenedCheckedEmails);

        await vm.UndoCheckedReadAsync();
        Assert.Equal("a", Assert.Single(marker.Unread!));
        Assert.Equal(["a", "c"], vm.OpenedEmails.Select(row => row.Email.MailId));
        Assert.True(vm.HasOpenedCheckedEmails);
        await vm.OpenCheckedAsync(vm.NoTaskEmails[1]);
        Assert.Equal(3, vm.OpenedCount);
        Assert.False(vm.HasOpenedCheckedEmails);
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
        Assert.Equal(selection.Length == 1 ? "Marked read in Outlook" : $"{selection.Length} marked read", vm.CheckedReadNotice);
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
        Assert.Equal("2 marked read", vm.CheckedReadNotice);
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
