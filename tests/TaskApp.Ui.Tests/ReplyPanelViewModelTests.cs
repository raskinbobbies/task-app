using TaskApp.Core;
using TaskApp.Core.Copilot;
using TaskApp.Extraction;
using TaskApp.Ui.Copilot;
using TaskApp.Ui.Now;

namespace TaskApp.Ui.Tests;

public class ReplyPanelViewModelTests : IDisposable
{
    private readonly Harness _h = new();
    private readonly FakeCopilotHost _host = new();

    public void Dispose() => _h.Dispose();

    private static TaskItem Mail(string summary = "Send the Q1 numbers to the finance team", string? requester = "Sam Rivers",
        SourceKind kind = SourceKind.Email) =>
        new()
        {
            Id = Guid.NewGuid(), Summary = summary, Requester = requester, SourceKind = kind, SourceIds = ["m1"],
            CreatedAt = Harness.Wed10am, AskedAt = Harness.Wed10am.AddDays(-1), LastTouchedAt = Harness.Wed10am,
        };

    private const string EnglishSubject = "Q1 numbers for the budget review";

    private static ReplyMail M(string subject = EnglishSubject) => new(subject, Harness.Wed10am.AddDays(-1));

    private ReplyPanelViewModel Panel() => new(_host, _h.Clock);

    [Fact]
    public void The_row_is_offered_for_english_mail_with_a_sender_and_a_subject()
    {
        Assert.True(ReplyPanelViewModel.IsOffered(Mail(), EnglishSubject));
        Assert.False(ReplyPanelViewModel.IsOffered(Mail(), null));
        Assert.False(ReplyPanelViewModel.IsOffered(Mail(), "  "));
        Assert.False(ReplyPanelViewModel.IsOffered(Mail(requester: null), EnglishSubject));
    }

    [Theory]
    [InlineData(SourceKind.TeamsDigest)]
    [InlineData(SourceKind.ManualCapture)]
    [InlineData(SourceKind.Sent)]
    [InlineData(SourceKind.Copilot)]
    public void The_row_is_not_offered_for_a_task_that_did_not_come_from_mail(SourceKind kind) =>
        Assert.False(ReplyPanelViewModel.IsOffered(Mail(kind: kind), EnglishSubject));

    [Fact]
    public void The_row_is_not_offered_for_german_or_french_mail()
    {
        Assert.False(ReplyPanelViewModel.IsOffered(Mail("Zahlen an das Team schicken und die Unterlagen für die Besprechung prüfen"),
            "Quartalszahlen für die Besprechung und die Unterlagen"));
        Assert.False(ReplyPanelViewModel.IsOffered(Mail("Envoyer les chiffres à l'équipe pour la réunion et vérifier les documents"),
            "Les chiffres du trimestre pour la réunion avec les équipes"));
    }

    [Fact]
    public void Opening_shows_the_sender_acknowledge_and_a_prompt_for_that_mail()
    {
        var vm = Panel();
        var task = Mail();
        vm.Open(task, M());

        Assert.True(vm.IsOpen);
        Assert.Equal("Reply to Sam Rivers", vm.Heading);
        Assert.True(vm.IsAcknowledge);
        Assert.Equal(ReplyStance.Acknowledge, vm.Stance);
        Assert.True(vm.YesEnabled);
        Assert.False(vm.ShowYesOff);
        Assert.Equal(CopilotPrompts.DraftReply("Sam Rivers", EnglishSubject, task.AskedAt, _h.Clock.LocalTimeZone, ReplyStance.Acknowledge, null), vm.Prompt);
        Assert.Contains("received Tuesday 9 December 2025 at 10:00,", vm.Prompt); // AskedAt: the day before the 10th, in the PC zone
    }

    [Fact]
    public void The_prompt_never_holds_the_task_summary()
    {
        var vm = Panel();
        vm.Open(Mail("Send the Q1 numbers to the finance team"), M());
        foreach (var stance in Enum.GetValues<ReplyStance>())
        {
            vm.Stance = stance;
            Assert.DoesNotContain("finance team", vm.Prompt);
            Assert.DoesNotContain("Send the Q1 numbers", vm.Prompt);
        }
    }

