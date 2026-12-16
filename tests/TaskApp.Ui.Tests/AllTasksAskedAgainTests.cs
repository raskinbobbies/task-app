using TaskApp.Core;
using TaskApp.Ui.Now;
using TaskApp.Ui.Rituals;

namespace TaskApp.Ui.Tests;

/// <summary>"Asked again" floating, filter chip, and amber badges across All tasks, Detail, Now and Triage. Fictional data only.</summary>
public class AllTasksAskedAgainTests : IDisposable
{
    private readonly Harness _h = new(new CoreOptions { TrackWaiting = true });
    private readonly List<Guid?> _shown = [];

    public void Dispose() => _h.Dispose();

    private TaskItem Chased(string summary, string? requester, TimeSpan ago, TaskState state = TaskState.Active)
    {
        var asked = Harness.Wed10am.AddDays(-3);
        var chased = Harness.Wed10am - ago;
        var t = new TaskItem
        {
            Id = Guid.NewGuid(), Summary = summary, Requester = requester, SourceKind = SourceKind.Email,
            SourceIds = [$"mail-{summary}"], State = state, CreatedAt = asked, AskedAt = asked,
            LastTouchedAt = asked, ChasedAt = chased,
        };
        _h.Store.Save(t);
        return t;
    }

    [Fact]
    public async Task Chased_tasks_float_to_top_newest_first_and_filter_chip_narrows_to_chased_only()
    {
        var older = Chased("Send budget draft", "Sam Rivers", TimeSpan.FromDays(2));
        var newer = Chased("Confirm vendor date", "Jo Park", TimeSpan.FromHours(1));
        var plain = _h.Add("Book the room", daysAgo: 1);
        // F7 waiting task is never chased (AnsweredAt, not ChasedAt).
        _h.Store.Save(new TaskItem
        {
            Id = Guid.NewGuid(), Summary = "Waiting ask", Requester = "Pat Lee", SourceKind = SourceKind.Sent,
            SourceIds = ["sent-1#to-ab12"], Direction = TaskDirection.Waiting, State = TaskState.Active,
            CreatedAt = Harness.Wed10am.AddDays(-2), AskedAt = Harness.Wed10am.AddDays(-2),
            LastTouchedAt = Harness.Wed10am.AddDays(-2), ChaseAt = Harness.Wed10am.AddDays(1),
        });

        var vm = new AllTasksViewModel(_h.Core, clock: _h.Clock, debounce: TimeSpan.Zero);
        vm.ShowTask += _shown.Add;
        await vm.OpenAsync();

        Assert.Equal((2, true, "Asked again (2)", "Asked again, 2 tasks"),
            (vm.AskedAgainCount, vm.ShowAskedAgainFilter, vm.AskedAgainFilterLabel, vm.AskedAgainFilterName));
        // Chased tasks float to the top (newest chase first), followed by remaining open tasks.
        Assert.Equal([newer.Id, older.Id, plain.Id], vm.Rows.Select(r => r.Id));
        Assert.Equal([newer.Id, older.Id, plain.Id], vm.ListRows.Select(r => r.Id));
        Assert.True(vm.Rows[0].IsAskedAgain);
        Assert.Equal("Asked again by Jo Park, today", vm.Rows[0].AskedAgainSpoken);
        Assert.True(vm.Rows[1].IsAskedAgain);
        Assert.Equal("Asked again by Sam Rivers, 2 days ago", vm.Rows[1].AskedAgainSpoken);
        Assert.False(vm.Rows[2].IsAskedAgain);
        Assert.Null(vm.Rows[2].AskedAgainSpoken);

        // Toggling the filter chip shows only chased tasks; toggling again restores all open tasks.
        vm.AskedAgainOnly = true;
        Assert.Equal([newer.Id, older.Id], vm.Rows.Select(r => r.Id));
        Assert.Equal([newer.Id, older.Id], vm.ListRows.Select(r => r.Id));
        Assert.StartsWith("Asked again by Jo Park, today.", vm.ListRows[0].SpokenName);
        Assert.Equal((newer.Id, newer.Id), (vm.SelectedId, _shown[^1]));

        vm.AskedAgainOnly = false;
        Assert.Equal([newer.Id, older.Id, plain.Id], vm.Rows.Select(r => r.Id));
    }

