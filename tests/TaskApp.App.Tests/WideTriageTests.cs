using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using TaskApp.App.Controls;
using TaskApp.Core;
using TaskApp.Ui;
using TaskApp.Ui.Copilot;
using TaskApp.Ui.Now;
using TaskApp.Ui.Rituals;
using TaskApp.Ui.Week;

namespace TaskApp.App.Tests;

/// <summary>Wide mode W5 (docs/ui/WIDE-MODE.md): triage with the mail beside the card, and the leftovers that came with it.
/// The real main window, off screen.</summary>
public class WideTriageTests
{
    private static readonly MailPreview Short = new("Sam Rivers", DateTimeOffset.UtcNow.AddHours(-1), ["Hello"]);
    private static readonly MailPreview Long = new("Sam Rivers", DateTimeOffset.UtcNow.AddHours(-1),
        [.. Enumerable.Range(1, 6).Select(i => $"Fictional line {i} of the budget review, long enough to wrap twice beside the card in a wide window.")]);

    [Theory]
    [InlineData(900, 600)]
    [InlineData(1280, 800)]
    public void The_card_is_on_the_left_the_mail_on_the_right_and_Undo_under_the_card(int width, int height) => Run(1, async t =>
    {
        await t.Triage(width, height, Long);
        await t.Vm.KeepCommand.ExecuteAsync();
        await t.Until(() => t.Vm.HasPreview);

        var workspace = width - WideLayout.Sidebar;
        var column = Math.Min(1000, workspace - 48);
        var side = t.Find<FrameworkElement>(null, "CardSide");
        var mail = t.Find<FrameworkElement>(null, "MailSide");
        Assert.True(side.ActualWidth >= (width >= 1280 ? 439.5 : 360), $"card column {side.ActualWidth}");
        Assert.Equal(WideLayout.Sidebar + (workspace - column) / 2.0, t.At(side).X, 1.5); // centred in the workspace, within a pixel of its edge
        Assert.Equal(column, t.At(mail).X + mail.ActualWidth - 12 - t.At(side).X, 1.5);
        Assert.Equal(40 - 12, t.At(mail).X - t.At(side).X - side.ActualWidth, 1.5);
        Assert.Contains(t.Visible<Button>(), b => AutomationProperties.GetAutomationId(b) == "Triage.Back");
        var eight = Math.Round(t.Window.ActualHeight * 0.08);
        var columnTop = t.At((FrameworkElement)t.Window.FindName("Column")).Y;
        Assert.Equal(columnTop + eight, t.At(t.Find<Button>("Triage.Back")).Y, 1.5);
        var done = t.Find<Button>("Triage.Done");
        Assert.InRange(t.At(t.Find<Button>("Triage.Undo")).Y - (t.At(done).Y + done.ActualHeight), 12, 50); // under the card
        var link = t.Find<Button>("Triage.OpenInOutlook");
        var text = t.Find<TextBox>("Triage.PreviewText");
        Assert.True(t.At(link).X >= t.At(mail).X && t.At(text).X > t.At(side).X + side.ActualWidth - 1);
        Assert.InRange(t.At(link).Y - (t.At(text).Y + text.ActualHeight), 0, 20); // the link follows the text
        if (width >= 1280) Assert.True(text.ExtentHeight <= text.ViewportHeight + 1, "six lines fit beside the card without scrolling");
        var subject = t.Find<TextBlock>("Triage.MailSubject");
        Assert.Equal("Budget review for the fictional quarter", subject.Text);
        Assert.Equal("Mail: Budget review for the fictional quarter", AutomationProperties.GetName(subject)); // read as before
    });

    [Theory]
    [InlineData("short")]
    [InlineData("long")]
    [InlineData("none")]
    [InlineData("closed")]
    public void The_cards_buttons_never_move_with_the_mail(string answer) => Run(1, async t =>
    {
        await t.Triage(900, 600, answer: null);
        var before = t.Buttons();

        var gate = t.Preview.Gate("m-1");
        if (answer == "closed") gate.SetException(new InvalidOperationException("Test: Outlook is closed"));
        else gate.SetResult(answer switch { "short" => Short, "long" => Long, _ => null });
        await t.Until(() => t.Vm.HasPreview || t.Vm.HasPreviewNote);
        Assert.Equal(before, t.Buttons());

        await t.Vm.OpenInOutlookCommand.ExecuteAsync(); // no mail there: an error line under the link
        await t.Settle();
        Assert.Equal(before, t.Buttons());
    });

