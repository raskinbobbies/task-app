namespace TaskApp.Core.Tests;

/// <summary>Selection, the undo sweep, storing and the pass over a fake reflect call (docs/CONTACTS-PROFILE.md, "Learning: the reflect pass").</summary>
public sealed class ReflectPassTests : IDisposable
{
    private static readonly string[] Topics = ["pricing proposals", "vendor audits", "contract renewals"];
    private readonly TaskStore _store = TaskStore.InMemory();
    private readonly FakeClock _clock = new(Fx.Wed10am.AddDays(1));
    private readonly List<string> _log = [];
    private readonly MemoryStore _memory;
    private readonly ContactStore _contacts;
    private readonly Contact _lena, _marcus, _priya, _dana;

    public ReflectPassTests()
    {
        _memory = new MemoryStore(_store, _clock, _log.Add);
        _contacts = new ContactStore(_store);
        _lena = Person("Lena Fischer");
        _marcus = Person("Marcus Webb");
        _priya = Person("Priya Nair");
        _dana = Person("Dana Cole");
    }

    public void Dispose() => _store.Dispose();

    private Contact Person(string name)
    {
        var c = new Contact { Id = Guid.NewGuid(), DisplayName = name, CreatedAt = Fx.Wed10am, UpdatedAt = Fx.Wed10am };
        _contacts.Add(c);
        return c;
    }

    private DateTimeOffset At(int minutes) => Fx.Wed10am.AddMinutes(minutes);

    private TaskItem Act(string summary, Contact? who, int minutes, TaskState state = TaskState.Done, Effort? model = null,
        int snoozes = 0, bool notMine = false, int askedDaysAgo = 0)
    {
        var task = Fx.Task(summary, state: state, touched: At(minutes), asked: Fx.Wed10am.AddDays(-askedDaysAgo))
            with { ContactId = who?.Id, ModelEffort = model, OwnerSnoozes = snoozes, NotMine = notMine };
        _store.Save(task);
        return task;
    }

    /// <summary>A task asked a month ago, so the contact has earlier history.</summary>
    private void History(params Contact[] who) { foreach (var c in who) Act("Older request", c, -60 * 24 * 30, TaskState.Active, askedDaysAgo: 30); }

    /// <summary><paramref name="count"/> done tasks, 8 to a topic, alternating between Lena and Marcus.</summary>
    private List<TaskItem> Seed(int count) => Enumerable.Range(0, count)
        .Select(i => Act($"{Topics[i / 8 % Topics.Length]} for Northgate {i}", i % 2 == 0 ? _lena : _marcus, i)).ToList();

    private ReflectCall Fake(Action<IReadOnlyList<ReflectTask>>? onCall = null, Func<IReadOnlyList<ReflectTask>, ReflectCandidate[]>? candidates = null) =>
        (batch, _, isDeleted, names, ct) =>
        {
            onCall?.Invoke(batch);
            ct.ThrowIfCancellationRequested();
            var found = candidates?.Invoke(batch) ?? [new ReflectCandidate(MemoryKind.Work, TopicOf(batch), null, null, Enumerable.Range(1, batch.Count).ToList())];
            return Task.FromResult(ReflectCheck.Run(batch, found, isDeleted, names));
        };

    private static string TopicOf(IReadOnlyList<ReflectTask> batch) => Topics.First(t => batch[0].Summary.StartsWith(t, StringComparison.Ordinal));

    private ReflectPass Pass(ReflectCall call, Func<string?>? hold = null) => new(_memory, call, hold, _log.Add);

    private IEnumerable<string> Topic() => _memory.List().Select(e => e.Note.Fields.Topic!);

    // ---- selection ----

