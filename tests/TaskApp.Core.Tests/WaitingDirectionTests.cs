using TaskApp.Core;

namespace TaskApp.Core.Tests;

/// <summary>
/// Every "these are the owner's tasks" caller, with a task waiting on someone else in the store (docs/SENT-ITEMS.md,
/// "F7: waiting on others", the caller table; Sent Items PR S7a). Nothing makes waiting tasks yet, so they are saved
/// directly.
/// </summary>
public sealed class WaitingDirectionTests : IDisposable
{
    private static readonly CoreOptions Owned = new()
    {
        OwnerName = "Alex Rivera", OwnerAddresses = ["alex.rivera@example.test"],
    };

    private readonly TaskStore _store = TaskStore.InMemory();
    private readonly FakeClock _clock = new(Fx.Wed10am);
    private readonly ContactStore _contacts;
    private readonly TaskService _svc;

    public WaitingDirectionTests()
    {
        _contacts = new ContactStore(_store);
        _svc = new TaskService(_store, Owned, _clock);
        _svc.StartContacts();
    }

    public void Dispose() => _store.Dispose();

    private TaskItem Save(TaskItem t)
    {
        _store.Save(t);
        return t;
    }

    private static TaskItem Waiting(TaskItem t) => t with { Direction = TaskDirection.Waiting };

    /// <summary>One owed and one waiting task in <paramref name="state"/>, the waiting one first.</summary>
    private (TaskItem Owed, TaskItem Waiting) Pair(TaskState state, Func<TaskItem, TaskItem>? with = null)
    {
        with ??= t => t;
        var waiting = Save(with(Waiting(Fx.Task("Waiting on the vendor quote", state: state))));
        var owed = Save(with(Fx.Task("Review the budget", state: state)));
        return (owed, waiting);
    }

    /// <summary>A task made from mail by <paramref name="from"/>, so it has a contact with keys.</summary>
    private TaskItem Mail(string from, string address, string? conversation = null)
    {
        _clock.Advance(TimeSpan.FromMinutes(1));
        var m = Fx.Msg(from: from, at: _clock.GetUtcNow(), conversation: conversation) with { FromAddress = address };
        return _svc.Ingest(m, Fx.Ask(m)).Task!;
    }

    private TaskItem MakeWaiting(TaskItem t) => Save(Waiting(_store.Get(t.Id)!));

    // ---- TaskStore ----

    [Fact]
    public void Store_lists_take_a_direction_and_null_is_both()
    {
        var (owed, waiting) = Pair(TaskState.Active, t => t with { ConversationId = "c1" });

        Assert.Equal([owed.Id], _store.ListByState(TaskDirection.Owed, TaskState.Active).Select(t => t.Id));
        Assert.Equal([waiting.Id], _store.ListByState(TaskDirection.Waiting, TaskState.Active).Select(t => t.Id));
        Assert.Equal(2, _store.ListByState(direction: null, TaskState.Active).Count);
        Assert.Empty(_store.ListByState(TaskDirection.Waiting, TaskState.New));
        Assert.Equal([owed.Id], _store.All(TaskDirection.Owed).Select(t => t.Id));
        Assert.Equal([waiting.Id], _store.All(TaskDirection.Waiting).Select(t => t.Id));
        Assert.Equal(2, _store.All(direction: null).Count);
        Assert.Equal(2, _store.FindByConversation("c1", direction: null).Count);
        Assert.Equal([waiting.Id], _store.FindByConversation("c1", TaskDirection.Waiting).Select(t => t.Id));
    }

    // ---- TaskService lists ----

    [Fact]
    public void Ranked_lists_and_end_of_day_leave_waiting_tasks_out()
    {
        var contact = Mail("Sam Lee", "sam.lee@contoso.example");
        var waiting = MakeWaiting(Mail("Sam Lee", "sam.lee@contoso.example"));
        _svc.Keep(contact.Id);
        _svc.Keep(waiting.Id);
        var id = _store.Get(contact.Id)!.ContactId!.Value;

        Assert.Equal([contact.Id], _svc.RankActive().Select(r => r.Item.Id));
        Assert.Equal([contact.Id], _svc.RankActive(id).Select(r => r.Item.Id));
        Assert.Equal([contact.Id], _svc.EndOfDay().Select(r => r.Item.Id));
    }

