using TaskApp.Core;
using TaskApp.Core.Copilot;
using TaskApp.Ui.Copilot;
using TaskApp.Ui.Now;

namespace TaskApp.Ui.Tests;

public class AskCopilotViewModelTests : IDisposable
{
    private readonly Harness _h = new();
    private readonly FakeCopilotHost _host = new();

    public void Dispose() => _h.Dispose();

    private const string Waiting = """
        STATUS | waiting
        WAITING ON | Sam Rivers
        LATEST | 2025-12-09 Sam said Friday works, but wants the regional split first.
        NEXT | Send Sam the regional split.
        SOURCE | https://teams.microsoft.com/l/message/19:abc/1765000000000
        """;

    private async Task<(TaskDetailViewModel Detail, AskCopilotViewModel Ask, TaskItem Task)> Open(string summary = "Send Sam the Q1 numbers",
        string requester = "Sam Rivers", TaskState state = TaskState.Active)
    {
        var task = _h.Add(summary, requester: requester, state: state, daysAgo: 2);
        var detail = new TaskDetailViewModel(_h.Core, _h.Clock);
        detail.UseCopilot(_host);
        await detail.OpenAsync(task.Id);
        return (detail, AskFor(task.Id, detail), task);
    }

    // The task page now copies a prompt in one click and has no panel; these drive the panel's view model as its page did.
    private AskCopilotViewModel AskFor(Guid id, TaskDetailViewModel? page = null)
    {
        AskCopilotViewModel? ask = null;
        ask = new AskCopilotViewModel(_h.Core, _host, _h.Clock, async () =>
        {
            if (page is not null) await page.RefreshAsync();
            if (_h.Service.Get(id) is { } t) ask!.Show(t);
            else ask!.Clear();
        });
        ask.Show(_h.Service.Get(id)!);
        return ask;
    }

    private int Events(Guid id) => _h.Service.History(id).Count;

    private async Task Paste(AskCopilotViewModel ask, string? clipboard)
    {
        _host.Clipboard = clipboard;
        await ask.PasteCommand.ExecuteAsync();
    }

    [Fact]
    public async Task The_panel_shows_the_filled_prompt_and_opening_it_copies_and_reads_nothing()
    {
        var (detail, ask, _) = await Open();
        Assert.True(detail.HasAsk);
        Assert.False(ask.IsOpen);
        Assert.Equal("Find everything about this task in my email, Teams chats and meetings since Monday 8 December 2025 (2025-12-08): " +
            "\"Send Sam the Q1 numbers\", asked by \"Sam Rivers\".", ask.Prompt.Split('\n')[0]);

        await ask.ToggleCommand.ExecuteAsync();

        Assert.True(ask.IsOpen);
        Assert.Equal(0, _host.Reads);
        Assert.Null(_host.Copied);
        Assert.False(ask.HasProposal);
    }

    [Fact]
    public async Task A_task_without_a_requester_asks_without_the_asked_by_clause()
    {
        var (_, ask, _) = await Open(requester: " ");
        Assert.DoesNotContain("asked by", ask.Prompt);
    }

    [Fact]
    public async Task Copy_puts_exactly_the_shown_prompt_on_the_clipboard_and_says_so()
    {
        var (_, ask, _) = await Open();
        await ask.CopyCommand.ExecuteAsync();
        Assert.Equal(ask.Prompt, _host.Copied);
        Assert.Equal(CopilotImportViewModel.CopiedText, ask.Notice);
        Assert.Equal(0, _host.Reads);

        _host.CopyWorks = false;
        await ask.CopyCommand.ExecuteAsync();
        Assert.Equal(CopilotImportViewModel.CopyFailedText, ask.Notice);
    }