    [Fact]
    public void Selects_done_not_mine_and_corrected_tasks_oldest_first_and_skips_plain_dropped()
    {
        var done = Act("Draft pricing proposals", _lena, 5);
        Act("Holiday rota request", _marcus, 4, TaskState.Dropped);
        var droppedCorrected = Act("Dropped after effort fix", _marcus, 4, TaskState.Dropped, model: Effort.Large);
        var notMine = Act("Cover the rota", _priya, 3, TaskState.Dropped, notMine: true);
        var corrected = Act("Review vendor audit", _lena, 2, TaskState.Active, model: Effort.Quick);
        Act("Still open", _lena, 1, TaskState.Active);
        Act("Waiting", _lena, 1, TaskState.Snoozed);

        var picked = _memory.SelectActed();

        Assert.Equal([corrected.Id, notMine.Id, droppedCorrected.Id, done.Id], picked.Select(t => t.TaskId));
        Assert.Equal([null, MemoryAction.NotMine, MemoryAction.Dropped, MemoryAction.Done], picked.Select(t => t.State));
        Assert.Equal(["Lena Fischer", "Marcus Webb", "Priya Nair"], picked.Select(t => t.ContactName).OfType<string>().Distinct().Order());
    }

    [Fact]
    public async Task Dismiss_drop_does_not_feed_not_mine_memory_while_not_mine_does()
    {
        History(_lena, _marcus);
        Act("Holiday rota for March", _lena, 1, TaskState.Dropped, notMine: false);
        Act("Holiday rota for April", _marcus, 2, TaskState.Dropped, notMine: false);

        await Pass(Fake(candidates: _ => [new ReflectCandidate(MemoryKind.NotMine, "holiday rota", null, null, [1, 2])])).RunAsync(default);
        Assert.Empty(_memory.All());

        Act("Holiday rota for May", _lena, 3, TaskState.Dropped, notMine: true);
        Act("Holiday rota for June", _marcus, 4, TaskState.Dropped, notMine: true);

        await Pass(Fake(candidates: _ => [new ReflectCandidate(MemoryKind.NotMine, "holiday rota", null, null, [1, 2])])).RunAsync(default);
        var learned = Assert.Single(_memory.All());
        Assert.Equal((MemoryKind.NotMine, "holiday rota"), (learned.Note.Fields.Kind, learned.Note.Fields.Topic));
        Assert.All(learned.Evidence, e => Assert.Equal(MemoryAction.NotMine, e.Action));
    }

    [Fact]
    public void A_task_snoozed_three_times_is_not_selected_for_that_alone()
    {
        Act("Snoozed again and again", _lena, 1, TaskState.Snoozed, snoozes: 3);
        Act("Snoozed then done", _lena, 2, snoozes: 4);

        Assert.Equal(["Snoozed then done"], _memory.SelectActed().Select(t => t.Summary));
    }

    [Fact]
    public void Tasks_at_or_before_the_watermark_and_the_last_reset_are_not_selected()
    {
        Seed(4);
        _memory.RecordRun(At(1), 2);
        Assert.Equal([2, 3], _memory.SelectActed().Select(t => (int)(t.At - Fx.Wed10am).TotalMinutes));

        _memory.Reset();
        Assert.Empty(_memory.SelectActed());
        Act("After the reset", _lena, 60 * 48);
        Assert.Single(_memory.SelectActed());
    }

    [Fact]
    public void Evidence_of_a_code_note_does_not_hide_a_corrected_task_but_a_learned_notes_does()
    {
        var tasks = Enumerable.Range(0, 3).Select(i => Act($"Check access request {i}", _lena, i, TaskState.Active, Effort.Medium)).ToList();
        _memory.Refresh(); // an effort fact for "access", with evidence on all three
        Assert.Contains(_memory.All(), e => e.Note.Fields.Kind == MemoryKind.EffortFact);
        Assert.Equal(3, _memory.SelectActed().Count);

        _memory.Add(new NoteFields(MemoryKind.Work, "access requests"), MemoryOrigin.Model,
            [new(tasks[0].Id, MemoryAction.Effort, tasks[0].LastTouchedAt)]);
        Assert.Equal([tasks[1].Id, tasks[2].Id], _memory.SelectActed().Select(t => t.TaskId));
    }

    // ---- undo sweep ----