    [Fact]
    public async Task Any_owner_action_clears_a_task_from_Asked_again_and_chip_hides_at_zero()
    {
        var first = Chased("Send budget draft", "Sam Rivers", TimeSpan.FromHours(1));
        var second = Chased("Confirm vendor date", "Jo Park", TimeSpan.FromHours(2));
        var vm = new AllTasksViewModel(_h.Core, clock: _h.Clock, debounce: TimeSpan.Zero);
        await vm.OpenAsync();
        vm.AskedAgainOnly = true;
        Assert.Equal(2, vm.AskedAgainCount);

        // Owner comment clears ChasedSinceTouched (LastTouchedAt moves to now).
        _h.Clock.Advance(TimeSpan.FromMinutes(5));
        _h.Service.AddComment(first.Id, "Working on it");
        await vm.RefreshAsync();
        Assert.Equal([second.Id], vm.AskedAgainRows.Select(r => r.Id));
        Assert.Equal("Asked again (1)", vm.AskedAgainFilterLabel);
        Assert.Equal("Asked again, 1 task", vm.AskedAgainFilterName);

        // Done clears the last one; Undo restores it.
        await vm.DoneCommand.ExecuteAsync(vm.ListRows[0].Row);
        Assert.Equal((0, "Asked again", "Asked again", true, "Nothing asked again."),
            (vm.AskedAgainCount, vm.AskedAgainFilterLabel, vm.AskedAgainFilterName, vm.IsEmpty, vm.EmptyText));
        // Clearing the filter when count is 0 hides the chip.
        vm.AskedAgainOnly = false;
        Assert.False(vm.ShowAskedAgainFilter);
        await vm.UndoCommand.ExecuteAsync(null);
        Assert.Equal([second.Id], vm.AskedAgainRows.Select(r => r.Id));
        Assert.True(vm.ShowAskedAgainFilter);
    }

    [Fact]
    public async Task Search_and_contact_filter_combine_with_Asked_again_filter()
    {
        var sam = new Contact { Id = Guid.NewGuid(), DisplayName = "Sam Rivers", CreatedAt = Harness.Wed10am, UpdatedAt = Harness.Wed10am };
        new ContactStore(_h.Store).Add(sam);
        var a = Chased("Send budget draft", "Sam Rivers", TimeSpan.FromHours(1));
        _h.Store.Save(a with { ContactId = sam.Id });
        Chased("Confirm vendor date", "Jo Park", TimeSpan.FromHours(2));

        var vm = new AllTasksViewModel(_h.Core, clock: _h.Clock, debounce: TimeSpan.Zero);
        await vm.OpenAsync();
        vm.AskedAgainOnly = true;

        await vm.SetSearchAsync("budget");
        Assert.Equal([a.Id], vm.Rows.Select(r => r.Id));
        Assert.Equal("1 open task found", vm.ResultSpoken);
        await vm.SetSearchAsync("zebra");
        Assert.Equal("Nothing asked again matches \u201czebra\u201d.", vm.EmptyText);
        await vm.SetSearchAsync(string.Empty);

        var choice = vm.Contacts.Single(c => c.Id == sam.Id);
        await vm.ChooseAsync(choice);
        Assert.Equal([a.Id], vm.Rows.Select(r => r.Id));
    }