    [Fact]
    public async Task Paste_reads_the_clipboard_once_and_writes_nothing()
    {
        var (_, ask, task) = await Open();
        var before = Events(task.Id);

        await Paste(ask, Waiting);

        Assert.Equal(1, _host.Reads);
        Assert.Equal(before, Events(task.Id));
        var after = _h.Service.Get(task.Id)!;
        Assert.Equal(task.State, after.State);
        Assert.Equal(TaskProgress.None, after.Progress);
        Assert.True(ask.HasComment);
        Assert.Equal("From Copilot: 2025-12-09 - Sam said Friday works, but wants the regional split first. " +
            "Next: Send Sam the regional split. Waiting on: Sam Rivers.\nhttps://teams.microsoft.com/l/message/19:abc/1765000000000", ask.ProposalText);
        Assert.False(ask.CouldntRead);
    }

    [Fact]
    public async Task Add_writes_one_owner_comment_with_the_edited_text_and_nothing_else()
    {
        var (detail, ask, task) = await Open();
        await Paste(ask, Waiting);
        ask.ProposalText = "From Copilot: Sam wants the split first. Waiting on: Sam Rivers.";
        var before = Events(task.Id);

        await ask.AddCommand.ExecuteAsync();

        var events = _h.Service.History(task.Id);
        Assert.Equal(before + 1, events.Count);
        var added = events[0];
        Assert.Equal(TaskEventKind.Comment, added.Kind);
        Assert.Equal(TaskEventCause.Owner, added.Cause);
        Assert.Equal("From Copilot: Sam wants the split first. Waiting on: Sam Rivers.", added.Text);
        var after = _h.Service.Get(task.Id)!;
        Assert.Equal(TaskProgress.None, after.Progress); // Copilot said waiting; Add never applies it
        Assert.True(after.IsOpen);
        Assert.False(ask.HasComment);
        Assert.Equal(AskCopilotViewModel.AddedText, ask.Notice);
        Assert.Contains(detail.Lines, l => l.IsComment && l.Text.StartsWith("From Copilot: Sam wants", StringComparison.Ordinal)); // the page refreshed
        Assert.True(ask.OfferWaiting); // the status offer stays until its own click
    }

    [Fact]
    public async Task Add_is_off_with_nothing_proposed_or_a_blank_box_and_never_adds_twice()
    {
        var (_, ask, task) = await Open();
        Assert.False(ask.AddCommand.CanExecute(null));
        await Paste(ask, Waiting);
        Assert.True(ask.AddCommand.CanExecute(null));
        ask.ProposalText = "   ";
        Assert.False(ask.AddCommand.CanExecute(null));
        ask.ProposalText = "A note";

        await ask.AddCommand.ExecuteAsync();
        await ask.AddCommand.ExecuteAsync();

        Assert.Single(_h.Service.History(task.Id), e => e.Kind == TaskEventKind.Comment);
    }

    [Fact]
    public async Task Discard_clears_the_proposal_and_the_offer_and_writes_nothing()
    {
        var (_, ask, task) = await Open();
        await Paste(ask, Waiting);
        var before = Events(task.Id);

        await ask.DiscardCommand.ExecuteAsync();

        Assert.False(ask.HasComment);
        Assert.False(ask.HasOffer);
        Assert.False(ask.HasProposal);
        Assert.Equal(string.Empty, ask.ProposalText);
        Assert.Equal(before, Events(task.Id));
    }

    [Theory]
    [InlineData("STATUS | done\nNEXT | Close it.", true, false)]
    [InlineData("STATUS | waiting\nNEXT | Wait.", false, true)]
    [InlineData("STATUS | open\nNEXT | Do it.", false, false)]
    public async Task The_status_Copilot_named_is_offered_and_never_applied(string answer, bool done, bool waiting)
    {
        var (_, ask, task) = await Open();

        await Paste(ask, answer);

        Assert.Equal(done, ask.OfferDone);
        Assert.Equal(waiting, ask.OfferWaiting);
        Assert.Equal(done, ask.MarkDoneCommand.CanExecute(null));
        Assert.Equal(waiting, ask.SetWaitingCommand.CanExecute(null));
        var after = _h.Service.Get(task.Id)!;
        Assert.True(after.IsOpen);
        Assert.Equal(TaskProgress.None, after.Progress);
    }

