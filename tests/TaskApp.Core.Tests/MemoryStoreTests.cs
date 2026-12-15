using Microsoft.Data.Sqlite;

namespace TaskApp.Core.Tests;

public sealed class MemoryStoreTests : IDisposable
{
    private readonly TaskStore _store = TaskStore.InMemory();
    private readonly FakeClock _clock = new(Fx.Wed10am);
    private readonly List<string> _log = [];
    private readonly MemoryStore _memory;
    private readonly ContactStore _contacts;

    public MemoryStoreTests()
    {
        _memory = new MemoryStore(_store, _clock, _log.Add);
        _contacts = new ContactStore(_store);
    }

    public void Dispose() => _store.Dispose();

    private static NoteFields Work(string topic) => new(MemoryKind.Work, topic);

    private TaskItem Save(string summary, Effort effort = Effort.Large, Effort? model = Effort.Medium)
    {
        var task = Fx.Task(summary, effort: effort, state: TaskState.Done, touched: _clock.GetUtcNow()) with { ModelEffort = model };
        _store.Save(task);
        return task;
    }

    private MemoryEvidence[] Evidence(MemoryAction action, params TaskItem[] tasks) =>
        tasks.Select(t => new MemoryEvidence(t.Id, action, t.LastTouchedAt)).ToArray();

    private Guid Learn(string topic, params TaskItem[] tasks) =>
        _memory.Add(Work(topic), MemoryOrigin.Model, Evidence(MemoryAction.Done, tasks)).Id!.Value;

    private Contact Lena()
    {
        var lena = new Contact { Id = Guid.NewGuid(), DisplayName = "Lena Fischer", CreatedAt = Fx.Wed10am, UpdatedAt = Fx.Wed10am };
        _contacts.Add(lena);
        return lena;
    }

    private IEnumerable<string> Sentences() => _memory.List().Select(e => e.Sentence);

    [Theory]
    [InlineData("Pricing proposals", "pricing proposal")]
    [InlineData("the access requests for Jamie's laptop", "access request jamie laptop")]
    [InlineData("status analysis of the bus", "status analysis bus")]
    [InlineData("pricing wills", "pricing")]
    public void Keys_use_lower_case_words_without_stop_words_or_a_plural_s(string topic, string words) =>
        Assert.Equal($"work||{words}", MemoryText.Key(Work(topic)));

    [Fact]
    public void Keys_fold_both_forms_of_a_letter() =>
        Assert.Equal(MemoryText.Key(Work("ΠΡΟΣΦΟΡΑΣ")), MemoryText.Key(Work("προσφορας")));

    [Fact]
    public void Writes_each_kind_of_sentence_from_the_fields_and_the_evidence()
    {
        var lena = Lena();
        var tasks = Enumerable.Range(0, 5).Select(i => Save($"Task {i}", model: null)).ToArray();
        _memory.Add(new(MemoryKind.Role, Text: "I run operations."), MemoryOrigin.Owner);
        _memory.Add(new(MemoryKind.Term, Name: "Northgate", Gloss: "customer in pricing work"), MemoryOrigin.Owner);
        _memory.Add(new(MemoryKind.Person, "pricing proposals", lena.Id), MemoryOrigin.Owner);
        _memory.Add(Work("access requests"), MemoryOrigin.Owner);
        _memory.Add(new(MemoryKind.NotMine, "holiday rota requests"), MemoryOrigin.Model, Evidence(MemoryAction.Dropped, tasks[..3]));
        Learn("vendor spend", tasks[3], tasks[4]);

        Assert.Equal(
            [
                "Access requests: recurring work.",
                "Holiday rota requests: you usually drop these (3 times).",
                "I run operations.",
                "Lena Fischer often asks for pricing proposals.",
                "Northgate: customer in pricing work.",
                "Vendor spend: recurring work (2 done).",
            ],
            Sentences().Order());
    }

    [Fact]
    public void A_work_note_says_the_usual_effort_of_the_last_five_corrections()
    {
        var tasks = new List<TaskItem>();
        foreach (var effort in new[] { Effort.Quick, Effort.Quick, Effort.Large, Effort.Large, Effort.Large, Effort.Large })
        {
            tasks.Add(Save("Draft", effort));
            _clock.Advance(TimeSpan.FromHours(1));
        }
        _memory.Add(Work("pricing"), MemoryOrigin.Model, Evidence(MemoryAction.Effort, [.. tasks]));

        Assert.Equal("Pricing: usually Large for you (4 of 5 corrections).", Assert.Single(Sentences()));
    }

