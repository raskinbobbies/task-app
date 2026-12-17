using TaskApp.Core;

namespace TaskApp.Core.Tests;

public class TaskServiceTests : IDisposable
{
    private readonly TaskStore _store = TaskStore.InMemory();
    private readonly FakeClock _clock = new(Fx.Wed10am);
    private readonly TaskService _svc;

    public TaskServiceTests() => _svc = new TaskService(_store, new CoreOptions(), _clock);
    public void Dispose() => _store.Dispose();

    private TaskItem Add(TaskItem t)
    {
        _store.Save(t);
        return t;
    }

    [Fact]
    public void Now_shows_the_top_task_and_the_next_two()
    {
        var names = new[] { "d5", "d1", "d0", "d3", "none" };
        Add(Fx.Task("d5", due: Fx.Wed10am.AddDays(5)));
        Add(Fx.Task("d1", due: Fx.Wed10am.AddDays(1)));
        Add(Fx.Task("d0", due: Fx.Wed10am.AddHours(4)));
        Add(Fx.Task("d3", due: Fx.Wed10am.AddDays(3)));
        Add(Fx.Task("none"));
        Add(Fx.Task("new one", due: Fx.Wed10am, state: TaskState.New));

        var now = _svc.Now();
        Assert.Equal("d0", now.Top!.Item.Summary);
        Assert.Equal(["d1", "d3"], now.Next.Select(r => r.Item.Summary));
        Assert.Equal(names.Length, _svc.RankActive().Count);
    }

    [Fact]
    public void Now_is_empty_with_no_active_tasks()
    {
        Add(Fx.Task(state: TaskState.New));
        var now = _svc.Now();
        Assert.Null(now.Top);
        Assert.Empty(now.Next);
    }

    [Fact]
    public void Now_with_low_energy_puts_a_quick_task_on_top()
    {
        Add(Fx.Task("big", effort: Effort.Large, due: Fx.Wed10am.AddDays(1)));
        Add(Fx.Task("quick", effort: Effort.Quick, due: Fx.Wed10am.AddDays(3)));
        Assert.Equal("big", _svc.Now().Top!.Item.Summary);
        Assert.Equal("quick", _svc.Now(energyLow: true).Top!.Item.Summary);
    }

    [Fact]
    public void Triage_queue_is_new_tasks_oldest_first()
    {
        Add(Fx.Task("mid", asked: Fx.Wed10am.AddDays(-1), state: TaskState.New));
        Add(Fx.Task("oldest", asked: Fx.Wed10am.AddDays(-3), state: TaskState.New));
        Add(Fx.Task("newest", asked: Fx.Wed10am, state: TaskState.New));
        Add(Fx.Task("active", asked: Fx.Wed10am.AddDays(-9)));
        Assert.Equal(["oldest", "mid", "newest"], _svc.TriageQueue().Select(t => t.Summary));
    }

    [Fact]
    public void Triage_actions_move_tasks_out_of_the_queue()
    {
        var keep = Add(Fx.Task("keep", state: TaskState.New));
        var later = Add(Fx.Task("later", state: TaskState.New));
        var drop = Add(Fx.Task("drop", state: TaskState.New));

        _svc.Keep(keep.Id);
        _svc.SnoozeUntilNextMorning(later.Id);
        _svc.Drop(drop.Id);

        Assert.Empty(_svc.TriageQueue());
        Assert.Equal(TaskState.Active, _svc.Get(keep.Id)!.State);
        Assert.Equal(TaskState.Snoozed, _svc.Get(later.Id)!.State);
        var dropped = _svc.Get(drop.Id)!;
        Assert.Equal(TaskState.Dropped, dropped.State);
        Assert.Equal(_clock.GetUtcNow(), dropped.ClosedAt);
        Assert.False(dropped.NotMine);
    }

    [Fact]
    public void Actions_record_the_touch_time()
    {
        var t = Add(Fx.Task(touched: Fx.Wed10am.AddDays(-5)));
        _clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(_clock.GetUtcNow(), _svc.SetNotes(t.Id, "Waiting on numbers from finance").LastTouchedAt);
        Assert.Equal("Waiting on numbers from finance", _svc.Get(t.Id)!.Notes);
        Assert.Null(_svc.SetNotes(t.Id, "  ").Notes);
    }

