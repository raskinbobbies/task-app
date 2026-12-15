using TaskApp.Core;

namespace TaskApp.Core.Tests;

public class RankerTests
{
    private static readonly DateTimeOffset Now = Fx.Wed10am;
    private readonly FakeClock _clock = new(Now);

    private Ranker R(params Contact[] contacts) =>
        new(new CoreOptions(), _clock, contacts.ToDictionary(c => c.Id).GetValueOrDefault);

    private static Contact Person(string name, double? weight = null) =>
        new() { Id = Guid.NewGuid(), DisplayName = name, Weight = weight, CreatedAt = Now, UpdatedAt = Now };

    [Theory]
    [InlineData(-2, "Overdue 2 days")]
    [InlineData(-1, "Overdue 1 day")]
    [InlineData(0, "Due today")]
    [InlineData(1, "Due tomorrow")]
    [InlineData(3, "Due in 3 days")]
    [InlineData(12, "Due in 12 days")]
    public void Explains_due_dates_in_calendar_days(int days, string expected)
    {
        var r = R().Score(Fx.Task(asked: Now, due: Now.AddDays(days)));
        Assert.StartsWith(expected + " · ", r.Explanation);
    }

    [Fact]
    public void Due_late_tonight_is_today_and_early_tomorrow_is_tomorrow()
    {
        var r = R();
        Assert.StartsWith("Due today", r.Score(Fx.Task(due: Now.Date.AddHours(23.5).ToOffset())).Explanation);
        Assert.StartsWith("Due tomorrow", r.Score(Fx.Task(due: Now.Date.AddDays(1).AddHours(0.5).ToOffset())).Explanation);
    }

    [Fact]
    public void Calendar_days_use_the_local_time_zone()
    {
        // 23:30 UTC Wednesday is already Thursday at UTC+2.
        var clock = new FakeClock(new DateTimeOffset(2025, 12, 10, 23, 30, 0, TimeSpan.Zero), TimeSpan.FromHours(2));
        var r = new Ranker(new CoreOptions(), clock);
        var due = new DateTimeOffset(2025, 12, 11, 12, 0, 0, TimeSpan.Zero);
        Assert.StartsWith("Due today", r.Score(Fx.Task(asked: clock.GetUtcNow(), due: due)).Explanation);
    }

    [Theory]
    // "By Friday 12 Dec" in a UTC-5 zone = Fri 23:59:59-05:00 (Sat 04:59:59 UTC).
    [InlineData("2025-12-11T10:00:00-05:00", "Due tomorrow", 40)]
    [InlineData("2025-12-12T00:00:00-05:00", "Due today", 50)]
    [InlineData("2025-12-12T23:59:00-05:00", "Due today", 50)]   // already Saturday in UTC, still Friday locally
    [InlineData("2025-12-13T00:00:30-05:00", "Overdue 1 day", 60)]
    [InlineData("2025-12-09T09:00:00-05:00", "Due in 3 days", 25)]
    public void Date_only_due_counts_as_end_of_the_local_day(string now, string expected, double duePoints)
    {
        var minus5 = TimeSpan.FromHours(-5);
        var tz = TimeZoneInfo.CreateCustomTimeZone("Minus5", minus5, "Minus5", "Minus5");
        var clock = new FakeClock(DateTimeOffset.Parse(now, System.Globalization.CultureInfo.InvariantCulture), tz);
        var due = DueDate.EndOfDay(new DateOnly(2025, 12, 12), tz);
        Assert.Equal(new DateTimeOffset(2025, 12, 12, 23, 59, 59, minus5), due);

        var r = new Ranker(new CoreOptions(), clock)
            .Score(Fx.Task(requester: null, asked: clock.GetUtcNow(), touched: clock.GetUtcNow(), due: due));
        Assert.Equal(expected + " · asked today", r.Explanation);
        Assert.Equal((10 + duePoints) * 1.0, r.Score, 6);
    }

    [Fact]
    public void Date_only_due_keeps_its_local_day_after_a_store_round_trip()
    {
        var plus10 = TimeSpan.FromHours(10);
        var tz = TimeZoneInfo.CreateCustomTimeZone("Plus10", plus10, "Plus10", "Plus10");
        var clock = new FakeClock(new DateTimeOffset(2025, 12, 11, 9, 0, 0, plus10), tz);
        using var store = TaskStore.InMemory();
        var task = Fx.Task(requester: null, asked: clock.GetUtcNow(), touched: clock.GetUtcNow(),
            due: DueDate.EndOfDay(new DateOnly(2025, 12, 12), tz));
        store.Save(task);

        var r = new Ranker(new CoreOptions(), clock).Score(store.Get(task.Id)!);
        Assert.Equal("Due tomorrow · asked today", r.Explanation);
    }