    [Fact]
    public void The_same_key_is_one_note_reinforced_by_the_model_and_kept_by_the_owner()
    {
        var (a, b) = (Save("Pricing a"), Save("Pricing b"));
        var id = Learn("pricing proposals", a);

        Assert.Equal(new MemoryResult(MemoryWrite.Merged, id),
            _memory.Add(Work("Pricing proposal"), MemoryOrigin.Model, Evidence(MemoryAction.Done, b)));
        Assert.Equal(0.6, _memory.Get(id)!.Strength, 3);
        Assert.Equal(2, Assert.Single(_memory.All()).Evidence.Count);

        Assert.Equal(MemoryWrite.Merged, _memory.Add(Work("pricing proposals"), MemoryOrigin.Owner).Outcome);
        Assert.Equal(MemoryOrigin.Owner, _memory.Get(id)!.Origin);
        Assert.Equal(MemoryWrite.Unchanged,
            _memory.Add(Work("pricing proposals"), MemoryOrigin.Model, Evidence(MemoryAction.Done, a)).Outcome);
        Assert.Equal("pricing proposals", _memory.Get(id)!.Fields.Topic);
    }

    [Fact]
    public void A_deleted_note_stays_gone_until_the_owner_adds_it_or_resets()
    {
        var task = Save("Pricing", model: null);
        _memory.Delete(Learn("pricing", task));

        Assert.Equal(MemoryWrite.Deleted,
            _memory.Add(Work("Pricing"), MemoryOrigin.Model, Evidence(MemoryAction.Done, task)).Outcome);
        Assert.Empty(_memory.All());

        var mine = _memory.Add(Work("pricing"), MemoryOrigin.Owner);
        Assert.Equal(MemoryWrite.Added, mine.Outcome);
        _memory.Delete(mine.Id!.Value);
        _memory.Reset();
        Learn("pricing", task);
        Assert.Single(_memory.All());
    }

    [Fact]
    public void Edit_makes_a_note_the_owners_and_replaces_a_learned_one_with_that_key()
    {
        var task = Save("Pricing");
        var (id, other) = (Learn("pricing", task), Learn("quotes", task));

        Assert.Equal(MemoryWrite.Merged, _memory.Edit(id, Work("quote")).Outcome);

        Assert.Null(_memory.Get(other));
        Assert.Equal((MemoryOrigin.Owner, "quote"), (_memory.Get(id)!.Origin, _memory.Get(id)!.Fields.Topic));
        var second = _memory.Add(Work("rota"), MemoryOrigin.Owner).Id!.Value;
        Assert.Equal(new MemoryResult(MemoryWrite.Unchanged, id), _memory.Edit(second, Work("quotes")));
        Assert.Equal(MemoryWrite.Missing, _memory.Edit(Guid.NewGuid(), Work("rota")).Outcome);
    }

    [Fact]
    public void Reset_keeps_the_owners_notes_unless_asked_and_moves_the_watermark()
    {
        Learn("pricing", Save("Pricing"));
        _memory.Add(Work("rota"), MemoryOrigin.Owner);
        _memory.SetPaused(true);
        _clock.Advance(TimeSpan.FromDays(1));

        _memory.Reset();

        Assert.Equal("rota", Assert.Single(_memory.All()).Note.Fields.Topic);
        Assert.Equal(new MemoryState(_clock.GetUtcNow(), true, null, 0, _clock.GetUtcNow()), _memory.State());
        _memory.Reset(alsoMine: true);
        Assert.Empty(_memory.All());
    }

    [Fact]
    public void A_run_is_recorded_and_the_watermark_only_moves_forward()
    {
        _memory.RecordRun(Fx.Wed10am, 6);
        _clock.Advance(TimeSpan.FromDays(1));
        _memory.RecordRun(Fx.Wed10am.AddDays(-1), 2);
        _memory.RecordRun(null, 3);

        Assert.Equal(new MemoryState(Fx.Wed10am, false, _clock.GetUtcNow(), 3, null), _memory.State());
    }

    [Fact]
    public void Learned_notes_halve_every_60_days_and_go_below_the_floor_but_owner_and_pinned_stay()
    {
        var task = Save("Pricing", model: null);
        var faded = Learn("pricing", task);
        var pinned = Learn("quotes", task);
        _memory.SetPinned(pinned, true);
        var mine = _memory.Add(Work("rota"), MemoryOrigin.Owner).Id!.Value;

        _clock.Advance(TimeSpan.FromDays(84)); // 0.4 is 0.15 after 85 days
        _memory.Refresh();
        Assert.NotNull(_memory.Get(faded));

        _clock.Advance(TimeSpan.FromDays(2));
        _memory.Refresh();
        Assert.Equal([mine, pinned], _memory.All().Select(e => e.Note.Id));
    }

