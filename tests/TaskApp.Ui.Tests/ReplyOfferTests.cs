using TaskApp.Core;
using TaskApp.Ui.Now;
using TaskApp.Ui.Rituals;

namespace TaskApp.Ui.Tests;

/// <summary>
/// The offer to close a task the owner has replied on (docs/SENT-ITEMS.md, "Where the offer lives"): the line on Now, the
/// full list and triage, "Not yet", "Show my reply" and "Already done". Fictional data only.
/// </summary>
public class ReplyOfferTests : IDisposable
{
    private static readonly DateTimeOffset Replied = Harness.Wed10am.AddMinutes(-18); // 09:42 today

    private readonly Harness _h = new(new CoreOptions { OfferDoneOnReply = true });
    private readonly FakeMailOpener _opener = new();
    public void Dispose() => _h.Dispose();

    private NowViewModel Vm(bool withOpener = true)
    {
        var vm = new NowViewModel(_h.Core, _h.Clock);
        if (withOpener) vm.UseMailOpener(_opener);
        return vm;
    }

    /// <summary>An open task the owner has replied on, as ingest leaves it.</summary>
    private TaskItem Replied_(string summary = "Send the staffing numbers", TaskState state = TaskState.Active, string entry = "sent-1")
    {
        var t = _h.Add(summary, state, sourceId: "AAA1") with { RepliedAt = Replied, ReplyId = entry, ConversationId = "c1" };
        _h.Store.Save(t);
        return t;
    }

    [Fact]
    public async Task The_card_shows_the_reply_line_in_the_nudge_lines_place_with_Not_yet_and_Show_my_reply()
    {
        Replied_();
        var vm = Vm();

        await vm.RefreshAsync();

        Assert.True(vm.ShowReply);
        Assert.Equal("You replied on this thread today · 09:42", vm.ReplyText);
        Assert.False(vm.ShowNudge);
        Assert.True(vm.NotYetCommand.CanExecute(null));
        Assert.True(vm.CanShowReply);
        Assert.True(vm.DoneCommand.CanExecute(null));
        Assert.DoesNotContain("replied", vm.Explanation); // the line says it; the why-line doesn't repeat it
        Assert.StartsWith("from Sam Rivers", vm.Explanation);
    }

    [Fact]
    public async Task Not_yet_on_a_task_a_search_has_dropped_takes_its_line_away_beside_the_list()
    {
        var task = Replied_();
        var list = new AllTasksViewModel(_h.Core, clock: _h.Clock);
        var detail = new TaskDetailViewModel(_h.Core, _h.Clock) { Beside = true };
        detail.UseList(list);
        await list.RefreshAsync();
        await detail.OpenAsync(task.Id);
        Assert.True(detail.HasReply);
        list.SearchText = "nothing is called this";
        await Patience.UntilAsync(() => list.OpenRow(task.Id) is null);
        Assert.True(detail.HasReply); // the row stays while its task is open

        _h.Clock.Advance(TimeSpan.FromMinutes(5)); // later than the task was made, so it counts as an action
        await detail.NotYetCommand.ExecuteAsync();

        Assert.False(detail.HasReply);
        Assert.False(detail.HasReplyMail);
    }

    [Fact]
    public async Task An_update_on_a_task_a_search_has_dropped_ends_its_offer_beside_the_list()
    {
        var task = Replied_();
        var list = new AllTasksViewModel(_h.Core, clock: _h.Clock);
        var detail = new TaskDetailViewModel(_h.Core, _h.Clock) { Beside = true };
        detail.UseList(list);
        await list.RefreshAsync();
        await detail.OpenAsync(task.Id);
        list.SearchText = "nothing is called this";
        await Patience.UntilAsync(() => list.OpenRow(task.Id) is null);

        _h.Clock.Advance(TimeSpan.FromMinutes(5)); // later than the task was made, so it counts as an action
        detail.CommentText = "Waiting for the split";
        await detail.AddCommentCommand.ExecuteAsync();

        Assert.False(detail.HasReply);
        Assert.False(detail.HasReplyMail);
    }

    [Fact]
    public async Task With_the_switch_off_nothing_shows()
    {
        using var off = new Harness();
        var t = off.Add("Send the staffing numbers") with { RepliedAt = Replied, ReplyId = "sent-1" };
        off.Store.Save(t);
        var vm = new NowViewModel(off.Core, off.Clock);

        await vm.RefreshAsync();

        Assert.False(vm.ShowReply);
        Assert.False(vm.NotYetCommand.CanExecute(null));
        Assert.DoesNotContain("replied", vm.Explanation);
    }

