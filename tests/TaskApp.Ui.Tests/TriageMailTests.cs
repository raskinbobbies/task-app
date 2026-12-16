using TaskApp.Core;
using TaskApp.Ui.Rituals;

namespace TaskApp.Ui.Tests;

public sealed class FakeMailOpener : IMailOpener
{
    public List<string> Opened { get; } = [];
    public List<string> OpenedLatest { get; } = [];
    public MailOpenResult Result { get; set; } = MailOpenResult.Opened;
    public bool Throws { get; set; }
    public TaskCompletionSource<MailOpenResult>? Gate { get; set; }

    public async Task<MailOpenResult> OpenAsync(string entryId, CancellationToken cancellationToken)
    {
        Opened.Add(entryId);
        if (Throws) throw new InvalidOperationException("Test: opener broke");
        return Gate is { } g ? await g.Task : Result;
    }

    public async Task<MailOpenResult> OpenLatestInThreadAsync(string entryId, CancellationToken cancellationToken)
    {
        OpenedLatest.Add(entryId);
        if (Throws) throw new InvalidOperationException("Test: opener broke");
        return Gate is { } g ? await g.Task : Result;
    }
}

public class TriageMailTests : IDisposable
{
    private readonly Harness _h = new();
    private readonly Dictionary<string, string> _subjects = new() { ["AAA1"] = "Q3 numbers for the board pack" };
    private TaskItem AddMulti(string summary, params string[] sourceIds)
    {
        var t = _h.Add(summary, TaskState.New) with { SourceIds = sourceIds };
        _h.Store.Save(t);
        return t;
    }

    private readonly FakeMailOpener _opener = new();

    private TriageViewModel Vm(bool withOpener = true)
    {
        var vm = new TriageViewModel(_h.Core);
        vm.UseMail(id => _subjects.GetValueOrDefault(id), withOpener ? _opener : null);
        return vm;
    }

    [Fact]
    public async Task Mail_task_shows_its_subject_and_the_open_button()
    {
        _h.Add("Send the Q3 numbers", TaskState.New, sourceId: "AAA1");
        var vm = Vm();

        await vm.StartAsync();

        Assert.Equal("Q3 numbers for the board pack", vm.MailSubject);
        Assert.True(vm.HasMailSubject);
        Assert.True(vm.CanOpenInOutlook);
    }

    [Fact]
    public async Task A_later_ask_of_the_same_mail_finds_the_mail_by_its_bare_id()
    {
        _h.Add("Send the Q3 numbers", TaskState.New, sourceId: "AAA1#1");
        var vm = Vm();
        await vm.StartAsync();

        Assert.Equal("Q3 numbers for the board pack", vm.MailSubject);
        await vm.OpenInOutlookCommand.ExecuteAsync();
        Assert.Equal(["AAA1"], _opener.Opened);
    }

    [Theory]
    [InlineData(SourceKind.ManualCapture)]
    [InlineData(SourceKind.TeamsDigest)]
    [InlineData(SourceKind.Voice)]
    public async Task Captures_and_Teams_have_no_subject_line_and_no_button(SourceKind kind)
    {
        _h.Add("Call the supplier", TaskState.New, kind: kind, sourceId: "AAA1"); // even if a row existed
        var vm = Vm();

        await vm.StartAsync();

        Assert.Null(vm.MailSubject);
        Assert.False(vm.HasMailSubject);
        Assert.False(vm.CanOpenInOutlook);
    }

    [Fact]
    public async Task A_purged_or_missing_row_and_a_subject_that_repeats_the_summary_leave_no_line()
    {
        _h.Add("Row is gone", TaskState.New, daysAgo: 3, sourceId: "NOROW");
        _h.Add("Same as subject", TaskState.New, daysAgo: 2, sourceId: "SAME");
        _subjects["SAME"] = "same as subject ";
        _h.Add("Blank subject", TaskState.New, daysAgo: 1, sourceId: "BLANK");
        _subjects["BLANK"] = "  ";
        var vm = Vm();
        await vm.StartAsync();

        Assert.Null(vm.MailSubject);
        Assert.True(vm.CanOpenInOutlook); // the mail may still be in Outlook
        await vm.KeepCommand.ExecuteAsync();
        Assert.Null(vm.MailSubject);
        await vm.KeepCommand.ExecuteAsync();
        Assert.Null(vm.MailSubject);
    }

