using TaskApp.Core;
using TaskApp.Core.Copilot;
using TaskApp.Ui.Copilot;
using TaskApp.Ui.Now;
using TaskApp.Ui.Settings;

namespace TaskApp.Ui.Tests;

public sealed class FakeCopilotHost : ICopilotHost
{
    public string? Clipboard { get; set; }
    public int Reads { get; private set; }
    public string? Copied { get; private set; }
    public bool CopyWorks { get; set; } = true;
    public bool OpenWorks { get; set; } = true;
    public List<Uri> Opened { get; } = [];
    public List<string> Hosts { get; } = [];
    public List<DateOnly> Imports { get; } = [];
    public DateOnly? Last { get; set; }
    public bool HostsThrow { get; set; }
    public bool RecordThrows { get; set; }

    public string? ReadClipboardText() { Reads++; return Clipboard; }
    public bool CopyToClipboard(string text) { if (CopyWorks) Copied = text; return CopyWorks; }
    public Exception? OpenThrows { get; set; }
    public bool OpenInBrowser(Uri uri) { if (OpenThrows is { } ex) throw ex; Opened.Add(uri); return OpenWorks; }
    public IReadOnlyList<string> TenantHosts => HostsThrow ? throw new IOException("Test: settings unreadable") : Hosts;
    public void ConfirmTenantHost(string host) => Hosts.Add(host);
    public DateOnly? LastImportOn => Last;
    public void RecordImport(DateOnly day) { if (RecordThrows) throw new IOException("Test: settings not saved"); Imports.Add(day); Last = day; }
}

public class CopilotImportViewModelTests : IDisposable
{
    private readonly Harness _h = new();
    private readonly FakeCopilotHost _host = new();
    private CopilotImportViewModel Vm(TimeProvider? clock = null) => new(_h.Core, _host, clock ?? _h.Clock);

    private const string Deck = "TASK | 2025-12-18 | Avery Quinn | teams | 2025-12-08 | Send the deck to the finance team | none";
    private const string Budget = "TASK | none | Robin Hale | meeting | 2025-12-09 | Book the budget review room | none";

    private static string Answer(params string[] lines) => string.Join('\n', lines) + $"\nEND TASKS {lines.Length}";

    private async Task<CopilotImportViewModel> Pasted(params string[] lines)
    {
        var vm = Vm();
        await vm.OpenAsync();
        _host.Clipboard = Answer(lines);
        await vm.PasteCommand.ExecuteAsync();
        return vm;
    }

    [Fact]
    public async Task Since_is_seven_days_back_the_first_time_and_the_last_import_day_after_that()
    {
        var vm = Vm();
        await vm.OpenAsync();
        Assert.Equal(new DateOnly(2025, 12, 3), vm.Since);
        Assert.Contains("Wednesday 3 December 2025 (2025-12-03)", vm.Prompt);

        _host.Last = new DateOnly(2025, 12, 8);
        await vm.OpenAsync();
        Assert.Equal(new DateOnly(2025, 12, 8), vm.Since);
    }

    [Fact]
    public async Task Since_is_never_more_than_14_days_back_and_never_in_the_future()
    {
        _host.Last = new DateOnly(2025, 10, 1);
        var vm = Vm();
        await vm.OpenAsync();
        Assert.Equal(new DateOnly(2025, 11, 26), vm.Since);
        Assert.Equal(new DateOnly(2025, 11, 26), vm.EarliestSince);
        Assert.Equal(new DateOnly(2025, 12, 10), vm.LatestSince);
        Assert.Equal("Wed 26 Nov", vm.SinceLabel);

        vm.Since = new DateOnly(2025, 1, 1);
        Assert.Equal(new DateOnly(2025, 11, 26), vm.Since);
        vm.Since = new DateOnly(2026, 1, 1);
        Assert.Equal(new DateOnly(2025, 12, 10), vm.Since);
        Assert.Equal("Today", vm.SinceLabel);
        vm.Since = new DateOnly(2025, 12, 9);
        Assert.Equal("Yesterday", vm.SinceLabel);
    }

    [Fact]
    public async Task Copy_puts_the_prompt_shown_on_the_clipboard_and_the_clipboard_is_not_read()
    {
        var vm = Vm();
        await vm.OpenAsync();
        vm.Since = new DateOnly(2025, 12, 5);

        await vm.CopyCommand.ExecuteAsync();

        Assert.Equal(vm.Prompt, _host.Copied);
        Assert.Equal(CopilotPrompts.Import(new DateOnly(2025, 12, 5)), _host.Copied);
        Assert.Equal(CopilotImportViewModel.CopiedText, vm.Notice);
        Assert.Equal(0, _host.Reads);
    }

    [Fact]
    public async Task A_copy_that_fails_says_so_and_shows_no_confirmation()
    {
        _host.CopyWorks = false;
        var vm = Vm();
        await vm.OpenAsync();
        await vm.CopyCommand.ExecuteAsync();
        Assert.Equal(CopilotImportViewModel.CopyFailedText, vm.Status);
        Assert.Null(vm.Notice);
    }

