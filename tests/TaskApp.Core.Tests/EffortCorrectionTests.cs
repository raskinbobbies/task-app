using TaskApp.Core;

namespace TaskApp.Core.Tests;

/// <summary>Owner effort corrections and the snooze count: what the work memory reads.</summary>
public class EffortCorrectionTests : IDisposable
{
    private readonly TaskStore _store = TaskStore.InMemory();
    private readonly FakeClock _clock = new(Fx.Wed10am);
    private readonly TaskService _svc;

    public EffortCorrectionTests() => _svc = new TaskService(_store, new CoreOptions(), _clock);
    public void Dispose() => _store.Dispose();

    private TaskItem Add(string summary = "Review the budget", Effort effort = Effort.Medium)
    {
        var t = Fx.Task(summary, effort: effort);
        _store.Save(t);
        return t;
    }

    private TaskItem Stored(TaskItem t) => _svc.Get(t.Id)!;

    [Theory]
    [InlineData(Effort.Medium)]
    [InlineData(Effort.Unknown)]
    public void The_first_correction_keeps_the_models_effort_and_later_ones_leave_it(Effort model)
    {
        var t = Add(effort: model);

        _svc.SetEffort(t.Id, Effort.Quick);
        Assert.Equal((Effort.Quick, model), (Stored(t).Effort, Stored(t).ModelEffort));

        _svc.SetEffort(t.Id, Effort.Large);
        Assert.Equal((Effort.Large, model), (Stored(t).Effort, Stored(t).ModelEffort));
    }

    [Fact]
    public void A_correction_touches_the_task_but_picking_the_same_effort_does_nothing()
    {
        var t = Add();
        _clock.Advance(TimeSpan.FromHours(1));

        _svc.SetEffort(t.Id, Effort.Medium);
        Assert.Null(Stored(t).ModelEffort);
        Assert.Equal(t.LastTouchedAt, Stored(t).LastTouchedAt);

        _svc.SetEffort(t.Id, Effort.Large);
        Assert.Equal(_clock.GetUtcNow(), Stored(t).LastTouchedAt);
    }

    [Fact]
    public void Going_back_to_the_models_effort_is_no_longer_a_correction_and_undo_brings_it_back()
    {
        var t = Add();
        var quick = _svc.SetEffort(t.Id, Effort.Quick);

        _svc.SetEffort(t.Id, Effort.Medium);
        Assert.Equal((Effort.Medium, (Effort?)null), (Stored(t).Effort, Stored(t).ModelEffort));

        _svc.Restore(quick);
        Assert.Equal((Effort.Quick, (Effort?)Effort.Medium), (Stored(t).Effort, Stored(t).ModelEffort));
    }

    [Fact]
    public void A_closed_task_cannot_be_corrected()
    {
        var t = Add();
        var done = _svc.Done(t.Id);
        _clock.Advance(TimeSpan.FromHours(1));

        _svc.SetEffort(t.Id, Effort.Large);

        Assert.Equal((Effort.Medium, (Effort?)null, done.LastTouchedAt),
            (Stored(t).Effort, Stored(t).ModelEffort, Stored(t).LastTouchedAt));
    }