    [Theory]
    [InlineData(900, 600, 1)]
    [InlineData(1280, 672, 1)]
    [InlineData(1360, 600, 1.5)]
    [InlineData(1810, 600, 2)]
    public void Buttons_Undo_and_the_error_lines_are_in_view(int width, int height, double textScale) => Run(textScale, async t =>
    {
        await t.Triage(width, height, Long);
        await t.Vm.KeepCommand.ExecuteAsync();
        await t.Until(() => t.Vm.HasPreview);
        Assert.True(t.Window.Layout.IsWide);
        await t.Vm.OpenInOutlookCommand.ExecuteAsync();
        await t.Settle();

        t.AssertInView(t.Find<Button>("Triage.OpenInOutlook"), t.Find<FrameworkElement>(null, "OpenLine"));
        t.Store.Dispose(); // the next decision fails: the error line and "Try again"
        await t.Vm.KeepCommand.ExecuteAsync();
        await t.Settle();
        Assert.True(t.Vm.HasStatus);
        t.AssertInView([.. new[] { "Triage.Keep", "Triage.Snooze", "Triage.NotForMe", "Triage.Done", "Triage.Undo" }.Select(id => t.Find<Button>(id)),
            t.Visible<TextBlock>().Single(x => x.Text == t.Vm.Status), t.Visible<Button>().Single(b => "Try again".Equals(b.Content))]);
    });

    private static readonly MailPreview Longest = new("Sam Rivers", DateTimeOffset.UtcNow.AddHours(-1),
        [.. Enumerable.Range(1, 15).Select(i => $"Fictional line {i} of the budget review, about eighty characters long here.")]);

    [Fact]
    public void The_mail_sits_on_a_quiet_sheet_level_with_the_card_down_to_the_windows_bottom() => Run(1, async t =>
    {
        await t.Triage(1280, 672, Short);
        var sheet = t.Find<Border>(null, "MailSheet");
        var card = t.Visible<Border>().First(b => AutomationProperties.GetName(b) == "Triage item");
        Assert.Equal(t.At(card).Y, t.At(sheet).Y, 1.5);
        Assert.InRange(t.Window.ActualHeight - (t.At(sheet).Y + sheet.ActualHeight), 0, 40);
        Assert.Null(sheet.Effect); // no shadow: the card reads first
        var subject = t.Find<TextBlock>("Triage.MailSubject");
        var title = t.Visible<TextBlock>().First(x => AutomationProperties.GetHeadingLevel(x) == AutomationHeadingLevel.Level1);
        Assert.True(subject.FontSize < title.FontSize && subject.FontWeight.ToOpenTypeWeight() < title.FontWeight.ToOpenTypeWeight(),
            $"subject {subject.FontSize} {subject.FontWeight}, title {title.FontSize} {title.FontWeight}");
        // A short mail: Open in Outlook follows its text, not the sheet's bottom.
        var text = t.Find<TextBox>("Triage.PreviewText");
        Assert.InRange(t.At(t.Find<Button>("Triage.OpenInOutlook")).Y - (t.At(text).Y + text.ActualHeight), 0, 20);
    });

    [Fact]
    public void A_long_mail_scrolls_in_the_sheet_with_Open_in_Outlook_under_it() => Run(1, async t =>
    {
        await t.Triage(1280, 672, Longest);
        var before = t.Buttons();
        var text = t.Find<TextBox>("Triage.PreviewText");
        Assert.True(text.ExtentHeight > text.ViewportHeight + 1, $"extent {text.ExtentHeight} in {text.ViewportHeight}");
        Assert.True(text.ViewportHeight > 200, $"the text uses the height: {text.ViewportHeight}");
        var link = t.Find<Button>("Triage.OpenInOutlook");
        t.AssertInView(link);
        Assert.True(t.At(link).Y >= t.At(text).Y + text.ActualHeight - 1);
        var sheet = t.Find<Border>(null, "MailSheet");
        Assert.True(t.At(link).Y + link.ActualHeight <= t.At(sheet).Y + sheet.ActualHeight);

        Keyboard.Focus(text);
        text.ScrollToEnd(); // what the keys and the wheel do
        await t.Settle();
        Assert.True(text.VerticalOffset > 0);
        Assert.Equal(before, t.Buttons());
    });