    [Fact]
    public async Task Copy_flips_HasCopied_and_Paste_or_reset_collapses_ShowPromptText()
    {
        var vm = Vm();
        await vm.OpenAsync();

        Assert.False(vm.HasCopied);
        Assert.Equal("Copy prompt", vm.CopyButtonLabel);
        Assert.False(vm.ShowPromptText);
        Assert.Equal("Show prompt ▾", vm.PromptToggleLabel);

        vm.ShowPromptText = true;
        Assert.Equal("Hide prompt ▴", vm.PromptToggleLabel);

        await vm.CopyCommand.ExecuteAsync();
        Assert.True(vm.HasCopied);
        Assert.Equal("Copied ✓", vm.CopyButtonLabel);

        // Changing Since invalidates the copied prompt so Step 1 becomes primary again.
        vm.Since = new DateOnly(2025, 12, 5);
        Assert.False(vm.HasCopied);
        Assert.Equal("Copy prompt", vm.CopyButtonLabel);

        await vm.CopyCommand.ExecuteAsync();
        Assert.True(vm.HasCopied);

        // Pasting automatically collapses the prompt preview and resets HasCopied on import.
        _host.Clipboard = Answer(Deck);
        await vm.PasteCommand.ExecuteAsync();
        Assert.False(vm.ShowPromptText);
        Assert.Equal("Show prompt ▾", vm.PromptToggleLabel);
        Assert.False(vm.HasCopied);

        // Opening fresh also collapses the prompt preview and resets HasCopied.
        vm.ShowPromptText = true;
        await vm.CopyCommand.ExecuteAsync();
        await vm.OpenAsync();
        Assert.False(vm.ShowPromptText);
        Assert.False(vm.HasCopied);
    }

    [Fact]
    public async Task Changing_since_updates_the_label_and_prompt_immediately()
    {
        var vm = Vm();
        await vm.OpenAsync();
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        vm.Since = new DateOnly(2025, 12, 8);

        Assert.Equal("Mon 8 Dec", vm.SinceLabel);
        Assert.Contains("Monday 8 December 2025 (2025-12-08)", vm.Prompt);
        Assert.Contains(nameof(vm.SinceLabel), raised);
        Assert.Contains(nameof(vm.Prompt), raised);
    }

    [Fact]
    public async Task Paste_reads_the_clipboard_then_shows_the_summary_and_the_first_card()
    {
        var vm = Vm();
        await vm.OpenAsync();
        Assert.Equal(0, _host.Reads);
        Assert.True(vm.ShowImport);
        _host.Clipboard = Answer(Deck, Budget);

        await vm.PasteCommand.ExecuteAsync();

        Assert.Equal(1, _host.Reads);
        Assert.Equal("Copilot found 2: 2 new", vm.SummaryLine);
        Assert.Equal([new DateOnly(2025, 12, 10)], _host.Imports);
        Assert.False(vm.ShowImport);
        Assert.True(vm.ShowCard);
        Assert.Equal("Send the deck to the finance team", vm.Current!.Summary);
        Assert.Equal("from Avery Quinn · Teams · asked Mon 8 Dec · due Thu 18 Dec", vm.Current.Meta);
        Assert.Equal("1 of 2", vm.ProgressText);
        Assert.False(vm.HasNotes);
        Assert.False(vm.Current.HasSameAs);
    }

    [Theory]
    [InlineData("", CopilotImportViewModel.NoTextText)]
    [InlineData("Here is some chatter, no lines.", CopilotImportViewModel.NoTaskLinesText)]
    public async Task A_paste_with_nothing_to_read_says_why_and_proposes_nothing(string clipboard, string said)
    {
        var vm = Vm();
        await vm.OpenAsync();
        _host.Clipboard = clipboard;
        await vm.PasteCommand.ExecuteAsync();
        Assert.Equal(said, vm.Status);
        Assert.Null(vm.Current);
        Assert.Empty(_h.Service.PendingProposals());
        Assert.Empty(_host.Imports);
    }

    [Fact]
    public async Task An_answer_over_200_KB_is_refused_unread()
    {
        var vm = Vm();
        await vm.OpenAsync();
        _host.Clipboard = new string('x', CopilotAnswer.MaxBytes + 1);
        await vm.PasteCommand.ExecuteAsync();
        Assert.Equal(CopilotImportViewModel.TooLongText, vm.Status);
    }

    [Fact]
    public async Task Nothing_found_is_a_quiet_line_with_the_date()
    {
        var vm = Vm();
        await vm.OpenAsync();
        _host.Clipboard = "END TASKS 0";
        await vm.PasteCommand.ExecuteAsync();
        Assert.Equal("Copilot found nothing since Wed 3 Dec.", vm.Notice);
        Assert.Null(vm.Status);
        Assert.Single(_host.Imports);
    }