    [Fact]
    public void Triage_morning_and_done_today_leave_waiting_tasks_out()
    {
        var (newOwed, _) = Pair(TaskState.New);
        Assert.Equal([newOwed.Id], _svc.TriageQueue().Select(t => t.Id));

        var (doneOwed, _) = Pair(TaskState.Done, t => t with { ClosedAt = Fx.Wed10am });
        Assert.Equal([doneOwed.Id], _svc.DoneToday().Select(t => t.Id));

        var (active, _) = Pair(TaskState.Active);
        var moved = _svc.CarryOverToTomorrow();
        Assert.Equal([active.Id], moved.Select(t => t.Id));
        var morning = _store.Get(active.Id)!.SnoozedUntil;
        Save(Waiting(Fx.Task("Waiting until the morning", state: TaskState.Snoozed)) with
            { SnoozedUntil = morning, CarriedOverTo = morning });
        Assert.Equal([active.Id], _svc.WaitingForMorning().Select(t => t.Id));
        Assert.Equal([active.Id], _svc.CarriedOverToMorning().Select(t => t.Id));
        Assert.Equal(1, _svc.UndoCarryOver(moved));
        Assert.Equal(2, _store.ListByState(direction: null, TaskState.Active).Count);
        Assert.Single(_store.ListByState(TaskDirection.Waiting, TaskState.Snoozed));
    }

    [Fact]
    public void A_snoozed_waiting_task_wakes_like_any_other()
    {
        var (_, waiting) = Pair(TaskState.Snoozed, t => t with { SnoozedUntil = Fx.Wed10am.AddHours(1) });
        Assert.Equal(Fx.Wed10am.AddHours(1), _svc.NextSnoozeWake());
        _clock.Advance(TimeSpan.FromHours(2));

        Assert.Equal(2, _svc.WakeSnoozed());
        Assert.Equal(TaskState.Active, _store.Get(waiting.Id)!.State);
    }

    [Fact]
    public void Contacts_count_open_tasks_and_waiting_on_them_apart()
    {
        var owed = Mail("Sam Lee", "sam.lee@contoso.example");
        var waiting = MakeWaiting(Mail("Sam Lee", "sam.lee@contoso.example"));
        var onlyWaiting = MakeWaiting(Mail("Jo Park", "jo.park@contoso.example"));
        foreach (var t in new[] { owed, waiting, onlyWaiting }) _svc.Keep(t.Id);

        var counts = _svc.ActiveTasksByContact().ToDictionary(c => c.Contact.DisplayName, c => (c.Active, c.Waiting));

        Assert.Equal((1, 1), counts["Sam Lee"]);
        Assert.Equal((0, 1), counts["Jo Park"]);
    }

    [Fact]
    public void The_weekly_review_counts_owed_tasks_only_and_export_has_both()
    {
        var owed = Mail("Sam Lee", "sam.lee@contoso.example");
        var waiting = MakeWaiting(Mail("Sam Lee", "sam.lee@contoso.example"));
        _svc.Keep(owed.Id);
        _svc.Keep(waiting.Id);

        var (doneOwed, doneWaiting) = Pair(TaskState.Done, t => t with { ClosedAt = Fx.Wed10am });
        Save(_store.Get(doneWaiting.Id)! with { AskedAt = Fx.Wed10am.AddDays(-30) }); // the oldest time, if it counted

        var review = _svc.Review();
        Assert.Equal(1, Assert.Single(review.Owed).Open);
        Assert.Equal([doneOwed.Id], review.Done.Select(t => t.Id));
        Assert.Equal(Fx.Wed10am, _store.OldestTaskTime());
        Assert.Equal(4, _svc.AllTasks().Count);
    }

    // ---- Ingest ----

    [Fact]
    public void Incoming_mail_never_merges_into_a_waiting_task_on_its_thread()
    {
        var waiting = MakeWaiting(Mail("Sam Lee", "sam.lee@contoso.example", conversation: "thread-1"));

        var reply = Mail("Sam Lee", "sam.lee@contoso.example", conversation: "thread-1");

        Assert.NotEqual(waiting.Id, reply.Id);
        Assert.Equal(TaskDirection.Owed, reply.Direction);
        Assert.Equal(waiting.SourceIds, _store.Get(waiting.Id)!.SourceIds);
    }

    [Fact]
    public void A_closed_or_not_mine_waiting_task_on_the_thread_neither_takes_nor_blocks_incoming_mail()
    {
        var notMine = MakeWaiting(Mail("Sam Lee", "sam.lee@contoso.example", conversation: "thread-1"));
        Save(_store.Get(notMine.Id)! with { State = TaskState.Dropped, NotMine = true, ClosedAt = Fx.Wed10am });
        var asked = Mail("Sam Lee", "sam.lee@contoso.example", conversation: "thread-1");
        Assert.NotEqual(notMine.Id, asked.Id); // not blocked as "not mine"

        // Closed after the next mail was sent: an owed task would take it as part of what was closed.
        var closed = MakeWaiting(Mail("Jo Park", "jo.park@contoso.example", conversation: "thread-2"));
        Save(_store.Get(closed.Id)! with { State = TaskState.Done, ClosedAt = Fx.Wed10am.AddDays(1) });
        var late = Mail("Jo Park", "jo.park@contoso.example", conversation: "thread-2");
        Assert.NotEqual(closed.Id, late.Id);
        Assert.Equal(closed.SourceIds, _store.Get(closed.Id)!.SourceIds);
    }