    [Fact]
    public void Done_and_not_mine()
    {
        var a = Add(Fx.Task("a"));
        var b = Add(Fx.Task("b"));
        _svc.Done(a.Id);
        _svc.NotMine(b.Id);
        Assert.Equal(TaskState.Done, _svc.Get(a.Id)!.State);
        var nb = _svc.Get(b.Id)!;
        Assert.Equal(TaskState.Dropped, nb.State);
        Assert.True(nb.NotMine);
        Assert.Null(_svc.Now().Top);
    }

    [Fact]
    public void Tomorrow_morning_is_nine_local_on_the_next_date()
    {
        Assert.Equal(new DateTimeOffset(2025, 12, 11, 9, 0, 0, TimeSpan.Zero), _svc.NextMorning());

        // 23:30 Wednesday UTC is 01:30 Thursday at UTC+2: morning hasn't come yet, so it's Thursday 08:00 local.
        var clock = new FakeClock(new DateTimeOffset(2025, 12, 10, 23, 30, 0, TimeSpan.Zero), TimeSpan.FromHours(2));
        var svc = new TaskService(_store, new CoreOptions { MorningHour = 8 }, clock);
        Assert.Equal(new DateTimeOffset(2025, 12, 11, 8, 0, 0, TimeSpan.FromHours(2)), svc.NextMorning());

        // Exactly at the morning hour, the next one is tomorrow's.
        clock.Set(new DateTimeOffset(2025, 12, 11, 8, 0, 0, TimeSpan.FromHours(2)));
        Assert.Equal(new DateTimeOffset(2025, 12, 12, 8, 0, 0, TimeSpan.FromHours(2)), svc.NextMorning());
    }

    [Fact]
    public void Next_morning_steps_past_a_dst_gap()
    {
        // A zone (UTC+0, summer UTC+1) whose clocks jump 09:00 → 10:00 on 30 March.
        var rule = TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(
            new DateTime(2000, 1, 1), new DateTime(2099, 12, 31), TimeSpan.FromHours(1),
            TimeZoneInfo.TransitionTime.CreateFixedDateRule(new DateTime(1, 1, 1, 9, 0, 0), 3, 30),
            TimeZoneInfo.TransitionTime.CreateFixedDateRule(new DateTime(1, 1, 1, 2, 0, 0), 10, 26));
        var tz = TimeZoneInfo.CreateCustomTimeZone("Gap", TimeSpan.Zero, "Gap", "Gap", "Gap Summer", [rule]);
        var clock = new FakeClock(new DateTimeOffset(2025, 3, 29, 12, 0, 0, TimeSpan.Zero), tz);
        var svc = new TaskService(_store, new CoreOptions(), clock);

        Assert.True(tz.IsInvalidTime(new DateTime(2025, 3, 30, 9, 0, 0)));
        Assert.Equal(new DateTimeOffset(2025, 3, 30, 10, 0, 0, TimeSpan.FromHours(1)), svc.NextMorning());
    }

    [Theory]
    [InlineData(-0.1, 3, 9)]
    [InlineData(0.6, -1, 9)]
    [InlineData(0.6, 3, 24)]
    [InlineData(0.6, 3, -1)]
    public void Invalid_settings_are_rejected(double minConfidence, int nudgeDays, int morningHour)
    {
        var o = new CoreOptions
        {
            MinConfidence = minConfidence,
            NudgeAfterDays = nudgeDays,
            MorningHour = morningHour,
        };
        Assert.Throws<ArgumentOutOfRangeException>(() => new TaskService(_store, o, _clock));
        Assert.Throws<ArgumentOutOfRangeException>(() => _svc.Options = o);
    }

    private Contact AddContact(string name, double? weight = null)
    {
        var c = new Contact
        {
            Id = Guid.NewGuid(), DisplayName = name, Weight = weight,
            CreatedAt = Fx.Wed10am, UpdatedAt = Fx.Wed10am,
        };
        new ContactStore(_store).Add(c);
        return c;
    }