    [Fact]
    public async Task A_count_mismatch_and_a_cut_off_answer_show_their_notes()
    {
        var vm = Vm();
        await vm.OpenAsync();
        _host.Clipboard = Deck + "\nEND TASKS 3";
        await vm.PasteCommand.ExecuteAsync();
        Assert.Equal(["Copilot said 3, Task read 1."], vm.Notes);

        _host.Clipboard = Budget;
        await vm.PasteCommand.ExecuteAsync();
        Assert.Equal(["Copilot's answer may be cut off. Try a shorter range."], vm.Notes);
        Assert.True(vm.HasNotes);
    }

    [Fact]
    public async Task Keep_adds_an_active_task_and_shows_the_next_card()
    {
        var vm = await Pasted(Deck, Budget);

        await vm.KeepCommand.ExecuteAsync();

        var task = Assert.Single(_h.Service.RankActive(false)).Item;
        Assert.Equal("Send the deck to the finance team", task.Summary);
        Assert.Equal(TaskState.Active, task.State);
        Assert.Equal("Book the budget review room", vm.Current!.Summary);
        Assert.Equal("2 of 2", vm.ProgressText);
        Assert.Null(vm.Notice);
    }

    [Fact]
    public async Task Dismiss_and_Dismiss_the_rest_leave_no_task_and_an_empty_page()
    {
        var vm = await Pasted(Deck, Budget);
        await vm.DismissCommand.ExecuteAsync();
        Assert.Equal("Book the budget review room", vm.Current!.Summary);

        await vm.DismissRestCommand.ExecuteAsync();

        Assert.Null(vm.Current);
        Assert.Equal("Skipped the rest.", vm.Notice);
        Assert.Empty(_h.Service.PendingProposals());
        Assert.Empty(_h.Service.RankActive(false));
        Assert.True(vm.ShowImport);
        Assert.True(vm.ShowAllDone);
    }

    [Fact]
    public async Task Done_for_now_closes_the_page_and_leaves_the_cards_waiting()
    {
        var vm = await Pasted(Deck, Budget);
        var closed = 0;
        vm.Closed += () => closed++;

        await vm.DoneForNowCommand.ExecuteAsync();

        Assert.Equal(1, closed);
        Assert.Equal(2, _h.Service.PendingProposals().Count);
        var again = Vm();
        await again.OpenAsync();
        Assert.True(again.ShowCard);
        Assert.False(again.ShowImport);
    }

    [Fact]
    public async Task A_card_like_an_open_task_offers_Same_as_and_it_adds_the_item_to_that_task()
    {
        var mine = _h.Add("Send the deck to the finance team", requester: "Avery Quinn");
        var vm = await Pasted(Deck);

        Assert.Equal("Copilot found 1: 1 looks like a task you have", vm.SummaryLine);
        Assert.False(vm.Current!.IsClosedMatch);
        Assert.Null(vm.Current.ClosedMatchNote);
        Assert.True(vm.Current.HasSameAs);
        Assert.Equal("\"Send the deck to the finance team\"", vm.Current.SameAsText);
        Assert.True(vm.SameAsCommand.CanExecute(null));

        await vm.SameAsCommand.ExecuteAsync();

        Assert.Null(vm.Current);
        Assert.DoesNotContain(_h.Service.RankActive(false), r => r.Item.Id != mine.Id);
        Assert.Contains(_h.Service.History(mine.Id), e => e.Kind == TaskEventKind.Comment && e.Text!.StartsWith("From Copilot: "));
    }

    [Fact]
    public async Task A_card_matching_a_recently_done_task_shows_Already_done_and_offers_Skip_or_Add_anyway()
    {
        var done = _h.Add("Send the deck to the finance team", requester: "Avery Quinn");
        _h.Service.Done(done.Id);
        var doneToo = _h.Add("Book the budget review room", requester: "Robin Hale");
        _h.Service.Done(doneToo.Id);
        _h.Clock.Advance(TimeSpan.FromDays(2));

        var vm = await Pasted(Deck, Budget);

        Assert.Equal("Copilot found 2: 2 look like closed tasks", vm.SummaryLine);
        Assert.True(vm.Current!.IsClosedMatch);
        Assert.Equal("Already done 2 days ago — \"Send the deck to the finance team\"", vm.Current.ClosedMatchNote);
        Assert.False(vm.Current.HasSameAs);
        Assert.False(vm.SameAsCommand.CanExecute(null));

        await vm.DismissCommand.ExecuteAsync(); // Skip the first closed match
        Assert.Empty(_h.Service.RankActive(false));

        // Add anyway on the second closed match creates a new active task while keeping the done one closed.
        Assert.True(vm.Current!.IsClosedMatch);
        Assert.Equal("Already done 2 days ago — \"Book the budget review room\"", vm.Current.ClosedMatchNote);
        await vm.KeepCommand.ExecuteAsync();

        Assert.Null(vm.Current);
        var added = Assert.Single(_h.Service.RankActive(false)).Item;
        Assert.NotEqual(doneToo.Id, added.Id);
        Assert.Equal(TaskState.Done, _h.Service.Get(doneToo.Id)!.State);
    }