    [Fact]
    public async Task The_subject_follows_the_card()
    {
        _h.Add("First", TaskState.New, daysAgo: 2, sourceId: "AAA1");
        _h.Add("Second", TaskState.New, daysAgo: 1, sourceId: "NOROW");
        var vm = Vm();
        await vm.StartAsync();
        Assert.True(vm.HasMailSubject);

        await vm.KeepCommand.ExecuteAsync();

        Assert.Equal("Second", vm.Summary);
        Assert.False(vm.HasMailSubject);
    }

    [Fact]
    public async Task Without_an_opener_the_subject_shows_but_the_button_is_hidden()
    {
        _h.Add("Send the Q3 numbers", TaskState.New, sourceId: "AAA1");
        var vm = Vm(withOpener: false);

        await vm.StartAsync();

        Assert.True(vm.HasMailSubject);
        Assert.False(vm.CanOpenInOutlook);
        Assert.False(vm.OpenInOutlookCommand.CanExecute(null));
    }

    [Fact]
    public async Task A_subject_lookup_that_throws_leaves_the_card_working()
    {
        _h.Add("Send the Q3 numbers", TaskState.New, sourceId: "AAA1");
        var vm = new TriageViewModel(_h.Core);
        vm.UseMail(_ => throw new InvalidOperationException("Test: queue closed"), _opener);

        await vm.StartAsync();

        Assert.True(vm.HasCurrent);
        Assert.False(vm.HasMailSubject);
        Assert.True(vm.CanOpenInOutlook);
    }

    [Fact]
    public async Task Open_passes_the_mail_id_and_says_nothing_when_it_works()
    {
        _h.Add("Send the Q3 numbers", TaskState.New, sourceId: "AAA1");
        var vm = Vm();
        await vm.StartAsync();

        await vm.OpenInOutlookCommand.ExecuteAsync();

        Assert.Equal(["AAA1"], _opener.Opened);
        Assert.False(vm.HasOpenMessage);
        Assert.False(vm.HasStatus);
    }

    [Theory]
    [InlineData(MailOpenResult.Unavailable, false, "Couldn't open that mail in Outlook.")] // busy, timed out, failed
    [InlineData(MailOpenResult.Unavailable, true, "Couldn't open that mail in Outlook.")]  // the opener itself broke
    [InlineData(MailOpenResult.NotFound, false, "Couldn't find that mail in Outlook. It may have been moved or deleted.")]
    [InlineData(MailOpenResult.NotRunning, false, "Outlook isn't running.")]
    public async Task A_failed_open_shows_a_quiet_line_and_keeps_the_card(MailOpenResult result, bool throws, string line)
    {
        _h.Add("Send the Q3 numbers", TaskState.New, sourceId: "AAA1");
        _opener.Result = result;
        _opener.Throws = throws;
        var vm = Vm();
        await vm.StartAsync();

        await vm.OpenInOutlookCommand.ExecuteAsync();

        Assert.Equal(line, vm.OpenMessage);
        Assert.True(vm.HasOpenMessage);
        Assert.False(vm.HasStatus); // not the red retry line
        Assert.True(vm.HasCurrent);
        Assert.True(vm.KeepCommand.CanExecute(null));
    }

    [Fact]
    public async Task The_line_clears_on_the_next_try_and_on_the_next_card()
    {
        _h.Add("First", TaskState.New, daysAgo: 2, sourceId: "AAA1");
        _h.Add("Second", TaskState.New, daysAgo: 1, sourceId: "BBB2");
        _opener.Result = MailOpenResult.NotFound;
        var vm = Vm();
        await vm.StartAsync();
        await vm.OpenInOutlookCommand.ExecuteAsync();
        Assert.True(vm.HasOpenMessage);

        _opener.Result = MailOpenResult.Opened;
        await vm.OpenInOutlookCommand.ExecuteAsync();
        Assert.False(vm.HasOpenMessage);

        _opener.Result = MailOpenResult.NotFound;
        await vm.OpenInOutlookCommand.ExecuteAsync();
        await vm.KeepCommand.ExecuteAsync();
        Assert.False(vm.HasOpenMessage);
    }

    [Fact]
    public async Task A_slow_open_that_fails_after_the_owner_moved_on_stays_silent()
    {
        _h.Add("First", TaskState.New, daysAgo: 2, sourceId: "AAA1");
        _h.Add("Second", TaskState.New, daysAgo: 1, sourceId: "BBB2");
        _opener.Gate = new TaskCompletionSource<MailOpenResult>();
        var vm = Vm();
        await vm.StartAsync();

        var open = vm.OpenInOutlookCommand.ExecuteAsync();
        Assert.False(vm.OpenInOutlookCommand.CanExecute(null)); // no second click while one is in flight
        await vm.KeepCommand.ExecuteAsync();
        _opener.Gate.SetResult(MailOpenResult.NotFound);
        await open;

        Assert.Equal("Second", vm.Summary);
        Assert.False(vm.HasOpenMessage);
    }