    [Fact]
    public void Ranking_and_explaining_read_the_stored_contact_weight()
    {
        var sam = AddContact("Sam Lee", 2);
        Add(Fx.Task("peer", due: Fx.Wed10am.AddDays(1)));
        var boss = Add(Fx.Task("boss", requester: "Lee, Sam", due: Fx.Wed10am.AddDays(3)) with { ContactId = sam.Id });

        var top = _svc.Now().Top!;
        Assert.Equal(boss.Id, top.Item.Id);
        Assert.Equal("Due in 3 days · from Sam Lee (×2) · asked today", top.Explanation);
        Assert.Equal(top.Explanation, _svc.Explain(boss));

        new ContactStore(_store).Delete(sam.Id);
        Assert.Equal("Due in 3 days · from Lee, Sam · asked today", _svc.Explain(boss));
    }

    [Fact]
    public void Rank_active_can_be_filtered_to_one_contact()
    {
        var sam = AddContact("Sam Lee");
        var jo = AddContact("Jo Park");
        var later = Add(Fx.Task("later", due: Fx.Wed10am.AddDays(5)) with { ContactId = sam.Id });
        var soon = Add(Fx.Task("soon", due: Fx.Wed10am) with { ContactId = sam.Id });
        Add(Fx.Task("other") with { ContactId = jo.Id });
        Add(Fx.Task("nobody"));
        Add(Fx.Task("untriaged", state: TaskState.New) with { ContactId = sam.Id });

        Assert.Equal([soon.Id, later.Id], _svc.RankActive(sam.Id).Select(r => r.Item.Id));
        Assert.Empty(_svc.RankActive(Guid.NewGuid()));
    }

    [Fact]
    public void Every_contact_is_listed_with_its_keys_and_first_address()
    {
        var sam = AddContact("Sam Lee");
        var jo = AddContact("Jo Park");
        var contacts = new ContactStore(_store);
        contacts.AddKey(new ContactKey(sam.Id, ContactKeyKind.Name, "Sam Lee", ContactKeyOrigin.Auto, Fx.Wed10am));
        contacts.AddKey(new ContactKey(sam.Id, ContactKeyKind.Address, "sam@example.test", ContactKeyOrigin.Auto, Fx.Wed10am));

        var all = _svc.ContactsWithKeys().ToDictionary(c => c.Contact.Id);

        Assert.Equal(2, all.Count);
        Assert.Equal("sam@example.test", all[sam.Id].Address);
        Assert.Equal(2, all[sam.Id].Keys.Count);
        Assert.Null(all[jo.Id].Address);
        Assert.Empty(all[jo.Id].Keys);
    }