    [Fact]
    public async Task A_card_matching_a_task_done_today_or_yesterday_formats_the_day_naturally()
    {
        var yesterday = _h.Add("Book the budget review room", requester: "Robin Hale");
        _h.Service.Done(yesterday.Id);
        _h.Clock.Advance(TimeSpan.FromDays(1));
        var today = _h.Add("Send the deck to the finance team", requester: "Avery Quinn");
        _h.Service.Done(today.Id);

        var vm = await Pasted(Deck, Budget);

        Assert.Equal("Already done today — \"Send the deck to the finance team\"", vm.Current!.ClosedMatchNote);
        await vm.DismissCommand.ExecuteAsync();
        Assert.Equal("Already done yesterday — \"Book the budget review room\"", vm.Current!.ClosedMatchNote);
    }

    [Fact]
    public async Task A_card_matching_a_recently_dropped_or_not_mine_task_shows_the_matching_closed_label()
    {
        var dropped = _h.Add("Send the deck to the finance team", requester: "Avery Quinn");
        _h.Service.Drop(dropped.Id);
        var notMine = _h.Add("Book the budget review room", requester: "Robin Hale");
        _h.Service.NotMine(notMine.Id);
        _h.Clock.Advance(TimeSpan.FromDays(2));

        var vm = await Pasted(Deck, Budget);

        Assert.True(vm.Current!.IsClosedMatch);
        Assert.False(vm.Current.HasSameAs);
        Assert.Equal("Already dropped 2 days ago — \"Send the deck to the finance team\"", vm.Current.ClosedMatchNote);
        await vm.DismissCommand.ExecuteAsync();

        Assert.True(vm.Current!.IsClosedMatch);
        Assert.False(vm.Current.HasSameAs);
        Assert.Equal("Marked not for me 2 days ago — \"Book the budget review room\"", vm.Current.ClosedMatchNote);
    }

    [Fact]
    public async Task Exact_link_match_against_a_closed_task_still_auto_skips_without_a_card()
    {
        var vm = await Pasted(WithLink(TeamsLink));
        await vm.KeepCommand.ExecuteAsync();
        var task = Assert.Single(_h.Service.RankActive(false)).Item;
        _h.Service.Done(task.Id);
        _h.Clock.Advance(TimeSpan.FromDays(2));

        _host.Clipboard = Answer(WithLink("https://teams.microsoft.com/l/message/19%3Aabc/123?tenantId=z"));
        await vm.PasteCommand.ExecuteAsync();

        Assert.Equal("Copilot found 1: 1 already in Task", vm.SummaryLine);
        Assert.Null(vm.Current);
        Assert.Empty(_h.Service.PendingProposals());
    }

    [Fact]
    public async Task Same_as_is_off_when_nothing_matched()
    {
        var vm = await Pasted(Deck);
        Assert.False(vm.SameAsCommand.CanExecute(null));
    }

    [Fact]
    public async Task A_reworded_item_after_a_dismissal_is_marked_like_one_you_dismissed_and_has_no_Same_as()
    {
        var vm = await Pasted(Deck);
        await vm.DismissCommand.ExecuteAsync();
        _host.Clipboard = Answer("TASK | none | Avery Quinn | teams | 2025-12-09 | Send the finance team the deck");

        await vm.PasteCommand.ExecuteAsync();

        Assert.Equal("Copilot found 1: 1 like one you dismissed", vm.SummaryLine);
        Assert.Equal("Like one you dismissed Wed 10 Dec: \"Send the deck to the finance team\"", vm.Current!.LikeNote);
        Assert.False(vm.Current.HasSameAs);
    }

    [Fact]
    public async Task A_line_that_joined_a_waiting_card_shows_what_copilot_also_said()
    {
        var vm = await Pasted(Deck);
        _host.Clipboard = Answer("TASK | none | Avery Quinn | teams | 2025-12-09 | Send the finance team the deck now");

        await vm.PasteCommand.ExecuteAsync();

        Assert.Equal("Copilot found 1: 1 joins a card waiting here", vm.SummaryLine);
        Assert.Equal("Copilot also said: Send the finance team the deck now", vm.Current!.AlsoSaid);
        Assert.Equal("1 of 1", vm.ProgressText);
    }

    [Fact]
    public async Task A_due_word_and_an_item_found_in_mail_are_said_on_the_card()
    {
        var vm = await Pasted("TASK | Friday | Avery Quinn | email | 2025-12-09 | Send the deck to the finance team | none");
        Assert.Equal("Copilot said due: Friday", vm.Current!.DueNote);
        Assert.Equal("Copilot found this in mail", vm.Current.MailNote);
        Assert.Equal("from Avery Quinn · Mail · asked Tue 9 Dec", vm.Current.Meta);
    }

