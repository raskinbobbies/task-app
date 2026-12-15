using Microsoft.Data.Sqlite;
using TaskApp.Core;

namespace TaskApp.Core.Tests;

/// <summary>Merge and undo of a contact's person notes, their evidence and tombstones.</summary>
public sealed class ContactMergeMemoryTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("task-merge-memory-");
    private readonly string _path;
    private readonly TaskStore _store;
    private readonly FakeClock _clock = new(Fx.Wed10am);
    private readonly TaskService _svc;
    private readonly MemoryStore _memory;
    private readonly ContactEditor _edit;

    public ContactMergeMemoryTests()
    {
        _path = Path.Combine(_dir.FullName, "task.db");
        _store = TaskStore.Open(_path);
        _svc = new TaskService(_store, new CoreOptions(), _clock);
        _memory = new MemoryStore(_store, _clock);
        _edit = new ContactEditor(_store, _clock);
    }

    public void Dispose()
    {
        _store.Dispose();
        SqliteConnection.ClearAllPools();
        _dir.Delete(recursive: true);
    }

    private TaskItem Mail(string from, string address)
    {
        _clock.Advance(TimeSpan.FromMinutes(1));
        var m = Fx.Msg(from: from, at: _clock.GetUtcNow()) with { FromAddress = address };
        return _svc.Ingest(m, Fx.Ask(m)).Task!;
    }

    private Guid Note(Guid contact, string topic, MemoryOrigin origin, TaskItem? task = null) =>
        _memory.Add(new(MemoryKind.Person, topic, contact), origin,
            task is null ? null : [new MemoryEvidence(task.Id, MemoryAction.Done, _clock.GetUtcNow())]).Id!.Value;

    private MemoryEntry? On(Guid contact, string topic) =>
        _memory.All().SingleOrDefault(e => e.Note.Fields.ContactId == contact && e.Note.Fields.Topic == topic);

    /// <summary>Every memory row, read through a second connection.</summary>
    private string Dump()
    {
        using var db = new SqliteConnection($"Data Source={_path};Pooling=False");
        db.Open();
        var lines = new List<string>();
        foreach (var sql in new[]
                 {
                     "SELECT * FROM memory ORDER BY id;", "SELECT * FROM memory_evidence ORDER BY memory_id, task_id;",
                     "SELECT * FROM memory_tombstones ORDER BY key;",
                 })
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = sql;
            using var r = cmd.ExecuteReader();
            while (r.Read())
                lines.Add(string.Join("|", Enumerable.Range(0, r.FieldCount).Select(i => Convert.ToString(r.GetValue(i)))));
        }
        return string.Join("\n", lines);
    }

    [Fact]
    public void Merge_moves_rekeys_and_folds_person_notes_and_undo_restores_every_row()
    {
        var aTask = Mail("Sam Lee", "sam.lee@contoso.example");
        var bTask = Mail("Sam Lee", "sam@fabrikam.example");
        var (a, b) = (aTask.ContactId!.Value, bTask.ContactId!.Value);
        Note(a, "pricing", MemoryOrigin.Owner, aTask);
        _memory.SetPinned(Note(b, "pricing", MemoryOrigin.Model, bTask), true); // collides with a's
        Note(b, "travel budgets", MemoryOrigin.Model, bTask);
        _memory.Delete(Note(a, "hiring plans", MemoryOrigin.Owner)); // a's tombstone
        Note(b, "hiring plans", MemoryOrigin.Owner); // an owner note: moves and clears a's tombstone
        _memory.Delete(Note(a, "budget reviews", MemoryOrigin.Owner)); // a's tombstone
        Note(b, "budget reviews", MemoryOrigin.Model, bTask); // dropped: the owner deleted it on a
        _memory.Delete(Note(b, "vendor contracts", MemoryOrigin.Owner)); // b's tombstone moves to a
        var before = Dump();

        _clock.Advance(TimeSpan.FromHours(1));
        var undo = _edit.Merge(a, b);

        var pricing = On(a, "pricing")!;
        Assert.Equal((MemoryOrigin.Owner, true, 1.0), (pricing.Note.Origin, pricing.Note.Pinned, pricing.Note.Strength));
        Assert.Equal(new[] { aTask.Id, bTask.Id }.Order(), pricing.Evidence.Select(e => e.TaskId).Order());
        Assert.NotNull(On(a, "travel budgets"));
        Assert.Equal(MemoryOrigin.Owner, On(a, "hiring plans")!.Note.Origin);
        Assert.Null(On(a, "budget reviews"));
        Assert.DoesNotContain(_memory.All(), e => e.Note.Fields.ContactId == b);
        Assert.Equal(MemoryWrite.Deleted, _memory.Add(new(MemoryKind.Person, "vendor contracts", a), MemoryOrigin.Model,
            [new MemoryEvidence(aTask.Id, MemoryAction.Done, _clock.GetUtcNow())]).Outcome);
        Assert.Equal(MemoryWrite.Deleted, _memory.Add(new(MemoryKind.Person, "budget reviews", a), MemoryOrigin.Model,
            [new MemoryEvidence(aTask.Id, MemoryAction.Done, _clock.GetUtcNow())]).Outcome);

        Assert.True(_edit.Undo(undo));
        Assert.Equal(before, Dump());
    }

    [Fact]
    public void Undo_leaves_out_evidence_for_a_task_deleted_since()
    {
        var aTask = Mail("Sam Lee", "sam.lee@contoso.example");
        var bTask = Mail("Sam Lee", "sam@fabrikam.example");
        var b = bTask.ContactId!.Value;
        Note(b, "pricing", MemoryOrigin.Model, bTask);
        var undo = _edit.Merge(aTask.ContactId!.Value, b);
        using (var db = new SqliteConnection($"Data Source={_path};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = $"PRAGMA foreign_keys = ON; DELETE FROM tasks WHERE id = '{bTask.Id}';";
            cmd.ExecuteNonQuery();
        }

        Assert.True(_edit.Undo(undo));
        Assert.Empty(On(b, "pricing")!.Evidence);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Folding_compares_strengths_as_of_now(bool keptPinned)
    {
        var aTask = Mail("Sam Lee", "sam.lee@contoso.example");
        var bTask = Mail("Sam Lee", "sam@fabrikam.example");
        var (a, b) = (aTask.ContactId!.Value, bTask.ContactId!.Value);
        for (var i = 0; i < 4; i++) Note(b, "pricing", MemoryOrigin.Model, bTask); // 0.4 + 3 × 0.2 = 1.0
        _clock.Advance(TimeSpan.FromDays(120)); // two half-lives: 0.25 now
        var kept = Note(a, "pricing", MemoryOrigin.Model, aTask); // 0.4
        if (keptPinned) _memory.SetPinned(kept, true);

        _edit.Merge(a, b);

        var note = On(a, "pricing")!.Note;
        Assert.Equal((kept, keptPinned, _clock.GetUtcNow()), (note.Id, note.Pinned, note.ConfirmedAt));
        Assert.Equal(0.4, note.Strength, 6);
    }

    [Theory]
    [InlineData(MemoryOrigin.Model)]
    [InlineData(MemoryOrigin.Owner)]
    public void An_owner_note_beats_a_model_note_on_either_side_and_two_owner_notes_keep_the_kept_one(MemoryOrigin keptOrigin)
    {
        var aTask = Mail("Sam Lee", "sam.lee@contoso.example");
        var bTask = Mail("Sam Lee", "sam@fabrikam.example");
        var (a, b) = (aTask.ContactId!.Value, bTask.ContactId!.Value);
        var kept = Note(a, "pricing", keptOrigin, aTask);
        _memory.Add(new(MemoryKind.Person, "PRICING!", b), MemoryOrigin.Owner,
            [new MemoryEvidence(bTask.Id, MemoryAction.Done, _clock.GetUtcNow())]);
        var before = Dump();

        var undo = _edit.Merge(a, b);

        var entry = _memory.All().Single(e => e.Note.Fields.ContactId == a);
        var topic = keptOrigin == MemoryOrigin.Owner ? "pricing" : "PRICING!";
        Assert.Equal((kept, topic, MemoryOrigin.Owner), (entry.Note.Id, entry.Note.Fields.Topic, entry.Note.Origin));
        Assert.Equal(new[] { aTask.Id, bTask.Id }.Order(), entry.Evidence.Select(e => e.TaskId).Order());
        Assert.True(_edit.Undo(undo));
        Assert.Equal(before, Dump());
    }

    public enum Since { KeptDeletedAndAddedAgain, KeyTakenByEdit, TombstoneWrittenAgain, EvidenceAdded, MovedDeleted }

    [Theory]
    [InlineData(Since.KeptDeletedAndAddedAgain)]
    [InlineData(Since.KeyTakenByEdit)]
    [InlineData(Since.TombstoneWrittenAgain)]
    [InlineData(Since.EvidenceAdded)]
    [InlineData(Since.MovedDeleted)]
    public void Undo_refuses_and_changes_nothing_once_memory_the_merge_wrote_has_changed(Since change)
    {
        var aTask = Mail("Sam Lee", "sam.lee@contoso.example");
        var bTask = Mail("Sam Lee", "sam@fabrikam.example");
        var (a, b) = (aTask.ContactId!.Value, bTask.ContactId!.Value);
        var held = Note(a, "pricing", MemoryOrigin.Model, aTask);
        Note(b, "pricing", MemoryOrigin.Model, bTask); // folds into held
        var moved = Note(b, "travel budgets", MemoryOrigin.Model, bTask);
        _memory.Delete(Note(b, "vendor contracts", MemoryOrigin.Owner)); // moves to a
        var other = Note(a, "hiring plans", MemoryOrigin.Owner);
        var undo = _edit.Merge(a, b);

        _clock.Advance(TimeSpan.FromHours(1));
        switch (change)
        {
            case Since.KeptDeletedAndAddedAgain:
                _memory.Delete(held);
                Note(a, "pricing", MemoryOrigin.Owner);
                break;
            case Since.KeyTakenByEdit:
                _memory.Edit(other, new(MemoryKind.Person, "pricing", a));
                break;
            case Since.TombstoneWrittenAgain:
                _memory.Delete(Note(a, "vendor contracts", MemoryOrigin.Owner));
                break;
            case Since.EvidenceAdded:
                Note(a, "pricing", MemoryOrigin.Model, Mail("Sam Lee", "sam.lee@contoso.example"));
                break;
            case Since.MovedDeleted:
                _memory.Delete(moved);
                break;
        }
        var before = Dump();

        Assert.False(_edit.Undo(undo));
        Assert.Equal(before, Dump());
        Assert.DoesNotContain(_memory.All(), e => e.Note.Fields.ContactId == b);
    }
}
