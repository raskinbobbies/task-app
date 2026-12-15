using TaskApp.Core;

namespace TaskApp.Pipeline.Tests;

/// <summary>
/// A sent mail withheld behind the late window because its sender wasn't read, on a source that stays healthy (a guarded
/// read refused once while the gate stayed open), is reached back for by the scheduled sweep, with a back-off and a cap
/// per row, not only after a restart. Other withheld mail and other sources sweep as before.
/// </summary>
public sealed class WithheldReachTests
{
    private static readonly DateTimeOffset At = Fx.Start.AddMinutes(-1);
    private static readonly TimeSpan Poll = TimeSpan.FromMinutes(5);
    /// <summary>A sweep read from before this reached back: the usual sweep after <see cref="AgedAsync"/> starts two days later.</summary>
    private static readonly DateTimeOffset Deeper = Fx.Start.AddDays(1);

    /// <summary>A sent mail as the Sent Items source gives it; no sender while the guarded read is refused.</summary>
    private static SourceMessage Sent(string id, DateTimeOffset at, bool senderRead) =>
        Fx.Msg(id, at, kind: SourceKind.Sent, from: senderRead ? "Alex Rivera" : "");

    /// <summary>
    /// <paramref name="first"/> is read on a healthy poll (withheld, or not), then five days pass with newer mail, so it
    /// is behind the late window. With <paramref name="resetAfter"/>, the source is started over that long in (as
    /// turning waiting off and on does).
    /// </summary>
    private static async Task<Rig> AgedAsync(SourceMessage first, bool withheld = true, TimeSpan? resetAfter = null)
    {
        var rig = new Rig();
        rig.Mail.Messages.Add(first);
        await rig.Pipeline.PollAsync("mail");
        await rig.Pipeline.PollAsync("calendar");
        await rig.DrainAsync();
        Assert.Equal(withheld, rig.Inbox.Get(first.SourceId)!.State == InboxState.Withheld);

        if (resetAfter is { } reset)
        {
            rig.Clock.Advance(reset);
            rig.Pipeline.ResetStart("mail");
        }
        rig.Clock.Advance(TimeSpan.FromDays(5) - (resetAfter ?? TimeSpan.Zero));
        rig.Mail.Messages.Add(Fx.Msg("later", rig.Clock.GetUtcNow().AddMinutes(-10)));
        // This poll moves the watermark; its sweep still reads from the old one, so the row isn't behind the window yet.
        await rig.Pipeline.PollAsync("mail");
        await rig.Pipeline.PollAsync("calendar");
        rig.Mail.Reads.Clear();
        rig.Calendar.Reads.Clear();
        return rig;
    }

    private static Task<Rig> AgedAsync() => AgedAsync(Sent("g", At, senderRead: false));

    /// <summary>Per rig: the sweep reads that reached back (each poll's first read is its main read).</summary>
    private readonly Dictionary<Rig, int> _deep = [];

    /// <summary>Polls both sources every five minutes for <paramref name="span"/>, or until <paramref name="stop"/>.</summary>
    private async Task RunAsync(Rig rig, TimeSpan span, Func<bool>? stop = null)
    {
        for (var t = TimeSpan.Zero; t < span; t += Poll)
        {
            rig.Clock.Advance(Poll);
            var before = rig.Mail.Reads.Count;
            await rig.Pipeline.PollAsync("mail");
            _deep[rig] = Deep(rig) + rig.Mail.Reads.Skip(before + 1).Count(r => r < Deeper);
            await rig.Pipeline.PollAsync("calendar");
            if (stop?.Invoke() == true) return;
        }
    }

    private int Deep(Rig rig) => _deep.GetValueOrDefault(rig);

    private async Task<TimeSpan> UntilPendingAsync(Rig rig, string id = "g")
    {
        var waited = TimeSpan.Zero;
        await RunAsync(rig, TimeSpan.FromHours(2), () =>
        {
            waited += Poll;
            return rig.Inbox.Get(id)!.State == InboxState.Pending;
        });
        Assert.Equal(InboxState.Pending, rig.Inbox.Get(id)!.State);
        return waited;
    }

    [Fact]
    public async Task A_sent_mail_withheld_behind_the_late_window_is_requeued_by_the_next_scheduled_sweep_without_a_restart()
    {
        await using var rig = await AgedAsync();
        rig.Mail.Messages[0] = Sent("g", At, senderRead: true); // the read can succeed now; the source was healthy all along

        var waited = await UntilPendingAsync(rig);

        Assert.Equal(rig.Options.LateSweepInterval, waited); // the next scheduled sweep
        Assert.Equal(1, Deep(rig));
    }

    [Fact]
    public async Task After_a_refused_reach_back_the_next_due_try_requeues_it()
    {
        await using var rig = await AgedAsync();
        await RunAsync(rig, TimeSpan.FromHours(1), () => Deep(rig) == 1); // the first reach-back: still refused
        Assert.Equal((1, InboxState.Withheld), (Deep(rig), rig.Inbox.Get("g")!.State));

        rig.Mail.Messages[0] = Sent("g", At, senderRead: true);
        var waited = await UntilPendingAsync(rig);

        Assert.Equal(rig.Options.LateSweepInterval, waited); // the second try waits 30 minutes
        Assert.Equal(2, Deep(rig));
    }

