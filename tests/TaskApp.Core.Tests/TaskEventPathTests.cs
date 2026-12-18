using System.Text.RegularExpressions;
using TaskApp.Core;

namespace TaskApp.Core.Tests;

/// <summary>
/// Every path in docs/TASK-UPDATES.md "Paths that must write events" writes its history lines through
/// <see cref="TaskStore.Save"/>, in the same transaction as the change.
/// </summary>
public class TaskEventPathTests : IDisposable
{
    private readonly TaskStore _store = TaskStore.InMemory();
    private readonly FakeClock _clock = new(Fx.Wed10am.AddHours(1));
    private readonly TaskService _svc;

    public TaskEventPathTests() => _svc = new TaskService(_store, new CoreOptions(), _clock);
    public void Dispose() => _store.Dispose();

    private static ExtractionResult Result(SourceMessage m, ExtractedAsk ask) => new(m.SourceId, ExtractionStatus.Completed, [ask]);

    private TaskItem In(SourceMessage m, ExtractedAsk? ask = null, bool flagged = false, bool body = false) =>
        _svc.Ingest(m, Result(m, ask ?? Fx.Ask(m)), flagged, body).Single().Task!;

    private long Mark(Guid id) => _store.Events(id).LastOrDefault()?.Seq ?? 0;

    /// <summary>The lines written after <paramref name="since"/>: kind, cause, old, new and the mail named.</summary>
    private List<(TaskEventKind, TaskEventCause, string?, string?, string?)> Since(Guid id, long since) =>
        _store.Events(id).Where(e => e.Seq > since).Select(e => (e.Kind, e.Cause, e.Old, e.New, e.SourceId)).ToList();

    private static string Time(DateTimeOffset t) => (string)TaskStore.Write(t);

    [Fact]
    public void A_new_task_writes_created_with_its_mail_and_received_time()
    {
        var m = Fx.Msg(at: Fx.Wed10am.AddMinutes(-20));
        var t = In(m);

        var e = Assert.Single(_store.Events(t.Id));
        Assert.Equal((TaskEventKind.Created, TaskEventCause.Mail, m.SourceId, m.ReceivedAt, _clock.GetUtcNow()),
            (e.Kind, e.Cause, e.SourceId, e.SourceAt, e.At));
    }

    [Fact]
    public void A_follow_up_writes_its_source_the_wake_and_the_closer_due_date()
    {
        var t = In(Fx.Msg(conversation: "c1", at: Fx.Wed10am.AddHours(-2)));
        _svc.Snooze(t.Id, Fx.Wed10am.AddDays(3));
        var mark = Mark(t.Id);
        var due = Fx.Wed10am.AddDays(1);
        var chaser = Fx.Msg(conversation: "c1", at: Fx.Wed10am.AddMinutes(30));

        In(chaser, Fx.Ask(chaser, due: due));

        var s = chaser.SourceId;
        Assert.Equal([
            (TaskEventKind.SourceAdded, TaskEventCause.Mail, null, null, s),
            (TaskEventKind.State, TaskEventCause.Mail, "snoozed", "active", s),
            (TaskEventKind.Due, TaskEventCause.Mail, null, Time(due), s),
        ], Since(t.Id, mark));
        Assert.All(_store.Events(t.Id).Where(e => e.Seq > mark), e => Assert.Equal(chaser.ReceivedAt, e.SourceAt));
    }

    [Fact]
    public void The_body_of_a_subject_task_that_merged_writes_what_it_changed()
    {
        var first = Fx.Msg(conversation: "conv-venue", subject: "Venue booking");
        var thread = In(first, Fx.Ask(first, summary: "Book the venue", effort: Effort.Unknown));
        var flagged = Fx.Msg(conversation: "conv-venue", subject: "Re: Venue booking", at: Fx.Wed10am.AddMinutes(30));
        In(flagged, Fx.Ask(flagged, summary: "Re: Venue booking", effort: Effort.Unknown), flagged: true);
        var mark = Mark(thread.Id);
        var due = Fx.Wed10am.AddDays(2);

        In(flagged, Fx.Ask(flagged, summary: "Book the venue by Friday", due: due, effort: Effort.Quick), body: true);

        Assert.Equal([
            (TaskEventKind.Due, TaskEventCause.Mail, null, Time(due), flagged.SourceId),
            (TaskEventKind.Effort, TaskEventCause.Mail, "unknown", "quick", flagged.SourceId),
        ], Since(thread.Id, mark));
    }