    [Fact]
    public async Task A_promise_reads_you_offered_and_a_keep_that_no_longer_applies_says_so_and_adds_nothing()
    {
        var vm = await Pasted("TASK | none | me | teams | 2025-12-09 | Call the supplier back | none");
        Assert.Equal("you offered · Teams · asked Tue 9 Dec", vm.Current!.Meta);

        _h.Service.DismissProposal(vm.Current.Key); // decided elsewhere while the card was open
        await vm.KeepCommand.ExecuteAsync();

        Assert.Equal(CopilotImportViewModel.DecideFailedText, vm.Status);
        Assert.Null(vm.Notice);
        Assert.Empty(_h.Service.RankActive(false));
        Assert.Null(vm.Current); // the page reloaded: nothing waits any more
    }

    [Fact]
    public async Task Nothing_found_today_reads_in_lower_case()
    {
        _host.Last = new DateOnly(2025, 12, 10);
        var vm = Vm();
        await vm.OpenAsync();
        _host.Clipboard = "END TASKS 0";
        await vm.PasteCommand.ExecuteAsync();
        Assert.Equal("Copilot found nothing since today.", vm.Notice);
    }

    // Failures from Core and the app's side never escape a command (they would end in async void), and say so.

    [Fact]
    public async Task A_load_that_fails_says_so_and_Try_again_clears_the_line_when_it_works()
    {
        await Pasted(WithLink(TeamsLink));
        var vm = Vm();
        _host.HostsThrow = true;

        await vm.OpenAsync();

        Assert.Equal(CopilotImportViewModel.LoadErrorText, vm.Status);
        Assert.True(vm.RetryCommand.CanExecute(null));

        _host.HostsThrow = false;
        await vm.RetryCommand.ExecuteAsync();

        Assert.Null(vm.Status);
        Assert.False(vm.RetryCommand.CanExecute(null));
        Assert.True(vm.ShowCard);
    }

    [Fact]
    public async Task A_paste_Core_cannot_save_says_so_and_shows_no_cards()
    {
        var vm = Vm(new FakeClock(Harness.Wed10am)); // the page's own clock keeps working
        await vm.OpenAsync();
        _host.Clipboard = Answer(Deck);
        _h.Clock.Broken = true; // Core's clock: the save throws
        await vm.PasteCommand.ExecuteAsync();
        _h.Clock.Broken = false;

        Assert.Equal(CopilotImportViewModel.ReadFailedText, vm.Status);
        Assert.Null(vm.Current);
        Assert.Null(vm.SummaryLine);
        Assert.Empty(_host.Imports);
        Assert.True(vm.PasteCommand.CanExecute(null));
    }

    [Fact]
    public async Task A_settings_file_that_will_not_save_does_not_hide_the_saved_cards()
    {
        _host.RecordThrows = true;
        var vm = await Pasted(Deck);

        Assert.Null(vm.Status);
        Assert.True(vm.ShowCard);
        Assert.Equal("Copilot found 1: 1 new", vm.SummaryLine);
        Assert.Single(_h.Service.PendingProposals());
    }

    [Fact]
    public async Task A_decision_that_fails_says_so()
    {
        var vm = Vm(new FakeClock(Harness.Wed10am));
        await vm.OpenAsync();
        _host.Clipboard = Answer(Deck, Budget);
        await vm.PasteCommand.ExecuteAsync();
        _h.Clock.Broken = true;
        await vm.DismissRestCommand.ExecuteAsync();
        _h.Clock.Broken = false;

        Assert.Equal(CopilotImportViewModel.DecideFailedText, vm.Status);
        Assert.Equal(2, _h.Service.PendingProposals().Count);
        Assert.True(vm.ShowCard);
    }

    [Fact]
    public async Task While_one_decision_is_running_another_cannot_start_on_the_same_card()
    {
        var vm = await Pasted(Deck, Budget);
        Task keep;
        using (_h.HoldStore())
        {
            keep = vm.KeepCommand.ExecuteAsync();
            Assert.False(vm.DismissCommand.CanExecute(null));
            Assert.False(vm.KeepCommand.CanExecute(null));
            await vm.DismissCommand.ExecuteAsync(); // pressed too soon: does nothing
        }
        await keep;

        Assert.Single(_h.Service.RankActive(false));
        Assert.Equal("Book the budget review room", vm.Current!.Summary);
        Assert.True(vm.DismissCommand.CanExecute(null));
    }

    [Fact]
    public async Task The_open_button_is_named_for_the_host()
    {
        Assert.Equal("Open in Teams", (await Pasted(WithLink(TeamsLink))).Current!.OpenLabel);
        var outlook = await Pasted(WithLink("https://outlook.office.com/mail/id/AAA").Replace("Send the deck", "Print the plan"));
        Assert.Equal("Open in Outlook", outlook.Current!.OpenLabel);
        _host.Hosts.Add("contoso.sharepoint.com");
        var sp = await Pasted(WithLink("https://contoso.sharepoint.com/sites/Site1/File1.docx").Replace("Send the deck", "Fix the sheet"));
        Assert.Equal("Open", sp.Current!.OpenLabel);
    }

