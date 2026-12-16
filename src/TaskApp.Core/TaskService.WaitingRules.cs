namespace TaskApp.Core;

// Waiting on others, resurfacing and ranking (docs/SENT-ITEMS.md, F7 "Resurfacing" and "Ranking alongside the owner's
// own tasks"). Like the rest of F7 it does nothing unless CoreOptions.TrackWaiting is on.
public sealed partial class TaskService
{
    /// <summary>"Still waiting" pushes the next chase this many working days on.</summary>
    public const int StillWaitingWorkingDays = 2;

    /// <summary>
    /// The "Waiting on" list: every active waiting task, by when it next comes back (<see cref="TaskItem.ChaseAt"/>), then
    /// the older ask, then id. Each carries the ranker's explanation, and the nudge line while a chase is due. Empty with
    /// <see cref="CoreOptions.TrackWaiting"/> off. Wakes any snooze that has run out first, and counts the comebacks a
    /// day of being shown has earned (<see cref="AdvanceComebacks"/>).
    /// </summary>
    public IReadOnlyList<RankedTask> RankWaiting() => !Options.TrackWaiting ? [] : store.Atomic(() =>
    {
        WakeSnoozed();
        return WaitingList();
    });

    /// <summary>One contact's part of <see cref="RankWaiting()"/>, in the same order: the contacts page's "Waiting on them".</summary>
    public IReadOnlyList<RankedTask> RankWaiting(Guid contactId) =>
        RankWaiting().Where(r => r.Item.ContactId == contactId).ToList();

    /// <summary>
    /// Open waiting tasks (new, active, snoozed) matching every word of <paramref name="text"/> (see
    /// <see cref="TaskStore.Search"/>), optionally one contact's: the active ones first, as <see cref="RankWaiting()"/>
    /// orders them, then the others, last touched first. The search the full list runs beside <see cref="SearchOpen"/>,
    /// which keeps to the tasks the owner owes. Empty with <see cref="CoreOptions.TrackWaiting"/> off.
    /// </summary>
    public IReadOnlyList<SearchHit> SearchWaiting(string? text, Guid? contactId = null, Guid? categoryId = null) => !Options.TrackWaiting ? [] : store.Atomic(() =>
    {
        var ranked = RankWaiting(); // wakes snoozed tasks first
        var found = store.Search(text, contactId, closed: false, TaskDirection.Waiting, categoryId: categoryId);
        var ids = found.Select(t => t.Id).ToHashSet();
        return (IReadOnlyList<SearchHit>)ranked.Where(r => ids.Contains(r.Item.Id)).Select(r => new SearchHit(r.Item, r.Explanation))
            .Concat(found.Where(t => t.State != TaskState.Active).OrderByDescending(t => t.LastTouchedAt).ThenBy(t => t.Id)
                .Select(t => new SearchHit(t, null)))
            .ToList();
    });

    /// <summary>
    /// The waiting tasks that may take a Now slot (a chase is due and fewer than <see cref="Ranker.MaxNowChases"/>
    /// comebacks went unanswered), highest score first. Empty with <see cref="CoreOptions.TrackWaiting"/> off.
    /// </summary>
    public IReadOnlyList<RankedTask> WaitingDue() => !Options.TrackWaiting ? [] : store.Atomic(() =>
    {
        WakeSnoozed();
        return DueWaiting(WaitingList());
    });

    private static IReadOnlyList<RankedTask> DueWaiting(IReadOnlyList<RankedTask> list) =>
        list.Where(r => r.Nudge)
            .OrderByDescending(r => r.Score).ThenBy(r => r.Item.AskedAt).ThenBy(r => r.Item.Id).ToList();

    private IReadOnlyList<RankedTask> WaitingList()
    {
        AdvanceComebacks();
        var ranker = NewRanker();
        return store.ListByState(TaskDirection.Waiting, TaskState.Active)
            .Select(t => ranker.Score(t))
            .OrderBy(r => r.Item.ChaseAt ?? DateTimeOffset.MaxValue)
            .ThenBy(r => r.Item.AskedAt)
            .ThenBy(r => r.Item.Id)
            .ToList();
    }