    [Fact]
    public async Task Mark_done_is_its_own_click_and_writes_no_comment()
    {
        var (detail, ask, task) = await Open();
        await Paste(ask, "STATUS | done\nLATEST | 2025-12-10 Sam confirmed receipt.");

        await ask.MarkDoneCommand.ExecuteAsync();

        var after = _h.Service.Get(task.Id)!;
        Assert.Equal(TaskState.Done, after.State);
        Assert.DoesNotContain(_h.Service.History(task.Id), e => e.Kind == TaskEventKind.Comment); // the comment is still only proposed
        Assert.True(ask.HasComment);
        Assert.False(ask.OfferDone);
        Assert.Equal(AskCopilotViewModel.DoneText, ask.Notice);
        Assert.Equal("Done", detail.ClosedLabel);
        Assert.True(detail.IsDone);
    }

    [Fact]
    public async Task Set_waiting_is_its_own_click_and_writes_one_status_line()
    {
        var (_, ask, task) = await Open();
        await Paste(ask, Waiting);
        var before = Events(task.Id);

        await ask.SetWaitingCommand.ExecuteAsync();

        Assert.Equal(TaskProgress.Waiting, _h.Service.Get(task.Id)!.Progress);
        Assert.Equal(before + 1, Events(task.Id));
        Assert.Equal(TaskEventKind.Progress, _h.Service.History(task.Id)[0].Kind);
        Assert.False(ask.OfferWaiting);
        Assert.True(ask.HasComment); // the comment is still only proposed
        Assert.Equal(AskCopilotViewModel.WaitingText, ask.Notice);
    }

    [Fact]
    public async Task A_task_already_waiting_or_already_closed_is_offered_no_status()
    {
        var (_, ask, task) = await Open();
        _h.Service.SetProgress(task.Id, TaskProgress.Waiting);
        var waiting = AskFor(task.Id);
        await Paste(waiting, Waiting + "\nNEXT | x");
        Assert.False(waiting.OfferWaiting);
        Assert.True(waiting.HasComment);

        _h.Service.Done(task.Id);
        waiting.Show(_h.Service.Get(task.Id)!);
        await Paste(waiting, "STATUS | done\nNEXT | x");
        Assert.False(waiting.OfferDone);
        Assert.True(waiting.HasComment); // a closed task still takes a comment
    }

    [Fact]
    public async Task An_ask_the_owner_sent_is_not_offered_Waiting_on_someone()
    {
        var (_, ask, task) = await Open();
        _h.Store.Save(_h.Service.Get(task.Id)! with { Direction = TaskDirection.Waiting }, TaskEventCause.Owner, task.CreatedAt);
        var sent = AskFor(task.Id);

        await Paste(sent, Waiting);

        Assert.False(sent.OfferWaiting);
        Assert.False(sent.SetWaitingCommand.CanExecute(null));
    }

    [Theory]
    [InlineData("I could not find anything about that task.")]
    [InlineData("Status: done")]
    [InlineData("TASK | none | Sam | teams | 2025-12-01 | Send the deck | none\nEND TASKS 1")]
    public async Task An_answer_with_no_recognised_label_offers_nothing_to_add(string answer)
    {
        var (_, ask, task) = await Open();
        var before = Events(task.Id);

        await Paste(ask, answer);

        Assert.True(ask.CouldntRead);
        Assert.Equal("Task couldn't read that answer.", AskCopilotViewModel.CouldntReadText);
        Assert.False(ask.HasComment);
        Assert.False(ask.HasOffer);
        Assert.False(ask.AddCommand.CanExecute(null));
        Assert.True(ask.HasProposal); // the "couldn't read" line is what shows
        Assert.Equal(before, Events(task.Id));
    }

