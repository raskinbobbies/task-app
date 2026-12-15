using TaskApp.Core;

namespace TaskApp.Pipeline.Tests;

/// <summary>"Read older mail": a one-off read of unseen mail from now minus N days, as backlog (IngestPipeline.ReadBackAsync).</summary>
public sealed class ReadBackTests
{
    private static DateTimeOffset Ago(double days) => Fx.Start.AddDays(-days);

    private static IEnumerable<string> Queued(Rig rig) =>
        rig.Inbox.List(InboxState.Pending).Select(e => e.SourceId).Order();

    [Fact]
    public async Task Queues_only_unseen_mail_in_the_window_and_leaves_the_watermark_alone()
    {
        await using var rig = new Rig();
        rig.Mail.Messages.Add(Fx.Msg("recent", Fx.Start.AddHours(-1)));
        Assert.Equal(1, await rig.Pipeline.PollAsync("mail"));
        await rig.DrainAsync(); // "recent" is read and finished
        var (mark, first) = (rig.Inbox.GetWatermark("mail"), rig.Inbox.GetFirstRead("mail"));
        rig.Extractor.Calls.Clear();

        rig.Mail.Messages.Add(Fx.Msg("old5", Ago(5)));
        rig.Mail.Messages.Add(Fx.Msg("old6", Ago(6)));
        rig.Mail.Messages.Add(Fx.Msg("old9", Ago(9))); // outside a 7-day window

        var result = await rig.Pipeline.ReadBackAsync("mail", TimeSpan.FromDays(7));

        Assert.Equal(new ReadBackResult(2, ReadBackEnd.Done, null), result);
        Assert.Equal(["old5", "old6"], Queued(rig)); // "recent" was seen: not queued again
        Assert.Equal(mark, rig.Inbox.GetWatermark("mail"));
        Assert.Equal(first, rig.Inbox.GetFirstRead("mail"));

        await rig.DrainAsync();
        Assert.Equal(["old5", "old6"], rig.Extractor.Calls.Order()); // "recent" isn't extracted twice

        // Doing it again finds nothing new.
        Assert.Equal(0, (await rig.Pipeline.ReadBackAsync("mail", TimeSpan.FromDays(7))).Added);
        Assert.Empty(Queued(rig));
    }

    [Fact]
    public async Task The_next_poll_still_reads_from_the_watermark_not_from_the_read_back()
    {
        await using var rig = new Rig();
        rig.Mail.Messages.Add(Fx.Msg("recent", Fx.Start.AddHours(-1)));
        await rig.Pipeline.PollAsync("mail");
        var mark = rig.Inbox.GetWatermark("mail")!.Value;
        rig.Mail.Messages.Add(Fx.Msg("old5", Ago(5)));
        await rig.Pipeline.ReadBackAsync("mail", TimeSpan.FromDays(7));

        rig.Mail.Reads.Clear();
        rig.Clock.Advance(TimeSpan.FromMinutes(5));
        await rig.Pipeline.PollAsync("mail");

        Assert.Equal(mark - rig.Options.Overlap, rig.Mail.Reads[0]); // the poll's own read
        Assert.Equal(mark, rig.Inbox.GetWatermark("mail")); // no newer mail: still there
    }

    [Fact]
    public async Task Caps_the_days_at_14()
    {
        await using var rig = new Rig();
        rig.Mail.Messages.Add(Fx.Msg("d13", Ago(13)));
        rig.Mail.Messages.Add(Fx.Msg("d15", Ago(15)));

        var result = await rig.Pipeline.ReadBackAsync("mail", TimeSpan.FromDays(30));

        Assert.Equal(Ago(14), rig.Mail.Reads[0]);
        Assert.Equal(1, result.Added);
        Assert.Equal(["d13"], Queued(rig));
        Assert.Equal(TimeSpan.FromDays(14), rig.Pipeline.MaxReadBack);
    }