    [Theory]
    [InlineData(1280, 672, 1)]
    [InlineData(1140, 600, 1)]
    [InlineData(1360, 672, 1.5)]
    public void Each_buttons_words_stand_in_one_line_and_the_four_in_one_row(int width, int height, double textScale) => Run(textScale, async t =>
    {
        await t.Triage(width, height, Short);
        Assert.True(t.Window.Layout.IsWide);
        var ids = new[] { "Triage.Keep", "Triage.Snooze", "Triage.NotForMe", "Triage.Done" };
        var buttons = ids.Select(id => t.Find<Button>(id)).ToList();
        Assert.Single(buttons.Select(b => Math.Round(t.At(b).Y)).Distinct());
        foreach (var button in buttons)
        {
            var words = Inside<TextBlock>(button).Where(x => x.IsVisible && x.Text.Length > 0).ToList();
            Assert.Single(words);
            Assert.True(words[0].ActualHeight < words[0].FontSize * 2, $"{AutomationProperties.GetAutomationId(button)}: {words[0].Text} is {words[0].ActualHeight} high");
            Assert.True(words[0].ActualWidth <= button.ActualWidth - 4, $"{words[0].Text} {words[0].ActualWidth} in {button.ActualWidth}");
        }
        Assert.Equal(["Keep", "Snooze till tomorrow", "Not for me", "Already done"], buttons.Select(b => Inside<TextBlock>(b).First(x => x.IsVisible).Text));
        var side = t.Find<FrameworkElement>(null, "CardSide");
        Assert.InRange(side.ActualWidth, 499.5, 640);
        Assert.True(t.Find<FrameworkElement>(null, "MailSide").ActualWidth >= 300);
    });