    [Fact]
    public async Task No_text_on_the_clipboard_a_failed_read_and_a_huge_paste_each_say_so()
    {
        var (_, ask, _) = await Open();
        await Paste(ask, null);
        Assert.Equal(CopilotImportViewModel.NoTextText, ask.Problem);
        Assert.False(ask.CouldntRead);

        await Paste(ask, "STATUS | done\n" + new string('x', CopilotAnswer.MaxBytes));
        Assert.Equal(CopilotImportViewModel.TooLongText, ask.Problem);
        Assert.False(ask.HasOffer);

        await Paste(ask, "STATUS | done");
        Assert.Null(ask.Problem); // the next good paste clears it
    }

    [Fact]
    public async Task A_second_paste_replaces_the_first_proposal()
    {
        var (_, ask, _) = await Open();
        await Paste(ask, Waiting);
        await Paste(ask, "STATUS | open\nNEXT | Ring Sam");
        Assert.Equal("From Copilot: Next: Ring Sam.", ask.ProposalText);
        Assert.False(ask.OfferWaiting);
    }

    [Fact]
    public async Task Links_that_are_not_allowed_are_left_out_and_the_owner_is_told()
    {
        var (_, ask, _) = await Open();
        await Paste(ask, "NEXT | Read it\nSOURCE | https://evil.example/x\nSOURCE | https://outlook.office.com/mail/item/2\nSOURCE | https://contoso.sharepoint.com/a");
        Assert.Equal("From Copilot: Next: Read it.\nhttps://outlook.office.com/mail/item/2", ask.ProposalText);
        Assert.Contains("2 links were left out", ask.LinksNote);

        _host.Hosts.Add("contoso.sharepoint.com"); // the owner's confirmed SharePoint
        await Paste(ask, "NEXT | Read it\nSOURCE | https://contoso.sharepoint.com/a");
        Assert.EndsWith("\nhttps://contoso.sharepoint.com/a", ask.ProposalText);
        Assert.Null(ask.LinksNote);
    }

    [Fact]
    public async Task Unreadable_settings_keep_no_sharepoint_link_instead_of_failing()
    {
        var (_, ask, _) = await Open();
        _host.HostsThrow = true;
        await Paste(ask, "NEXT | Read it\nSOURCE | https://contoso.sharepoint.com/a");
        Assert.Equal("From Copilot: Next: Read it.", ask.ProposalText);
    }

    [Fact]
    public async Task A_failed_save_keeps_the_proposal_and_says_so()
    {
        var (_, ask, task) = await Open();
        await Paste(ask, Waiting);
        _h.Clock.Broken = true;

        await ask.AddCommand.ExecuteAsync();
        _h.Clock.Broken = false;

        Assert.True(ask.HasComment);
        Assert.StartsWith("From Copilot:", ask.ProposalText);
        Assert.Equal(AskCopilotViewModel.SaveErrorText, ask.Notice);
        Assert.DoesNotContain(_h.Service.History(task.Id), e => e.Kind == TaskEventKind.Comment);
        Assert.True(ask.AddCommand.CanExecute(null)); // try again
    }

    [Fact]
    public async Task Another_task_starts_with_a_closed_empty_panel_and_its_own_prompt()
    {
        var (_, ask, _) = await Open();
        await ask.ToggleCommand.ExecuteAsync();
        await Paste(ask, Waiting);
        var other = _h.Add("Book the budget room", requester: "Robin Hale");

        ask.Show(other);

        Assert.False(ask.IsOpen);
        Assert.False(ask.HasProposal);
        Assert.Equal(string.Empty, ask.ProposalText);
        Assert.Contains("\"Book the budget room\", asked by \"Robin Hale\"", ask.Prompt);
    }

    [Fact]
    public async Task A_refresh_of_the_same_task_keeps_the_proposal()
    {
        var (_, ask, task) = await Open();
        await ask.ToggleCommand.ExecuteAsync();
        await Paste(ask, Waiting);
        ask.ProposalText = "My edit";

        ask.Show(_h.Service.Get(task.Id)!);

        Assert.True(ask.IsOpen);
        Assert.Equal("My edit", ask.ProposalText);
        Assert.True(ask.OfferWaiting);
    }