    [Fact]
    public async Task A_capped_source_is_read_in_pages_and_every_mail_is_queued_once()
    {
        await using var rig = new Rig();
        rig.Mail.Cap = 2;
        rig.MailComplete = false; // each read is cut short, as Outlook's item cap does
        for (var i = 1; i <= 5; i++) rig.Mail.Messages.Add(Fx.Msg($"m{i}", Ago(10 - i)));
        var counts = new List<int>();

        var result = await rig.Pipeline.ReadBackAsync("mail", TimeSpan.FromDays(14), new Sync(counts.Add));

        Assert.Equal(5, result.Added);
        Assert.Equal(["m1", "m2", "m3", "m4", "m5"], Queued(rig));
        Assert.Equal([2, 4, 5, 5], counts); // the last page found nothing newer and ended it
        Assert.Equal(Ago(14), rig.Mail.Reads[0]);
        Assert.True(rig.Mail.Reads[1] > rig.Mail.Reads[0]); // later pages start after what the page before returned
    }

    [Fact]
    public async Task New_mail_arriving_during_a_read_back_is_polled_in_and_read_before_the_backlog()
    {
        await using var rig = new Rig();
        rig.Mail.Messages.Add(Fx.Msg("recent", Fx.Start.AddHours(-1)));
        await rig.Pipeline.PollAsync("mail");
        await rig.DrainAsync();
        rig.Extractor.Calls.Clear();
        rig.Mail.Cap = 2;
        rig.MailComplete = false;
        for (var i = 1; i <= 4; i++) rig.Mail.Messages.Add(Fx.Msg($"old{i}", Ago(10 - i)));
        var polled = -1;

        // Between the first and second page a poll runs (the gate is free), as the 5-minute poll does.
        var result = await rig.Pipeline.ReadBackAsync("mail", TimeSpan.FromDays(14), new Sync(found =>
        {
            if (found != 2 || polled >= 0) return;
            rig.Mail.Messages.Add(Fx.Msg("fresh", Fx.Start.AddMinutes(30)));
            rig.MailComplete = true;
            rig.Clock.Advance(TimeSpan.FromMinutes(31));
            polled = rig.Pipeline.PollAsync("mail").GetAwaiter().GetResult();
        }));

        Assert.Equal(1, polled);
        Assert.Equal(4, result.Added);
        await rig.DrainAsync();
        Assert.Equal("fresh", rig.Extractor.Calls[0]); // new mail first, though it was queued last
        Assert.Equal(["fresh", "old1", "old2", "old3", "old4"], rig.Extractor.Calls);
    }

    [Fact]
    public async Task Outlook_not_running_queues_nothing_and_says_so()
    {
        await using var rig = new Rig(extra: r => new PipelineSource("box", r.Other, TimeSpan.FromMilliseconds(50),
            Classify: _ => new SourceReport(SourceState.NotRunning, "Outlook isn't running")));
        rig.Other.Throw = new InvalidOperationException("no outlook");

        var result = await rig.Pipeline.ReadBackAsync("box", TimeSpan.FromDays(7));

        Assert.Equal(new ReadBackResult(0, ReadBackEnd.SourceNotRunning, "Outlook isn't running"), result);
        Assert.Empty(Queued(rig));
        Assert.Null(rig.Inbox.GetWatermark("box"));
    }

    [Fact]
    public async Task A_read_that_fails_part_way_keeps_what_it_queued()
    {
        await using var rig = new Rig();
        rig.Mail.Messages.Add(Fx.Msg("a", Ago(5)));
        rig.Mail.Messages.Add(Fx.Msg("b", Ago(4)));
        rig.Mail.Throw = new IOException("mailbox went away");
        rig.Mail.ThrowAfter = 1;

        var result = await rig.Pipeline.ReadBackAsync("mail", TimeSpan.FromDays(7));

        Assert.Equal(new ReadBackResult(1, ReadBackEnd.Failed, "mailbox went away"), result);
        Assert.Equal(["a"], Queued(rig));
    }

    [Fact]
    public async Task A_source_that_isnt_sent_to_the_model_is_left_alone()
    {
        await using var rig = new Rig(extra: r => new PipelineSource("box", r.Other, TimeSpan.FromMilliseconds(50), Extract: false));
        rig.Other.Messages.Add(Fx.Msg("o1", Ago(3)));

        Assert.Equal(0, (await rig.Pipeline.ReadBackAsync("box", TimeSpan.FromDays(7))).Added);
        Assert.Empty(rig.Other.Reads);
    }

