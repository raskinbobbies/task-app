using TaskApp.Core.Copilot;

namespace TaskApp.Core.Tests.Copilot;

public sealed class CopilotImportTests : IDisposable
{
    private readonly TaskStore _store = TaskStore.InMemory();
    private readonly FakeClock _clock = new(Fx.Wed10am);
    private readonly TaskService _svc;
    private static readonly CoreOptions Owner = new() { OwnerName = "Jordan Blake", OwnerAliases = ["JB"] };

    public CopilotImportTests() => _svc = new TaskService(_store, Owner, _clock);

    public void Dispose() => _store.Dispose();

    private static string Line(string what, string from = "Avery Quinn", string due = "none", string asked = "2025-12-08",
        string source = "teams", string link = "none") =>
        $"TASK | {due} | {from} | {source} | {asked} | {what} | {link}";

    private CopilotImportSummary Paste(params string[] lines) =>
        _svc.ProposeFromCopilot(CopilotAnswer.Parse(string.Join("\n", lines) + $"\nEND TASKS {lines.Length}", Owner), _clock.GetUtcNow());

    private int Contacts() => new ContactStore(_store).All().Count;

    /// <summary>A mail task from Sam Rivers, with his contact.</summary>
    private TaskItem MailTask(string summary)
    {
        var m = Fx.Msg(from: "Sam Rivers");
        return _svc.Ingest(m, Fx.Ask(m, summary)).Task!;
    }

    [Fact]
    public void Keep_makes_an_active_copilot_task_added_by_the_owner()
    {
        var summary = Paste(Line("Send the Northgate pricing sheet", due: "2025-12-12"));
        Assert.Equal((1, 1), (summary.Found, summary.New));
        Assert.Equal("Copilot found 1: 1 new", summary.Line());

        var card = Assert.Single(_svc.PendingProposals());
        var task = _svc.KeepProposal(card.Key);

        Assert.Equal((TaskState.Active, SourceKind.Copilot, "Avery Quinn"), (task.State, task.SourceKind, task.Requester));
        Assert.Equal([card.Key], task.SourceIds);
        Assert.Equal(new DateTimeOffset(2025, 12, 8, 0, 0, 0, TimeSpan.Zero), task.AskedAt);
        Assert.Equal(new DateTimeOffset(2025, 12, 12, 23, 59, 59, TimeSpan.Zero), task.DueAt);
        var created = _svc.History(task.Id).Single(e => e.Kind == TaskEventKind.Created);
        Assert.Equal(TaskEventCause.Owner, created.Cause);
        Assert.Empty(_svc.PendingProposals());
    }

    [Fact]
    public void Kept_promise_has_the_owner_as_requester_and_no_contact()
    {
        Paste(Line("Share the Northgate notes", from: "me"));
        var task = _svc.KeepProposal(_svc.PendingProposals().Single().Key);
        Assert.Equal((ContactResolver.Self, (Guid?)null), (task.Requester, task.ContactId));
    }

    [Fact]
    public void Mail_ingest_still_records_cause_mail()
    {
        var task = MailTask("Review the Northgate pricing proposal");
        Assert.Equal(TaskEventCause.Mail, _svc.History(task.Id).Single(e => e.Kind == TaskEventKind.Created).Cause);
    }

    [Fact]
    public void Same_item_in_a_later_paste_is_already_in_task()
    {
        var line = Line("Send the Northgate pricing sheet");
        Paste(line);
        _svc.KeepProposal(_svc.PendingProposals().Single().Key);

        var again = Paste(line);
        Assert.Equal((0, 1), (again.New, again.AlreadyInTask));
        Assert.Empty(_svc.PendingProposals());
    }

    [Fact]
    public void Same_link_twice_across_pastes_is_one_item_and_a_reworded_one_offers_same_as()
    {
        const string link = "https://teams.microsoft.com/l/message/19:abc/1700000000000?context=x";
        Paste(Line("Send the Northgate pricing sheet", link: link));
        var task = _svc.KeepProposal(_svc.PendingProposals().Single().Key);
        Assert.Equal(1, Paste(Line("Send the Northgate pricing sheet", link: link.Replace("?context=x", "?tenantId=y"))).AlreadyInTask);

        var reworded = Line("Email Avery the pricing sheet", link: link.Replace("?context=x", "?tenantId=y"));
        Assert.Equal((0, 1), (Paste(reworded).New, _svc.PendingProposals().Count));
        var card = _svc.PendingProposals().Single();
        Assert.Equal(task.Id, card.MatchTaskId); // never a second task unasked
        _svc.MergeProposal(card.Key, task.Id);
        Assert.Equal(1, Paste(reworded).AlreadyInTask);
    }

    [Fact]
    public void Dismissed_key_is_skipped_but_a_reworded_ask_shows_as_like_one_you_dismissed()
    {
        Paste(Line("Review the Northgate pricing proposal"));
        _svc.DismissProposal(_svc.PendingProposals().Single().Key);

        Assert.Equal(1, Paste(Line("Review the Northgate pricing proposal")).Dismissed);
        Assert.Empty(_svc.PendingProposals());

        var reworded = Paste(Line("Review pricing proposal for Northgate"));
        Assert.Equal(1, reworded.LikeDismissed);
        var card = Assert.Single(_svc.PendingProposals());
        Assert.Equal("Review the Northgate pricing proposal", card.LikeSummary);
        Assert.Equal(Fx.Wed10am, card.LikeDismissedAt);
        Assert.Null(card.MatchTaskId);
    }