    /// <summary>
    /// Comebacks advance by themselves (owner answer 8: "then every 2 working days; after 3 unanswered comebacks it
    /// stays quietly"). A waiting task that may take a Now slot and was shown (<see cref="TaskItem.LastSurfacedAt"/>) on a
    /// day its chase was due counts as one comeback once a later calendar day begins: <see cref="TaskItem.Chases"/> goes
    /// up by one and <see cref="TaskItem.ChaseAt"/> moves <see cref="StillWaitingWorkingDays"/> working days on from now,
    /// as the owner's Still waiting does, but as a sweep: it is not an owner action. A task that was never shown, or
    /// that the owner answered or acted on (which moves <c>chase_at</c> or closes it), doesn't count; with the third
    /// comeback it is out of the Now slots and so never shown again.
    /// </summary>
    private void AdvanceComebacks()
    {
        var ranker = NewRanker();
        var now = UtcNow;
        foreach (var t in store.ListByState(TaskDirection.Waiting, TaskState.Active))
        {
            if (!ranker.TakesNowSlot(t, now) || t.LastSurfacedAt is not { } shown) continue;
            if (ranker.CalendarDays(t.ChaseAt!.Value, shown) < 0 || ranker.CalendarDays(shown, now) < 1) continue;
            Save(t with { Chases = t.Chases + 1, ChaseAt = AddWorkingDays(now, StillWaitingWorkingDays, clock.LocalTimeZone) },
                TaskEventCause.Sweep);
        }
    }

    /// <summary>
    /// The owner's "Still waiting": the next chase moves <see cref="StillWaitingWorkingDays"/> working days on from now
    /// and <see cref="TaskItem.Chases"/> goes up by one. An owner action (resets the nudge clock; Undo puts both back).
    /// Does nothing for a closed task, or with <see cref="CoreOptions.TrackWaiting"/> off; throws for a task the owner owes.
    /// </summary>
    public TaskItem StillWaiting(Guid id) => store.Atomic(() =>
    {
        var task = Require(id);
        if (task.Direction != TaskDirection.Waiting)
            throw new InvalidOperationException("Only a task the owner is waiting on can be 'still waiting'.");
        if (!Options.TrackWaiting || !task.IsOpen) return task;
        return Act(id, t => t with
        {
            ChaseAt = AddWorkingDays(UtcNow, StillWaitingWorkingDays, clock.LocalTimeZone),
            Chases = t.Chases + 1,
        });
    });

    /// <summary>
    /// With <see cref="CoreOptions.TrackWaiting"/> on, the Now card and the next two: the owner's own ranking, plus at
    /// most <see cref="Ranker.MaxWaitingInNow"/> waiting task whose chase is due, in its place by score, which counts as
    /// shown that day (<see cref="TaskItem.LastSurfacedAt"/>) in any of the three slots. Runs inside
    /// <see cref="Now"/>'s one transaction, after the owed ranking has woken the snoozes.
    /// </summary>
    private NowView NowWithWaiting(IReadOnlyList<RankedTask> owed)
    {
        var slots = owed.Take(3).Concat(DueWaiting(WaitingList()).Take(Ranker.MaxWaitingInNow))
            .OrderByDescending(r => r.Score).ThenBy(r => r.Item.AskedAt).ThenBy(r => r.Item.Id)
            .Take(3).ToList();
        // The UI marks only the top card as shown, so a due waiting task in the next two rows would never count a
        // comeback and would hold its slot for good: Now counts it as shown (once a day) wherever in the three it is.
        var now = UtcNow;
        var ranker = NewRanker();
        foreach (var w in slots.Where(r => r.Item.Direction == TaskDirection.Waiting))
            if (w.Item.LastSurfacedAt is not { } shown || ranker.CalendarDays(shown, now) != 0)
                Save(w.Item with { LastSurfacedAt = now }, TaskEventCause.Owner); // writes no history, as MarkSurfaced
        return new NowView(slots.FirstOrDefault(), slots.Skip(1).ToList());
    }

    private Ranker NewRanker() => new(Options, clock, _contactStore.All().ToDictionary(c => c.Id).GetValueOrDefault);
}