    [Fact]
    public async Task Cost_one_withheld_row_reaches_back_six_times_in_a_day_and_other_sources_read_as_before()
    {
        await using var baseline = await AgedAsync(Sent("g", At, senderRead: true), withheld: false);
        await RunAsync(baseline, TimeSpan.FromDays(1));
        await using var rig = await AgedAsync();
        await RunAsync(rig, TimeSpan.FromDays(1));

        // 288 polls and 48 scheduled sweeps a day either way: the row deepens six sweeps, it adds no reads.
        Assert.Equal(288 + 48, baseline.Mail.Reads.Count);
        Assert.Equal(baseline.Mail.Reads.Count, rig.Mail.Reads.Count);
        Assert.Equal(0, Deep(baseline));
        // Tries 30 min, 1 h, 2 h, 4 h, 8 h and 16 h in (the next at 32 h): each gap twice the one before.
        Assert.Equal(6, Deep(rig));
        // A source with no withheld rows reads exactly as before, the same reads from the same points.
        Assert.Equal(baseline.Calendar.Reads, rig.Calendar.Reads);
        Assert.Equal(InboxState.Withheld, rig.Inbox.Get("g")!.State);
    }

    [Fact]
    public async Task A_row_refused_on_every_try_is_given_up_after_its_tries_and_stays_listed()
    {
        await using var rig = await AgedAsync();
        await RunAsync(rig, TimeSpan.FromDays(4));

        Assert.Equal(rig.Options.WithheldReachTries, Deep(rig));
        await RunAsync(rig, TimeSpan.FromDays(1));
        Assert.Equal(rig.Options.WithheldReachTries, Deep(rig));
        Assert.Equal(InboxState.Withheld, rig.Inbox.Get("g")!.State);
        Assert.Equal(1, rig.Pipeline.Status.WithheldCount);
    }

    [Fact]
    public async Task An_inbox_mail_withheld_for_a_blank_body_causes_no_reach_back()
    {
        // Attachment-only or rights-protected: the body reads blank every time, so a deep read would buy nothing.
        await using var rig = await AgedAsync(Fx.Msg("g", At, body: ""));
        await RunAsync(rig, TimeSpan.FromDays(1));

        Assert.Equal(0, Deep(rig));
        Assert.Equal(InboxState.Withheld, rig.Inbox.Get("g")!.State);
    }

    [Fact]
    public async Task A_row_behind_the_sources_first_read_causes_no_reach_back()
    {
        // Waiting turned off and on a day later: the start-over moves first_read past the withheld row, and no read
        // reaches behind the first read, so reaching for it would read from that floor on every sweep.
        await using var rig = await AgedAsync(Sent("g", At, senderRead: false), resetAfter: TimeSpan.FromDays(1));
        await RunAsync(rig, TimeSpan.FromDays(1));

        Assert.Equal(0, Deep(rig));
        Assert.Equal(288 + 48, rig.Mail.Reads.Count);
        Assert.Equal(InboxState.Withheld, rig.Inbox.Get("g")!.State);
    }

    [Fact]
    public async Task A_deep_read_cut_at_its_cap_still_reads_the_late_window_and_counts_the_try()
    {
        await using var rig = await AgedAsync();
        // Outlook's Sent read: oldest first, capped, and says it was cut short.
        rig.Mail.Cap = 1;
        rig.MailComplete = false;
        var late = rig.Clock.GetUtcNow().AddDays(-1); // a late arrival inside the window, behind the watermark
        rig.Mail.Messages.Add(Fx.Msg("late", late));

        await RunAsync(rig, TimeSpan.FromHours(1), () => Deep(rig) == 1);

        Assert.Equal(InboxState.Withheld, rig.Inbox.Get("g")!.State); // the capped deep read returned only "g"
        Assert.NotNull(rig.Inbox.Get("late")); // the same sweep read the late window after it
        await RunAsync(rig, TimeSpan.FromDays(1));
        Assert.Equal(6, Deep(rig)); // "g" came back still refused: each try counted, so it backs off as usual
    }

    [Fact]
    public async Task A_deep_read_cut_short_before_any_mail_keeps_the_rows_turn()
    {
        await using var rig = await AgedAsync();
        rig.Mail.Cap = 0; // the time budget ran out before the first item
        rig.MailComplete = false;
        await RunAsync(rig, TimeSpan.FromHours(2), () => Deep(rig) == 2); // charged, the second would wait an hour

        rig.Mail.Cap = int.MaxValue;
        rig.MailComplete = true;
        rig.Mail.Messages[0] = Sent("g", At, senderRead: true);
        Assert.Equal(rig.Options.LateSweepInterval, await UntilPendingAsync(rig)); // not charged: no back-off
    }

    [Fact]
    public async Task A_partial_read_whose_horizon_is_short_of_the_row_doesnt_charge_it_though_newer_mail_came_back()
    {
        await using var rig = await AgedAsync();
        rig.Mail.Messages[0] = Sent("g", At, senderRead: true);
        rig.Mail.Messages.Add(Fx.Msg("newer", At.AddDays(1))); // a folder read past "g"'s time
        rig.Mail.Cap = 1;
        rig.MailComplete = false;
        rig.MailHorizon = At.AddHours(-1); // the least-read folder only got this far: "g"'s minute is unproven
        var deep = rig.Mail;
        // The read returns "newer" but skips "g": drop it from what the source returns while the horizon is short.
        var g = deep.Messages[0];
        deep.Messages.RemoveAt(0);
        await RunAsync(rig, TimeSpan.FromHours(2), () => Deep(rig) == 2);

        // Neither read was charged (gaps stay 30 min), so the read that has it requeues it 30 min later.
        deep.Messages.Insert(0, g);
        rig.Mail.Cap = int.MaxValue;
        rig.MailComplete = true;
        rig.MailHorizon = null;
        Assert.Equal(rig.Options.LateSweepInterval, await UntilPendingAsync(rig));
    }
}