    [Fact]
    public void Pending_card_is_updated_by_the_same_key_and_by_a_reworded_line()
    {
        Paste(Line("Review the Northgate pricing proposal"));
        var first = _svc.PendingProposals().Single();

        Assert.Equal(1, Paste(Line("Review the Northgate pricing proposal", due: "2025-12-19")).Waiting);
        Assert.Equal(new DateOnly(2025, 12, 19), _svc.PendingProposals().Single().Item!.Due);

        var reworded = Paste(Line("Review pricing proposal for Northgate", due: "2025-12-31", link: "https://teams.microsoft.com/l/message/9"));
        Assert.Equal((0, 1), (reworded.Waiting, reworded.Joined));
        var card = Assert.Single(_svc.PendingProposals());
        // The card keeps its key, text and due date; it only takes what it lacked (the link).
        Assert.Equal((first.Key, "Review the Northgate pricing proposal", new DateOnly(2025, 12, 19)),
            (card.Key, card.Item!.What, card.Item.Due));
        Assert.Equal("https://teams.microsoft.com/l/message/9", card.Item.Link);
    }

    [Fact]
    public void A_split_ask_stays_one_card_and_both_keys_reach_the_kept_task()
    {
        var a = Line("Review the Northgate pricing proposal");
        var b = Line("Review pricing proposal for Northgate", due: "2025-12-19");
        var summary = Paste(a, b);
        Assert.Equal((1, 1), (summary.New, summary.Joined));
        Assert.Equal("Copilot found 2: 1 new, 1 joins a card waiting here", summary.Line());
        var card = Assert.Single(_svc.PendingProposals());
        Assert.Equal(("Review the Northgate pricing proposal", new DateOnly(2025, 12, 19)), (card.Item!.What, card.Item.Due));
        Assert.Single(card.Absorbed);

        var task = _svc.KeepProposal(card.Key);
        Assert.Equal([card.Key, card.Absorbed[0]], task.SourceIds);
        Assert.Equal(2, Paste(a, b).AlreadyInTask);
        Assert.Empty(_svc.PendingProposals());
    }

    [Fact]
    public void A_joined_line_keeps_its_text_and_reaches_the_kept_task()
    {
        Paste(Line("Send the Q3 deck to finance"), Line("Review the Q3 deck slides"), Line("Send the Q3 deck to finance", asked: "none"));
        var card = Assert.Single(_svc.PendingProposals());
        Assert.Equal("Send the Q3 deck to finance", card.Item!.What);
        Assert.Equal(["Review the Q3 deck slides"], card.AlsoSaid); // the same words again add nothing

        var task = _svc.KeepProposal(card.Key);
        Assert.Contains(_svc.History(task.Id), e => e.Kind == TaskEventKind.Comment && e.Text == "Copilot also said: Review the Q3 deck slides");
    }

    [Fact]
    public void Same_as_comment_carries_what_joined_lines_said()
    {
        var task = MailTask("Send the Q3 deck to finance");
        Paste(Line("Send finance the Q3 deck", from: "Sam Rivers"), Line("Review the Q3 deck slides", from: "Sam Rivers"));
        _svc.MergeProposal(_svc.PendingProposals().Single().Key, task.Id);
        Assert.Contains(_svc.History(task.Id), e => e.Kind == TaskEventKind.Comment &&
            e.Text == "From Copilot: Send finance the Q3 deck. Copilot also said: Review the Q3 deck slides");
    }

    [Fact]
    public void Like_one_you_dismissed_never_joins_another_persons_card()
    {
        Paste(Line("Send the deck to finance", from: "Avery Quinn"), Line("Send the deck to finance", from: "Morgan Lee"));
        Assert.Equal(2, _svc.DismissPendingProposals()); // one "dismiss the rest": same time, same text

        var reworded = Paste(Line("Send finance the deck", from: "Morgan Lee"), Line("Send finance the deck", from: "Avery Quinn"));
        Assert.Equal((2, 0), (reworded.LikeDismissed, reworded.Joined));
        var cards = _svc.PendingProposals();
        Assert.Equal(["Avery Quinn", "Morgan Lee"], cards.Select(c => c.Item!.From).Order());
        Assert.Equal(2, cards.Select(c => c.LikeKey).Distinct().Count());
    }

    [Fact]
    public void Same_as_adds_the_absorbed_keys_too()
    {
        var task = MailTask("Review the Northgate pricing proposal");
        Paste(Line("Review pricing proposal for Northgate", from: "Sam Rivers"), Line("Northgate pricing proposal review", from: "Sam Rivers"));
        var card = Assert.Single(_svc.PendingProposals());
        _svc.MergeProposal(card.Key, task.Id);
        Assert.Equal(2, Paste(Line("Northgate pricing proposal review", from: "Sam Rivers")).AlreadyInTask
            + Paste(Line("Review pricing proposal for Northgate", from: "Sam Rivers")).AlreadyInTask);
    }

