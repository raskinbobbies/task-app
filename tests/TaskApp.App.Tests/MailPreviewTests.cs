using TaskApp.Core;
using TaskApp.Outlook.Mapping;
using TaskApp.Outlook.Com;

namespace TaskApp.App.Tests;

public sealed class MailPreviewTests
{
    private static readonly MailPreview Fine = new("Sam Rivers", new DateTimeOffset(2026, 12, 3, 9, 15, 0, TimeSpan.Zero), ["Hello"]);

    [Fact]
    public async Task The_answer_of_the_outlook_thread_is_returned_with_the_short_limit()
    {
        TimeSpan? limit = null;
        var preview = new OutlookMailPreview((_, _, l) => { limit = l; return Task.FromResult<MailPreview?>(Fine); });

        Assert.Same(Fine, await preview.GetAsync("AAA1", CancellationToken.None));
        Assert.Equal(TimeSpan.FromMilliseconds(1500), limit);
    }

    [Fact]
    public async Task A_blank_id_is_a_miss_without_asking_outlook()
    {
        var asked = false;
        var preview = new OutlookMailPreview((_, _, _) => { asked = true; return Task.FromResult<MailPreview?>(Fine); });

        Assert.Null(await preview.GetAsync(" ", CancellationToken.None));
        Assert.False(asked);
    }

    [Theory]
    [InlineData(OutlookStatus.NotRunning)]
    [InlineData(OutlookStatus.Busy)]
    public async Task Outlook_closed_or_busy_is_a_quiet_miss(OutlookStatus status)
    {
        var lines = new List<string>();
        var preview = new OutlookMailPreview((_, _, _) => throw new OutlookUnavailableException(status, "x"), log: lines.Add);

        Assert.Null(await preview.GetAsync("AAA1", CancellationToken.None));
        Assert.Empty(lines);
    }

    [Fact]
    public async Task Any_other_failure_is_a_miss_and_the_log_has_the_error_type_only()
    {
        var lines = new List<string>();
        var preview = new OutlookMailPreview((_, _, _) => throw new InvalidOperationException("Body: secret plans"), log: lines.Add);

        Assert.Null(await preview.GetAsync("AAA1", CancellationToken.None));
        var line = Assert.Single(lines);
        Assert.Contains("InvalidOperationException", line);
        Assert.DoesNotContain("secret", line);
    }

    [Fact]
    public async Task A_failing_log_never_decides_the_outcome()
    {
        var preview = new OutlookMailPreview((_, _, _) => throw new InvalidOperationException("x"), log: _ => throw new System.IO.IOException("disk full"));

        Assert.Null(await preview.GetAsync("AAA1", CancellationToken.None));
    }

    [Fact]
    public async Task The_callers_own_cancellation_is_not_swallowed()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var preview = new OutlookMailPreview((_, ct, _) => Task.FromCanceled<MailPreview?>(ct));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => preview.GetAsync("AAA1", cts.Token));
    }
}