    [Fact]
    public void Late_mail_attached_to_a_closed_task_writes_only_its_source()
    {
        var t = In(Fx.Msg(conversation: "c2", at: Fx.Wed10am.AddHours(-3)));
        _svc.Done(t.Id);
        var mark = Mark(t.Id);
        var late = Fx.Msg(conversation: "c2", at: Fx.Wed10am.AddHours(-1));

        In(late, Fx.Ask(late, due: Fx.Wed10am.AddDays(1)));

        Assert.Equal([(TaskEventKind.SourceAdded, TaskEventCause.Mail, null, null, late.SourceId)], Since(t.Id, mark));
    }

    [Fact]
    public void A_flag_reopening_a_closed_task_writes_reopened_and_the_new_ask()
    {
        var t = In(Fx.Msg(conversation: "c3", at: Fx.Wed10am.AddHours(-3)));
        _svc.NotMine(t.Id);
        var mark = Mark(t.Id);
        var m = Fx.Msg(conversation: "c3", at: Fx.Wed10am.AddHours(-1));

        In(m, Fx.Ask(m, summary: "Send the revised deck"), flagged: true);

        Assert.Equal([
            (TaskEventKind.SourceAdded, TaskEventCause.Mail, null, null, m.SourceId),
            (TaskEventKind.Reopened, TaskEventCause.Mail, "not_mine", "active", m.SourceId),
            (TaskEventKind.Summary, TaskEventCause.Mail, "Send the quarterly deck", "Send the revised deck", m.SourceId),
        ], Since(t.Id, mark));
    }

    [Fact]
    public void A_subject_only_task_getting_the_real_ask_writes_each_changed_field()
    {
        var m = Fx.Msg(subject: "Venue");
        var t = In(m, Fx.Ask(m, summary: "Venue", effort: Effort.Unknown), flagged: true);
        var mark = Mark(t.Id);
        var due = Fx.Wed10am.AddDays(2);

        In(m, Fx.Ask(m, summary: "Book the venue", due: due, effort: Effort.Quick), body: true);

        var lines = Since(t.Id, mark);
        Assert.Equal([TaskEventKind.Due, TaskEventKind.Effort, TaskEventKind.Summary],
            lines.Select(l => l.Item1).Where(k => k != TaskEventKind.Notes));
        Assert.All(lines, l => Assert.Equal((TaskEventCause.Mail, m.SourceId), (l.Item2, l.Item5)));
    }

    [Fact]
    public void A_snooze_waking_and_the_end_of_day_carry_over_are_sweeps()
    {
        var woken = In(Fx.Msg());
        _svc.Keep(woken.Id);
        _svc.Snooze(woken.Id, _clock.GetUtcNow().AddHours(1));
        var carried = In(Fx.Msg());
        _svc.Keep(carried.Id);
        var (wokenMark, carriedMark) = (Mark(woken.Id), Mark(carried.Id));
        _clock.Advance(TimeSpan.FromHours(2));

        Assert.Equal(1, _svc.WakeSnoozed());
        var before = _svc.CarryOverToTomorrow();

        // Woken, then carried over with the other active task.
        var morning = Time(_svc.NextMorning());
        Assert.Equal([
            (TaskEventKind.State, TaskEventCause.Sweep, "snoozed", "active", null),
            (TaskEventKind.Snooze, TaskEventCause.Sweep, null, morning, null),
        ], Since(woken.Id, wokenMark));
        Assert.Equal([(TaskEventKind.Snooze, TaskEventCause.Sweep, null, morning, null)], Since(carried.Id, carriedMark));

        // Undo of the carry-over puts the state back, as undo.
        var mark = Mark(carried.Id);
        Assert.Equal(2, _svc.UndoCarryOver(before));
        Assert.Equal([(TaskEventKind.State, TaskEventCause.Undo, "snoozed", "active", null)], Since(carried.Id, mark));
    }