    [Fact]
    public void Lines_like_one_dismissed_item_give_one_card()
    {
        Paste(Line("Review the Northgate pricing proposal"));
        _svc.DismissProposal(_svc.PendingProposals().Single().Key);

        var split = Paste(Line("Review pricing proposal for Northgate"), Line("Northgate pricing proposal review"));
        Assert.Equal((1, 1), (split.LikeDismissed, split.Joined));
        var card = Assert.Single(_svc.PendingProposals());
        Assert.Equal("Review the Northgate pricing proposal", card.LikeSummary);

        // A second rewording in a later paste joins the same card, not a second "like one you dismissed".
        Assert.Equal(1, Paste(Line("Check the pricing proposal for Northgate today")).Joined);
        Assert.Single(_svc.PendingProposals());
    }

    [Fact]
    public void Summary_match_with_the_same_contact_offers_same_as()
    {
        var task = MailTask("Review the Northgate pricing proposal");
        var contacts = Contacts();

        var summary = Paste(Line("Review pricing proposal for Northgate", from: "Sam Rivers"));
        Assert.Equal((0, 1), (summary.New, summary.LikeTasks));
        Assert.Equal(task.Id, _svc.PendingProposals().Single().MatchTaskId);
        Assert.Equal(contacts, Contacts());
    }

    [Fact]
    public void Same_words_from_another_person_are_not_matched()
    {
        MailTask("Review the Northgate pricing proposal");
        var summary = Paste(Line("Review the Northgate pricing proposal", from: "Avery Quinn"));
        Assert.Equal((1, 0), (summary.New, summary.LikeTasks));
        Assert.Null(_svc.PendingProposals().Single().MatchTaskId);
    }

    [Fact]
    public void One_shared_word_is_not_the_same_thing()
    {
        MailTask("Review the Northgate pricing proposal");
        Assert.Equal(1, Paste(Line("Book the Northgate offsite", from: "Sam Rivers")).New);
    }

    [Fact]
    public void Promise_matches_the_owners_own_task()
    {
        var m = Fx.Msg(from: "Jordan Blake", kind: SourceKind.ManualCapture);
        var own = _svc.Ingest(m, Fx.Ask(m, "Finalise the Northgate budget forecast", requester: ContactResolver.Self)).Task!;
        Paste(Line("Finalise Northgate budget forecast", from: "me"));
        Assert.Equal(own.Id, _svc.PendingProposals().Single().MatchTaskId);
    }

    [Fact]
    public void Same_as_on_a_closed_task_adds_the_link_and_a_comment_without_reopening()
    {
        var task = MailTask("Review the Northgate pricing proposal");
        _svc.Done(task.Id);
        _clock.Advance(TimeSpan.FromDays(3));

        Paste(Line("Review pricing proposal for Northgate", from: "Sam Rivers", due: "Friday"));
        var card = _svc.PendingProposals().Single();
        Assert.Equal(task.Id, card.MatchTaskId);

        var merged = _svc.MergeProposal(card.Key, task.Id);
        Assert.Equal(TaskState.Done, merged.State);
        Assert.Contains(card.Key, _svc.Get(task.Id)!.SourceIds);
        var history = _svc.History(task.Id);
        Assert.Contains(history, e => e is { Kind: TaskEventKind.SourceAdded, Cause: TaskEventCause.Owner } && e.SourceId == card.Key);
        Assert.Contains(history, e => e.Kind == TaskEventKind.Comment &&
            e.Text == "From Copilot: Review pricing proposal for Northgate (Copilot said due: Friday)");
        Assert.Empty(_svc.PendingProposals());

        Assert.Equal(1, Paste(Line("Review pricing proposal for Northgate", from: "Sam Rivers", due: "Friday")).AlreadyInTask);
    }

    [Fact]
    public void Task_closed_more_than_14_days_ago_is_not_matched()
    {
        var task = MailTask("Review the Northgate pricing proposal");
        _svc.Done(task.Id);
        _clock.Advance(TimeSpan.FromDays(15));
        Paste(Line("Review pricing proposal for Northgate", from: "Sam Rivers"));
        Assert.Null(_svc.PendingProposals().Single().MatchTaskId);
    }

    [Fact]
    public void Closed_task_matches_are_counted_separately_from_open_tasks_in_summary()
    {
        MailTask("Send the Q3 budget figures");
        var done = MailTask("Review the Northgate pricing proposal");
        var dropped = MailTask("Book the offsite conference room");
        var notMine = MailTask("Approve the vendor travel request");
        _svc.Done(done.Id);
        _svc.Drop(dropped.Id);
        _svc.NotMine(notMine.Id);
        _clock.Advance(TimeSpan.FromDays(2));

        var single = Paste(Line("Review pricing proposal for Northgate", from: "Sam Rivers"));
        Assert.Equal((0, 1), (single.LikeTasks, single.LikeClosed));
        Assert.Equal("Copilot found 1: 1 looks like a closed task", single.Line());
        _svc.DismissPendingProposals();

        var both = Paste(
            Line("Send Q3 budget figures to finance", from: "Sam Rivers"),
            Line("Reserve the offsite conference room", from: "Sam Rivers"),
            Line("Sign off vendor travel request", from: "Sam Rivers"));
        Assert.Equal((1, 2), (both.LikeTasks, both.LikeClosed));
        Assert.Equal("Copilot found 3: 1 looks like a task you have, 2 look like closed tasks", both.Line());
    }