    [Fact]
    public async Task Now_Detail_and_Triage_view_models_expose_badge_and_Narrator_name()
    {
        var chased = Chased("Send budget draft", "Sam Rivers", TimeSpan.FromHours(1));
        var now = new NowViewModel(_h.Core, _h.Clock);
        await now.RefreshAsync();
        Assert.True(now.ShowNudge);
        Assert.True(now.ShowAskedAgain);
        Assert.False(now.ShowPlainNudge);
        Assert.Equal("Asked again by Sam Rivers, today", now.AskedAgainSpoken);
        Assert.Equal("Sam Rivers · today", now.AskedAgainDetail);

        // TaskDetailViewModel shows the amber pill + detail for open chased tasks, hidden after Done.
        var detail = new TaskDetailViewModel(_h.Core, _h.Clock);
        await detail.OpenAsync(chased.Id);
        Assert.True(detail.ShowAskedAgain);
        Assert.Equal("Asked again by Sam Rivers, today", detail.AskedAgainSpoken);
        Assert.Equal("Sam Rivers · today", detail.AskedAgainDetail);

        // Non-chased aged nudge keeps plain nudge pill and no Asked again badge.
        _h.Service.Done(now.TopId!.Value);
        await detail.RefreshAsync();
        Assert.False(detail.ShowAskedAgain);
        Assert.Equal(string.Empty, detail.AskedAgainDetail);

        _h.Add("Old task", daysAgo: 4);
        await now.RefreshAsync();
        Assert.True(now.ShowNudge);
        Assert.True(now.ShowPlainNudge);
        Assert.False(now.ShowAskedAgain);
        Assert.Equal(string.Empty, now.AskedAgainSpoken);

        // Triage card: chased New item gets badge; plain New item does not.
        Chased("Chased triage item", "Jo Park", TimeSpan.FromDays(1), TaskState.New);
        _h.Add("Plain triage item", state: TaskState.New, daysAgo: 0);
        var triage = new TriageViewModel(_h.Core, _h.Clock);
        await triage.StartAsync();
        Assert.True(triage.IsAskedAgain);
        Assert.Equal("Asked again by Jo Park, 1 day ago", triage.AskedAgainSpoken);

        await triage.KeepCommand.ExecuteAsync(null);
        Assert.False(triage.IsAskedAgain);
        Assert.Equal(string.Empty, triage.AskedAgainSpoken);
    }

    [Fact]
    public async Task New_ask_after_done_floats_in_All_tasks_and_shows_in_triage_until_acted_on()
    {
        var done = _h.Add("Send Q1 draft", requester: "Sam Rivers", daysAgo: 4);
        _h.Store.Save(done with { ConversationId = "thread-1" });
        _h.Clock.Advance(TimeSpan.FromDays(-2));
        _h.Service.Done(done.Id);
        _h.Clock.Advance(TimeSpan.FromDays(2));

        var msg = new SourceMessage("mail-follow", SourceKind.Email, "Sam Rivers", "sam@example.test", ["me@example.test"], [],
            "Re: Q1 draft", "Can you also send Q2?", Harness.Wed10am, "thread-1");
        var ask = new ExtractedAsk("mail-follow", true, "Send Q2 draft", "Sam Rivers", null, Effort.Quick, 0.9);
        var follow = _h.Service.Ingest(msg, ask).Task!;
        Assert.Equal(done.Id, follow.FollowsTaskId);

        var vm = new AllTasksViewModel(_h.Core, clock: _h.Clock, debounce: TimeSpan.Zero);
        await vm.OpenAsync();
        Assert.Single(vm.AskedAgainRows, r => r.Id == follow.Id && r.IsAskedAgain && r.AskedAgainSpoken == "Asked again by Sam Rivers, today");

        var triage = new TriageViewModel(_h.Core, _h.Clock);
        await triage.StartAsync();
        Assert.True(triage.IsAskedAgain);
        Assert.Equal("Asked again by Sam Rivers, today", triage.AskedAgainSpoken);

        _h.Clock.Advance(TimeSpan.FromMinutes(5));
        await triage.KeepCommand.ExecuteAsync(null);
        await vm.RefreshAsync();
        Assert.Single(vm.AskedAgainRows, r => r.Id == follow.Id); // a triage Keep leaves the mark standing

        _h.Service.Touch(follow.Id); // Start
        await vm.RefreshAsync();
        Assert.Empty(vm.AskedAgainRows);
    }
}