    [Fact]
    public async Task Only_a_link_that_may_open_has_a_button_label()
    {
        Assert.Null((await Pasted(WithLink("https://evil.example/x"))).Current!.OpenLabel);
        var ask = await Pasted(WithLink("https://contoso.sharepoint.com/sites/Site1/File1.docx").Replace("Send the deck", "Fix the sheet"));
        Assert.Equal(CardLink.AskTenant, ask.Current!.Link);
        Assert.Null(ask.Current.OpenLabel);
    }

    [Theory]
    [InlineData(CardLink.Open, true, false, false)]
    [InlineData(CardLink.AskTenant, false, true, true)] // the owner can read what is being asked about
    [InlineData(CardLink.Plain, false, false, true)]
    [InlineData(CardLink.None, false, false, false)]
    public void The_card_says_which_link_part_to_draw(CardLink link, bool open, bool ask, bool text)
    {
        var card = new CopilotCard("copilot:k", "Send the deck", "", null, null, null, null, null, null, link,
            "https://teams.microsoft.com/l/x", "teams.microsoft.com", null);

        Assert.Equal((open, ask, text), (card.HasOpen, card.HasAsk, card.ShowLinkText));
    }

    [Fact]
    public async Task A_host_list_that_cannot_be_read_when_opening_says_so_and_opens_nothing()
    {
        var vm = await Pasted(WithLink(TeamsLink));
        _host.HostsThrow = true;
        await vm.OpenLinkCommand.ExecuteAsync();
        Assert.Equal(CopilotImportViewModel.LinkFailedText, vm.Status);
        Assert.Empty(_host.Opened);
    }

    [Fact]
    public async Task The_count_of_waiting_proposals_needs_no_load()
    {
        Assert.Equal(0, _h.Service.PendingProposalCount());
        await Pasted(Deck, Budget);
        Assert.Equal(2, _h.Service.PendingProposalCount());
    }

    // Links: only Microsoft hosts (and the owner's confirmed SharePoint host) open, and what opens is the parsed uri.

    private const string TeamsLink = "https://teams.microsoft.com/l/message/19%3Aabc/123?context=x&tenantId=y";

    private static string WithLink(string link) =>
        $"TASK | none | Avery Quinn | teams | 2025-12-09 | Send the deck to the finance team | {link}";

    [Fact]
    public async Task A_teams_link_shows_in_full_with_its_host_and_opens_the_parsed_uri()
    {
        var vm = await Pasted(WithLink("HTTPS://TEAMS.Microsoft.com/l/message/19%3Aabc/123?context=x&tenantId=y"));

        Assert.Equal(CardLink.Open, vm.Current!.Link);
        Assert.Equal(TeamsLink, vm.Current.LinkText);
        Assert.Equal("opens teams.microsoft.com", vm.Current.OpensText);
        await vm.OpenLinkCommand.ExecuteAsync();

        var opened = Assert.Single(_host.Opened);
        Assert.Equal(TeamsLink, opened.AbsoluteUri);
    }

    [Theory]
    [InlineData("https://evil.example/l/message/1")]
    [InlineData("https://teams.microsoft.com.evil.example/x")]
    [InlineData("https://sharepoint.com/x")]
    public async Task A_link_on_any_other_host_is_plain_text_and_is_never_opened(string link)
    {
        var vm = await Pasted(WithLink(link));

        Assert.Equal(CardLink.Plain, vm.Current!.Link);
        Assert.False(vm.OpenLinkCommand.CanExecute(null));
        await vm.OpenLinkCommand.ExecuteAsync();
        Assert.Empty(_host.Opened);
    }

    [Theory]
    [InlineData("https://teams.microsoft.com@evil.example/x")]
    [InlineData("http://teams.microsoft.com/x")]
    [InlineData("https://xn--teams-microsoft.com/x")]
    [InlineData("javascript:alert(1)")]
    public async Task A_link_that_fails_the_shape_rules_never_reaches_the_card(string link)
    {
        var vm = await Pasted(WithLink(link));
        Assert.Equal(CardLink.None, vm.Current!.Link);
        Assert.Null(vm.Current.LinkText);
        await vm.OpenLinkCommand.ExecuteAsync();
        Assert.Empty(_host.Opened);
    }

    [Fact]
    public async Task A_card_without_a_link_has_no_link_row()
    {
        var vm = await Pasted(Deck);
        Assert.Equal(CardLink.None, vm.Current!.Link);
        Assert.False(vm.Current.HasLink);
    }

    [Fact]
    public async Task A_sharepoint_link_asks_once_and_only_a_yes_stores_the_host()
    {
        var vm = await Pasted(WithLink("https://contoso.sharepoint.com/sites/Site1/File1.docx"));

        Assert.Equal(CardLink.AskTenant, vm.Current!.Link);
        Assert.Equal("Is contoso.sharepoint.com your company's SharePoint?", vm.Current.AskText);
        Assert.False(vm.OpenLinkCommand.CanExecute(null));
        await vm.OpenLinkCommand.ExecuteAsync();
        Assert.Empty(_host.Opened);

        await vm.ConfirmHostCommand.ExecuteAsync();

        Assert.Equal(["contoso.sharepoint.com"], _host.Hosts);
        Assert.Equal(CardLink.Open, vm.Current!.Link);
        await vm.OpenLinkCommand.ExecuteAsync();
        Assert.Equal("https://contoso.sharepoint.com/sites/Site1/File1.docx", Assert.Single(_host.Opened).AbsoluteUri);
    }