    [Fact]
    public void De_dup_never_creates_contacts()
    {
        var before = Contacts();
        Paste(Line("Review the Northgate pricing proposal", from: "Riley Moss"), Line("Book a room", from: "Casey Ward"));
        _svc.DismissPendingProposals();
        Paste(Line("Review pricing proposal for Northgate", from: "Riley Moss"));
        Assert.Equal(before, Contacts());
    }

    [Fact]
    public void Mail_items_are_proposed_and_marked()
    {
        Paste(Line("Send the Northgate pricing sheet", source: "email"));
        Assert.True(_svc.PendingProposals().Single().InMail);
    }

    [Fact]
    public void Unreadable_lines_wait_until_ignored_and_are_not_added_twice()
    {
        var summary = Paste(Line("Send the deck"), "TASK | none | Avery Quinn | teams");
        Assert.Equal(1, summary.Unreadable);
        var line = Assert.Single(_svc.UnreadableLines());
        Assert.Equal("TASK | none | Avery Quinn | teams", line.Raw);

        Paste("TASK | none | Avery Quinn | teams");
        Assert.Single(_svc.UnreadableLines());
        _svc.IgnoreUnreadable(line.Key);
        Assert.Empty(_svc.UnreadableLines());
        Paste("TASK | none | Avery Quinn | teams");
        Assert.Empty(_svc.UnreadableLines());
    }

    [Fact]
    public void Dismiss_the_rest_and_purge_after_60_days()
    {
        Paste(Line("Send the deck"), Line("Book a room", from: "Casey Ward"));
        Assert.Equal(2, _svc.DismissPendingProposals());
        Assert.Empty(_svc.PendingProposals());

        _clock.Advance(TimeSpan.FromDays(61));
        Assert.Equal(1, Paste(Line("Send the deck")).New); // the dismissal is gone
    }

    [Fact]
    public void Decisions_need_a_waiting_proposal()
    {
        Assert.Throws<KeyNotFoundException>(() => _svc.KeepProposal("copilot:none"));
        Paste(Line("Send the deck"));
        var key = _svc.PendingProposals().Single().Key;
        _svc.DismissProposal(key);
        Assert.Throws<KeyNotFoundException>(() => _svc.KeepProposal(key));
    }

    [Fact]
    public void Item_key_uses_the_link_else_from_what_and_asked()
    {
        var a = CopilotAnswer.Parse(Line("Send the deck") + "\n" + Line("send  the DECK", from: "avery quinn") + "\n" +
                                    Line("Send the deck", asked: "none") + "\n" + Line("Send the deck", from: "me") + "\n" +
                                    Line("Send the deck", from: "JB"), Owner).Items;
        Assert.Equal(CopilotKeys.Item(a[0]), CopilotKeys.Item(a[0] with { What = "send the DECK", From = "avery quinn" }));
        Assert.Equal(CopilotKeys.Item(a[0]), CopilotKeys.Item(a[0] with { From = " Avery  Quinn " }));
        Assert.NotEqual(CopilotKeys.Item(a[0]), CopilotKeys.Item(a[0] with { Asked = null }));
        Assert.StartsWith("copilot:", CopilotKeys.Item(a[0]));
        Assert.Equal(16, CopilotKeys.Item(a[0]).Length - "copilot:".Length);
        var me = a.Where(i => i.FromOwner).ToList();
        Assert.Equal(CopilotKeys.Item(me[0]), CopilotKeys.Item(me[0] with { From = "JB" }));
        var linked = a[0] with { Link = "https://Teams.Microsoft.com/l/message/1?tenantId=x#top" };
        Assert.StartsWith("copilot:https://teams.microsoft.com/l/message/1#what-", CopilotKeys.Item(linked));
        Assert.Equal(CopilotKeys.Item(linked), CopilotKeys.Item(linked with { What = "send the DECK", Asked = null }));
        Assert.NotEqual(CopilotKeys.Item(linked), CopilotKeys.Item(linked with { What = "Book a room" }));
    }

    // ---- One link shared by several items (a meeting recap) ----

    private const string Recap = "https://teams.microsoft.com/l/meetingrecap?threadId=19:meeting_abc@thread.v2";

    /// <summary>A card as stored before a shared link was told apart by its text: its key is the link alone.</summary>
    private string OldCard(string what, string from = "Avery Quinn", string link = Recap, string[]? alsoSaid = null, string[]? absorbed = null)
    {
        var item = CopilotAnswer.Parse(Line(what, from, link: link), Owner).Items.Single();
        var key = CopilotKeys.Prefix + LinkCheck.Normalise(link);
        _store.PutProposal(new CopilotProposal(key, CopilotProposalStatus.Pending, item, _clock.GetUtcNow())
        { AlsoSaid = alsoSaid ?? [], Absorbed = absorbed ?? [] });
        return key;
    }