    [Fact]
    public void Undo_puts_back_the_chase_and_keeps_a_newer_answer()
    {
        var before = MakeWaiting(Mail("Sam Lee", "sam.lee@contoso.example")) with
            { ChaseAt = Fx.Wed10am.AddDays(2), Chases = 1 };
        Save(before);
        var answered = Fx.Wed10am.AddHours(3);
        Save(_store.Get(before.Id)! with { ChaseAt = Fx.Wed10am.AddDays(5), Chases = 2, AnsweredAt = answered });

        var back = _svc.Restore(before);

        Assert.Equal((Fx.Wed10am.AddDays(2), 1, answered), (back.ChaseAt!.Value, back.Chases, back.AnsweredAt!.Value));
        Assert.Equal((back.ChaseAt, back.Chases, back.AnsweredAt), (_store.Get(before.Id)!.ChaseAt,
            _store.Get(before.Id)!.Chases, _store.Get(before.Id)!.AnsweredAt));
    }

    // ---- Raw SQL: memory, resolver backfill ----

    [Fact]
    public void Effort_facts_and_the_reflect_pass_read_owed_tasks_only()
    {
        var memory = new MemoryStore(_store, _clock);
        for (var i = 0; i < 3; i++)
            Save(Waiting(Fx.Task("Approve access", effort: Effort.Quick, state: TaskState.Done)) with { ModelEffort = Effort.Large });
        memory.Refresh();
        Assert.Empty(memory.All());
        Assert.Empty(memory.SelectActed());

        var owed = Save(Fx.Task("Approve access", state: TaskState.Done));
        Assert.Equal([owed.Id], memory.SelectActed().Select(t => t.TaskId));
    }

    [Fact]
    public void The_contact_backfill_links_owed_tasks_only()
    {
        using var store = TaskStore.InMemory();
        var owed = Fx.Task(requester: "Marcus Webb");
        var waiting = Waiting(Fx.Task(requester: "Lena Fischer"));
        store.Save(owed);
        store.Save(waiting);

        new TaskService(store, new CoreOptions(), _clock).StartContacts();

        Assert.NotNull(store.Get(owed.Id)!.ContactId);
        Assert.Null(store.Get(waiting.Id)!.ContactId);
        Assert.Equal(["Marcus Webb"], new ContactStore(store).All().Select(c => c.DisplayName));
    }

    // ---- ContactEditor: both directions ----

    [Fact]
    public void Merge_and_its_undo_move_waiting_tasks_too()
    {
        var edit = new ContactEditor(_store, _clock);
        var keep = _store.Get(Mail("Sam Lee", "sam.lee@contoso.example").Id)!.ContactId!.Value;
        var waiting = MakeWaiting(Mail("Lee, Sam (Sales)", "sales@contoso.example"));
        var folded = waiting.ContactId!.Value;

        var undo = edit.Merge(keep, folded);
        Assert.Equal(keep, _store.Get(waiting.Id)!.ContactId);

        Assert.True(edit.Undo(undo));
        Assert.Equal(folded, _store.Get(waiting.Id)!.ContactId);
        Assert.Equal(TaskDirection.Waiting, _store.Get(waiting.Id)!.Direction);
    }

    [Fact]
    public void Split_moves_waiting_tasks_with_their_key_and_delete_unlinks_them()
    {
        var edit = new ContactEditor(_store, _clock);
        var work = Mail("Sam Lee", "sam.lee@contoso.example");
        var id = _store.Get(work.Id)!.ContactId!.Value;
        edit.AddKey(id, ContactKeyKind.Address, "sam@fabrikam.example");
        var waiting = MakeWaiting(Mail("Sam Lee", "sam@fabrikam.example"));
        Assert.Equal(id, waiting.ContactId);

        var made = edit.Split(id, [(ContactKeyKind.Address, "sam@fabrikam.example")]);
        Assert.Equal(made, _store.Get(waiting.Id)!.ContactId);

        Assert.True(edit.Delete(made));
        Assert.Null(_store.Get(waiting.Id)!.ContactId);
        Assert.Equal(("Sam Lee", TaskDirection.Waiting), (_store.Get(waiting.Id)!.Requester, _store.Get(waiting.Id)!.Direction));
    }
}