    [Fact]
    public void Full_explanation_line()
    {
        var sam = Person("Sam Rivers", 2);
        var r = R(sam).Score(Fx.Task(asked: Now.AddDays(-3), due: Now.AddDays(1)) with { ContactId = sam.Id });
        Assert.Equal("Due tomorrow · from Sam Rivers (×2) · waiting 3 days", r.Explanation);
    }

    [Fact]
    public void Explanation_without_due_weight_or_requester()
    {
        Assert.Equal("from Sam Rivers · asked today", R().Score(Fx.Task(asked: Now)).Explanation);
        Assert.Equal("waiting 1 day", R().Score(Fx.Task(requester: null, asked: Now.AddDays(-1))).Explanation);
        var lee = Person("Lee Chan", 1.5);
        Assert.Equal("from Lee Chan (×1.5) · asked today",
            R(lee).Score(Fx.Task(requester: "Lee", asked: Now) with { ContactId = lee.Id }).Explanation);
    }

    [Fact]
    public void A_task_with_no_contact_weighs_one_even_when_the_name_matches()
    {
        var r = R(Person("Sam Rivers", 2)).Score(Fx.Task(asked: Now, effort: Effort.Medium));
        Assert.Equal("from Sam Rivers · asked today", r.Explanation);
        Assert.Equal(10, r.Score, 6);
    }

    [Fact]
    public void A_contact_with_no_weight_weighs_one_and_gives_its_name()
    {
        var sam = Person("Sam Lee");
        var r = R(sam).Score(Fx.Task(requester: "Lee, Sam", asked: Now) with { ContactId = sam.Id });
        Assert.Equal("from Sam Lee · asked today", r.Explanation);
        Assert.Equal(10, r.Score, 6);
    }

    [Fact]
    public void A_shared_contact_gives_its_weight_but_the_requester_keeps_their_name()
    {
        var shared = Person("Sam Lee (Jira)", 2) with { Shared = true };
        var t = Fx.Task(requester: "Jo Park", asked: Now.AddDays(-4), touched: Now.AddDays(-4))
            with { ContactId = shared.Id };

        var r = R(shared).Score(t);

        Assert.Equal("from Jo Park (×2) · waiting 4 days", r.Explanation);
        Assert.Equal("Jo Park asked 4 days ago", r.NudgeText);
        Assert.Equal((10 + 12 + 15) * 2.0, r.Score, 6);
    }

    [Fact]
    public void The_nudge_text_uses_the_contact_name()
    {
        var sam = Person("Sam Lee");
        var t = Fx.Task(requester: "S. Lee", asked: Now.AddDays(-4), touched: Now.AddDays(-4)) with { ContactId = sam.Id };
        Assert.Equal("Sam Lee asked 4 days ago", R(sam).Score(t).NudgeText);
    }

    [Fact]
    public void Score_follows_the_documented_formula()
    {
        // (10 base + 40 due tomorrow + 3×3 waiting) × 2 weight × 1.1 quick
        var sam = Person("Sam Rivers", 2);
        var r = R(sam).Score(Fx.Task(asked: Now.AddDays(-3), due: Now.AddDays(1), effort: Effort.Quick, touched: Now)
            with { ContactId = sam.Id });
        Assert.Equal((10 + 40 + 9) * 2 * 1.1, r.Score, 6);
    }

    [Fact]
    public void Sooner_due_ranks_first()
    {
        var later = Fx.Task("later", due: Now.AddDays(5));
        var overdue = Fx.Task("overdue", due: Now.AddDays(-1));
        var tomorrow = Fx.Task("tomorrow", due: Now.AddDays(1));
        var none = Fx.Task("none");
        Assert.Equal(["overdue", "tomorrow", "later", "none"],
            R().Rank([later, none, tomorrow, overdue]).Select(x => x.Item.Summary));
    }

    [Fact]
    public void Contact_weight_lifts_a_manager_ask()
    {
        var sam = Person("Sam Rivers", 2);
        var peer = Fx.Task("peer", requester: "Jo Park", due: Now.AddDays(1));
        var boss = Fx.Task("boss", requester: "Sam Rivers", due: Now.AddDays(3)) with { ContactId = sam.Id };
        Assert.Equal("peer", R().Rank([peer, boss])[0].Item.Summary);
        Assert.Equal("boss", R(sam).Rank([peer, boss])[0].Item.Summary);
    }