    [Fact]
    public void Each_owner_action_writes_its_change_as_owner()
    {
        var t = In(Fx.Msg());
        var until = _clock.GetUtcNow().AddDays(1);
        (Action Act, (TaskEventKind, string?, string?)[] Lines)[] steps =
        [
            (() => _svc.Keep(t.Id), [(TaskEventKind.State, "new", "active")]),
            (() => _svc.Snooze(t.Id, until), [(TaskEventKind.Snooze, null, Time(until))]),
            (() => _svc.Keep(t.Id), [(TaskEventKind.State, "snoozed", "active")]),
            (() => _svc.SetEffort(t.Id, Effort.Quick), [(TaskEventKind.Effort, "medium", "quick")]),
            (() => _svc.SetNotes(t.Id, "Ask Priya for the figures"), [(TaskEventKind.Notes, null, "Ask Priya for the figures")]),
            (() => _svc.Done(t.Id), [(TaskEventKind.State, "active", "done")]),
            (() => _svc.Keep(t.Id), [(TaskEventKind.State, "done", "active")]),
            (() => _svc.Drop(t.Id), [(TaskEventKind.State, "active", "dropped")]),
            (() => _svc.Keep(t.Id), [(TaskEventKind.State, "dropped", "active")]),
            (() => _svc.NotMine(t.Id), [(TaskEventKind.State, "active", "not_mine")]),
            (() => _svc.MarkSurfaced(t.Id), []),
        ];
        foreach (var (act, lines) in steps)
        {
            var mark = Mark(t.Id);
            act();
            Assert.Equal(lines.Select(l => (l.Item1, TaskEventCause.Owner, l.Item2, l.Item3, (string?)null)), Since(t.Id, mark));
        }
    }

    [Fact]
    public void Undo_writes_what_it_put_back_as_undo()
    {
        var t = In(Fx.Msg());
        _svc.Keep(t.Id);
        var before = _svc.Get(t.Id)!;
        _svc.Done(t.Id);
        var mark = Mark(t.Id);

        _svc.Restore(before);

        Assert.Equal([(TaskEventKind.State, TaskEventCause.Undo, "done", "active", null)], Since(t.Id, mark));
    }

    [Fact]
    public void Undo_of_done_back_to_a_snooze_writes_the_state_and_the_snooze()
    {
        var t = In(Fx.Msg());
        var until = _clock.GetUtcNow().AddDays(2);
        _svc.Snooze(t.Id, until);
        var before = _svc.Get(t.Id)!;
        _svc.Done(t.Id);
        var mark = Mark(t.Id);

        _svc.Restore(before);

        Assert.Equal([
            (TaskEventKind.State, TaskEventCause.Undo, "done", "snoozed", null),
            (TaskEventKind.Snooze, TaskEventCause.Undo, null, Time(until), null),
        ], Since(t.Id, mark));
    }

    [Fact]
    public void Flagging_a_closed_tasks_own_mail_again_names_it_with_its_received_time()
    {
        var m = Fx.Msg(at: Fx.Wed10am.AddMinutes(-40));
        var t = In(m);
        _svc.Done(t.Id);
        var mark = Mark(t.Id);

        In(m, flagged: true);

        var e = Assert.Single(_store.Events(t.Id), e => e.Seq > mark);
        Assert.Equal((TaskEventKind.Reopened, "done", "active", m.SourceId, m.ReceivedAt), (e.Kind, e.Old, e.New, e.SourceId, e.SourceAt));
    }

    [Fact]
    public void A_rolled_back_change_leaves_no_history()
    {
        var t = In(Fx.Msg());
        var mark = Mark(t.Id);

        Assert.Throws<TimeoutException>(() => _store.Atomic<bool>(() =>
        {
            _svc.Done(t.Id);
            _svc.SetNotes(t.Id, "Gone with the rollback");
            throw new TimeoutException();
        }));

        Assert.Empty(Since(t.Id, mark));
        Assert.Equal(TaskState.New, _svc.Get(t.Id)!.State);
    }