    [Fact]
    public async Task Undoing_an_action_removes_its_evidence_and_forgets_a_note_left_with_none()
    {
        var tasks = Seed(8);
        await Pass(Fake()).RunAsync(default);
        var id = Assert.Single(_memory.All()).Note.Id;

        _store.Save(tasks[0] with { State = TaskState.Active }); // Done undone
        Assert.Equal(1, _memory.SweepUndone());
        Assert.Equal(7, _memory.Get(id) is null ? 0 : _memory.All().Single().Evidence.Count);

        foreach (var t in tasks.Skip(1)) _store.Save(t with { State = TaskState.Active });
        Assert.Equal(7, _memory.SweepUndone());
        Assert.Null(_memory.Get(id));
    }

    [Fact]
    public void A_reset_effort_loses_its_evidence_and_a_task_marked_done_again_keeps_it()
    {
        var corrected = Act("Check access", _lena, 1, TaskState.Active, Effort.Medium);
        var done = Act("Pricing proposals", _lena, 2);
        _memory.Add(new NoteFields(MemoryKind.Work, "pricing"), MemoryOrigin.Model,
            [new(corrected.Id, MemoryAction.Effort, At(1)), new(done.Id, MemoryAction.Done, At(2))]);

        _store.Save(corrected with { ModelEffort = null });
        _store.Save(done with { State = TaskState.Active });
        _store.Save(done with { State = TaskState.Done });

        Assert.Equal(1, _memory.SweepUndone());
        Assert.Equal([MemoryAction.Done], _memory.All().Single().Evidence.Select(e => e.Action));
    }

    // ---- the pass ----

    [Fact]
    public async Task A_pass_stores_notes_per_batch_and_moves_the_watermark_and_last_run()
    {
        History(_lena, _marcus);
        var tasks = Seed(16);

        var result = await Pass(Fake()).RunAsync(default);

        Assert.Equal((2, 16, 2, 0, (string?)null), (result.Batches, result.Tasks, result.Added, result.Merged, result.Stopped));
        Assert.Equal(["pricing proposals", "vendor audits"], Topic().Order());
        var state = _memory.State();
        Assert.Equal(tasks[^1].LastTouchedAt, state.Watermark);
        Assert.Equal((_clock.GetUtcNow(), 16), (state.LastRunAt, state.LastRunTasks));
        Assert.All(_memory.All(), e => Assert.False(e.Note.Pinned));
        Assert.Empty(_memory.SelectActed());
    }

    [Fact]
    public async Task A_pass_takes_three_batches_and_a_single_task_left_waits_for_the_next()
    {
        var tasks = Seed(30);
        var batches = new List<int>();

        await Pass(Fake(b => batches.Add(b.Count))).RunAsync(default);
        Assert.Equal([8, 8, 8], batches);
        Assert.Equal(tasks[23].LastTouchedAt, _memory.State().Watermark);

        batches.Clear();
        _memory.RecordRun(tasks[28].LastTouchedAt, 0); // 29th done, 30th waits alone
        await Pass(Fake(b => batches.Add(b.Count))).RunAsync(default);
        Assert.Empty(batches);
        Assert.Equal(tasks[28].LastTouchedAt, _memory.State().Watermark);
    }

    [Fact]
    public async Task Cancelling_mid_pass_keeps_the_stored_batches_and_the_watermark_past_only_those()
    {
        var tasks = Seed(24);
        using var cts = new CancellationTokenSource();
        var calls = 0;
        var pass = Pass(Fake(_ => { if (++calls == 2) cts.Cancel(); }));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pass.RunAsync(cts.Token));