    [Fact]
    public void Picking_a_stance_changes_the_prompt_and_the_radio_flags()
    {
        var vm = Panel();
        vm.Open(Mail(), M());
        var changed = new List<string>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName ?? "");

        vm.IsNo = true;
        Assert.True(vm.IsNo);
        Assert.False(vm.IsAcknowledge);
        Assert.Contains(CopilotPrompts.StanceSentence(ReplyStance.No), vm.Prompt);
        Assert.Contains(nameof(ReplyPanelViewModel.Prompt), changed);
        Assert.Contains(nameof(ReplyPanelViewModel.IsAcknowledge), changed);

        vm.IsAcknowledge = false; // a radio group un-checking the old one is not a pick
        Assert.True(vm.IsNo);
        vm.IsAsk = true;
        Assert.Contains(CopilotPrompts.StanceSentence(ReplyStance.Ask), vm.Prompt);
    }

    [Theory]
    [InlineData("Please send your bank details so we can pay the invoice")]
    [InlineData("Your verification code is below, please confirm it")]
    public void Yes_is_off_for_mail_about_payment_bank_details_or_codes(string subject)
    {
        var vm = Panel();
        vm.Open(Mail(), M(subject));

        Assert.False(vm.YesEnabled);
        Assert.True(vm.ShowYesOff);
        vm.IsYes = true;
        Assert.Equal(ReplyStance.Acknowledge, vm.Stance);
        vm.Stance = ReplyStance.Yes;
        Assert.Equal(ReplyStance.Acknowledge, vm.Stance);
        vm.IsNo = true; // the other three still work
        Assert.Equal(ReplyStance.No, vm.Stance);
    }

    [Fact]
    public void The_gate_also_reads_the_task_summary_and_the_sender()
    {
        var vm = Panel();
        vm.Open(Mail("Confirm the new bank details for the supplier payment"), M());
        Assert.False(vm.YesEnabled);
    }

    [Fact]
    public void A_note_goes_into_the_prompt_and_stops_at_300_characters()
    {
        var vm = Panel();
        vm.Open(Mail(), M());
        Assert.Equal(300, vm.NoteMaxLength);

        vm.Note = "Away on Thursday";
        Assert.Contains("My own words (the only reasons, dates and times you may use): \"Away on Thursday\"", vm.Prompt);
        Assert.DoesNotContain(CopilotPrompts.NoNoteLine, vm.Prompt);

        vm.Note = new string('w', 500);
        Assert.Equal(300, vm.Note.Length);
        Assert.Contains("\"" + new string('w', 300) + "\"", vm.Prompt);

        vm.Note = "";
        Assert.Contains(CopilotPrompts.NoNoteLine, vm.Prompt);
    }

    [Fact]
    public void Copy_puts_the_prompt_on_the_clipboard_and_says_so()
    {
        var vm = Panel();
        vm.Open(Mail(), M());
        vm.Note = "Back Monday";

        vm.CopyCommand.Execute(null);
        Assert.Equal(vm.Prompt, _host.Copied);
        Assert.Equal(ReplyPanelViewModel.CopiedText, vm.Notice);
        Assert.True(vm.HasNotice);
        Assert.Equal(0, _host.Reads); // the panel never reads the clipboard

        vm.Note = "Back Tuesday"; // the copy no longer matches what shows
        Assert.False(vm.HasNotice);
    }

    [Fact]
    public void A_failed_copy_says_so()
    {
        _host.CopyWorks = false;
        var vm = Panel();
        vm.Open(Mail(), M());
        vm.CopyCommand.Execute(null);
        Assert.Null(_host.Copied);
        Assert.Equal(CopilotImportViewModel.CopyFailedText, vm.Notice);
    }

    [Fact]
    public void Closing_forgets_the_note_the_stance_and_the_prompt()
    {
        var vm = Panel();
        vm.Open(Mail(), M());
        vm.IsNo = true;
        vm.Note = "Away";

        vm.CloseCommand.Execute(null);
        Assert.False(vm.IsOpen);
        Assert.Equal("", vm.Note);
        Assert.Equal("", vm.Prompt);
        Assert.False(vm.CopyCommand.CanExecute(null));

        vm.Open(Mail(), M());
        Assert.Equal(ReplyStance.Acknowledge, vm.Stance);
        Assert.Equal("", vm.Note);
    }

    [Fact]
    public void Opening_again_for_the_same_task_keeps_what_the_owner_typed()
    {
        var vm = Panel();
        var task = Mail();
        vm.Open(task, M());
        vm.IsAsk = true;
        vm.Note = "Which room?";
        vm.Open(task, M());
        Assert.Equal(ReplyStance.Ask, vm.Stance);
        Assert.Equal("Which room?", vm.Note);
    }

    [Fact]
    public void The_note_limit_matches_the_one_the_old_draft_panel_used() =>
        Assert.Equal(DraftReplyPrompt.MaxNoteChars, CopilotPrompts.ReplyNoteChars);

    // The Now card: the row's availability follows the card's task and loads its subject off the UI thread.

    private static async Task<bool> Eventually(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++) await Task.Delay(10);
        return condition();
    }

    private async Task<NowViewModel> NowWith(Func<string, ReplyMail?>? mailOf, bool clipboard = true)
    {
        var now = new NowViewModel(_h.Core, _h.Clock);
        now.UseReplyPanel(clipboard ? _host : null, mailOf);
        await now.RefreshAsync();
        return now;
    }

    [Fact]
    public async Task Now_offers_the_row_for_the_card_when_its_mail_has_an_english_subject()
    {
        _h.Add("Send the Q1 numbers to the finance team", sourceId: "mail-1");
        var now = await NowWith(id => id == "mail-1" ? M() : null);
        Assert.True(await Eventually(() => now.CanDraftReply));

        now.OpenReplyPanelCommand.Execute(null);
        Assert.True(now.ReplyPanel!.IsOpen);
        Assert.Equal("Reply to Sam Rivers", now.ReplyPanel.Heading);
        Assert.Contains($"with the subject \"{EnglishSubject}\"", now.ReplyPanel.Prompt);
    }

    [Fact]
    public async Task Start_is_not_the_default_button_while_the_panel_is_open()
    {
        _h.Add("Send the Q1 numbers to the finance team", sourceId: "mail-1");
        var now = await NowWith(_ => M());
        Assert.True(await Eventually(() => now.CanDraftReply));
        Assert.True(now.StartIsDefault);
        var raised = new List<bool>(); // the button's binding reads it only when it is raised
        now.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(NowViewModel.StartIsDefault)) raised.Add(now.StartIsDefault); };

        now.OpenReplyPanelCommand.Execute(null);
        Assert.False(now.StartIsDefault);
        now.ReplyPanel!.Close();
        Assert.True(now.StartIsDefault);

        Assert.Equal([false, true], raised);
    }

    [Fact]
    public async Task Now_offers_no_row_without_a_subject_a_clipboard_or_a_mail_task()
    {
        _h.Add("Send the Q1 numbers to the finance team", sourceId: "mail-1");
        var noSubject = await NowWith(_ => null);
        await Task.Delay(100);
        Assert.False(noSubject.CanDraftReply);

        var noClipboard = await NowWith(_ => M(), clipboard: false);
        await Task.Delay(100);
        Assert.False(noClipboard.CanDraftReply);
        Assert.Null(noClipboard.ReplyPanel);
    }

    [Fact]
    public async Task Now_offers_no_row_for_a_capture()
    {
        _h.Add("Buy a printer", kind: SourceKind.ManualCapture);
        var now = await NowWith(_ => M());
        await Task.Delay(100);
        Assert.False(now.CanDraftReply);
    }

    [Fact]
    public async Task A_focus_closes_the_panel_and_drops_the_note()
    {
        _h.Add("Send the Q1 numbers to the finance team", sourceId: "mail-1");
        var now = await NowWith(_ => M());
        Assert.True(await Eventually(() => now.CanDraftReply));
        now.OpenReplyPanelCommand.Execute(null);
        now.ReplyPanel!.Note = "Away";

        now.StartFocusCommand.Execute(null);
        Assert.False(now.ReplyPanel.IsOpen);
        Assert.Equal("", now.ReplyPanel.Note);
        Assert.False(now.CanDraftReply);
    }

    [Fact]
    public async Task A_new_card_closes_the_panel()
    {
        var first = _h.Add("Send the Q1 numbers to the finance team", sourceId: "mail-1");
        var now = await NowWith(_ => M());
        Assert.True(await Eventually(() => now.CanDraftReply));
        now.OpenReplyPanelCommand.Execute(null);

        _h.Add("Book the budget review room", daysAgo: 5, sourceId: "mail-2", effort: Effort.Quick);
        await now.DoneCommand.ExecuteAsync();
        Assert.NotEqual(first.Id, now.TopId);
        Assert.False(now.ReplyPanel!.IsOpen);
    }

    // Review fixes: the gate follows the item, a miss is retried, offer and open judge the same item, and the panel
    // closes when the row would no longer be offered.

    [Fact]
    public void The_gate_is_judged_again_when_the_task_changes_under_an_open_panel()
    {
        var vm = Panel();
        var task = Mail();
        vm.Open(task, M());
        vm.IsYes = true;
        vm.Note = "Away Thursday";
        Assert.Equal(ReplyStance.Yes, vm.Stance);

        vm.Update(task with { Summary = "Confirm the new bank details for the supplier payment" }, M());

        Assert.False(vm.YesEnabled);
        Assert.True(vm.ShowYesOff);
        Assert.Equal(ReplyStance.Acknowledge, vm.Stance);
        Assert.Contains(CopilotPrompts.StanceSentence(ReplyStance.Acknowledge), vm.Prompt);
        Assert.Equal("Away Thursday", vm.Note); // the owner's words stay
    }

    [Fact]
    public void Opening_again_for_the_same_task_takes_in_a_changed_sender_and_mail()
    {
        var vm = Panel();
        var task = Mail();
        vm.Open(task, M());
        vm.Open(task with { Requester = "Priya Nair" }, new ReplyMail("Room booking for Friday", Harness.Wed10am.AddHours(-2)));

        Assert.Equal("Reply to Priya Nair", vm.Heading);
        Assert.Contains("from \"Priya Nair\" with the subject \"Room booking for Friday\", received Wednesday 10 December 2025 at 08:00,", vm.Prompt);
    }

    [Fact]
    public void The_prompt_takes_its_time_from_the_mail_not_the_task()
    {
        var vm = Panel();
        var task = Mail(); // AskedAt: Tuesday 9 December 2025 10:00
        vm.Open(task, new ReplyMail(EnglishSubject, Harness.Wed10am.AddHours(-3)));
        Assert.Contains("received Wednesday 10 December 2025 at 07:00,", vm.Prompt);
    }

    [Fact]
    public async Task Now_keeps_the_panel_gate_current_after_a_refresh_changes_the_task()
    {
        var task = _h.Add("Send the Q1 numbers to the finance team", sourceId: "mail-1");
        var now = await NowWith(_ => M());
        Assert.True(await Eventually(() => now.CanDraftReply));
        now.OpenReplyPanelCommand.Execute(null);
        now.ReplyPanel!.IsYes = true;
        Assert.Equal(ReplyStance.Yes, now.ReplyPanel.Stance);

        _h.Store.Save(task with { Summary = "Confirm the new bank details for the supplier payment" });
        await now.RefreshAsync();

        Assert.True(now.ReplyPanel.IsOpen);
        Assert.False(now.ReplyPanel.YesEnabled);
        Assert.Equal(ReplyStance.Acknowledge, now.ReplyPanel.Stance);
    }

    [Fact]
    public async Task A_missed_read_is_tried_again_on_the_next_refresh()
    {
        _h.Add("Send the Q1 numbers to the finance team", sourceId: "mail-1");
        var calls = 0;
        var now = await NowWith(_ =>
        {
            calls++;
            return calls switch { 1 => null, 2 => throw new IOException("Test: queue busy"), _ => M() };
        });
        Assert.True(await Eventually(() => calls >= 1));
        Assert.False(now.CanDraftReply);

        _h.Clock.Advance(NowViewModel.ReplyRetryEvery + TimeSpan.FromSeconds(1)); // a miss is left alone for a while
        await now.RefreshAsync(); // second read throws
        Assert.True(await Eventually(() => calls >= 2));
        await Task.Delay(50);
        Assert.False(now.CanDraftReply);

        _h.Clock.Advance(NowViewModel.ReplyRetryEvery + TimeSpan.FromSeconds(1));
        await now.RefreshAsync(); // third read works
        Assert.True(await Eventually(() => now.CanDraftReply));
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task Now_reads_the_mail_once_while_it_has_it()
    {
        _h.Add("Send the Q1 numbers to the finance team", sourceId: "mail-1");
        var calls = 0;
        var now = await NowWith(_ => { calls++; return M(); });
        Assert.True(await Eventually(() => now.CanDraftReply));
        await now.RefreshAsync();
        await now.RefreshAsync();
        await Task.Delay(50);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task The_command_neither_opens_nor_uses_a_loaded_item_that_is_no_longer_offered()
    {
        // The loaded mail is German and so is the task line: judged on the current item, the row is not offered.
        _h.Add("Zahlen an das Team schicken und die Unterlagen für die Besprechung prüfen", sourceId: "mail-1");
        var now = await NowWith(_ => M("Quartalszahlen für die Besprechung und die Unterlagen"));
        await Task.Delay(100);

        Assert.False(now.CanDraftReply);
        Assert.False(now.OpenReplyPanelCommand.CanExecute(null));
        now.OpenReplyPanelCommand.Execute(null);
        Assert.False(now.ReplyPanel!.IsOpen);
    }

    [Fact]
    public async Task The_panel_closes_when_the_row_stops_being_offered_for_the_card()
    {
        var task = _h.Add("Send the Q1 numbers to the finance team", sourceId: "mail-1");
        var now = await NowWith(_ => M());
        Assert.True(await Eventually(() => now.CanDraftReply));
        now.OpenReplyPanelCommand.Execute(null);
        now.ReplyPanel!.Note = "Away";

        _h.Store.Save(task with { SourceKind = SourceKind.ManualCapture }); // same card, no longer a mail task
        await now.RefreshAsync();

        Assert.False(now.CanDraftReply);
        Assert.False(now.ReplyPanel.IsOpen);
        Assert.Equal("", now.ReplyPanel.Note);
        Assert.Equal("", now.ReplyPanel.Prompt);
    }

    [Fact]
    public async Task Hiding_the_window_closes_the_panel_and_drops_the_note()
    {
        _h.Add("Send the Q1 numbers to the finance team", sourceId: "mail-1");
        var now = await NowWith(_ => M());
        now.WindowVisible = true;
        Assert.True(await Eventually(() => now.CanDraftReply));
        now.OpenReplyPanelCommand.Execute(null);
        now.ReplyPanel!.Note = "Away";

        now.WindowVisible = false;

        Assert.False(now.ReplyPanel.IsOpen);
        Assert.Equal("", now.ReplyPanel.Note);
        Assert.Equal("", now.ReplyPanel.Prompt);
    }

    // Second review: a newer mail keeps the panel open, an unchanged refresh keeps "Copied.", a permanent miss backs off.

    [Fact]
    public async Task A_newer_mail_on_the_card_keeps_the_panel_open_and_the_note_until_it_is_read()
    {
        var task = _h.Add("Send the Q1 numbers to the finance team", sourceId: "mail-1");
        using var release = new ManualResetEventSlim();
        var now = await NowWith(id => id == "mail-1" ? M() : WaitFor(release, new ReplyMail("Re: Q1 numbers, new figures", Harness.Wed10am.AddHours(-1))));
        Assert.True(await Eventually(() => now.CanDraftReply));
        now.OpenReplyPanelCommand.Execute(null);
        now.ReplyPanel!.IsAsk = true;
        now.ReplyPanel.Note = "Which figures?";

        _h.Store.Save(task with { SourceIds = ["mail-1", "mail-2"] }); // a reply arrives: the newest mail is mail-2
        await now.RefreshAsync();

        Assert.False(now.CanDraftReply); // the row waits for the read of mail-2 ...
        Assert.True(now.ReplyPanel.IsOpen); // ... but the open panel stays, with the note
        Assert.Equal("Which figures?", now.ReplyPanel.Note);
        Assert.Equal(ReplyStance.Ask, now.ReplyPanel.Stance);

        release.Set();
        // The row and the panel both take the new mail in when the read ends (here on a pool thread, so wait for the prompt).
        Assert.True(await Eventually(() => now.CanDraftReply && now.ReplyPanel.Prompt.Contains("new figures")));
        Assert.True(now.ReplyPanel.IsOpen);
        Assert.Equal("Which figures?", now.ReplyPanel.Note);
        Assert.Contains("with the subject \"Re: Q1 numbers, new figures\", received Wednesday 10 December 2025 at 09:00,", now.ReplyPanel.Prompt);
    }

    private static ReplyMail WaitFor(ManualResetEventSlim gate, ReplyMail mail)
    {
        gate.Wait(TimeSpan.FromSeconds(10));
        return mail;
    }

    [Fact]
    public async Task A_newer_mail_that_is_not_english_closes_the_panel_when_it_is_read()
    {
        var task = _h.Add("Send the Q1 numbers to the finance team", sourceId: "mail-1");
        var now = await NowWith(id => id == "mail-1" ? M() : new ReplyMail("Zahlen für die Besprechung und die Unterlagen", Harness.Wed10am));
        Assert.True(await Eventually(() => now.CanDraftReply));
        now.OpenReplyPanelCommand.Execute(null);

        _h.Store.Save(task with { Summary = "Zahlen an das Team schicken und die Unterlagen prüfen", SourceIds = ["mail-1", "mail-2"] });
        await now.RefreshAsync();

        Assert.True(await Eventually(() => !now.ReplyPanel!.IsOpen));
    }

    [Fact]
    public void An_unchanged_refresh_keeps_the_copied_line_and_raises_nothing()
    {
        var vm = Panel();
        var task = Mail();
        vm.Open(task, M());
        vm.CopyCommand.Execute(null);
        Assert.Equal(ReplyPanelViewModel.CopiedText, vm.Notice);
        var raised = new List<string>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName ?? "");

        vm.Update(task, M());
        vm.Update(task with { Summary = "Send the Q1 numbers to the finance team, please" }, M()); // nothing the prompt or gate reads

        Assert.Equal(ReplyPanelViewModel.CopiedText, vm.Notice);
        Assert.Empty(raised);
    }

    [Fact]
    public void A_change_that_alters_the_prompt_clears_the_copied_line()
    {
        var vm = Panel();
        var task = Mail();
        vm.Open(task, M());
        vm.CopyCommand.Execute(null);

        vm.Update(task, M("Q1 numbers, new figures for the budget review"));

        Assert.False(vm.HasNotice); // the copy no longer matches
        Assert.Contains("new figures", vm.Prompt);
    }

    [Fact]
    public async Task Now_keeps_the_copied_line_through_a_refresh_that_changes_nothing()
    {
        _h.Add("Send the Q1 numbers to the finance team", sourceId: "mail-1");
        var now = await NowWith(_ => M());
        Assert.True(await Eventually(() => now.CanDraftReply));
        now.OpenReplyPanelCommand.Execute(null);
        now.ReplyPanel!.CopyCommand.Execute(null);

        await now.RefreshAsync();
        await now.RefreshAsync();

        Assert.True(now.ReplyPanel.HasNotice);
        Assert.Equal(ReplyPanelViewModel.CopiedText, now.ReplyPanel.Notice);
    }

    [Fact]
    public async Task A_permanent_miss_is_read_once_per_interval_and_at_once_for_another_mail()
    {
        var task = _h.Add("Send the Q1 numbers to the finance team", sourceId: "mail-1");
        var calls = new List<string>();
        var now = await NowWith(id => { lock (calls) calls.Add(id); return null; });
        Assert.True(await Eventually(() => calls.Count == 1));

        await now.RefreshAsync();
        await now.RefreshAsync();
        await Task.Delay(50);
        Assert.Single(calls); // within the interval: no re-read

        _h.Clock.Advance(NowViewModel.ReplyRetryEvery + TimeSpan.FromSeconds(1));
        await now.RefreshAsync();
        Assert.True(await Eventually(() => calls.Count == 2));
        Assert.Equal(["mail-1", "mail-1"], calls);

        _h.Store.Save(task with { SourceIds = ["mail-1", "mail-2"] }); // another mail: tried at once
        await now.RefreshAsync();
        Assert.True(await Eventually(() => calls.Count == 3));
        Assert.Equal("mail-2", calls[2]);
    }
}