    [Fact]
    public void Active_tasks_are_counted_per_contact_as_the_filter_lists_them()
    {
        var sam = AddContact("Sam Lee");
        var jo = AddContact("Jo Park");
        var ari = AddContact("Ari Moss");
        var finished = AddContact("Kit Done");
        AddContact("No Tasks");
        Add(Fx.Task() with { ContactId = ari.Id });
        Add(Fx.Task() with { ContactId = jo.Id });
        foreach (var state in new[] { TaskState.New, TaskState.Active, TaskState.Done, TaskState.Dropped })
            Add(Fx.Task(state: state) with { ContactId = sam.Id });
        Add(Fx.Task(state: TaskState.Done) with { ContactId = finished.Id });
        Add(Fx.Task());
        // A snooze that has run out is active again; one still running is not counted.
        Add(Fx.Task(state: TaskState.Snoozed) with { ContactId = sam.Id, SnoozedUntil = Fx.Wed10am.AddHours(-1) });
        Add(Fx.Task(state: TaskState.Snoozed) with { ContactId = sam.Id, SnoozedUntil = Fx.Wed10am.AddDays(1) });

        var counts = _svc.ActiveTasksByContact();

        Assert.Equal([("Sam Lee", 2), ("Ari Moss", 1), ("Jo Park", 1)],
            counts.Select(c => (c.Contact.DisplayName, c.Active)));
        Assert.All(counts, c => Assert.Equal(c.Active, _svc.RankActive(c.Contact.Id).Count));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(4)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void A_contact_weight_must_be_one_the_owner_can_pick(double weight)
    {
        var sam = AddContact("Sam Lee");

        Assert.Throws<ArgumentOutOfRangeException>(() => _svc.SetContactWeight(sam.Id, weight));
        Assert.False(_svc.SetContactWeight(Guid.NewGuid(), 2));
    }

    [Fact]
    public void Snooze_wakes_the_next_morning_across_days()
    {
        var t = Add(Fx.Task());
        _clock.Set(new DateTimeOffset(2025, 12, 10, 17, 45, 0, TimeSpan.Zero));
        _svc.SnoozeUntilNextMorning(t.Id);
        Assert.Null(_svc.Now().Top);

        _clock.Set(new DateTimeOffset(2025, 12, 11, 8, 59, 0, TimeSpan.Zero));
        Assert.Null(_svc.Now().Top);
        Assert.Equal(TaskState.Snoozed, _svc.Get(t.Id)!.State);

        _clock.Set(new DateTimeOffset(2025, 12, 11, 9, 0, 0, TimeSpan.Zero));
        Assert.Equal(t.Id, _svc.Now().Top!.Item.Id);
        var woke = _svc.Get(t.Id)!;
        Assert.Equal(TaskState.Active, woke.State);
        Assert.Null(woke.SnoozedUntil);
    }

    [Fact]
    public void Snooze_over_a_weekend_wakes_after_several_days()
    {
        var t = Add(Fx.Task());
        _svc.Snooze(t.Id, new DateTimeOffset(2025, 12, 15, 9, 0, 0, TimeSpan.Zero));
        _clock.Set(new DateTimeOffset(2025, 12, 13, 9, 0, 0, TimeSpan.Zero));
        Assert.Equal(0, _svc.WakeSnoozed());
        _clock.Set(new DateTimeOffset(2025, 12, 16, 9, 0, 0, TimeSpan.Zero));
        Assert.Equal(1, _svc.WakeSnoozed());
    }

    [Fact]
    public void Snooze_into_the_past_throws()
    {
        var t = Add(Fx.Task());
        Assert.Throws<ArgumentOutOfRangeException>(() => _svc.Snooze(t.Id, Fx.Wed10am));
    }

    [Fact]
    public void Actions_on_a_missing_task_throw()
    {
        Assert.Throws<KeyNotFoundException>(() => _svc.Done(Guid.NewGuid()));
    }

    [Fact]
    public void End_of_day_lists_active_tasks_and_carries_them_to_tomorrow()
    {
        var open = Add(Fx.Task("open"));
        var finished = Add(Fx.Task("finished"));
        Add(Fx.Task("triage", state: TaskState.New));
        _svc.Done(finished.Id);

        Assert.Equal(["open"], _svc.EndOfDay().Select(r => r.Item.Summary));
        Assert.Equal(["finished"], _svc.DoneToday().Select(t => t.Summary));

        var moved = _svc.CarryOverToTomorrow();
        Assert.Equal([open.Id], moved.Select(t => t.Id));
        Assert.Equal(TaskState.Active, moved[0].State);
        Assert.Equal(_svc.NextMorning(), _svc.Get(open.Id)!.SnoozedUntil);
        Assert.Empty(_svc.EndOfDay());
    }

    [Fact]
    public void Carried_over_to_morning_leaves_out_owner_snoozes_and_undo_clears_it()
    {
        var snoozed = Add(Fx.Task("owner snoozed"));
        _svc.SnoozeUntilNextMorning(snoozed.Id);
        var open = Add(Fx.Task("open"));

        var moved = _svc.CarryOverToTomorrow();
        Assert.Equal(_svc.NextMorning(), _svc.Get(open.Id)!.CarriedOverTo);
        Assert.Null(_svc.Get(snoozed.Id)!.CarriedOverTo);
        Assert.Equal(2, _svc.WaitingForMorning().Count);
        Assert.Equal([open.Id], _svc.CarriedOverToMorning().Select(t => t.Id));

        _svc.Restore(moved[0]);
        Assert.Null(_svc.Get(open.Id)!.CarriedOverTo);
        Assert.Empty(_svc.CarriedOverToMorning());
    }

    [Fact]
    public void Has_any_task_counts_closed_tasks_too()
    {
        Assert.False(_svc.HasAnyTask());
        _svc.Drop(Add(Fx.Task()).Id);
        Assert.True(_svc.HasAnyTask());
    }

    [Fact]
    public void Done_today_resets_at_local_midnight()
    {
        var t = Add(Fx.Task());
        _svc.Done(t.Id);
        _clock.Advance(TimeSpan.FromHours(14)); // Thursday 00:00
        Assert.Empty(_svc.DoneToday());
    }

    [Fact]
    public void Resurfacing_nudges_an_untouched_task_until_the_owner_acts()
    {
        var t = Add(Fx.Task(asked: Fx.Wed10am, touched: Fx.Wed10am));
        _clock.Advance(TimeSpan.FromDays(2));
        Assert.False(_svc.Now().Top!.Nudge);

        _clock.Advance(TimeSpan.FromDays(1));
        var top = _svc.Now().Top!;
        Assert.True(top.Nudge);
        Assert.Equal("Sam Rivers asked 3 days ago", top.NudgeText);

        // Being shown isn't an owner action; keeping it is.
        _svc.MarkSurfaced(t.Id);
        Assert.Equal(_clock.GetUtcNow(), _svc.Get(t.Id)!.LastSurfacedAt);
        Assert.True(_svc.Now().Top!.Nudge);
        _svc.Keep(t.Id);
        Assert.False(_svc.Now().Top!.Nudge);
    }

    [Fact]
    public void A_task_woken_from_snooze_counts_from_the_snooze_action()
    {
        var t = Add(Fx.Task(touched: Fx.Wed10am));
        _svc.Snooze(t.Id, Fx.Wed10am.AddDays(4));
        _clock.Advance(TimeSpan.FromDays(4));
        Assert.True(_svc.Now().Top!.Nudge);
    }

    [Fact]
    public void Carry_over_is_not_a_touch_so_the_nudge_still_fires()
    {
        var t = Add(Fx.Task(touched: Fx.Wed10am));
        _clock.Advance(TimeSpan.FromHours(8)); // Wed 18:00
        _svc.CarryOverToTomorrow();
        Assert.Equal(Fx.Wed10am, _svc.Get(t.Id)!.LastTouchedAt);

        _clock.Set(Fx.Wed10am.AddDays(3)); // Saturday: woke at 9, untouched for 3 days
        _svc.WakeSnoozed();
        Assert.True(_svc.Now().Top!.Nudge);
    }

    [Fact]
    public void Keep_after_a_carry_over_then_an_owner_snooze_is_not_counted_as_carried()
    {
        var t = Add(Fx.Task("carried then kept"));
        _clock.Advance(TimeSpan.FromHours(12)); // 22:00
        _svc.CarryOverToTomorrow();
        Assert.Single(_svc.CarriedOverToMorning());

        _clock.Advance(TimeSpan.FromHours(1)); // 23:00
        _svc.Keep(t.Id);
        Assert.Null(_svc.Get(t.Id)!.CarriedOverTo);
        _svc.SnoozeUntilNextMorning(t.Id);

        Assert.Single(_svc.WaitingForMorning());
        Assert.Empty(_svc.CarriedOverToMorning());
    }

    [Fact]
    public void A_chaser_that_resurfaces_a_carried_task_clears_the_carry_over()
    {
        var m = Fx.Msg(conversation: "conv-resurface", at: Fx.Wed10am);
        var t = _svc.Ingest(m, Fx.Ask(m)).Task!;
        _svc.Keep(t.Id);
        _clock.Advance(TimeSpan.FromHours(12));
        _svc.CarryOverToTomorrow();

        _clock.Advance(TimeSpan.FromHours(1));
        var chase = Fx.Msg(conversation: "conv-resurface", at: _clock.GetUtcNow());
        _svc.Ingest(chase, Fx.Ask(chase));
        var back = _svc.Get(t.Id)!;
        Assert.Equal(TaskState.Active, back.State);
        Assert.Null(back.CarriedOverTo);

        _svc.SnoozeUntilNextMorning(t.Id);
        Assert.Empty(_svc.CarriedOverToMorning());
    }

    [Theory]
    [InlineData("snooze")]
    [InlineData("done")]
    [InlineData("drop")]
    [InlineData("notmine")]
    [InlineData("wake")]
    public void Owner_actions_and_waking_clear_the_carry_over(string action)
    {
        var t = Add(Fx.Task("carried"));
        _clock.Advance(TimeSpan.FromHours(12));
        _svc.CarryOverToTomorrow();
        Assert.NotNull(_svc.Get(t.Id)!.CarriedOverTo);

        switch (action)
        {
            case "snooze": _svc.Snooze(t.Id, _clock.GetUtcNow().AddHours(2)); break;
            case "done": _svc.Done(t.Id); break;
            case "drop": _svc.Drop(t.Id); break;
            case "notmine": _svc.NotMine(t.Id); break;
            case "wake":
                _clock.Advance(TimeSpan.FromDays(1));
                Assert.Equal(1, _svc.WakeSnoozed());
                break;
        }
        Assert.Null(_svc.Get(t.Id)!.CarriedOverTo);
    }

    [Fact]
    public void Notes_keep_the_carry_over()
    {
        var t = Add(Fx.Task("carried"));
        _clock.Advance(TimeSpan.FromHours(12));
        _svc.CarryOverToTomorrow();
        _svc.SetNotes(t.Id, "ring them first");
        Assert.Single(_svc.CarriedOverToMorning());
    }

    [Fact]
    public void Carry_over_leaves_a_later_chaser_counted_as_a_chaser()
    {
        var m = Fx.Msg(conversation: "conv-carry", at: Fx.Wed10am);
        var t = _svc.Ingest(m, Fx.Ask(m)).Task!;
        _svc.Keep(t.Id);
        _clock.Advance(TimeSpan.FromHours(8));
        _svc.CarryOverToTomorrow();

        // Sent at 17:00, before the carry-over, but only read in at 18:30 (Outlook was closed).
        _clock.Advance(TimeSpan.FromMinutes(30));
        var chase = Fx.Msg(conversation: "conv-carry", at: Fx.Wed10am.AddHours(7));
        _svc.Ingest(chase, Fx.Ask(chase));
        Assert.True(_svc.Get(t.Id)!.ChasedSinceTouched);
    }

    [Fact]
    public void Restore_puts_back_owner_fields_and_keeps_what_ingest_changed()
    {
        var t = Add(Fx.Task("restore me"));
        var before = _svc.Get(t.Id)!;
        _clock.Advance(TimeSpan.FromHours(1));
        _svc.NotMine(t.Id);
        _store.Save(_svc.Get(t.Id)! with { SourceIds = [.. t.SourceIds, "src-later"] });

        var back = _svc.Restore(before);
        Assert.Equal(TaskState.Active, back.State);
        Assert.Null(back.ClosedAt);
        Assert.False(back.NotMine);
        Assert.Equal(before.LastTouchedAt, back.LastTouchedAt);
        Assert.Contains("src-later", back.SourceIds);
        Assert.Equal(TaskState.Active, _svc.Get(t.Id)!.State);
    }

    [Fact]
    public void Restore_of_a_missing_task_throws()
    {
        Assert.Throws<KeyNotFoundException>(() => _svc.Restore(Fx.Task()));
    }

    [Fact]
    public void Waiting_for_morning_lists_only_tasks_due_back_at_the_next_morning()
    {
        Add(Fx.Task("carried"));
        var later = Add(Fx.Task("later"));
        _svc.Snooze(later.Id, Fx.Wed10am.AddDays(3));
        _svc.CarryOverToTomorrow();

        Assert.Equal(["carried"], _svc.WaitingForMorning().Select(x => x.Summary));
        _clock.Advance(TimeSpan.FromDays(1)); // Thursday 10:00: that morning has passed
        Assert.Empty(_svc.WaitingForMorning());
    }

    [Fact]
    public void Explain_gives_the_ranking_line_for_any_task()
    {
        var t = Add(Fx.Task("triage me", due: Fx.Wed10am.AddDays(5), state: TaskState.New));
        Assert.Empty(_svc.RankActive());
        var line = _svc.Explain(t);
        Assert.Contains("Due in 5 days", line);
        Assert.Contains("Sam Rivers", line);
    }

    [Fact]
    public void New_ask_after_done_links_to_newest_done_owed_task_and_counts_as_asked_again_until_acted_on()
    {
        var m1 = Fx.Msg("m1", conversation: "thread-done", at: Fx.Wed10am.AddDays(-5));
        var first = _svc.Ingest(m1, Fx.Ask(m1, "Send Q1 draft")).Task!;
        _clock.Set(Fx.Wed10am.AddDays(-4));
        _svc.Done(first.Id);

        var m2 = Fx.Msg("m2", conversation: "thread-done", at: Fx.Wed10am.AddDays(-3));
        var second = _svc.Ingest(m2, Fx.Ask(m2, "Send Q2 draft")).Task!;
        Assert.Equal(first.Id, second.FollowsTaskId);
        _clock.Set(Fx.Wed10am.AddDays(-2));
        _svc.Done(second.Id);

        _clock.Set(Fx.Wed10am);
        var m3 = Fx.Msg("m3", conversation: "thread-done", at: Fx.Wed10am);
        var res = _svc.Ingest(m3, Fx.Ask(m3, "Send Q3 draft"));
        Assert.Equal(IngestOutcome.Created, res.Outcome);
        var third = res.Task!;
        Assert.Equal(second.Id, third.FollowsTaskId);
        Assert.True(third.AskedAgain);
        Assert.Equal(third.AskedAt, third.AskedAgainAt);

        // Ranking: same +15 nudge boost and "asked again" wording as a chaser when active and untouched.
        var activeUntouched = third with { State = TaskState.Active };
        var ranker = new Ranker(new CoreOptions(), _clock);
        var scored = ranker.Score(activeUntouched);
        Assert.True(scored.Nudge);
        Assert.Equal("Sam Rivers asked again today", scored.NudgeText);
        var plain = activeUntouched with { FollowsTaskId = null };
        Assert.Equal(Ranker.NudgeBonus, scored.Score - ranker.Score(plain).Score, 5);

        // Triage Keep leaves the mark standing; acting on it (here Touch, as Start does) clears AskedAgain and the nudge boost.
        _clock.Advance(TimeSpan.FromMinutes(5));
        Assert.True(_svc.Keep(third.Id).AskedAgain);
        var kept = _svc.Touch(third.Id);
        Assert.Equal(second.Id, kept.FollowsTaskId);
        Assert.False(kept.AskedAgain);
        Assert.Null(kept.AskedAgainAt);
        Assert.False(ranker.Score(kept).Nudge);
    }

    [Fact]
    public void Dropped_not_mine_flagged_late_and_waiting_done_do_not_set_follows_task_id()
    {
        // Dropped (not Done) -> new task does not link.
        var d1 = Fx.Msg("d1", conversation: "t-drop", at: Fx.Wed10am.AddDays(-2));
        var dropped = _svc.Ingest(d1, Fx.Ask(d1, "Old ask")).Task!;
        _clock.Set(Fx.Wed10am.AddDays(-1));
        _svc.Drop(dropped.Id);
        _clock.Set(Fx.Wed10am);
        var d2 = Fx.Msg("d2", conversation: "t-drop", at: Fx.Wed10am);
        var afterDrop = _svc.Ingest(d2, Fx.Ask(d2, "New ask"));
        Assert.Equal(IngestOutcome.Created, afterDrop.Outcome);
        Assert.Null(afterDrop.Task!.FollowsTaskId);
        Assert.False(afterDrop.Task.AskedAgain);

        // NotMine (also Dropped, not Done) -> newer ask creates a fresh unlinked task instead of muting the thread.
        var n1 = Fx.Msg("n1", conversation: "t-nm", at: Fx.Wed10am.AddDays(-2));
        var nm = _svc.Ingest(n1, Fx.Ask(n1, "Not mine")).Task!;
        _clock.Set(Fx.Wed10am.AddDays(-1));
        _svc.NotMine(nm.Id);
        _clock.Set(Fx.Wed10am);
        var n2 = Fx.Msg("n2", conversation: "t-nm", at: Fx.Wed10am);
        var afterNotMine = _svc.Ingest(n2, Fx.Ask(n2, "Again"));
        Assert.Equal(IngestOutcome.Created, afterNotMine.Outcome);
        Assert.Null(afterNotMine.Task!.FollowsTaskId);

        // Late mail (received before close) -> AttachedToClosed; flagged mail on done -> Reopened, never linked.
        var l1 = Fx.Msg("l1", conversation: "t-done", at: Fx.Wed10am.AddDays(-3));
        var done = _svc.Ingest(l1, Fx.Ask(l1, "Done ask")).Task!;
        _clock.Set(Fx.Wed10am.AddDays(-1));
        _svc.Done(done.Id);
        _clock.Set(Fx.Wed10am);
        var l2 = Fx.Msg("l2", conversation: "t-done", at: Fx.Wed10am.AddDays(-2));
        Assert.Equal(IngestOutcome.AttachedToClosed, _svc.Ingest(l2, Fx.Ask(l2, "Late")).Outcome);
        var flagged = _svc.Ingest(l1, new ExtractionResult("l1", ExtractionStatus.Completed, [Fx.Ask(l1, "Done ask")], "fake"), ownerFlagged: true).Single();
        Assert.Equal(IngestOutcome.Reopened, flagged.Outcome);
        Assert.Null(flagged.Task!.FollowsTaskId);

        // Waiting-direction Done task on same conversation does not link an incoming owed task.
        var waitingDone = Fx.Task("Waiting ask", state: TaskState.Done) with
        {
            ConversationId = "t-wait", Direction = TaskDirection.Waiting, ClosedAt = Fx.Wed10am.AddDays(-1),
        };
        _store.Save(waitingDone);
        var w1 = Fx.Msg("w1", conversation: "t-wait", at: Fx.Wed10am);
        var owed = _svc.Ingest(w1, Fx.Ask(w1, "Incoming owed")).Task!;
        Assert.Null(owed.FollowsTaskId);
    }

    [Fact]
    public void State_transitions_clear_NotMine_and_reopening_transitions_clear_ClosedAt()
    {
        var t1 = Add(Fx.Task("For Done"));
        _svc.NotMine(t1.Id);
        var done = _svc.Done(t1.Id);
        Assert.Equal(TaskState.Done, done.State);
        Assert.False(done.NotMine);
        Assert.NotNull(done.ClosedAt);

        var t2 = Add(Fx.Task("For Drop"));
        _svc.NotMine(t2.Id);
        var dropped = _svc.Drop(t2.Id);
        Assert.Equal(TaskState.Dropped, dropped.State);
        Assert.False(dropped.NotMine);
        Assert.NotNull(dropped.ClosedAt);

        var t3 = Add(Fx.Task("For Keep"));
        _svc.NotMine(t3.Id);
        var kept = _svc.Keep(t3.Id);
        Assert.Equal(TaskState.Active, kept.State);
        Assert.False(kept.NotMine);
        Assert.Null(kept.ClosedAt);

        var t4 = Add(Fx.Task("For Snooze"));
        _svc.NotMine(t4.Id);
        var snoozed = _svc.Snooze(t4.Id, Fx.Wed10am.AddDays(1));
        Assert.Equal(TaskState.Snoozed, snoozed.State);
        Assert.False(snoozed.NotMine);
        Assert.Null(snoozed.ClosedAt);
    }
}
