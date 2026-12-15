using TaskApp.Core;
using TaskApp.Ui.Now;
using TaskApp.Ui.Rituals;

namespace TaskApp.Ui.Tests;

/// <summary>"Asked again" tab and badge across All tasks, Now and triage. Fictional data only.</summary>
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
    public async Task Tab_lists_chased_open_tasks_newest_chase_first_while_keeping_them_in_Tasks()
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

        Assert.Equal((2, "Asked again (2)", "Asked again, 2 tasks"), (vm.AskedAgainCount, vm.AskedAgainTabLabel, vm.AskedAgainTabName));
        // Chased tasks stay in Tasks too, with their badge flags and Narrator names.
        Assert.Contains(vm.Rows, r => r.Id == newer.Id && r.IsAskedAgain && r.AskedAgainSpoken == "Asked again by Jo Park, today");
        Assert.Contains(vm.Rows, r => r.Id == older.Id && r.IsAskedAgain && r.AskedAgainSpoken == "Asked again by Sam Rivers, 2 days ago");
        Assert.Contains(vm.Rows, r => r.Id == plain.Id && !r.IsAskedAgain && r.AskedAgainSpoken is null);

        vm.SetTab(AllTasksTab.AskedAgain);
        Assert.True(vm.ShowAskedAgainTab);
        Assert.Equal([newer.Id, older.Id], vm.ListRows.Select(r => r.Id));
        Assert.StartsWith("Asked again by Jo Park, today.", vm.ListRows[0].SpokenName);
        Assert.Equal((newer.Id, newer.Id), (vm.SelectedId, _shown[^1]));
    }

    [Fact]
    public async Task Any_owner_action_clears_a_task_from_Asked_again_and_count_hides_at_zero()
    {
        var first = Chased("Send budget draft", "Sam Rivers", TimeSpan.FromHours(1));
        var second = Chased("Confirm vendor date", "Jo Park", TimeSpan.FromHours(2));
        var vm = new AllTasksViewModel(_h.Core, clock: _h.Clock, debounce: TimeSpan.Zero);
        await vm.OpenAsync();
        vm.SetTab(AllTasksTab.AskedAgain);
        Assert.Equal(2, vm.AskedAgainCount);

        // Owner comment clears ChasedSinceTouched (LastTouchedAt moves to now).
        _h.Clock.Advance(TimeSpan.FromMinutes(5));
        _h.Service.AddComment(first.Id, "Working on it");
        await vm.RefreshAsync();
        Assert.Equal([second.Id], vm.AskedAgainRows.Select(r => r.Id));
        Assert.Equal("Asked again (1)", vm.AskedAgainTabLabel);
        Assert.Equal("Asked again, 1 task", vm.AskedAgainTabName);

        // Done clears the last one; count hides and Undo restores it.
        await vm.DoneCommand.ExecuteAsync(vm.ListRows[0].Row);
        Assert.Equal((0, "Asked again", "Asked again", true, "Nothing asked again."),
            (vm.AskedAgainCount, vm.AskedAgainTabLabel, vm.AskedAgainTabName, vm.IsEmpty, vm.EmptyText));
        await vm.UndoCommand.ExecuteAsync(null);
        Assert.Equal([second.Id], vm.AskedAgainRows.Select(r => r.Id));
    }

    [Fact]
    public async Task Search_contact_filter_and_JumpToAskedAgain_work_on_the_tab()
    {
        var sam = new Contact { Id = Guid.NewGuid(), DisplayName = "Sam Rivers", CreatedAt = Harness.Wed10am, UpdatedAt = Harness.Wed10am };
        new ContactStore(_h.Store).Add(sam);
        var a = Chased("Send budget draft", "Sam Rivers", TimeSpan.FromHours(1));
        _h.Store.Save(a with { ContactId = sam.Id });
        var b = Chased("Confirm vendor date", "Jo Park", TimeSpan.FromHours(2));

        var vm = new AllTasksViewModel(_h.Core, clock: _h.Clock, debounce: TimeSpan.Zero);
        vm.ShowTask += _shown.Add;
        await vm.OpenAsync();

        vm.JumpToAskedAgain(b.Id);
        Assert.Equal((AllTasksTab.AskedAgain, b.Id, b.Id), (vm.Tab, vm.SelectedId, _shown[^1]));

        await vm.SetSearchAsync("budget");
        Assert.Equal([a.Id], vm.AskedAgainRows.Select(r => r.Id));
        Assert.Equal("1 open task found", vm.ResultSpoken);
        await vm.SetSearchAsync("zebra");
        Assert.Equal("Nothing asked again matches \u201czebra\u201d.", vm.EmptyText);
        await vm.SetSearchAsync(string.Empty);

        var choice = vm.Contacts.Single(c => c.Id == sam.Id);
        await vm.ChooseAsync(choice);
        Assert.Equal([a.Id], vm.AskedAgainRows.Select(r => r.Id));
    }

    [Fact]
    public async Task Now_and_triage_view_models_expose_badge_and_Narrator_name_without_duplicating_nudge()
    {
        Chased("Send budget draft", "Sam Rivers", TimeSpan.FromHours(1));
        var now = new NowViewModel(_h.Core, _h.Clock);
        await now.RefreshAsync();
        Assert.True(now.ShowNudge);
        Assert.True(now.ShowAskedAgain);
        Assert.False(now.ShowPlainNudge);
        Assert.Equal("Asked again by Sam Rivers, today", now.AskedAgainSpoken);
        Assert.Equal("Sam Rivers · today", now.AskedAgainDetail);

        // Non-chased aged nudge keeps plain nudge pill and no Asked again badge.
        _h.Service.Done(now.TopId!.Value);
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
    public async Task New_ask_after_done_appears_in_Asked_again_tab_and_triage_until_acted_on()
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
        Assert.Empty(vm.AskedAgainRows);
    }
}