    [Fact]
    public void Two_actions_from_one_meeting_are_two_cards_with_their_own_keys()
    {
        var a = Line("Send the Northgate pricing sheet", link: Recap);
        var b = Line("Book the offsite venue", link: Recap);
        Assert.Equal((2, 2), (Paste(a, b).Found, _svc.PendingProposals().Count));
        Assert.Equal(2, _svc.PendingProposals().Select(c => c.Key).Distinct().Count());

        _svc.KeepProposal(_svc.PendingProposals().Single(c => c.Item!.What.StartsWith("Send")).Key);
        _svc.DismissProposal(_svc.PendingProposals().Single().Key);
        var again = Paste(a, b);
        Assert.Equal((0, 1, 1), (again.New, again.AlreadyInTask, again.Dismissed));
    }

    [Fact]
    public void Next_weeks_action_from_the_same_series_is_new()
    {
        Paste(Line("Send the Northgate pricing sheet", link: Recap));
        _svc.KeepProposal(_svc.PendingProposals().Single().Key);
        var next = Paste(Line("Draft the hiring plan", asked: "2025-12-15", link: Recap));
        Assert.Equal((1, 0), (next.New, next.AlreadyInTask));
    }

    [Fact]
    public void A_shared_link_with_like_words_from_someone_else_is_a_separate_item()
    {
        Paste(Line("Send the Q3 budget figures", from: "Avery Quinn", link: Recap));
        _svc.KeepProposal(_svc.PendingProposals().Single().Key);
        Assert.Equal(1, Paste(Line("Send the Q3 budget figures", from: "Morgan Lee", link: Recap)).New);
    }

    [Fact]
    public void A_reworded_line_with_a_dismissed_items_link_shows_as_like_it()
    {
        Paste(Line("Send the Northgate pricing sheet", link: Recap));
        _svc.DismissProposal(_svc.PendingProposals().Single().Key);
        Assert.Equal(1, Paste(Line("Email the Northgate pricing sheet", link: Recap)).LikeDismissed);
        Assert.Equal("Send the Northgate pricing sheet", _svc.PendingProposals().Single().LikeSummary);
    }

    [Fact]
    public void A_like_task_on_a_kept_or_dismissed_items_link_is_never_hidden()
    {
        var kept = Line("Send the Q3 budget to finance", link: Recap);
        Paste(kept);
        var task = _svc.KeepProposal(_svc.PendingProposals().Single().Key);
        var again = Paste(kept, Line("Review the Q3 budget with finance", link: Recap));
        Assert.Equal((1, 1), (again.AlreadyInTask, again.LikeTasks));
        Assert.Equal(task.Id, _svc.PendingProposals().Single().MatchTaskId);
        _svc.DismissPendingProposals();

        Paste(Line("Approve vendor contract", link: Recap));
        _svc.DismissPendingProposals();
        var sign = Paste(Line("Sign vendor contract", link: Recap));
        Assert.Equal((0, 1), (sign.Dismissed, sign.LikeDismissed));
        Assert.Equal("Approve vendor contract", _svc.PendingProposals().Single().LikeSummary);
    }

    [Fact]
    public void A_kept_items_short_name_on_the_same_link_is_the_same_person()
    {
        Paste(Line("Send the Q3 budget to finance", from: "Avery Quinn", link: Recap));
        var task = _svc.KeepProposal(_svc.PendingProposals().Single().Key);
        Assert.NotNull(task.ContactId);
        Assert.Equal(1, Paste(Line("Send the Q3 budget to finance", from: "Avery", link: Recap)).AlreadyInTask);
        Assert.Equal(1, Paste(Line("Email finance the Q3 budget", from: "Avery", link: Recap)).LikeTasks);
    }

    [Fact]
    public void A_short_name_with_a_contact_of_its_own_is_still_the_same_person_on_the_same_link()
    {
        Paste(Line("Send the Q3 budget to finance", from: "Avery Quinn", link: Recap));
        var quinn = _svc.KeepProposal(_svc.PendingProposals().Single().Key);
        Paste(Line("Book the room", from: "Avery"));
        var avery = _svc.KeepProposal(_svc.PendingProposals().Single().Key);
        Assert.NotNull(avery.ContactId);
        Assert.NotEqual(quinn.ContactId, avery.ContactId);

        Assert.Equal(1, Paste(Line("Send the Q3 budget to finance", from: "Avery", link: Recap)).AlreadyInTask);
    }

    [Theory]
    [InlineData("Avery Quinn", "Avery Stone")]
    [InlineData("Avery Q.", "Avery S.")]
    [InlineData("Avery Quinn", "Avery S.")]
    public void Two_people_with_one_first_name_stay_apart_on_the_same_link(string one, string other)
    {
        Paste(Line("Send the Q3 budget to finance", from: one, link: Recap), Line("Book the room", from: other));
        foreach (var card in _svc.PendingProposals()) Assert.NotNull(_svc.KeepProposal(card.Key).ContactId);

        Assert.Equal(1, Paste(Line("Send the Q3 budget to finance", from: other, link: Recap)).New);
    }