    [Fact]
    public async Task Answering_No_stores_nothing_and_the_link_stays_plain_until_the_next_visit()
    {
        var vm = await Pasted(WithLink("https://contoso.sharepoint.com/sites/Site1/File1.docx"));

        await vm.NotMyHostCommand.ExecuteAsync();

        Assert.Empty(_host.Hosts);
        Assert.Equal(CardLink.Plain, vm.Current!.Link);
        await vm.OpenAsync();
        Assert.Equal(CardLink.AskTenant, vm.Current!.Link);
    }

    [Fact]
    public async Task A_confirmed_host_opens_without_asking_and_a_browser_that_fails_says_so()
    {
        _host.Hosts.Add("contoso-my.sharepoint.com");
        _host.OpenWorks = false;
        var vm = await Pasted(WithLink("https://contoso-my.sharepoint.com/personal/person_a_contoso_com/Documents/File1.docx"));

        Assert.Equal(CardLink.Open, vm.Current!.Link);
        await vm.OpenLinkCommand.ExecuteAsync();

        Assert.Equal(CopilotImportViewModel.LinkFailedText, vm.Status);
    }

    [Fact]
    public async Task A_sharepoint_look_alike_of_a_confirmed_host_is_not_opened()
    {
        _host.Hosts.Add("contoso.sharepoint.com");
        var vm = await Pasted(WithLink("https://contoso.sharepoint.com.evil.example/x"));
        Assert.Equal(CardLink.Plain, vm.Current!.Link);
    }

    // Lines Task couldn't read.

    private const string Broken = "TASK | none | Avery Quinn | teams | Send the deck";

    [Fact]
    public async Task Unreadable_lines_show_after_the_last_card_and_can_be_ignored()
    {
        var vm = await Pasted(Deck, Broken);
        Assert.False(vm.ShowUnreadable);
        Assert.Equal("1 line Task couldn't read", vm.UnreadableTitle);
        await vm.DismissCommand.ExecuteAsync();

        Assert.True(vm.ShowUnreadable);
        var row = Assert.Single(vm.Unreadable);
        Assert.Equal(Broken, row.Text);

        await vm.IgnoreCommand.ExecuteAsync(row);

        Assert.Empty(vm.Unreadable);
        Assert.False(vm.ShowUnreadable);
        Assert.Empty(_h.Service.UnreadableLines());
    }

    [Fact]
    public async Task Add_as_task_hands_the_raw_line_to_the_app_and_keeps_the_row_until_it_is_ignored()
    {
        var vm = await Pasted(Broken);
        string? text = null;
        vm.AddAsTaskRequested += t => text = t;
        var row = vm.Unreadable.Single();

        await vm.AddAsTaskCommand.ExecuteAsync(row);

        Assert.Equal(Broken, text);
        Assert.Single(vm.Unreadable);
        Assert.Empty(_h.Service.RankActive(false)); // nothing becomes a task without the owner's edit and save
    }

    [Fact]
    public async Task Paste_another_answer_brings_the_prompt_back_without_losing_the_cards()
    {
        var vm = await Pasted(Deck);
        Assert.False(vm.ShowImport);

        await vm.PasteAnotherCommand.ExecuteAsync();
        Assert.True(vm.ShowImport);
        Assert.False(vm.ShowCard);

        await vm.BackToProposalsCommand.ExecuteAsync();
        Assert.True(vm.ShowCard);
        Assert.Single(_h.Service.PendingProposals());
    }

    // The header menu row and the settings the page keeps.

    [Fact]
    public async Task The_header_menu_row_counts_what_waits()
    {
        var now = new NowViewModel(_h.Core, _h.Clock);
        await now.RefreshAsync();
        Assert.Equal("Ask Copilot…", now.CopilotMenuText);

        await Pasted(Deck, Budget);
        await now.RefreshAsync();

        Assert.Equal(2, now.CopilotWaiting);
        Assert.Equal("Ask Copilot (2 to look at)", now.CopilotMenuText);
    }