    [Fact]
    public async Task Mark_done_does_not_close_a_task_that_was_closed_elsewhere()
    {
        var (_, ask, task) = await Open();
        await Paste(ask, "STATUS | done\nNEXT | Close it.");
        _h.Service.Drop(task.Id); // the owner dropped it in another window after the paste
        var before = Events(task.Id);

        await ask.MarkDoneCommand.ExecuteAsync();

        Assert.Equal(TaskState.Dropped, _h.Service.Get(task.Id)!.State);
        Assert.Equal(before, Events(task.Id));
        Assert.Equal(AskCopilotViewModel.ClosedElsewhereText, ask.Notice);
        Assert.False(ask.OfferDone);
    }

    [Fact]
    public async Task Waiting_on_me_offers_no_waiting_status()
    {
        var (_, ask, _) = await Open();
        await Paste(ask, "STATUS | waiting\nWAITING ON | me\nNEXT | Reply to Sam.");
        Assert.False(ask.OfferWaiting);
        Assert.True(ask.HasComment);
    }

    [Fact]
    public async Task Discard_is_there_when_only_a_message_or_an_offer_shows()
    {
        var (_, ask, _) = await Open();
        Assert.False(ask.DiscardAlone);

        await Paste(ask, "nothing useful");
        Assert.True(ask.DiscardAlone); // "couldn't read"
        await ask.DiscardCommand.ExecuteAsync();
        Assert.False(ask.CouldntRead);
        Assert.False(ask.DiscardAlone);

        await Paste(ask, null);
        Assert.True(ask.DiscardAlone); // no text on the clipboard
        await ask.DiscardCommand.ExecuteAsync();
        Assert.False(ask.HasProblem);

        await Paste(ask, "STATUS | done");
        Assert.True(ask.DiscardAlone); // an offer, no comment
        await Paste(ask, Waiting);
        Assert.False(ask.DiscardAlone); // the comment has its own Discard
    }

    [Fact]
    public async Task The_page_button_copies_the_rich_prompt_in_one_click_and_says_so()
    {
        var task = _h.Add("Send Sam the Q1 numbers", requester: "Sam Rivers", daysAgo: 2);
        var category = _h.Service.AddCategory("Finance");
        _h.Service.SetCategory(task.Id, category.Id);
        _h.Service.AddComment(task.Id, "Asked Robin for the split");
        var detail = new TaskDetailViewModel(_h.Core, _h.Clock);
        detail.UseCopilot(_host);
        await detail.OpenAsync(task.Id);

        await detail.AskCopilotCommand.ExecuteAsync();

        Assert.Equal(TaskHelpPrompt.CopiedText, detail.Note);
        Assert.Equal(0, _host.Reads);
        var lines = _host.Copied!.Split('\n');
        Assert.Equal("Help me complete this task: \"Send Sam the Q1 numbers\"", lines[0]);
        Assert.Contains("- Asked by: \"Sam Rivers\"", lines);
        Assert.Contains("- Source: Outlook", lines);
        Assert.Contains("- Asked: 2025-12-08", lines);
        Assert.Contains("- Category: Finance", lines);
        Assert.Contains("  - Asked Robin for the split", lines);
        Assert.Equal(CopilotPrompts.TaskHelpAsk, lines[^1]);

        _host.CopyWorks = false;
        await detail.AskCopilotCommand.ExecuteAsync();
        Assert.Equal(TaskHelpPrompt.CopyFailedText, detail.Note);
    }

    [Fact]
    public async Task Without_a_clipboard_the_page_has_no_ask_button()
    {
        var task = _h.Add("Send the deck");
        var detail = new TaskDetailViewModel(_h.Core, _h.Clock);
        await detail.OpenAsync(task.Id);
        Assert.False(detail.HasAsk);
    }

    [Fact]
    public async Task A_missing_task_has_no_ask_button()
    {
        var detail = new TaskDetailViewModel(_h.Core, _h.Clock);
        detail.UseCopilot(_host);
        await detail.OpenAsync(Guid.NewGuid());
        Assert.False(detail.HasAsk);
    }
}