    [Fact]
    public void Older_unanswered_asks_climb()
    {
        var fresh = Fx.Task("fresh", asked: Now);
        var stale = Fx.Task("stale", asked: Now.AddDays(-4), touched: Now);
        Assert.Equal(["stale", "fresh"], R().Rank([fresh, stale]).Select(x => x.Item.Summary));
    }

    [Fact]
    public void Waiting_points_cap_at_ten_days()
    {
        var a = R().Score(Fx.Task(asked: Now.AddDays(-10), touched: Now));
        var b = R().Score(Fx.Task(asked: Now.AddDays(-30), touched: Now));
        Assert.Equal(a.Score, b.Score);
        Assert.EndsWith("waiting 30 days", b.Explanation);
    }

    [Fact]
    public void Low_energy_favours_quick_tasks()
    {
        var large = Fx.Task("large", effort: Effort.Large, due: Now.AddDays(1));
        var quick = Fx.Task("quick", effort: Effort.Quick, due: Now.AddDays(3));
        Assert.Equal("large", R().Rank([large, quick])[0].Item.Summary);

        var low = R().Rank([large, quick], energyLow: true);
        Assert.Equal("quick", low[0].Item.Summary);
        Assert.EndsWith(" · quick win", low[0].Explanation);
        Assert.DoesNotContain("quick win", low[1].Explanation);
    }

    [Fact]
    public void Ties_break_by_older_ask_then_id()
    {
        var a = Fx.Task("a", asked: Now.AddHours(-2));
        var b = Fx.Task("b", asked: Now.AddHours(-1));
        Assert.Equal(["a", "b"], R().Rank([b, a]).Select(x => x.Item.Summary));

        var c = Fx.Task("c", asked: Now) with { Id = Guid.Parse("00000000-0000-0000-0000-000000000002") };
        var d = Fx.Task("d", asked: Now) with { Id = Guid.Parse("00000000-0000-0000-0000-000000000001") };
        Assert.Equal(["d", "c"], R().Rank([c, d]).Select(x => x.Item.Summary));
    }

    [Fact]
    public void Untouched_active_task_gets_a_nudge()
    {
        var t = Fx.Task(asked: Now.AddDays(-3), touched: Now.AddDays(-3));
        var r = R().Score(t);
        Assert.True(r.Nudge);
        Assert.Equal("Sam Rivers asked 3 days ago", r.NudgeText);
        Assert.Equal((10 + 9 + 15) * 1.0, r.Score, 6);
    }

    [Fact]
    public void No_nudge_when_recently_touched_not_active_or_under_threshold()
    {
        Assert.False(R().Score(Fx.Task(asked: Now.AddDays(-5), touched: Now.AddDays(-1))).Nudge);
        Assert.False(R().Score(Fx.Task(asked: Now.AddDays(-5), touched: Now.AddDays(-5), state: TaskState.New)).Nudge);
        Assert.False(new Ranker(new CoreOptions { NudgeAfterDays = 6 }, _clock)
            .Score(Fx.Task(asked: Now.AddDays(-5), touched: Now.AddDays(-5))).Nudge);
        Assert.True(new Ranker(new CoreOptions { NudgeAfterDays = 1 }, _clock)
            .Score(Fx.Task(asked: Now.AddDays(-1), touched: Now.AddDays(-1))).Nudge);
    }

    [Fact]
    public void Chased_active_task_is_nudged_before_the_threshold()
    {
        var t = Fx.Task(asked: Now.AddDays(-1), touched: Now.AddDays(-1)) with { ChasedAt = Now.AddHours(-1) };
        var r = R().Score(t);
        Assert.True(r.Nudge);
        Assert.Equal("Sam Rivers asked again today", r.NudgeText);
        Assert.Equal("Asked again today", R().Score(t with { Requester = null }).NudgeText);
    }

    [Fact]
    public void Nudge_text_without_a_requester()
    {
        var r = R().Score(Fx.Task(requester: null, asked: Now.AddDays(-4), touched: Now.AddDays(-4)));
        Assert.Equal("Asked 4 days ago", r.NudgeText);
    }
}

file static class DateTimeExtensions
{
    public static DateTimeOffset ToOffset(this DateTime local) => new(local, TimeSpan.Zero);
}