    [Fact]
    public void Two_contacts_with_one_name_written_two_ways_are_the_same_person_on_the_same_link()
    {
        Paste(Line("Send the Q3 budget to finance", from: "Avery Quinn", link: Recap));
        var quinn = _svc.KeepProposal(_svc.PendingProposals().Single().Key);
        Paste(Line("Book the room", from: "Avery Q."));
        var q = _svc.KeepProposal(_svc.PendingProposals().Single().Key);
        Assert.NotEqual(quinn.ContactId, q.ContactId);

        Assert.Equal(1, Paste(Line("Send the Q3 budget to finance", from: "Avery Q.", link: Recap)).AlreadyInTask);
    }

    [Theory]
    [InlineData("Avery Q.", "Avery S.", 1, 0)]
    [InlineData("Avery Quinn", "Avery S.", 1, 0)]
    [InlineData("Avery Smith", "Avery S.", 0, 1)]
    [InlineData("Avery", "Avery S.", 0, 1)]
    public void An_initial_without_contacts_matches_only_a_word_starting_with_it_on_the_same_link(string one, string other, int @new, int joined)
    {
        Paste(Line("Send the Q3 budget to finance", from: one, link: Recap));
        var summary = Paste(Line("Email finance the Q3 budget", from: other, link: Recap));
        Assert.Equal((@new, joined), (summary.New, summary.Joined));
    }

    [Fact]
    public void An_old_waiting_card_is_not_taken_over_by_another_person()
    {
        var key = OldCard("Send the Q3 budget to finance", from: "Avery Quinn");
        var summary = Paste(Line("Send the Q3 budget to finance", from: "Avery Quinn", link: Recap),
            Line("Send the Q3 budget to finance", from: "Morgan Lee", link: Recap));
        Assert.Equal((1, 1), (summary.Waiting, summary.New));
        Assert.Equal("Avery Quinn", _svc.PendingProposals().Single(c => c.Key == key).Item!.From);
        Assert.Contains(_svc.PendingProposals(), c => c.Item!.From == "Morgan Lee");
    }

    [Theory]
    [InlineData("")]
    [InlineData("-")]
    [InlineData("none")]
    public void Two_missing_names_on_the_same_link_are_the_same_person(string from)
    {
        Paste(Line("Send the Q3 budget to finance", from: from, link: Recap));
        Assert.Equal(1, Paste(Line("Email finance the Q3 budget", from: "-", link: Recap)).Joined);
        _svc.DismissPendingProposals();
        Assert.Equal(1, Paste(Line("Forward the Q3 budget to finance", from: "-", link: Recap)).LikeDismissed);
        _svc.DismissPendingProposals();

        const string other = "https://teams.microsoft.com/l/message/19:abc/7";
        Paste(Line("Book the offsite venue", from: from, link: other));
        var task = _svc.KeepProposal(_svc.PendingProposals().Single().Key);
        Assert.Equal(1, Paste(Line("Reserve the offsite venue", from: "", link: other)).LikeTasks);
        Assert.Equal(task.Id, _svc.PendingProposals().Single().MatchTaskId);
    }

    [Theory]
    [InlineData("Send the Northgate pricing sheet")]
    [InlineData("Call Robin")] // one content word: too short for the shared-words test, the same text all the same
    public void Items_stored_under_the_link_alone_do_not_come_back(string what)
    {
        var line = Line(what, from: "Bo", link: Recap);
        var key = OldCard(what, from: "Bo");
        Assert.Equal(1, Paste(line).Waiting);
        Assert.Equal(key, Assert.Single(_svc.PendingProposals()).Key);

        _svc.DismissProposal(key);
        Assert.Equal((0, 1), (Paste(line).New, Paste(line).Dismissed));

        key = OldCard(what, from: "Bo");
        var task = _svc.KeepProposal(key);
        Assert.Equal((0, 1), (Paste(line).New, Paste(line).AlreadyInTask));
        _clock.Advance(TimeSpan.FromDays(61)); // the proposal is purged, the task stays
        Assert.Equal((0, 1), (Paste(line).New, Paste(line).AlreadyInTask));
        Assert.Equal([key], _svc.Get(task.Id)!.SourceIds);
        Assert.Equal(1, Paste(Line("Book the offsite venue", link: Recap)).New);
    }

    [Fact]
    public void A_line_an_old_card_absorbed_by_its_link_does_not_come_back()
    {
        const string other = "https://teams.microsoft.com/l/message/19:abc/7";
        var key = OldCard("Send the Q3 deck to finance", from: "Sam Rivers", link: other,
            alsoSaid: ["Review the Q3 deck slides"], absorbed: [CopilotKeys.Prefix + LinkCheck.Normalise(Recap)]);
        _svc.KeepProposal(key);
        var again = Paste(Line("Review the Q3 deck slides", from: "Sam Hale", link: Recap));
        Assert.Equal((0, 1), (again.New, again.AlreadyInTask));
    }

    // ---- Lines that join a card ----