    [Fact]
    public void Unknown_is_not_a_correction() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => _svc.SetEffort(Add().Id, Effort.Unknown));

    [Fact]
    public void Ranking_uses_the_corrected_effort()
    {
        Add("first");
        var second = Add("second");

        _svc.SetEffort(second.Id, Effort.Quick);

        Assert.Equal("second", _svc.RankActive(energyLow: true)[0].Item.Summary);
        Assert.Equal("second", _svc.RankActive()[0].Item.Summary);
    }

    [Fact]
    public void Corrections_made_after_a_memory_reset_make_effort_facts()
    {
        var tasks = new[] { "Renew badge access", "Grant repo access", "Check door access" }.Select(s => Add(s)).ToList();
        var memory = new MemoryStore(_store, _clock);
        _clock.Advance(TimeSpan.FromHours(1));
        memory.Reset();
        _clock.Advance(TimeSpan.FromHours(1));

        foreach (var t in tasks) _svc.SetEffort(t.Id, Effort.Quick);
        memory.Refresh();

        Assert.Contains(memory.All(), e => e.Note.Fields.Kind == MemoryKind.EffortFact);
    }

    [Fact]
    public void Undo_takes_back_a_correction()
    {
        var t = Add();
        _clock.Advance(TimeSpan.FromHours(1));
        _svc.SetEffort(t.Id, Effort.Quick);

        _svc.Restore(t);

        Assert.Equal((Effort.Medium, (Effort?)null, t.LastTouchedAt),
            (Stored(t).Effort, Stored(t).ModelEffort, Stored(t).LastTouchedAt));
    }

    [Fact]
    public void Undo_of_a_second_correction_keeps_the_first()
    {
        var t = Add();
        var first = _svc.SetEffort(t.Id, Effort.Quick);
        _svc.SetEffort(t.Id, Effort.Large);

        _svc.Restore(first);

        Assert.Equal((Effort.Quick, (Effort?)Effort.Medium), (Stored(t).Effort, Stored(t).ModelEffort));
    }

    [Fact]
    public void Undo_of_another_action_keeps_an_effort_filled_in_since()
    {
        var t = Add(effort: Effort.Unknown);
        _svc.Done(t.Id);
        _store.Save(Stored(t) with { Effort = Effort.Quick }); // as a follow-up would

        _svc.Restore(t);

        Assert.Equal(Effort.Quick, Stored(t).Effort);
    }

    [Fact]
    public void Every_owner_snooze_counts_and_undo_takes_it_back()
    {
        var t = Add();
        var once = _svc.Snooze(t.Id, _clock.GetUtcNow().AddHours(2));
        var twice = _svc.SnoozeUntilNextMorning(t.Id);
        _svc.SnoozeUntilTomorrowMorning(t.Id);
        Assert.Equal((1, 2, 3), (once.OwnerSnoozes, twice.OwnerSnoozes, Stored(t).OwnerSnoozes));

        _svc.Restore(twice);
        Assert.Equal(2, Stored(t).OwnerSnoozes);
        _svc.Restore(t);
        Assert.Equal(0, Stored(t).OwnerSnoozes);
    }

    [Fact]
    public void Carry_over_and_a_wake_do_not_count_as_snoozes()
    {
        var t = Add();
        _svc.CarryOverToTomorrow();
        _clock.Advance(TimeSpan.FromDays(1));
        _svc.WakeSnoozed();

        Assert.Equal(0, Stored(t).OwnerSnoozes);
    }

    [Theory]
    [InlineData(Effort.Large, Effort.Large)]
    [InlineData(Effort.Unknown, Effort.Quick)]
    public void A_flag_with_a_new_ask_drops_the_old_correction_and_undo_leaves_it_dropped(Effort asked, Effort effort)
    {
        var first = Fx.Msg(conversation: "c1");
        var t = _svc.Ingest(first, Fx.Ask(first)).Task!;
        var corrected = _svc.SetEffort(t.Id, Effort.Quick);
        _clock.Advance(TimeSpan.FromDays(1));
        _svc.NotMine(t.Id);

        var again = Fx.Msg(conversation: "c1", at: first.ReceivedAt.AddHours(1));
        var ask = Fx.Ask(again, "Send the revised deck", effort: asked);
        _svc.Ingest(again, new ExtractionResult(again.SourceId, ExtractionStatus.Completed, [ask]), ownerFlagged: true);
        Assert.Equal((effort, (Effort?)null), (Stored(t).Effort, Stored(t).ModelEffort));

        _svc.Restore(corrected);
        Assert.Equal((effort, (Effort?)null), (Stored(t).Effort, Stored(t).ModelEffort));
    }
}
