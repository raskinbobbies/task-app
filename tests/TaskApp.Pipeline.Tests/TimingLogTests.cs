using TaskApp.Core;

namespace TaskApp.Pipeline.Tests;

public sealed class TimingLogTests
{
    private const string SecretSubject = "Zebra budget review";
    private const string SecretBody = "Please wire the quokka invoice before Friday";
    private const string SecretFrom = "Zora Quill";

    private static int _n;

    private static SourceMessage Mail(string id, string subject = SecretSubject, SourceKind kind = SourceKind.Email) =>
        Fx.Msg($"secret-id-{id}", Fx.Start.AddSeconds(-600 + Interlocked.Increment(ref _n)), subject, kind, SecretBody, SecretFrom);

    [Fact]
    public async Task Each_finished_message_gets_one_timing_line_with_its_outcome_and_no_message_text()
    {
        await using var rig = new Rig();
        rig.Extractor.Handler = (m, _) =>
        {
            var late = m.SourceId.EndsWith("-late", StringComparison.Ordinal);
            rig.Extractor.Stats = new ExtractionStats(TimeSpan.FromSeconds(13.6), 812, 61, TimedOut: late);
            return Task.FromResult(m.SourceId.EndsWith("-none", StringComparison.Ordinal)
                ? Fx.Completed(m, 0)
                : m.SourceId.EndsWith("-late", StringComparison.Ordinal)
                    ? new ExtractionResult(m.SourceId, ExtractionStatus.RetryLater, [], "timed out after 60 s")
                    : m.SourceId.EndsWith("-bad", StringComparison.Ordinal)
                        ? new ExtractionResult(m.SourceId, ExtractionStatus.Failed, [], "the model's answer was cut off")
                        : Fx.Completed(m, 1));
        };
        // The timed-out one is last: a retry-later holds the whole queue.
        rig.Mail.Messages.AddRange([Mail("-task"), Mail("-none"), Mail("-bad"), Mail("-news", "Weekly newsletter"), Mail("-late")]);
        await rig.Pipeline.PollAsync("mail");
        await rig.DrainAsync();

        Assert.Equal(5, rig.Infos.Count);
        Assert.All(rig.Infos, l => Assert.Matches(@"^ingest: mail done in \d+\.\d s( \(model [\d.]+ s, prompt \d+ tok, \d+ out\))? result=[a-z-]+$", l));
        Assert.Single(rig.Infos, l => l.EndsWith("result=task", StringComparison.Ordinal));
        Assert.Single(rig.Infos, l => l.EndsWith("result=no-task", StringComparison.Ordinal));
        Assert.Single(rig.Infos, l => l.EndsWith("result=timed-out", StringComparison.Ordinal));
        Assert.Single(rig.Infos, l => l.EndsWith("result=failed", StringComparison.Ordinal));
        var filtered = Assert.Single(rig.Infos, l => l.EndsWith("result=filtered", StringComparison.Ordinal));
        Assert.DoesNotContain("model", filtered); // the pre-filter never called the model
        Assert.Contains("(model 13.6 s, prompt 812 tok, 61 out) result=task", rig.Infos.Single(l => l.EndsWith("result=task", StringComparison.Ordinal)));

        var log = string.Join("\n", rig.Infos);
        foreach (var text in new[] { "Zebra", "quokka", "Zora", "Quill", "secret-id", "sam@example", "newsletter", "conv-" })
            Assert.DoesNotContain(text, log, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<string> OneLineAsync(Rig rig, SourceMessage message)
    {
        rig.Mail.Messages.Add(message);
        await rig.Pipeline.PollAsync("mail");
        await rig.DrainAsync();
        return Assert.Single(rig.Infos);
    }

    [Fact]
    public async Task Mail_without_a_readable_body_is_withheld_and_never_reaches_the_model()
    {
        await using var rig = new Rig();
        var line = await OneLineAsync(rig, Fx.Msg("w", Fx.Start.AddMinutes(-5), body: ""));

        Assert.EndsWith(" result=withheld", line);
        Assert.DoesNotContain("model", line);
    }

    [Fact]
    public async Task A_busy_model_is_retry_later_and_a_wait_that_ran_out_is_not_a_timeout()
    {
        await using var busy = new Rig();
        busy.Extractor.Handler = (m, _) => Task.FromResult(new ExtractionResult(m.SourceId, ExtractionStatus.RetryLater, [], "Model busy"));
        Assert.EndsWith(" result=retry-later", await OneLineAsync(busy, Mail("busy")));

        await using var queued = new Rig();
        queued.Extractor.Handler = (m, _) =>
        {
            queued.Extractor.Stats = new ExtractionStats(TimeSpan.Zero, 0, 0, TimeSpan.FromSeconds(300));
            return Task.FromResult(new ExtractionResult(m.SourceId, ExtractionStatus.RetryLater, [], "timed out waiting for the model (360 s)"));
        };
        var line = await OneLineAsync(queued, Mail("queued"));
        Assert.EndsWith(" result=retry-later", line);
        Assert.Contains("(wait 300.0 s)", line); // no model time or tokens: it never had the model
    }

    [Fact]
    public async Task A_generation_timeout_shows_its_time_and_no_made_up_token_counts()
    {
        await using var rig = new Rig();
        rig.Extractor.Handler = (m, _) =>
        {
            rig.Extractor.Stats = new ExtractionStats(TimeSpan.FromSeconds(60), 0, 0, TimedOut: true);
            return Task.FromResult(new ExtractionResult(m.SourceId, ExtractionStatus.RetryLater, [], "this message: timed out after 60 s"));
        };
        var line = await OneLineAsync(rig, Mail("slow"));

        Assert.EndsWith("(model 60.0 s) result=timed-out", line);
    }

    [Fact]
    public async Task An_extractor_that_throws_is_retry_later_and_failed_once_the_tries_are_used()
    {
        await using var once = new Rig();
        once.Extractor.Handler = (_, _) => throw new InvalidOperationException("boom");
        Assert.EndsWith(" result=retry-later", await OneLineAsync(once, Mail("t")));

        await using var last = new Rig(new PipelineOptions { MaxAttempts = 1 });
        last.Extractor.Handler = (_, _) => throw new InvalidOperationException("boom");
        Assert.EndsWith(" result=failed", await OneLineAsync(last, Mail("t")));
    }

    [Fact]
    public async Task A_message_the_app_kept_dying_on_is_failed()
    {
        await using var rig = new Rig(new PipelineOptions { MaxAttempts = 2 });
        rig.Mail.Messages.Add(Mail("d"));
        await rig.Pipeline.PollAsync("mail");
        rig.Inbox.BeginAttempt("secret-id-d", 2, Fx.Start.AddSeconds(-1), Fx.Start.AddMinutes(-1)); // two tries recorded, none finished
        await rig.DrainAsync();

        Assert.EndsWith(" result=failed", Assert.Single(rig.Infos));
    }

    [Fact]
    public async Task Numbers_left_by_an_earlier_item_never_reach_the_next_line()
    {
        await using var rig = new Rig();
        rig.Extractor.Stats = new ExtractionStats(TimeSpan.FromSeconds(99), 5000, 400); // left over, unused
        rig.Mail.Messages.AddRange([Mail("a", "Weekly newsletter"), Mail("b")]);
        await rig.Pipeline.PollAsync("mail");
        await rig.DrainAsync();

        Assert.Equal(2, rig.Infos.Count);
        Assert.All(rig.Infos, l => Assert.DoesNotContain("99", l));
        Assert.All(rig.Infos, l => Assert.DoesNotContain("5000", l));
    }

    [Fact]
    public async Task A_log_that_throws_does_not_stop_ingest()
    {
        await using var rig = new Rig { ThrowOnInfo = true };
        rig.Mail.Messages.AddRange([Mail("a"), Mail("b")]);
        await rig.Pipeline.PollAsync("mail");
        Assert.Equal(2, await rig.DrainAsync());

        Assert.All(["secret-id-a", "secret-id-b"], id => Assert.Equal(InboxState.Extracted, rig.Inbox.Get(id)!.State));
        Assert.Empty(rig.Infos);
    }

    [Fact]
    public async Task The_line_names_only_the_source_kind()
    {
        await using var rig = new Rig();
        rig.Mail.Messages.AddRange([Mail("a", kind: SourceKind.TeamsDigest), Mail("b", kind: SourceKind.ManualCapture)]);
        await rig.Pipeline.PollAsync("mail");
        await rig.DrainAsync();

        Assert.Equal(2, rig.Infos.Count);
        Assert.Contains(rig.Infos, l => l.StartsWith("ingest: teams done in ", StringComparison.Ordinal));
        Assert.Contains(rig.Infos, l => l.StartsWith("ingest: capture done in ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_message_cancelled_by_shutdown_gets_no_line()
    {
        await using var rig = new Rig();
        rig.Mail.Messages.Add(Mail("a"));
        await rig.Pipeline.PollAsync("mail");
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        rig.Extractor.Handler = (_, ct) => Task.FromCanceled<ExtractionResult>(ct);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rig.Pipeline.ProcessNextAsync(cts.Token));

        Assert.Empty(rig.Infos);
    }
}