        Assert.Equal(tasks[7].LastTouchedAt, _memory.State().Watermark);
        Assert.Equal(16, _memory.SelectActed().Count);
        Assert.Single(_memory.All());
    }

    [Fact]
    public async Task Pause_is_honoured_before_each_batch()
    {
        Seed(24);
        var pass = Pass(Fake(_ => _memory.SetPaused(true)));

        var result = await pass.RunAsync(default);

        Assert.Equal((1, "paused"), (result.Batches, result.Stopped));
        Assert.Equal(0, (await Pass(Fake(_ => throw new InvalidOperationException("called"))).RunAsync(default)).Batches);
    }

    [Fact]
    public async Task A_hold_such_as_mail_waiting_stops_the_pass_before_the_batch()
    {
        var tasks = Seed(24);
        var asks = 0;

        var result = await Pass(Fake(), () => ++asks > 1 ? "mail waiting" : null).RunAsync(default);

        Assert.Equal((1, "mail waiting"), (result.Batches, result.Stopped));
        Assert.Equal(tasks[7].LastTouchedAt, _memory.State().Watermark);
    }

    [Fact]
    public async Task A_reset_during_a_call_stores_nothing_from_that_batch()
    {
        Seed(16);

        var result = await Pass(Fake(_ => _memory.Reset())).RunAsync(default);

        Assert.Equal((0, "reset"), (result.Batches, result.Stopped));
        Assert.Empty(_memory.All());
        Assert.Equal(_memory.State().ResetAt, _memory.State().Watermark);
    }

    [Fact]
    public async Task Contact_names_reach_the_check_even_for_a_contact_outside_the_batch()
    {
        Seed(8);
        ReflectResult? seen = null;
        var call = new ReflectCall((batch, notes, isDeleted, names, ct) =>
        {
            var result = ReflectCheck.Run(batch, [new ReflectCandidate(MemoryKind.Work, "pricing proposals Priya Nair", null, null, [1, 2])], isDeleted, names);
            return Task.FromResult(seen = result);
        });
        foreach (var t in _store.All(TaskDirection.Owed)) _store.Save(t with { Summary = t.Summary + " Priya Nair" });

        await Pass(call).RunAsync(default);

        Assert.Equal(1, seen!.Rejected[ReflectReject.Name]);
        Assert.Empty(_memory.All());
        Assert.Contains("Priya Nair", _memory.ContactNames());
    }

    [Fact]
    public async Task At_most_six_notes_are_added_per_pass_and_the_log_has_no_text()
    {
        Seed(24);
        var topics = new[] { "pricing proposals", "vendor audits", "contract renewals" };
        var call = Fake(candidates: batch => topics.Select(t => new ReflectCandidate(MemoryKind.Work, t, null, null, [1, 2, 3, 4])).Concat(
            batch.Count == 8 ? [new ReflectCandidate(MemoryKind.Work, TopicOf(batch) + " Northgate", null, null, [5, 6, 7])] : []).ToArray());

        var result = await Pass(call).RunAsync(default);

        Assert.Equal(6, _memory.All().Count);
        Assert.True(result.Added <= ReflectPass.MaxAdds);
        Assert.DoesNotContain(_log, line => line.Contains("pricing", StringComparison.OrdinalIgnoreCase) || line.Contains("Lena", StringComparison.Ordinal));
    }

    // ---- poisoning rules ----

    private ReflectTask Reflect(TaskItem t, Contact who) =>
        new(t.Id, MemoryAction.Done, t.Effort, null, who.Id, t.Summary, t.LastTouchedAt, who.DisplayName);

    private StoredBatch Store(string topic, params (TaskItem Task, Contact Who)[] evidence)
    {
        var batch = evidence.Select(e => Reflect(e.Task, e.Who)).ToList();
        var note = new LearnedNote(new NoteFields(MemoryKind.Work, topic),
            batch.Select(t => new MemoryEvidence(t.TaskId, MemoryAction.Done, t.At)).ToList());
        return _memory.StoreLearned(batch, [note], 6, null, batch.Count, _memory.State().ResetAt);
    }

    [Fact]
    public void Waiting_tasks_are_never_selected_and_are_no_contact_history()
    {
        foreach (var c in new[] { _lena, _marcus })
            _store.Save(Act("Older request", c, -60 * 24 * 30, askedDaysAgo: 30) with { Direction = TaskDirection.Waiting });
        Assert.Empty(_memory.SelectActed());

        var a = (Act("Pricing proposals one", _lena, 1), _lena);
        var b = (Act("Pricing proposals two", _marcus, 2), _marcus);
        Assert.Equal(1, Store("pricing proposals", a, b).Added);
        Assert.Equal(0.2, _memory.All().Single().Note.Strength); // weak: neither contact is established
    }

    [Fact]
    public void A_new_note_without_two_contacts_with_history_is_weak_and_one_with_them_is_not()
    {
        var a = (Act("Pricing proposals one", _lena, 1), _lena);
        var b = (Act("Pricing proposals two", _marcus, 2), _marcus);
        Assert.Equal(1, Store("pricing proposals", a, b).Added);
        var weak = _memory.All().Single().Note.Strength;

        History(_lena, _marcus);
        var c = (Act("Vendor audits one", _lena, 3), _lena);
        var d = (Act("Vendor audits two", _marcus, 4), _marcus);
        Assert.Equal(1, Store("vendor audits", c, d).Added);

        var strong = _memory.All().Single(e => e.Note.Fields.Topic == "vendor audits").Note.Strength;
        Assert.Equal((0.2, 0.4), (weak, strong));
    }

    [Fact]
    public void A_reinforcement_from_a_sender_already_behind_the_note_does_not_count()
    {
        History(_lena, _marcus, _priya);
        Store("pricing proposals", (Act("Pricing proposals a", _lena, 1), _lena), (Act("Pricing proposals b", _marcus, 2), _marcus));
        var id = _memory.All().Single().Note.Id;

        var same = Store("pricing proposals", (Act("Pricing proposals c", _lena, 3), _lena), (Act("Pricing proposals d", _priya, 4), _priya));
        Assert.Equal((0, 0, 1), (same.Added, same.Merged, same.Skipped["shared-sender"]));
        Assert.Equal((0.4, 2), (_memory.Get(id)!.Strength, _memory.All().Single().Evidence.Count));

        History(_dana);
        var other = Store("pricing proposals", (Act("Pricing proposals e", _priya, 5), _priya), (Act("Pricing proposals f", _dana, 6), _dana));
        Assert.Equal(1, other.Merged);
        Assert.Equal(0.6, _memory.Get(id)!.Strength, 3);
    }

    [Fact]
    public void A_reinforcement_without_two_established_contacts_does_not_count_either()
    {
        Store("pricing proposals", (Act("Pricing proposals a", _lena, 1), _lena), (Act("Pricing proposals b", _marcus, 2), _marcus));

        var result = Store("pricing proposals", (Act("Pricing proposals c", _priya, 3), _priya), (Act("Pricing proposals d", _priya, 4), _priya));

        Assert.Equal(1, result.Skipped["first-time"]);
        Assert.Equal(0.2, _memory.All().Single().Note.Strength);
    }

    [Fact]
    public void Notes_backed_by_established_contacts_take_the_adds_first_and_nothing_is_pinned()
    {
        History(_lena, _marcus);
        var batch = new[]
        {
            Reflect(Act("Vendor audits one", _priya, 1), _priya), Reflect(Act("Vendor audits two", _priya, 2), _priya),
            Reflect(Act("Pricing proposals one", _lena, 3), _lena), Reflect(Act("Pricing proposals two", _marcus, 4), _marcus),
        };
        LearnedNote Learned(string topic, int a, int b) => new(new NoteFields(MemoryKind.Work, topic),
            [new(batch[a].TaskId, MemoryAction.Done, batch[a].At), new(batch[b].TaskId, MemoryAction.Done, batch[b].At)]);

        var stored = _memory.StoreLearned(batch, [Learned("vendor audits", 0, 1), Learned("pricing proposals", 2, 3)], 1, null, 4, null);

        Assert.Equal((1, 1), (stored.Added, stored.Skipped["cap"]));
        Assert.Equal(["pricing proposals"], Topic());
        Assert.All(_memory.All(), e => Assert.False(e.Note.Pinned));
    }

    // ---- ties, first enable, person notes, tombstones, review fixes ----

    private async Task<List<int>> Batches(int count, Func<int, int> minute)
    {
        for (var i = 0; i < count; i++) Act($"{Topics[0]} for Northgate {i}", i % 2 == 0 ? _lena : _marcus, minute(i));
        var sizes = new List<int>();
        await Pass(Fake(b => sizes.Add(b.Count))).RunAsync(default);
        return sizes;
    }

    [Fact]
    public async Task Nine_tasks_with_one_time_make_two_batches_and_the_watermark_passes_the_tie()
    {
        var sizes = await Batches(9, _ => 5);

        Assert.Equal([7, 2], sizes);
        Assert.Equal(At(5), _memory.State().Watermark);
        Assert.Empty(_memory.SelectActed());
    }

    [Fact]
    public async Task A_tie_across_the_edge_of_the_pass_is_read_to_its_end()
    {
        var sizes = await Batches(26, i => Math.Min(i, 23)); // the 24th, 25th and 26th share a time

        Assert.Equal([8, 8, 8, 2], sizes);
        Assert.Equal(At(23), _memory.State().Watermark);
        Assert.Empty(_memory.SelectActed());
    }

    [Fact]
    public void The_first_enable_starts_from_now_not_from_the_history()
    {
        Seed(4); // acted on before learning was turned on
        _memory.BeginLearning();
        Assert.Empty(_memory.SelectActed());

        Act("Pricing proposals later", _lena, 60 * 30);
        _clock.Advance(TimeSpan.FromDays(1));
        _memory.BeginLearning(); // already started: no change
        Assert.Single(_memory.SelectActed());
    }

    [Fact]
    public void A_person_note_can_be_reinforced_by_the_same_person_but_a_work_note_cannot()
    {
        History(_lena, _marcus);
        LearnedNote Person(params TaskItem[] t) => new(new NoteFields(MemoryKind.Person, "pricing proposals", _lena.Id),
            t.Select(x => new MemoryEvidence(x.Id, MemoryAction.Done, x.LastTouchedAt)).ToList());
        StoredBatch Run(LearnedNote n, params TaskItem[] t) => _memory.StoreLearned(
            t.Select(x => Reflect(x, _lena)).ToList(), [n], 6, null, 2, null);
        TaskItem[] Pair(int minute) => [Act($"Pricing proposals {minute}", _lena, minute), Act($"Pricing proposals {minute + 1}", _lena, minute + 1)];

        var first = Pair(1);
        Assert.Equal(1, Run(Person(first), first).Added);
        var second = Pair(3);
        Assert.Equal(1, Run(Person(second), second).Merged);
        Assert.Equal(0.6, _memory.All().Single().Note.Strength, 3);
        Assert.Equal(4, _memory.All().Single().Evidence.Count);
    }

    [Fact]
    public async Task A_deleted_note_is_not_learned_again_through_a_whole_pass()
    {
        History(_lena, _marcus);
        Seed(8);
        await Pass(Fake()).RunAsync(default);
        _memory.Delete(Assert.Single(_memory.All()).Note.Id);

        for (var i = 0; i < 8; i++) Act($"{Topics[0]} for Tidewater {i}", i % 2 == 0 ? _lena : _marcus, 100 + i);
        ReflectResult? seen = null;
        var call = new ReflectCall(async (batch, notes, isDeleted, names, ct) =>
            seen = await Fake()(batch, notes, isDeleted, names, ct));
        await Pass(call).RunAsync(default);

        Assert.Equal(1, seen!.Rejected[ReflectReject.Deleted]);
        Assert.Empty(_memory.All());
    }

    [Fact]
    public void A_note_whose_evidence_is_not_in_the_batch_is_skipped_not_thrown()
    {
        var a = Act("Pricing proposals one", _lena, 1);
        var stranger = Guid.NewGuid();
        var note = new LearnedNote(new NoteFields(MemoryKind.Work, "pricing proposals"),
            [new(a.Id, MemoryAction.Done, At(1)), new(stranger, MemoryAction.Done, At(2))]);

        var stored = _memory.StoreLearned([Reflect(a, _lena)], [note], 6, null, 1, null);

        Assert.Equal(1, stored.Skipped["gone"]);
        Assert.Empty(_memory.All());
    }

    [Fact]
    public async Task A_paused_pass_still_sweeps_undone_evidence()
    {
        var tasks = Seed(8);
        await Pass(Fake()).RunAsync(default);
        _store.Save(tasks[0] with { State = TaskState.Active });
        _memory.SetPaused(true);

        var result = await Pass(Fake()).RunAsync(default);

        Assert.Equal("paused", result.Stopped);
        Assert.Equal(7, _memory.All().Single().Evidence.Count);
    }
}