    [Fact]
    public async Task One_recipient_name_makes_it_You_replied_to_Sam()
    {
        Replied_();
        _h.Store.AddOwnerReply(new OwnerReply("sent-1", "c1", Replied, "Sam Rivers", Replied));
        var vm = Vm();

        await vm.RefreshAsync();

        Assert.Equal("You replied to Sam Rivers today · 09:42", vm.ReplyText);
    }

    [Fact]
    public async Task Several_recipients_fall_back_to_the_thread_form()
    {
        Replied_();
        _h.Store.AddOwnerReply(new OwnerReply("sent-1", "c1", Replied, "Sam Rivers; Pat Lee", Replied));
        var vm = Vm();

        await vm.RefreshAsync();

        Assert.Equal("You replied on this thread today · 09:42", vm.ReplyText);
    }

    [Fact]
    public async Task Not_yet_hides_the_line_and_keeps_it_hidden_and_the_task_stays_where_it_is()
    {
        var t = Replied_();
        var vm = Vm();
        await vm.RefreshAsync();
        _h.Clock.Advance(TimeSpan.FromMinutes(5));

        await vm.NotYetCommand.ExecuteAsync(null);
        await vm.RefreshAsync();
        _h.Clock.Advance(TimeSpan.FromDays(1)); // nothing brings it back with time
        await vm.RefreshAsync();

        Assert.False(vm.ShowReply);
        Assert.False(vm.NotYetCommand.CanExecute(null));
        Assert.Equal(t.Id, vm.TopId);
        var after = _h.Store.Get(t.Id)!;
        Assert.Equal(TaskState.Active, after.State);
        Assert.True(after.OwnerHasActed); // an owner action
        Assert.False(_h.Service.ReplyOffered(after));
    }