    [Fact]
    public void A_joined_line_keeps_its_own_person_and_due_date()
    {
        Paste(Line("Send the Q3 deck to finance", due: "2025-12-12"),
            Line("Review the Q3 deck slides", from: "Avery", due: "2025-12-19"),
            Line("Share the Q3 deck slides", due: "Friday"));
        var card = Assert.Single(_svc.PendingProposals());
        Assert.Equal(["Review the Q3 deck slides (from Avery, due Fri 19 Dec)", "Share the Q3 deck slides (Copilot said due: Friday)"], card.AlsoSaid);
        Assert.Equal(new DateOnly(2025, 12, 12), card.Item!.Due);

        var task = _svc.KeepProposal(card.Key);
        Assert.Contains(_svc.History(task.Id), e => e.Text?.Contains("(from Avery, due Fri 19 Dec)") == true);
    }

    [Fact]
    public void The_same_words_with_another_due_date_are_said_too_and_only_once()
    {
        var card = Line("Send the Q3 deck to finance", due: "2025-12-12");
        var later = Line("Send the Q3 deck to finance", due: "2025-12-19", asked: "none");
        Paste(card);
        Paste(later);
        Paste(card, "chatter"); // the card's own line refreshes it
        Paste(later); // an absorbed line again
        Assert.Equal(["Send the Q3 deck to finance (due Fri 19 Dec)"], Assert.Single(_svc.PendingProposals()).AlsoSaid);

        Paste(Line("Send the Q3 deck to finance", due: "2025-12-22", asked: "none")); // it moved
        Assert.Equal("Send the Q3 deck to finance (due Mon 22 Dec)", _svc.PendingProposals().Single().AlsoSaid[^1]);
    }

    [Fact]
    public void A_joined_line_with_an_earlier_due_date_moves_the_card_to_it()
    {
        Paste(Line("Send the Q3 deck to finance", due: "2025-12-19"), Line("Share the Q3 deck with finance", due: "2025-12-12"));
        var card = Assert.Single(_svc.PendingProposals());
        Assert.Equal(new DateOnly(2025, 12, 12), card.Item!.Due);
        Assert.Equal(["Share the Q3 deck with finance (due Fri 12 Dec)"], card.AlsoSaid);
    }

    [Fact]
    public void A_date_from_a_joined_line_keeps_what_copilot_said_instead()
    {
        Paste(Line("Send the Q3 deck to finance", due: "Friday"), Line("Share the Q3 deck with finance", due: "2025-12-19"));
        var card = Assert.Single(_svc.PendingProposals()).Item!;
        Assert.Equal((new DateOnly(2025, 12, 19), "Friday"), (card.Due, card.DueText));
    }

    [Theory]
    [InlineData("Friday", "2025-12-19")]
    [InlineData("by Thurs", "2025-12-18")]
    [InlineData("Tues", "2025-12-16")]
    public void A_date_from_a_joined_line_keeps_copilots_weekday(string said, string date)
    {
        Paste(Line("Send the Q3 deck to finance", due: said), Line("Share the Q3 deck with finance", due: date));
        Assert.Equal(said, Assert.Single(_svc.PendingProposals()).Item!.DueText);
    }

    [Fact]
    public void The_cards_own_line_again_can_move_its_due_date_later()
    {
        Paste(Line("Send the Q3 deck to finance", due: "2025-12-12"));
        Paste(Line("Send the Q3 deck to finance", due: "2025-12-19"));
        Assert.Equal(new DateOnly(2025, 12, 19), Assert.Single(_svc.PendingProposals()).Item!.Due);
        Paste(Line("Send the Q3 deck to finance", due: "Friday"));
        Assert.Equal((null, "Friday"), (_svc.PendingProposals().Single().Item!.Due, _svc.PendingProposals().Single().Item!.DueText));
    }

    [Fact]
    public void What_copilot_said_instead_of_a_date_goes_when_it_does_not_fit_the_date()
    {
        Paste(Line("Send the Q3 deck to finance", due: "Friday"), Line("Share the Q3 deck with finance", due: "2025-12-22"));
        var card = Assert.Single(_svc.PendingProposals()).Item!;
        Assert.Equal((new DateOnly(2025, 12, 22), null), (card.Due, card.DueText));
    }

    [Fact]
    public void The_cards_own_line_again_keeps_what_joined_lines_gave()
    {
        var own = Line("Send the Q3 deck to finance");
        Paste(own, Line("Share the Q3 deck with finance", due: "2025-12-19", link: Recap));
        Paste(own, "chatter");
        var card = Assert.Single(_svc.PendingProposals()).Item!;
        Assert.Equal((new DateOnly(2025, 12, 19), Recap), (card.Due, card.Link));
    }

    [Fact]
    public void A_joined_line_with_another_link_keeps_it()
    {
        const string other = "https://teams.microsoft.com/l/message/19:abc/7";
        Paste(Line("Send the Q3 deck to finance", link: Recap), Line("Share the Q3 deck with finance", link: other));
        var card = Assert.Single(_svc.PendingProposals());
        Assert.Equal(Recap, card.Item!.Link);
        Assert.Equal([$"Share the Q3 deck with finance (link {other})"], card.AlsoSaid);

        var task = _svc.KeepProposal(card.Key);
        Assert.Contains(_svc.History(task.Id), e => e.Text?.Contains(other) == true);
    }