    [Fact]
    public async Task The_newest_mail_of_the_task_is_the_one_shown_and_opened()
    {
        _subjects["BBB2"] = "Re: Q3 numbers (chaser)";
        AddMulti("Send the Q3 numbers", "AAA1", "BBB2#1");
        var vm = Vm();

        await vm.StartAsync();
        await vm.OpenInOutlookCommand.ExecuteAsync();

        Assert.Equal("Re: Q3 numbers (chaser)", vm.MailSubject);
        Assert.Equal(["BBB2"], _opener.Opened);
    }

    [Fact]
    public async Task Open_waits_while_a_decision_is_in_flight()
    {
        _h.Add("First", TaskState.New, daysAgo: 2, sourceId: "AAA1");
        _h.Add("Second", TaskState.New, daysAgo: 1, sourceId: "BBB2");
        var vm = Vm();
        await vm.StartAsync();

        Task keep;
        using (_h.HoldStore())
        {
            keep = vm.KeepCommand.ExecuteAsync();
            Assert.False(vm.OpenInOutlookCommand.CanExecute(null));
            Assert.True(vm.CanOpenInOutlook); // the button stays; only its command waits
        }
        await keep;

        Assert.True(vm.OpenInOutlookCommand.CanExecute(null));
    }

    [Fact]
    public async Task A_slow_subject_for_an_earlier_card_never_lands_on_a_later_one()
    {
        _h.Add("First", TaskState.New, daysAgo: 3, sourceId: "SLOW");
        _h.Add("Second", TaskState.New, daysAgo: 2, sourceId: "AAA1");
        _h.Add("Third", TaskState.New, daysAgo: 1, sourceId: "NOROW");
        _subjects["SLOW"] = "Subject of the first mail";
        var release = new ManualResetEventSlim();
        var vm = new TriageViewModel(_h.Core);
        vm.UseMail(id => { if (id == "SLOW") release.Wait(Patience.HangGuard); return _subjects.GetValueOrDefault(id); }, _opener);

        var first = vm.StartAsync(); // card 1's lookup is stuck
        await Patience.UntilAsync(() => vm.Summary == "First", "the queue to load"); // the queue is loaded, the lookup is not
        Assert.Equal("First", vm.Summary);
        var open = vm.OpenInOutlookCommand.ExecuteAsync();
        Assert.Null(vm.MailSubject);
        await open;
        Assert.Equal(["SLOW"], _opener.Opened);

        await vm.KeepCommand.ExecuteAsync();
        await vm.KeepCommand.ExecuteAsync(); // now on "Third", which has no subject
        release.Set();
        await first;

        Assert.Equal("Third", vm.Summary);
        Assert.Null(vm.MailSubject);
        Assert.False(vm.HasMailSubject);
    }

    [Fact]
    public async Task Overlapping_refreshes_end_with_the_current_cards_subject_and_meta()
    {
        _h.Add("First", TaskState.New, daysAgo: 2, sourceId: "NOROW", requester: "Jordan Lee");
        _h.Add("Second", TaskState.New, daysAgo: 1, sourceId: "AAA1", requester: "Sam Rivers");
        var vm = Vm();
        await vm.StartAsync();

        await Task.WhenAll(vm.KeepCommand.ExecuteAsync(), vm.RefreshAsync(), vm.RefreshAsync());

        Assert.Equal("Second", vm.Summary);
        Assert.Equal("Q3 numbers for the board pack", vm.MailSubject);
        Assert.Contains("Sam Rivers", vm.Meta);
    }

    [Fact]
    public async Task Open_latest_in_thread_passes_the_mail_id_and_surfaces_failure_message()
    {
        AddMulti("Send the Q3 numbers", "AAA1", "BBB2#1");
        var vm = Vm();
        await vm.StartAsync();

        Assert.True(vm.OpenLatestInThreadCommand.CanExecute(null));
        await vm.OpenLatestInThreadCommand.ExecuteAsync();
        Assert.Equal(["BBB2"], _opener.OpenedLatest);
        Assert.Empty(_opener.Opened);
        Assert.False(vm.HasOpenMessage);

        _opener.Result = MailOpenResult.NotRunning;
        await vm.OpenLatestInThreadCommand.ExecuteAsync();
        Assert.Equal("Outlook isn't running.", vm.OpenMessage);
    }

    public void Dispose() => _h.Dispose();
}