    [Fact]
    public async Task Not_yet_survives_a_restart()
    {
        var path = Path.Combine(Path.GetTempPath(), $"reply-offer-{Guid.NewGuid():N}.db");
        var options = new CoreOptions { OfferDoneOnReply = true };
        var clock = new FakeClock(Harness.Wed10am);
        try
        {
            Guid id;
            using (var store = TaskStore.Open(path))
            {
                var service = new TaskService(store, options, clock);
                var t = new TaskItem
                {
                    Id = Guid.NewGuid(), Summary = "Send the staffing numbers", Requester = "Sam Rivers", SourceKind = SourceKind.Email,
                    SourceIds = ["AAA1"], CreatedAt = Harness.Wed10am, AskedAt = Harness.Wed10am, LastTouchedAt = Harness.Wed10am,
                    State = TaskState.Active, RepliedAt = Replied, ReplyId = "sent-1", ConversationId = "c1",
                };
                store.Save(t);
                id = t.Id;
                var vm = new NowViewModel(new CoreGateway(service), clock);
                await vm.RefreshAsync();
                Assert.True(vm.ShowReply);
                clock.Advance(TimeSpan.FromMinutes(5));
                await vm.NotYetCommand.ExecuteAsync(null);
                Assert.False(vm.ShowReply);
            }

            clock.Advance(TimeSpan.FromHours(1));
            using var reopened = TaskStore.Open(path); // the app started again: nothing but the file is left
            var fresh = new NowViewModel(new CoreGateway(new TaskService(reopened, options, clock)), clock);
            await fresh.RefreshAsync();

            Assert.Equal(id, fresh.TopId);
            Assert.False(fresh.ShowReply);
            Assert.False(fresh.NotYetCommand.CanExecute(null));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            foreach (var f in Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(path) + "*")) File.Delete(f);
        }
    }

    [Fact]
    public async Task A_newer_reply_after_Not_yet_offers_again()
    {
        var t = Replied_();
        var vm = Vm();
        await vm.RefreshAsync();
        _h.Clock.Advance(TimeSpan.FromMinutes(5));
        await vm.NotYetCommand.ExecuteAsync(null);

        _h.Store.Save(_h.Store.Get(t.Id)! with { RepliedAt = _h.Clock.GetUtcNow().AddMinutes(1), ReplyId = "sent-2" });
        _h.Clock.Advance(TimeSpan.FromMinutes(2));
        await vm.RefreshAsync();

        Assert.True(vm.ShowReply);
    }

    [Fact]
    public async Task Done_closes_the_task()
    {
        var t = Replied_();
        var vm = Vm();
        await vm.RefreshAsync();

        await vm.DoneCommand.ExecuteAsync(null);

        Assert.Equal(TaskState.Done, _h.Store.Get(t.Id)!.State);
        Assert.False(vm.ShowReply);
    }

    [Fact]
    public async Task Show_my_reply_opens_the_sent_mail_by_its_entry_id()
    {
        Replied_(entry: "SENT9");
        var vm = Vm();
        await vm.RefreshAsync();

        await vm.ShowReplyCommand.ExecuteAsync(null);

        Assert.Equal(["SENT9"], _opener.Opened); // the reply's id, not the ask's ("AAA1")
        Assert.False(vm.HasOpenMessage);
        Assert.True(vm.ShowReply); // opening changes nothing
    }

    [Fact]
    public async Task Show_my_reply_that_cannot_open_says_so_quietly()
    {
        Replied_();
        _opener.Result = MailOpenResult.NotFound;
        var vm = Vm();
        await vm.RefreshAsync();

        await vm.ShowReplyCommand.ExecuteAsync(null);

        Assert.Equal(TaskMail.Message(MailOpenResult.NotFound), vm.OpenMessage);
        Assert.True(vm.ShowReply);
    }

    [Fact]
    public async Task Without_an_opener_there_is_no_Show_my_reply_but_the_rest_stays()
    {
        Replied_();
        var vm = Vm(withOpener: false);

        await vm.RefreshAsync();

        Assert.True(vm.ShowReply);
        Assert.False(vm.CanShowReply);
    }

    [Fact]
    public async Task A_reply_opener_of_its_own_serves_a_run_with_no_mailbox()
    {
        Replied_();
        var vm = new NowViewModel(_h.Core, _h.Clock);
        vm.UseMailOpener(null, _opener);
        await vm.RefreshAsync();

        Assert.True(vm.CanShowReply);
        Assert.False(vm.CanOpenInOutlook); // the ask's mail still needs a real mailbox
        await vm.ShowReplyCommand.ExecuteAsync(null);
        Assert.Equal(["sent-1"], _opener.Opened);
    }

    [Fact]
    public async Task While_focusing_the_line_and_its_buttons_are_gone()
    {
        Replied_();
        var vm = Vm();
        await vm.RefreshAsync();

        await vm.StartFocusCommand.ExecuteAsync(null);

        Assert.False(vm.ShowReply);
        Assert.False(vm.CanShowReply);
        Assert.False(vm.NotYetCommand.CanExecute(null));
    }

    [Fact]
    public async Task A_chaser_after_the_reply_replaces_the_line_with_the_nudge()
    {
        var t = Replied_();
        _h.Store.Save(_h.Store.Get(t.Id)! with { ChasedAt = Harness.Wed10am.AddMinutes(1) });
        var vm = Vm();

        await vm.RefreshAsync();

        Assert.False(vm.ShowReply);
        Assert.True(vm.ShowNudge);
    }

    [Fact]
    public async Task A_reply_made_yesterday_reads_yesterday()
    {
        var t = Replied_();
        _h.Store.Save(_h.Store.Get(t.Id)! with { RepliedAt = Replied.AddDays(-1) });
        var vm = Vm();

        await vm.RefreshAsync();

        Assert.Equal("You replied on this thread yesterday · 09:42", vm.ReplyText);
        Assert.DoesNotContain("replied", vm.Explanation);
    }

    // ---- The full list ----

    [Fact]
    public async Task A_list_row_carries_the_line_and_Not_yet_hides_it()
    {
        Replied_();
        _h.Add("Book the room");
        var vm = new AllTasksViewModel(_h.Core, clock: _h.Clock);
        await vm.OpenAsync();
        var row = vm.Rows.Single(r => r.HasReply);
        Assert.Equal("You replied on this thread today · 09:42", row.ReplyLine);
        Assert.False(vm.Rows.Single(r => !r.HasReply).HasReply);

        _h.Clock.Advance(TimeSpan.FromMinutes(1));
        await vm.NotYetCommand.ExecuteAsync(row);

        Assert.DoesNotContain(vm.Rows, r => r.HasReply);
        Assert.Equal(2, vm.Rows.Count); // nothing moved or closed
    }

    [Fact]
    public async Task A_list_row_can_show_the_reply_and_its_why_line_does_not_repeat_it()
    {
        Replied_(entry: "SENT9");
        var vm = new AllTasksViewModel(_h.Core, clock: _h.Clock);
        vm.UseMailOpener(_opener);
        await vm.OpenAsync();
        var row = vm.Rows.Single();
        Assert.True(row.HasReplyMail);
        Assert.DoesNotContain("replied", row.Explanation);

        await vm.ShowReplyCommand.ExecuteAsync(row);

        Assert.Equal(["SENT9"], _opener.Opened);
        Assert.False(vm.HasOpenMessage);
    }

    [Fact]
    public async Task A_list_row_says_so_quietly_when_the_reply_cannot_open_and_has_no_link_without_an_opener()
    {
        Replied_();
        _opener.Result = MailOpenResult.NotFound;
        var vm = new AllTasksViewModel(_h.Core, clock: _h.Clock);
        vm.UseMailOpener(_opener);
        await vm.OpenAsync();
        await vm.ShowReplyCommand.ExecuteAsync(vm.Rows.Single());
        Assert.Contains(TaskMail.Message(MailOpenResult.NotFound)!, vm.OpenMessage);

        var none = new AllTasksViewModel(_h.Core, clock: _h.Clock);
        await none.OpenAsync();
        Assert.True(none.Rows.Single().HasReply);
        Assert.False(none.Rows.Single().HasReplyMail);
    }

    [Fact]
    public async Task A_snoozed_task_found_by_search_shows_the_line_too_and_is_not_woken()
    {
        var t = Replied_("Send the staffing numbers", TaskState.Snoozed) with { SnoozedUntil = Harness.Wed10am.AddDays(2) };
        _h.Store.Save(t);
        var vm = new AllTasksViewModel(_h.Core, clock: _h.Clock, debounce: TimeSpan.Zero);

        await vm.OpenAsync();
        await vm.SetSearchAsync("staffing");

        Assert.True(vm.Rows.Single().HasReply);
        Assert.Equal(TaskState.Snoozed, _h.Store.Get(t.Id)!.State);
    }

    // ---- Triage ----

    [Fact]
    public async Task Triage_shows_the_line_under_the_summary_and_Already_done_closes_it_with_Undo()
    {
        var t = Replied_("Send the staffing numbers", TaskState.New);
        var vm = new TriageViewModel(_h.Core, _h.Clock);
        await vm.StartAsync();
        Assert.True(vm.HasReply);
        Assert.Equal("You replied on this thread today · 09:42", vm.ReplyText);
        Assert.DoesNotContain("replied", vm.Meta);
        Assert.True(vm.KeepCommand.CanExecute(null) && vm.SnoozeCommand.CanExecute(null) && vm.NotForMeCommand.CanExecute(null));

        await vm.DoneCommand.ExecuteAsync(null);

        Assert.Equal(TaskState.Done, _h.Store.Get(t.Id)!.State);
        Assert.True(vm.IsFinished);
        await vm.UndoCommand.ExecuteAsync(null);
        Assert.Equal(TaskState.New, _h.Store.Get(t.Id)!.State);
    }

    [Fact]
    public async Task Triage_shows_no_line_for_an_item_without_a_reply_but_Already_done_is_still_there()
    {
        var t = _h.Add("Book the room", TaskState.New);
        var vm = new TriageViewModel(_h.Core, _h.Clock);

        await vm.StartAsync();

        Assert.False(vm.HasReply);
        Assert.Equal(string.Empty, vm.ReplyText);
        Assert.True(vm.DoneCommand.CanExecute(null)); // "Already done" sits in the Keep / Snooze / Not for me row on every card

        await vm.DoneCommand.ExecuteAsync(null);

        Assert.Equal(TaskState.Done, _h.Store.Get(t.Id)!.State);
        Assert.True(vm.IsFinished);
        Assert.False(vm.DoneCommand.CanExecute(null)); // nothing left on the card
        await vm.UndoCommand.ExecuteAsync(null);
        Assert.Equal(TaskState.New, _h.Store.Get(t.Id)!.State);
        Assert.True(vm.DoneCommand.CanExecute(null));
    }

    [Fact]
    public async Task The_line_never_changes_the_ranking_or_wakes_a_snooze()
    {
        // Two tasks of the same age; the reply is on the second. The order is the same with or without it.
        var first = _h.Add("Send the staffing numbers", daysAgo: 1);
        var second = _h.Add("Book the room", daysAgo: 1, requester: "Pat Lee");
        var plain = _h.Service.RankActive().Select(r => (r.Item.Id, r.Score)).ToList();

        _h.Store.Save(second with { RepliedAt = Replied, ReplyId = "sent-1" });
        var with = _h.Service.RankActive();

        Assert.Equal(plain, with.Select(r => (r.Item.Id, r.Score)).ToList());
        Assert.Contains("you replied today", with.Single(r => r.Item.Id == second.Id).Explanation);
        Assert.DoesNotContain("replied", with.Single(r => r.Item.Id == first.Id).Explanation);
    }

    [Fact]
    public async Task Waiting_task_reply_offer_carries_answered_id_and_uses_Open_reply_label()
    {
        using var h = new Harness(new CoreOptions { OfferDoneOnReply = true, TrackWaiting = true });
        var opener = new FakeMailOpener();
        var asked = Harness.Wed10am.AddDays(-4);
        var waiting = new TaskItem
        {
            Id = Guid.NewGuid(), Summary = "Send the quarterly deck", Requester = "Pat Lee",
            SourceKind = SourceKind.Sent, SourceIds = ["sent-1#to-ab12"], Direction = TaskDirection.Waiting,
            State = TaskState.Active, CreatedAt = asked, AskedAt = asked, LastTouchedAt = asked,
            ChaseAt = Harness.Wed10am.AddHours(-1), AnsweredAt = Harness.Wed10am.AddMinutes(-15), AnsweredId = "in-reply-99",
        };
        var unansweredWaiting = new TaskItem
        {
            Id = Guid.NewGuid(), Summary = "Confirm the venue", Requester = "Pat Lee",
            SourceKind = SourceKind.Sent, SourceIds = ["sent-3#to-ab12"], Direction = TaskDirection.Waiting,
            State = TaskState.Active, CreatedAt = asked, AskedAt = asked, LastTouchedAt = asked,
            ChaseAt = Harness.Wed10am.AddHours(-1),
        };
        h.Store.Save(unansweredWaiting);
        h.Store.Save(waiting);

        // ReplyOffer.For carries AnsweredId on waiting tasks.
        var offer = ReplyOffer.For(h.Service, waiting, h.Clock);
        Assert.NotNull(offer);
        Assert.Equal("in-reply-99", offer!.ReplyId);

        // NowViewModel: waiting card says "Open reply"; owed card says "Show my reply".
        var now = new NowViewModel(h.Core, h.Clock) { WindowVisible = true };
        now.UseMailOpener(opener);
        await now.RefreshAsync();
        Assert.True(now.IsWaiting);
        Assert.Equal("Open reply", now.ShowReplyLabel);

        var owed = h.Add("Book the room") with { RepliedAt = Replied, ReplyId = "sent-2", ConversationId = "c2" };
        h.Store.Save(owed);
        await now.DoneCommand.ExecuteAsync(null);
        Assert.False(now.IsWaiting);
        Assert.True(now.CanShowReply);
        Assert.Equal("Show my reply", now.ShowReplyLabel);

        // AllTasksViewModel + TaskDetailViewModel: answered waiting task opens AnsweredId and says "Open reply".
        var list = new AllTasksViewModel(h.Core, clock: h.Clock, debounce: TimeSpan.Zero);
        list.UseMailOpener(opener);
        await list.OpenAsync();
        var wRow = Assert.Single(list.WaitingRows);
        var oRow = Assert.Single(list.Rows);
        Assert.Equal("Open reply", wRow.ShowReplyLabel);
        Assert.Equal("Show my reply", oRow.ShowReplyLabel);
        Assert.True(wRow.HasReplyMail);
        await list.ShowReplyCommand.ExecuteAsync(wRow);
        Assert.Equal(["in-reply-99"], opener.Opened);

        var detail = new TaskDetailViewModel(h.Core, h.Clock) { Beside = true };
        detail.UseList(list);
        list.SetTab(AllTasksTab.Waiting);
        await detail.OpenAsync(waiting.Id);
        Assert.True(detail.HasReplyMail);
        Assert.Equal("Open reply", detail.ShowReplyLabel);
        list.SetTab(AllTasksTab.Tasks);
        await detail.OpenAsync(owed.Id);
        Assert.True(detail.HasReplyMail);
        Assert.Equal("Show my reply", detail.ShowReplyLabel);
    }
}