    /// <summary>A write to <c>tasks</c> or <c>task_events</c>, however the table is spelled: OR IGNORE/REPLACE, quoted,
    /// <c>main.</c>, an alias. <c>set</c> is an update's assignments, <c>rest</c> what follows a history write.</summary>
    private static readonly Regex Write = new(
        """(?:UPDATE\s+(?:OR\s+\w+\s+)?(?:main\s*\.\s*)?\\?["`\[]?tasks\\?["`\]]?(?:\s+(?:AS\s+)?(?!SET\b)\w+)?\s+SET\s+(?<set>[^;"]*?)(?:\bWHERE\b|;|")"""
        + """|(?<insert>(?:INSERT\s+(?:OR\s+\w+\s+)?|REPLACE\s+)INTO\s+(?:main\s*\.\s*)?\\?["`\[]?tasks\b)"""
        + """|(?<events>(?:UPDATE\s+(?:OR\s+\w+\s+)?|DELETE\s+FROM\s+)(?:main\s*\.\s*)?\\?["`\[]?task_events\b(?<rest>[^;]*)))""",
        RegexOptions.IgnoreCase);

    [Theory]
    [InlineData("UPDATE OR IGNORE tasks SET state = 3;")]
    [InlineData("UPDATE OR REPLACE \"tasks\" SET state = 3;")]
    [InlineData("UPDATE main.tasks SET state = 3;")]
    [InlineData("update tasks AS t SET state = 3 WHERE t.id = $id;")]
    [InlineData("UPDATE tasks t SET state = 3;")]
    [InlineData("INSERT OR REPLACE INTO main.tasks (id) VALUES ($id);")]
    [InlineData("UPDATE task_events SET text = 'x';")]
    [InlineData("DELETE FROM \"task_events\" WHERE task_id = $t;")]
    public void The_write_pattern_catches_every_spelling(string sql) => Assert.Matches(Write, sql);

    [Fact]
    public void Nothing_but_Save_writes_a_tasks_own_fields_and_history_is_only_appended()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "TaskApp.sln"))) root = Path.GetDirectoryName(root)!;
        var (found, seen) = (new List<string>(), 0);
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
                     .Concat(Directory.EnumerateFiles(Path.Combine(root, "tools"), "*.cs", SearchOption.AllDirectories)))
        {
            var name = Path.GetFileName(file);
            foreach (Match m in Write.Matches(File.ReadAllText(file)))
            {
                var set = m.Groups["set"].Value.Trim();
                var allowed = m.Groups["insert"].Success ? name == "TaskStore.cs" // Save itself
                    // Only a comment is ever deleted (TaskStore.DeleteComment) or edited (TaskStore.UpdateComment, owner comments only); nothing else touches history.
                    : m.Groups["events"].Success ? name == "TaskStore.cs" &&
                                                   (m.Value.StartsWith("DELETE", StringComparison.Ordinal) ||
                                                    (m.Value.StartsWith("UPDATE", StringComparison.Ordinal) &&
                                                     m.Groups["rest"].Value.Contains("SET text = $text", StringComparison.Ordinal) &&
                                                     m.Groups["rest"].Value.Contains("cause = 'owner'", StringComparison.Ordinal))) &&
                                                   m.Groups["rest"].Value.Contains("kind = 'comment'", StringComparison.Ordinal)
                    // Contact relinks (ContactEditor, ContactResolver) aren't history; v6 filled a new column, v9 settled touch times and v18 backfilled category_manual.
                    : Regex.IsMatch(set, @"^contact_id\s*=\s*\$\w+$") ||
                      (name == "TaskStore.cs" && (set.StartsWith("newest_source_at = MAX(asked_at", StringComparison.Ordinal) ||
                                                  set == "last_touched_at = created_at" ||
                                                  set == "category_manual = 1"));
                if (!allowed) found.Add($"{name}: {m.Value}");
                seen++;
            }
        }
        Assert.Empty(found);
        Assert.True(seen >= 7, $"Only {seen} writes found: the pattern no longer matches the code.");
    }
}