    [Fact]
    public void Only_plain_sharepoint_hosts_survive_in_settings()
    {
        var cleaned = (new AppSettings
        {
            CopilotTenantHosts = ["Contoso.SharePoint.com", "contoso-my.sharepoint.com", "teams.microsoft.com", "evil.example",
                "a.b.sharepoint.com", "sharepoint.com", "contoso.sharepoint.com", "-x.sharepoint.com", "x.sharepoint.com/y", ""],
        }).Cleaned();

        Assert.Equal(["contoso.sharepoint.com", "contoso-my.sharepoint.com"], cleaned.CopilotTenantHosts);
    }

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task Since_label_updates_on_open_even_when_the_day_did_not_change()
    {
        var vm = await Pasted(Deck); // today is now the last import
        await vm.OpenAsync();
        Assert.Equal("Today", vm.SinceLabel);
        _h.Clock.Advance(TimeSpan.FromDays(1));
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        await vm.OpenAsync();

        Assert.Equal(new DateOnly(2025, 12, 10), vm.Since);
        Assert.Equal("Yesterday", vm.SinceLabel);
        Assert.Contains(nameof(vm.SinceLabel), raised);
        Assert.Contains(nameof(vm.LatestSince), raised);
    }

    [Fact]
    public async Task A_link_that_fails_to_open_is_logged_without_the_link()
    {
        const string link = "https://teams.microsoft.com/l/message/19:secret-thread/1";
        var logged = new System.Collections.Concurrent.ConcurrentQueue<string>();
        UiLog.Sink = (context, ex) => logged.Enqueue($"{context}: {ex}");
        try
        {
            var vm = await Pasted($"TASK | none | Avery Quinn | teams | 2025-12-08 | Send the deck to the finance team | {link}");
            _host.OpenThrows = new System.ComponentModel.Win32Exception(1155, $"Couldn't start '{link}'");
            await vm.OpenLinkCommand.ExecuteAsync();
            Assert.Equal(CopilotImportViewModel.LinkFailedText, vm.Status);
        }
        finally { UiLog.Sink = null; }
        var line = Assert.Single(logged, l => l.StartsWith("copilot open link"));
        Assert.Contains("Win32Exception 1155", line);
        Assert.DoesNotContain("secret-thread", line);
    }

    [Fact]
    public async Task Done_on_new_proposal_creates_done_task_with_requester_and_email_and_advances()
    {
        const string withEmail = "TASK | 2025-12-18 | Avery Quinn <avery.quinn@contoso.example> | teams | 2025-12-08 | Send the deck to the finance team | none";
        var vm = await Pasted(withEmail, Budget);

        Assert.True(vm.DoneCommand.CanExecute(null));
        Assert.Equal("1 of 2", vm.ProgressText);

        await vm.DoneCommand.ExecuteAsync();

        var doneTask = Assert.Single(_h.Store.All(null), t => t.State == TaskState.Done);
        Assert.Equal("Send the deck to the finance team", doneTask.Summary);
        Assert.Equal("Avery Quinn", doneTask.Requester);
        Assert.Equal("avery.quinn@contoso.example", doneTask.RequesterAddress);
        Assert.NotNull(doneTask.ClosedAt);
        Assert.NotNull(doneTask.ContactId);
        Assert.Equal(new DateOnly(2025, 12, 18), DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(doneTask.DueAt!.Value, _h.Clock.LocalTimeZone).DateTime));
        Assert.DoesNotContain(_h.Store.All(null), t => t.State == TaskState.Active);

        // Advances cleanly to the second item, then finishes.
        Assert.True(vm.ShowCard);
        Assert.Equal("Book the budget review room", vm.Current!.Summary);
        Assert.Equal("2 of 2", vm.ProgressText);

        await vm.DoneCommand.ExecuteAsync();
        Assert.Equal(2, _h.Store.All(null).Count(t => t.State == TaskState.Done));
        Assert.False(vm.HasCurrent);
        Assert.True(vm.ShowAllDone);
    }

    [Fact]
    public async Task Done_on_open_task_match_merges_and_completes_the_existing_open_task()
    {
        var open = _h.Add("Send the deck to the finance team", TaskState.Active, requester: "Avery Quinn");
        var vm = await Pasted(Deck, Budget);

        Assert.True(vm.Current!.HasSameAs);
        Assert.Equal(open.Id, vm.Current.SameAsTaskId);

        await vm.DoneCommand.ExecuteAsync();

        var updated = _h.Service.Get(open.Id)!;
        Assert.Equal(TaskState.Done, updated.State);
        Assert.NotNull(updated.ClosedAt);
        Assert.Single(_h.Store.All(null)); // no duplicate created
        Assert.Contains(updated.SourceIds, s => s.StartsWith("copilot:", StringComparison.Ordinal));
        Assert.Equal("Book the budget review room", vm.Current!.Summary);
    }

    [Fact]
    public async Task Done_on_already_closed_match_skips_without_creating_duplicate()
    {
        var existing = _h.Add("Send the deck to the finance team", TaskState.Active, requester: "Avery Quinn");
        _h.Service.Done(existing.Id);

        var vm = await Pasted(Deck, Budget);

        Assert.True(vm.Current!.IsClosedMatch);

        await vm.DoneCommand.ExecuteAsync();

        Assert.Single(_h.Store.All(null)); // no duplicate created
        Assert.Equal(TaskState.Done, _h.Service.Get(existing.Id)!.State);
        Assert.Equal("Book the budget review room", vm.Current!.Summary);
    }
}