    [Fact]
    public async Task Cancelling_stops_the_read()
    {
        await using var rig = new Rig();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            rig.Pipeline.ReadBackAsync("mail", TimeSpan.FromDays(7), null, cts.Token));
    }

    [Fact]
    public async Task Mail_newer_than_the_watermark_is_ordinary_mail_not_backlog()
    {
        await using var rig = new Rig();
        rig.Mail.Messages.Add(Fx.Msg("recent", Fx.Start.AddHours(-1)));
        await rig.Pipeline.PollAsync("mail");
        await rig.DrainAsync();
        rig.Extractor.Calls.Clear();
        // Arrived after the last poll, so the read-back's page reads it first; the poll hasn't queued it yet.
        rig.Mail.Messages.Add(Fx.Msg("fresh", Fx.Start.AddMinutes(-2)));
        rig.Mail.Messages.Add(Fx.Msg("old", Ago(5)));

        Assert.Equal(2, (await rig.Pipeline.ReadBackAsync("mail", TimeSpan.FromDays(7))).Added);
        Assert.Equal(0, await rig.Pipeline.PollAsync("mail")); // the poll's insert is a no-op

        await rig.DrainAsync();
        Assert.Equal(["fresh", "old"], rig.Extractor.Calls); // "fresh" first, though "old" is older
    }

    [Fact]
    public void A_poll_that_reads_a_pending_backlog_row_makes_it_ordinary_mail()
    {
        using var inbox = InboxStore.InMemory();
        inbox.Enqueue(Fx.Msg("older", Ago(6)), "mail", false, Fx.Start, backlog: true);
        inbox.Enqueue(Fx.Msg("x", Ago(5)), "mail", false, Fx.Start, backlog: true);
        Assert.Equal("older", inbox.NextDue(Fx.Start, "mail")!.SourceId);

        Assert.False(inbox.Enqueue(Fx.Msg("x", Ago(5)), "mail", false, Fx.Start, clearBacklog: true));

        Assert.Equal("x", inbox.NextDue(Fx.Start, "mail")!.SourceId);
    }

    [Fact]
    public void Backlog_rows_come_after_every_other_due_row_including_other_sources()
    {
        using var inbox = InboxStore.InMemory();
        inbox.Enqueue(Fx.Msg("old", Ago(6)), "mail", false, Fx.Start, backlog: true);
        inbox.Enqueue(Fx.Msg("sent1", Ago(1)), "sent", false, Fx.Start.AddMinutes(5));

        Assert.Equal("sent1", inbox.NextDue(Fx.Start.AddHours(1), "mail")!.SourceId);
        inbox.Finish("sent1", InboxState.Extracted, "Created", 1, Fx.Start, flagged: false);
        Assert.Equal("old", inbox.NextDue(Fx.Start.AddHours(1), "mail")!.SourceId);
    }

    [Fact]
    public void Flagging_a_backlog_row_makes_it_ordinary_mail_whether_pending_or_in_flight()
    {
        using var inbox = InboxStore.InMemory();
        foreach (var id in new[] { "a", "b" })
        {
            inbox.Enqueue(Fx.Msg("older", Ago(6)), "mail", false, Fx.Start, backlog: true);
            inbox.Enqueue(Fx.Msg(id, Ago(5)), "mail", false, Fx.Start, backlog: true);
        }

        inbox.Enqueue(Fx.Msg("a", Ago(5)), "mail", true, Fx.Start); // flagged while still queued
        Assert.Equal("a", inbox.NextDue(Fx.Start, "mail")!.SourceId);
        inbox.Finish("a", InboxState.Extracted, "Created", 1, Fx.Start, flagged: true);

        // "b" is flagged while the model reads it: the finish finds the new flag and requeues it.
        Assert.False(inbox.Finish("b", InboxState.Extracted, "Created", 1, Fx.Start, flagged: true));
        Assert.Equal("b", inbox.NextDue(Fx.Start, "mail")!.SourceId);
    }

    [Fact]
    public async Task A_guarded_source_ends_the_read_with_nothing_queued_and_a_later_read_gets_the_mail()
    {
        await using var rig = new Rig();
        rig.Mail.Messages.Add(Fx.Msg("g1", Ago(5), body: ""));
        rig.Mail.Messages.Add(Fx.Msg("ok", Ago(4)));
        rig.MailReport = () => new SourceReport(new SourceState("GuardDenied", Healthy: false), "Outlook's security prompt was denied");

        var result = await rig.Pipeline.ReadBackAsync("mail", TimeSpan.FromDays(7));

        Assert.Equal(new ReadBackResult(1, ReadBackEnd.Blocked, "Outlook's security prompt was denied"), result);
        Assert.Null(rig.Inbox.Get("g1")); // no body-less row to be stranded behind the first read
        Assert.Equal(["ok"], Queued(rig));

        rig.MailReport = null;
        rig.Mail.Messages[0] = Fx.Msg("g1", Ago(5)); // access is back: the body comes with it
        Assert.Equal(1, (await rig.Pipeline.ReadBackAsync("mail", TimeSpan.FromDays(7))).Added);
        Assert.Equal(["g1", "ok"], Queued(rig));
    }

    [Fact]
    public async Task Mail_with_no_body_from_a_healthy_source_is_skipped_quietly()
    {
        await using var rig = new Rig();
        rig.Mail.Messages.Add(Fx.Msg("empty", Ago(5), body: ""));

        Assert.Equal(new ReadBackResult(0, ReadBackEnd.Done, null), await rig.Pipeline.ReadBackAsync("mail", TimeSpan.FromDays(7)));
        Assert.Null(rig.Inbox.Get("empty"));
    }

    [Fact]
    public async Task Withheld_mail_found_again_with_its_body_is_requeued()
    {
        await using var rig = new Rig();
        rig.Mail.Messages.Add(Fx.Msg("w", Ago(1), body: ""));
        await rig.Pipeline.PollAsync("mail");
        await rig.DrainAsync();
        Assert.Equal(InboxState.Withheld, rig.Inbox.Get("w")!.State);
        rig.Mail.Messages[0] = Fx.Msg("w", Ago(1));

        Assert.Equal(1, (await rig.Pipeline.ReadBackAsync("mail", TimeSpan.FromDays(7))).Added);

        Assert.Equal(InboxState.Pending, rig.Inbox.Get("w")!.State);
        await rig.DrainAsync();
        Assert.Equal(InboxState.Extracted, rig.Inbox.Get("w")!.State);
    }

    [Fact]
    public async Task A_read_cut_short_with_nothing_newer_is_partial()
    {
        await using var rig = new Rig();
        rig.MailComplete = false;
        rig.Mail.Messages.Add(Fx.Msg("a", Ago(5)));

        var result = await rig.Pipeline.ReadBackAsync("mail", TimeSpan.FromDays(7));

        Assert.Equal(new ReadBackResult(1, ReadBackEnd.Partial, null), result);
        Assert.Equal(["a"], Queued(rig));
    }

    [Fact]
    public async Task A_complete_read_is_done_and_a_source_with_its_own_lookback_is_refused()
    {
        await using var rig = new Rig(extra: r => new PipelineSource("box", r.Other, TimeSpan.FromMilliseconds(50),
            InitialLookback: TimeSpan.Zero));
        rig.Mail.Messages.Add(Fx.Msg("a", Ago(5)));
        rig.Other.Messages.Add(Fx.Msg("o", Ago(5)));

        Assert.Equal(ReadBackEnd.Done, (await rig.Pipeline.ReadBackAsync("mail", TimeSpan.FromDays(7))).End);
        Assert.Equal(ReadBackEnd.Failed, (await rig.Pipeline.ReadBackAsync("box", TimeSpan.FromDays(7))).End);
        Assert.Empty(rig.Other.Reads);
    }

    /// <summary>Calls back inline, so a test can act between pages.</summary>
    private sealed class Sync(Action<int> report) : IProgress<int>
    {
        public void Report(int value) => report(value);
    }
}