    /// <summary>At 150 % and 175 % display scaling layout rounding takes a fraction of a pixel off the row: still one row.</summary>
    [Theory]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(1.75)]
    public void The_buttons_stay_in_one_row_at_a_high_display_scale(double dpi) => Run(1.5, async t =>
    {
        await t.Triage(1360, 672, Short);
        VisualTreeHelper.SetRootDpi(t.Window, new DpiScale(dpi, dpi));
        t.Window.Width = 1361; // a fresh layout at that scale
        await t.Settle();
        Assert.True(t.Window.Layout.IsWide);
        Assert.Equal(4, t.Find<System.Windows.Controls.Primitives.UniformGrid>(null, "Choices").Columns);
        Assert.Single(t.Buttons().Select(p => Math.Round(p.Y)).Distinct());
    });

    /// <summary>Below the breakpoint, every part of the card where it stood after the Focus alignment (2026-12-15: Segoe UI Variable Text).</summary>
    [Theory(Skip = NarrowGone.Reason)]
    [InlineData(440, 700, 1, "Triage.Back 16,44 66x24; Triage.Keep 45,410 83x57; Triage.Snooze 134,410 83x57; Triage.NotForMe 223,410 83x57; Triage.Done 312,410 83x57; Triage.MailSubject 45,194 350x20; Triage.PreviewHeader 45,222 350x16; Triage.PreviewText 37,240 366x116; Triage.OpenInOutlook 37,364 137x26; Triage.Undo 376,654 48x26; Snooze|Snooze/13; till tomorrow|till tomorrow/12; |Already/done/13; Mail: Budget review for the fictional quarter 14; Hello, could you look at the fictional budget review before Friday?//It needs the numbers for the quarter.")]
    [InlineData(440, 700, 1.5, "Triage.Back 16,44 80x32; Triage.Keep 45,518 83x96; Triage.Snooze 134,518 83x96; Triage.NotForMe 223,518 83x96; Triage.Done 312,518 83x96; Triage.MailSubject 45,271 350x60; Triage.PreviewHeader 45,339 350x24; Triage.PreviewText 37,365 366x116; Triage.OpenInOutlook 37,489 186x34; Triage.Undo 359,646 65x34; Snooze|Snooze/19.5; till tomorrow|till tomorrow/18; |Already/done/19.5; Mail: Budget review for the fictional quarter 21; Hello, could you look at the fictional budget review before Friday?//It needs the numbers for the quarter.")]
    public void The_narrow_card_is_as_before(int width, int height, double textScale, string expected) => Run(textScale, async t =>
    {
        var mail = new MailPreview("Sam Rivers", DateTimeOffset.UtcNow.AddHours(-1),
            ["Hello, could you look at the fictional budget review before Friday?", "", "It needs the numbers for the quarter."]);
        await t.Triage(width, height, mail);
        await t.Vm.KeepCommand.ExecuteAsync(); // Undo shows
        await t.Until(() => t.Vm.HasPreview);
        Assert.False(t.Window.Layout.IsWide);
        var parts = new[] { "Triage.Back", "Triage.Keep", "Triage.Snooze", "Triage.NotForMe", "Triage.Done", "Triage.MailSubject",
            "Triage.PreviewHeader", "Triage.PreviewText", "Triage.OpenInOutlook", "Triage.Undo" }.Select(id => t.Find<FrameworkElement>(id))
            .Select(e => $"{AutomationProperties.GetAutomationId(e)} {t.At(e).X:0},{t.At(e).Y:0} {e.ActualWidth:0}x{e.ActualHeight:0}");
        var words = new[] { "Triage.Snooze", "Triage.Done" }.SelectMany(id => Inside<TextBlock>(t.Find<Button>(id)))
            .Select(x => $"{x.Text}|{string.Concat(x.Inlines.OfType<System.Windows.Documents.Run>().Select(r => r.Text + "/"))}{x.FontSize:0.#}");
        var subject = t.Find<TextBlock>("Triage.MailSubject");
        var actual = string.Join("; ", [.. parts, .. words, $"{subject.Text} {subject.FontSize:0.#}", t.Find<TextBox>("Triage.PreviewText").Text.Replace("\n", "/")]);
        Assert.True(actual == expected, $"The narrow card changed:\n{actual}");
    });

    [Fact]
    public void Tab_takes_the_card_then_Undo_then_the_mail_and_the_narrow_order_comes_back() => Run(1, async t =>
    {
        await t.Triage(440, 600, Short);
        await t.Vm.KeepCommand.ExecuteAsync();
        await t.Until(() => t.Vm.HasPreview);
        t.Window.Height = 900;
        await t.Settle();
        var narrow = t.Tabs();

        await t.Resize(1000);
        Assert.Equal(["Triage.Snooze", "Triage.NotForMe", "Triage.Done", "Triage.Undo", "Triage.PreviewText", "Triage.OpenInOutlook", "Triage.OpenLatest",
            "Triage.Tab.Email", "Triage.Tab.Copilot", "Triage.Refresh", "Triage.Back", "Nav.Now", "Triage.Keep"], t.Tabs());

        await t.Resize(440);
        Assert.Equal(narrow, t.Tabs());
    });

    [Fact]
    public void Refresh_button_and_F5_check_mail_and_show_live_status_lines_in_Triage() => Run(1, async t =>
    {
        await t.Triage(1280, 700, Short);
        var refresh = t.Find<Button>("Triage.Refresh");
        Assert.Equal(TaskApp.Ui.Sync.StatusViewModel.CheckNowText, AutomationProperties.GetName(refresh));
        Assert.Equal("Check for new mail now (F5)", refresh.ToolTip);
        Assert.Same(t.Status, t.Window.TriageView.StatusLines.DataContext);
        Assert.True(refresh.IsEnabled);

        t.Window.TriageView.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(t.Window)!, 0, Key.F5)
        {
            RoutedEvent = UIElement.PreviewKeyDownEvent,
        });
        await t.Settle();
        Assert.Equal(1, t.Actions.Checks);
        Assert.False(refresh.IsEnabled);
        Assert.Contains(t.Visible<TextBlock>(), x => x.Text == TaskApp.Ui.Sync.StatusViewModel.CheckingText);

        t.Actions.Running.SetResult();
        await t.Settle();
        Assert.True(refresh.IsEnabled);
        Assert.Contains(t.Visible<TextBlock>(), x => x.Text == TaskApp.Ui.Sync.StatusViewModel.CheckedNoNewText);
    });

    [Fact]
    public void The_mail_side_has_a_name_and_holds_one_quiet_line_without_a_mail() => Run(1, async t =>
    {
        t.AddNoMail();
        await t.Show(1000, 600);
        var side = t.Find<ScrollViewer>(null, "MailSide");
        var peer = UIElementAutomationPeer.CreatePeerForElement(side);
        Assert.Equal("The mail", peer.GetName());
        Assert.True(peer.IsControlElement());
        Assert.False(side.Focusable);
        Assert.Equal(["No mail with this one."], Inside<TextBlock>(side).Where(x => x.IsVisible).Select(x => x.Text));
    });

    [Theory(Skip = NarrowGone.Reason)]
    [InlineData("Triage.OpenInOutlook")]
    [InlineData("Triage.PreviewText")]
    [InlineData("Triage.Snooze")]
    public void Crossing_the_breakpoint_keeps_focus_reads_nothing_again_and_announces_nothing(string focus) => Run(1, async t =>
    {
        await t.Triage(440, 700, Long);
        await t.Vm.OpenInOutlookCommand.ExecuteAsync(); // a line a screen reader has heard
        await t.Settle();
        var on = t.Find<FrameworkElement>(focus);
        Assert.Same(on, Keyboard.Focus(on));
        var card = t.Find<Button>("Triage.Keep");
        var said = 0;
        void Count(UIElement _) => said++;
        LiveRegion.Raised += Count;
        try
        {
            foreach (var width in new[] { 1000, 440, 1000 })
            {
                await t.Resize(width);
                Assert.Same(on, t.Find<FrameworkElement>(focus));
                Assert.Same(on, Keyboard.FocusedElement);
                Assert.Same(card, t.Find<Button>("Triage.Keep"));
                var shown = width == 1000 ? t.Vm.PreviewText : string.Join('\n', MailPreviewText.Narrow(t.Vm.PreviewText.Split('\n')));
                Assert.Equal(shown, t.Find<TextBox>("Triage.PreviewText").Text);
                Assert.True(t.Find<TextBlock>(null, "OpenLine").IsVisible);
            }
        }
        finally { LiveRegion.Raised -= Count; }
        Assert.Equal(1, t.Preview.Asked);
        Assert.Equal(0, said);
    });

    [Fact(Skip = NarrowGone.Reason)]
    public void The_links_focus_ring_is_not_clipped_in_a_scrolled_card() => Run(1, async t =>
    {
        await t.Triage(440, 500, Long);
        var scroll = t.Find<ScrollViewer>(null, "CardScroll");
        var link = t.Find<Button>("Triage.OpenInOutlook");
        Assert.True(scroll.ScrollableHeight > 0);
        Keyboard.Focus(link);
        await t.Settle();

        var at = link.TransformToAncestor(scroll).Transform(default);
        Assert.True(at.X >= 4, $"ring cut on the left: {at.X}");
        Assert.True(at.Y + link.ActualHeight + 4 <= scroll.ViewportHeight + 0.5, $"ring cut below: {at.Y + link.ActualHeight} in {scroll.ViewportHeight}");
    });

    [Fact(Skip = NarrowGone.Reason)]
    public void A_window_that_grows_under_the_focused_scrolling_part_leaves_focus_where_the_keys_work() => Run(1, async t =>
    {
        await t.Triage(440, 420, Long);
        var scroll = t.Find<ScrollViewer>(null, "CardScroll");
        Assert.Same(scroll, Keyboard.Focus(scroll));

        t.Window.Height = 900;
        await t.Settle();

        Assert.False(scroll.Focusable);
        Assert.Same(t.Find<Button>("Triage.Keep"), Keyboard.FocusedElement);
    });

    [Fact]
    public void Dismiss_the_rest_stands_under_the_card() => Run(1, async t =>
    {
        var vm = new CopilotImportViewModel(t.Core, new Pasted($"TASK | none | Avery Quinn | teams | {DateTime.Now:yyyy-MM-dd} | Send the deck | none\nEND TASKS 1"), TimeProvider.System);
        await t.Show(1000, 900);
        t.Window.SetCopilot(vm);
        await t.Window.SwitchTo(Screen.Copilot);
        await vm.PasteCommand.ExecuteAsync();
        await t.Settle();

        double Gap() => t.At(t.Find<Button>("Copilot.DismissRest")).Y - (t.At(t.Find<Button>("Copilot.Card.DoneForNow")).Y + t.Find<Button>("Copilot.Card.DoneForNow").ActualHeight);
        Assert.InRange(Gap(), 0, 60);
        Assert.Equal(t.At(t.Find<Button>("Copilot.Card.PasteAnother")).Y, t.At(t.Find<Button>("Copilot.DismissRest")).Y, 0.5);
    });

    [Fact]
    public void End_of_days_button_follows_the_summary_inside_Todays_wrap_up_card() => Run(1, async t =>
    {
        t.AddNoMail();
        await t.Show(1000, 900);
        await t.Vm.KeepCommand.ExecuteAsync(); // an open task, so there is one to carry over
        await t.Window.SwitchTo(Screen.EndOfDay);
        await t.Until(() => t.Visible<Button>().Any(b => AutomationProperties.GetAutomationId(b) == "EndOfDay.Carry"));

        double Gap()
        {
            var summary = t.Find<TextBlock>("Plan.WrapUp.Summary");
            return t.At(t.Find<Button>("EndOfDay.Carry")).Y - (t.At(summary).Y + summary.ActualHeight);
        }
        Assert.InRange(Gap(), 0, 40);
        await t.Resize(899);
        Assert.InRange(Gap(), 0, 40);
    });

    private sealed class Pasted(string text) : ICopilotHost
    {
        public string? ReadClipboardText() => text;
        public bool CopyToClipboard(string copied) => true;
        public bool OpenInBrowser(Uri uri) => true;
        public IReadOnlyList<string> TenantHosts => [];
        public void ConfirmTenantHost(string host) { }
        public DateOnly? LastImportOn => null;
        public void RecordImport(DateOnly day) { }
    }

    private sealed class Stage
    {
        private readonly TaskService _service;

        public Stage()
        {
            _service = new TaskService(Store, new CoreOptions(), TimeProvider.System);
            Core = new CoreGateway(_service);
            Vm = new TriageViewModel(Core);
            Status = new TaskApp.Ui.Sync.StatusViewModel(Actions, new Model());
            Reading = new TaskApp.Ui.Sync.ReadingViewModel(TimeProvider.System, _ => { }, _ => { }, (_, _) => new NoHandle());
            Status.UseReading(Reading);
        }

        private sealed class NoHandle : IDisposable { public void Dispose() { } }
        private sealed class Model : TaskApp.Ui.Sync.IModelSetup
        {
            public long SizeBytes => 1;
            public void Dispose() { }
            public Task<string?> FindInstalledAsync(CancellationToken ct) => Task.FromResult<string?>(null);
            public Task<string> DownloadAsync(IProgress<TaskApp.Extraction.ModelDownloadProgress> progress, CancellationToken ct) => Task.FromResult("");
            public Task<string> ImportAsync(string file, IProgress<TaskApp.Extraction.ModelDownloadProgress> progress, CancellationToken ct) => Task.FromResult("");
        }

        public TaskStore Store { get; } = TaskStore.InMemory();
        public CoreGateway Core { get; }
        public TriageViewModel Vm { get; }
        public WideNowTests.CountingActions Actions { get; } = new();
        public TaskApp.Ui.Sync.StatusViewModel Status { get; }
        public TaskApp.Ui.Sync.ReadingViewModel Reading { get; }
        public TriageLayoutTests.Gated Preview { get; } = new();
        public MainWindow Window { get; private set; } = null!;

        public void AddMail(string id, SourceKind kind = SourceKind.Email)
        {
            var mail = new SourceMessage(id, kind, "Sam Rivers", "sam.rivers@example.test", ["me@example.test"], [],
                "Budget numbers", "Could you do this?", DateTimeOffset.UtcNow.AddHours(-1), null);
            _service.Ingest(mail, new ExtractedAsk(id, true, "Send the budget numbers " + id, "Sam Rivers", null, Effort.Medium, 0.9));
        }

        public void AddNoMail() => AddMail("chat-1", SourceKind.TeamsDigest);

        public async Task Show(int width, int height)
        {
            Vm.UseMail(_ => "Budget review for the fictional quarter", new TriageLayoutTests.NoMail());
            Vm.UsePreview(Preview);
            Window = new MainWindow(new NowViewModel(Core, TimeProvider.System), Vm, new EndOfDayViewModel(Core),
                new AllTasksViewModel(Core), new WeekViewModel(Core, TimeProvider.System, TimeSpan.Zero), "Ctrl+Alt+Space", Status)
            {
                WindowStartupLocation = WindowStartupLocation.Manual, Left = -32000, Top = -32000,
                ShowActivated = false, ShowInTaskbar = false, AllowClose = true,
            };
            Window.SetPlan(new TaskApp.Ui.Plan.PlanViewModel(Core, _ => Task.FromResult<IReadOnlyList<TaskApp.Ui.Meetings.CalendarMeeting>>([]),
                () => new TimeOnly(17, 0), TimeProvider.System));
            Window.Show();
            (Window.Width, Window.Height) = (width, height);
            await Window.SwitchTo(Screen.Triage);
            await Settle();
        }

        /// <summary>Triage over two mails; a null answer leaves the read of the first still going.</summary>
        public async Task Triage(int width, int height, MailPreview? answer)
        {
            AddMail("m-1");
            AddMail("m-2");
            if (answer is not null)
                foreach (var id in new[] { "m-1", "m-2" }) Preview.Gate(id).SetResult(answer);
            await Show(width, height);
            await Until(() => Vm.HasCurrent && (answer is null || Vm.HasPreview));
        }

        public async Task Resize(double width)
        {
            Window.Width = width;
            await Settle();
        }

        public IEnumerable<T> Visible<T>() where T : FrameworkElement => Inside<T>(Window).Where(e => e.IsVisible);

        public T Find<T>(string? id, string? name = null) where T : FrameworkElement => Visible<FrameworkElement>()
            .Where(e => id is null ? e.Name == name : AutomationProperties.GetAutomationId(e) == id).OfType<T>().First();

        public T Find<T>(string id) where T : FrameworkElement => Find<T>(id, null);

        public Point At(FrameworkElement element) => element.TransformToAncestor(Window).Transform(default);

        public List<Point> Buttons() => [.. new[] { "Triage.Keep", "Triage.Snooze", "Triage.NotForMe", "Triage.Done" }.Select(id => At(Find<Button>(id)))];

        /// <summary>Where Tab goes from Keep, one round.</summary>
        public List<string> Tabs()
        {
            Keyboard.Focus(Find<Button>("Triage.Keep"));
            var seen = new List<string>();
            while (seen.Count < 16 && seen.LastOrDefault() != "Triage.Keep")
            {
                ((UIElement)Keyboard.FocusedElement).MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
                seen.Add(AutomationProperties.GetAutomationId((UIElement)Keyboard.FocusedElement));
            }
            return seen;
        }

        /// <summary>Nothing cuts it off: it is inside the window, and a point just inside its top and bottom edge reaches it.</summary>
        public void AssertInView(params FrameworkElement[] elements)
        {
            foreach (var element in elements)
                foreach (var y in new[] { 2, element.ActualHeight - 2 })
                {
                    var at = element.TransformToAncestor(Window).Transform(new Point(Math.Min(element.ActualWidth / 2, 12), y));
                    var hit = Window.InputHitTest(at) as DependencyObject;
                    while (hit is not null && hit != element) hit = VisualTreeHelper.GetParent(hit);
                    Assert.True(hit == element, $"{AutomationProperties.GetAutomationId(element)} {element.Name} is cut off at y {at.Y:0} of {Window.ActualHeight:0}");
                }
        }

        public async Task Settle()
        {
            for (var i = 0; i < 3; i++)
            {
                await Task.Delay(40);
                await Dispatcher.Yield(DispatcherPriority.ContextIdle);
            }
        }

        public async Task Until(Func<bool> condition)
        {
            var limit = DateTime.UtcNow.AddSeconds(30);
            while (!condition())
            {
                Assert.True(DateTime.UtcNow < limit, "Still waiting for the view model: it hangs.");
                await Task.Delay(5);
            }
            await Settle();
        }
    }

    private static IEnumerable<T> Inside<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T found) yield return found;
            foreach (var inner in Inside<T>(child)) yield return inner;
        }
    }

    private static void Run(double textScale, Func<Stage, Task> test) => WpfHost.Run(() =>
    {
        using var size = new TextSize(WpfHost.AppResources(), textScale);
        var frame = new DispatcherFrame();
        Exception? failed = null;
        Dispatcher.CurrentDispatcher.BeginInvoke(async () =>
        {
            Stage? stage = null;
            try { await test(stage = new Stage()); }
            catch (Exception e) { failed = e; }
            finally
            {
                stage?.Window?.Close();
                frame.Continue = false;
            }
        });
        Dispatcher.PushFrame(frame);
        if (failed is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failed);
        return 0;
    });
}