    [Theory]
    [InlineData("Avery Quinn", "Avery Stone", 2)] // one shared first name
    [InlineData("Avery Quinn", "Avery Li", 2)]
    [InlineData("Avery Quinn", "Avery", 1)]
    [InlineData("Avery Quinn", "Quinn, Avery", 1)]
    [InlineData("Avery Quinn", "Avery Jane Quinn", 1)]
    [InlineData("Avery Quinn", "Avery Q.", 1)] // an initial stands for a word starting with it
    [InlineData("Avery Smith", "Avery S.", 1)]
    [InlineData("Avery Quinn", "Avery S.", 2)]
    [InlineData("Avery Q.", "Avery S.", 2)]
    [InlineData("Avery Quinn", "A. Quinn", 1)]
    [InlineData("Avery Quinn", "A. Stone", 2)] // nothing but an initial in common
    [InlineData("Avery Quinn", "Stone, Avery Q.", 2)] // a word of the shorter name never stands for an initial
    [InlineData("Avery Dekker", "Avery van D.", 2)]
    [InlineData("Avery Q.", "Avery Jane Quinn", 1)]
    [InlineData("Avery A.", "Avery Jane Quinn", 2)] // one word stands for one part only
    [InlineData("Avery S.", "Sam Avery Quinn", 2)] // in order
    [InlineData("Quinn, Avery J.", "Avery Jane Quinn", 1)]
    [InlineData("Quinn Avery", "Avery Jane Quinn", 1)] // surname first, no comma
    [InlineData("Avery Jane Quinn", "Quinn Avery", 1)]
    [InlineData("Quinn A.", "Avery Jane Quinn", 2)] // turned round only with whole words
    [InlineData("Li Wu", "Wu Li", 1)]
    public void Two_full_names_join_only_when_the_shorter_one_matches_whole(string first, string second, int cards)
    {
        Paste(Line("Send the Q3 deck to finance", from: first), Line("Send finance the Q3 deck", from: second));
        Assert.Equal(cards, _svc.PendingProposals().Count);
    }

    [Fact]
    public void A_name_word_does_not_match_when_one_side_has_a_contact()
    {
        MailTask("Review the Northgate pricing proposal"); // from Sam Rivers, a contact
        Assert.Equal((1, 0), (Paste(Line("Review pricing proposal for Northgate", from: "Sam")) is var s ? s.New : 0, s.LikeTasks));
    }

    [Fact]
    public void Keep_from_eight_column_line_saves_requester_address_and_links_contact_with_email_key()
    {
        Paste("TASK | 2025-12-12 | Priya Nair | priya.nair@acme.example | teams | 2025-12-08 | Send the Q1 forecast | none");
        var card = Assert.Single(_svc.PendingProposals());
        Assert.Equal("priya.nair@acme.example", card.Item!.FromAddress);

        var task = _svc.KeepProposal(card.Key);

        Assert.Equal("Priya Nair", task.Requester);
        Assert.Equal("priya.nair@acme.example", task.RequesterAddress);
        Assert.NotNull(task.ContactId);
        var contacts = new ContactStore(_store);
        var contact = contacts.Get(task.ContactId!.Value);
        Assert.NotNull(contact);
        Assert.Equal("Priya Nair", contact.DisplayName);
        var keys = contacts.Keys(contact.Id);
        Assert.Contains(keys, k => k.Kind == ContactKeyKind.Address && k.Value == "priya.nair@acme.example");
        Assert.Equal("Acme", ContactDomainCompany.FromAddress(task.RequesterAddress));
    }

    [Fact]
    public void Keep_from_eight_column_line_with_dash_email_leaves_requester_address_null()
    {
        Paste("TASK | none | Priya Nair | - | meeting | 2025-12-08 | Share the meeting notes | none");
        var task = _svc.KeepProposal(_svc.PendingProposals().Single().Key);

        Assert.Equal("Priya Nair", task.Requester);
        Assert.Null(task.RequesterAddress);
        Assert.NotNull(task.ContactId);
        Assert.DoesNotContain(new ContactStore(_store).Keys(task.ContactId!.Value), k => k.Kind == ContactKeyKind.Address);
    }

    [Fact]
    public void Keep_from_eight_column_line_enriches_existing_name_only_contact_with_email_key()
    {
        Paste(Line("First ask without email", from: "Priya Nair"));
        var first = _svc.KeepProposal(_svc.PendingProposals().Single().Key);
        Assert.Null(first.RequesterAddress);

        Paste("TASK | none | Priya Nair | priya.nair@acme.example | teams | 2025-12-09 | Second ask with email | none");
        var second = _svc.KeepProposal(_svc.PendingProposals().Single().Key);

        Assert.Equal(first.ContactId, second.ContactId);
        Assert.Equal("priya.nair@acme.example", second.RequesterAddress);
        Assert.Contains(new ContactStore(_store).Keys(second.ContactId!.Value),
            k => k.Kind == ContactKeyKind.Address && k.Value == "priya.nair@acme.example");
    }
}