    [Fact]
    public void A_learned_note_whose_tasks_are_gone_is_forgotten_and_a_deleted_contact_takes_its_notes()
    {
        var path = Path.Combine(Path.GetTempPath(), $"taskapp-test-{Guid.NewGuid():N}.db");
        try
        {
            using var store = TaskStore.Open(path);
            var (memory, contacts) = (new MemoryStore(store, _clock), new ContactStore(store));
            var lena = new Contact { Id = Guid.NewGuid(), DisplayName = "Lena Fischer", CreatedAt = Fx.Wed10am, UpdatedAt = Fx.Wed10am };
            contacts.Add(lena);
            var task = Fx.Task(state: TaskState.Done);
            store.Save(task);
            var learned = memory.Add(Work("pricing"), MemoryOrigin.Model, Evidence(MemoryAction.Done, task)).Id!.Value;
            memory.Add(new(MemoryKind.Person, "pricing", lena.Id), MemoryOrigin.Owner);

            // Nothing in the app deletes a task yet, so do it the way a later delete would.
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
            {
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = "PRAGMA foreign_keys = ON; DELETE FROM tasks;";
                cmd.ExecuteNonQuery();
            }
            contacts.Delete(lena.Id);
            memory.Refresh();

            Assert.Null(memory.Get(learned));
            Assert.Empty(memory.All());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Caps_drop_the_weakest_learned_note_and_refuse_a_41st_of_the_owners()
    {
        var task = Save("Work");
        var weakest = Learn("topic0", task);
        _clock.Advance(TimeSpan.FromDays(1));
        for (var i = 1; i <= MemoryStore.ModelCap; i++) Learn($"topic{i}", task);
        Assert.Equal(MemoryStore.ModelCap, _memory.All().Count);
        Assert.Null(_memory.Get(weakest));

        for (var i = 0; i < MemoryStore.OwnerCap; i++) _memory.Add(Work($"mine{i}"), MemoryOrigin.Owner);
        Assert.Equal(MemoryWrite.Full, _memory.Add(Work("one more"), MemoryOrigin.Owner).Outcome);
        var learned = _memory.All().First(e => e.Note.Origin == MemoryOrigin.Model).Note.Id;
        Assert.Equal(MemoryWrite.Full, _memory.Edit(learned, Work("edited")).Outcome);
        Assert.Equal(MemoryWrite.Merged, _memory.Add(Work("mine0"), MemoryOrigin.Owner).Outcome);
    }

    [Fact]
    public void A_gone_contact_or_gone_evidence_writes_nothing()
    {
        var task = Save("Pricing");
        var gone = new NoteFields(MemoryKind.Person, "pricing", Guid.NewGuid());
        Assert.Equal(MemoryWrite.Missing, _memory.Add(gone, MemoryOrigin.Model, Evidence(MemoryAction.Done, task)).Outcome);
        Assert.Equal(MemoryWrite.Missing, _memory.Add(gone, MemoryOrigin.Owner).Outcome);
        var id = _memory.Add(gone with { ContactId = Lena().Id }, MemoryOrigin.Owner).Id!.Value;
        Assert.Equal(MemoryWrite.Missing, _memory.Edit(id, gone).Outcome);

        Assert.Equal(MemoryWrite.Missing,
            _memory.Add(Work("rota"), MemoryOrigin.Model, Evidence(MemoryAction.Done, Fx.Task())).Outcome);
        Assert.Single(_memory.All());
    }

    [Fact]
    public void An_edit_cannot_change_the_kind()
    {
        var id = _memory.Add(Work("rota"), MemoryOrigin.Owner).Id!.Value;
        Assert.Throws<ArgumentException>(() => _memory.Edit(id, new(MemoryKind.Role, Text: "I run the rota.")));
        Assert.Equal(MemoryKind.Work, _memory.Get(id)!.Fields.Kind);
    }

    [Fact]
    public void Pinning_and_unpinning_does_not_revive_a_faded_note()
    {
        var id = Learn("pricing", Save("Pricing"));
        _clock.Advance(TimeSpan.FromDays(60));

        _memory.SetPinned(id, true);
        _memory.SetPinned(id, false);
        _memory.SetPinned(id, false);

        Assert.Equal(0.2, _memory.Get(id)!.Strength, 3);
    }

    [Fact]
    public void Effort_facts_skip_common_words_and_keep_the_ten_with_most_tasks()
    {
        var words = Enumerable.Range(0, 12).Select(i => $"topic{(char)('a' + i)}").ToArray();
        for (var i = 0; i < 3; i++) Save($"Send the updated team numbers before Friday in March {string.Join(' ', words)}");
        Save(words[11]); // the one with a fourth task
        _memory.Refresh();

        var facts = _memory.All().Select(e => e.Note.Fields.Topic!).ToList();
        Assert.Equal(MemoryStore.EffortFactCap, facts.Count);
        Assert.Equal("topicl", facts[0]);
        Assert.DoesNotContain(facts, f => f is "send" or "updated" or "team" or "before" or "friday" or "march");

        // A pinned fact keeps its place; a deleted one makes room for the next.
        _memory.SetPinned(_memory.All().Single(e => e.Note.Fields.Topic == "topicb").Note.Id, true);
        _memory.Delete(_memory.All().Single(e => e.Note.Fields.Topic == "topicl").Note.Id);
        _memory.Refresh();
        Assert.Equal(MemoryStore.EffortFactCap, _memory.All().Count);
    }

    [Fact]
    public void Effort_facts_need_three_corrections_that_agree()
    {
        for (var i = 0; i < 3; i++) Save("Approve access", Effort.Quick);
        Save("Approve quote", Effort.Large); // "approve" now disagrees
        Save("Check invoice", Effort.Quick);
        Save("Check invoice", Effort.Quick);
        Save("Check invoice", Effort.Quick, model: null); // not corrected

        _memory.Refresh();

        var fact = Assert.Single(_memory.All());
        Assert.Equal("Tasks about \"access\": usually Quick for you (3 of 3 corrections).", fact.Sentence);
        Assert.Equal((MemoryOrigin.Code, 3), (fact.Note.Origin, fact.Evidence.Count));
        _memory.Refresh();
        Assert.Equal(fact.Note, Assert.Single(_memory.All()).Note);
    }

    [Fact]
    public void An_effort_fact_follows_the_corrections_and_stays_deleted()
    {
        var tasks = Enumerable.Range(0, 3).Select(_ => Save("Invoice", Effort.Quick)).ToArray();
        _memory.Refresh();
        _store.Save(tasks[0] with { ModelEffort = null });
        _memory.Refresh();
        Assert.Empty(_memory.All());

        _store.Save(tasks[0]);
        _memory.Refresh();
        _memory.Delete(Assert.Single(_memory.All()).Note.Id);
        _memory.Refresh();
        Assert.Empty(_memory.All());
    }

    [Fact]
    public void Reset_leaves_out_corrections_from_before_it()
    {
        var tasks = Enumerable.Range(0, 3).Select(_ => Save("Invoice", Effort.Quick)).ToArray();
        _clock.Advance(TimeSpan.FromDays(1));
        _memory.Reset();
        _memory.Refresh();
        Assert.Empty(_memory.All());

        _clock.Advance(TimeSpan.FromDays(1));
        foreach (var task in tasks) _store.Save(task with { LastTouchedAt = _clock.GetUtcNow() }); // the known limit
        _memory.Refresh();
        Assert.Single(_memory.All());
    }

    [Fact]
    public void Of_notes_mostly_sharing_their_tasks_only_the_stronger_is_listed()
    {
        for (var i = 0; i < 3; i++) Save("Vendor access", Effort.Quick);
        _memory.Refresh();

        Assert.Equal(2, _memory.All().Count);
        Assert.Single(_memory.List());
    }

    [Fact]
    public void No_log_line_has_note_text_or_a_contact_name()
    {
        var lena = Lena();
        var tasks = Enumerable.Range(0, 3).Select(_ => Save("Northgate invoice", Effort.Quick)).ToArray();
        var id = _memory.Add(new(MemoryKind.Person, "pricing proposals", lena.Id), MemoryOrigin.Model,
            Evidence(MemoryAction.Done, tasks)).Id!.Value;
        _memory.Add(new(MemoryKind.Term, Name: "Harbour", Gloss: "customer"), MemoryOrigin.Owner);
        _memory.Add(new(MemoryKind.Role, Text: "Operations"), MemoryOrigin.Owner);
        _memory.Refresh();
        _memory.List();
        _memory.Delete(id);
        _memory.Add(new(MemoryKind.Person, "pricing proposals", lena.Id), MemoryOrigin.Model, Evidence(MemoryAction.Done, tasks));
        _memory.RecordRun(_clock.GetUtcNow(), 3);
        _memory.Reset(alsoMine: true);

        Assert.NotEmpty(_log);
        foreach (var word in new[] { "Lena", "Fischer", "pricing", "proposal", "Northgate", "invoice", "Harbour", "customer", "Operations" })
            Assert.DoesNotContain(_log, line => line.Contains(word, StringComparison.OrdinalIgnoreCase));
    }
}
