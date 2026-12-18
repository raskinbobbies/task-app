using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using TaskApp.App.Controls;
using TaskApp.App.Meetings;
using TaskApp.Core;
using TaskApp.Ui;
using TaskApp.Ui.Meetings;
using TaskApp.Ui.Now;
using TaskApp.Ui.Plan;
using TaskApp.Ui.Rituals;
using TaskApp.Ui.Week;

namespace TaskApp.App.Tests;

/// <summary>Audit PR 5: at Windows text sizes of 150 % and 200 %, nothing is cut off with no way to read it, narrow or wide.
/// The real main window and meeting prompt, never shown on screen.</summary>
public class TextFitTests
{
    /// <summary>Text size, and the window's least width or a width just above 900 times the text size. Task is always
    /// wide (2026-12-16); the narrow widths below 900 that were here have no layout left.</summary>
    public static TheoryData<double, int> Sizes => new()
    {
        { 1, 900 }, { 1, 910 },
        { 1.5, 1360 },
        { 2, 1810 },
    };

    [Theory, MemberData(nameof(Sizes))]
    public void Triage_fits(double scale, int width) => Run(scale, async t =>
    {
        await t.Show(width, Screen.Triage);
        await t.Triage.OpenInOutlookCommand.ExecuteAsync(); // the line under the link: the mail is gone
        await t.Settle();
        t.AssertFits();
    });

    [Theory, MemberData(nameof(Sizes))]
    public void Plan_fits(double scale, int width) => Run(scale, async t =>
    {
        await t.Show(width, Screen.Plan);
        t.Shown<Button>().First(b => AutomationProperties.GetAutomationId(b).EndsWith(".Prep")).Command.Execute(null);
        await t.Plan.CopyPlanCommand.ExecuteAsync();
        await t.Settle();
        t.AssertFits();
    });

    [Theory, MemberData(nameof(Sizes))]
    public void All_tasks_fits(double scale, int width) => Run(scale, async t =>
    {
        await t.Show(width, Screen.AllTasks);
        t.AllTasks.IncludeHistory = true;
        await t.Settle();
        var wide = width >= 900 * scale;
        Assert.Equal(wide, t.Shown<ListBox>().Any(x => AutomationProperties.GetAutomationId(x) == "AllTasks.List"));
        t.AssertFits();
        if (wide)
        {
            Assert.Contains(t.Shown<Button>(), b => AutomationProperties.GetAutomationId(b) == "Detail.Done"); // a task was measured too
            return; // wide rows hold only text
        }

        // An owed row's summary has the row's whole width at larger text, not what four buttons leave.
        var summary = t.Shown<TextBlock>().First(x => x.Text.StartsWith("Send the finance"));
        if (scale > 1) Assert.True(summary.ActualWidth >= Math.Min(width, 440) - 60, /* the narrow column */ $"summary is {summary.ActualWidth} of {width}");
        var done = t.Shown<Button>().First(b => AutomationProperties.GetAutomationId(b) == "AllTasks.Done");
        if (scale > 1)
        {
            Assert.True(t.At(done).Y > t.At(summary).Y + summary.ActualHeight, "the buttons are not under the text");
            return;
        }
        Assert.True(t.At(done).X >= t.At(summary).X + summary.ActualWidth, "the buttons are not at the text's right");

        // At 100 % each button is centred in its row, not at its top.
        var buttons = (Panel)VisualTreeHelper.GetParent(done);
        var row = (FrameworkElement)VisualTreeHelper.GetParent(buttons);
        Assert.True(row.ActualHeight > done.ActualHeight + 4, $"the row is {row.ActualHeight}: centring proves nothing");
        Assert.All(buttons.Children.OfType<Button>().Where(b => b.IsVisible),
            b => Assert.Equal(t.At(row).Y + row.ActualHeight / 2, t.At(b).Y + b.ActualHeight / 2, 1.0));
    });

    [Theory, MemberData(nameof(Sizes))]
    public void Week_fits(double scale, int width) => Run(scale, async t =>
    {
        await t.Show(width, Screen.Week);
        t.AssertFits();
        var done = t.Shown<TextBlock>().Where(x => x.Text.StartsWith("Sent the fictional") && x.TextTrimming != TextTrimming.None).ToList();
        Assert.All(done, x => Assert.Equal(x.Text, x.ToolTip)); // one line each, the rest in the tooltip
        if (width < 900 * scale) Assert.NotEmpty(done);
    });

    [Theory, MemberData(nameof(Sizes))]
    public void End_of_day_fits(double scale, int width) => Run(scale, async t =>
    {
        await t.Show(width, Screen.EndOfDay);
        t.AssertFits();
        var done = t.Shown<TextBlock>().Where(x => x.Text.StartsWith("Sent the fictional")).ToList();
        Assert.NotEmpty(done);
        Assert.All(done, x => Assert.Equal(TextTrimming.None, x.TextTrimming)); // the whole title wraps, so it needs no tooltip
    });

    [Theory]
    [InlineData(1)]
    [InlineData(1.5)]
    [InlineData(2)]
    public void The_meeting_prompt_fits_and_shows_two_heading_lines(double scale) => Run(scale, async t =>
    {
        const string subject = "Fictional quarterly planning review for the regional operations team and its new suppliers, follow-up";
        foreach (var fails in new[] { false, true })
        {
            var vm = new MeetingPromptViewModel(new NoSink(), new Voice(fails), TimeProvider.System);
            await vm.ShowAsync(new MeetingEnded("m-1", subject, DateTimeOffset.UtcNow, Tentative: fails));
            if (fails) await vm.DownloadModelAsync(); // the error line and "Try again"
            var window = new MeetingPromptWindow(vm);
            var content = (FrameworkElement)window.Content;
            content.Measure(new Size(window.Width, double.PositiveInfinity));
            content.Arrange(new Rect(content.DesiredSize));
            await t.Settle();
            content.UpdateLayout();

            Assert.Equal(fails, vm.CanRetryDownload);
            AssertNothingCut(content);
            var heading = All<TextBlock>(content).Single(x => AutomationProperties.GetAutomationId(x) == "MeetingPrompt.Heading");
            Assert.Equal(2 * heading.LineHeight, heading.ActualHeight, 1.0);
        }
    });

    private static IEnumerable<T> All<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T found) yield return found;
            foreach (var inner in All<T>(child)) yield return inner;
        }
    }

    /// <summary>At 125 % display scale layout rounding takes up to 0.8 from an element's slot.</summary>
    private const double Rounding = 1;

    /// <summary>WPF gives an element whose content needs more than it was arranged in a layout clip smaller than itself.
    /// A trimmed text is cut too, unless its tooltip has the whole of it.</summary>
    private static void AssertNothingCut(FrameworkElement root)
    {
        var cut = new List<string>();
        foreach (var e in All<FrameworkElement>(root).Where(e => e.Visibility == Visibility.Visible && Shows(e, root)))
        {
            // A text box scrolls what it holds, and its own parts are drawn over its edges.
            if (InTextBox(e, root) || e is Status.Announcer) continue;
            var what = e is TextBlock block ? $"'{block.Text}'" : $"{e.GetType().Name} {e.Name} {AutomationProperties.GetAutomationId(e)}";
            if (LayoutInformation.GetLayoutClip(e) is { Bounds: var clip } && (clip.Width < e.RenderSize.Width - Rounding || clip.Height < e.RenderSize.Height - Rounding))
                cut.Add($"{what}: {e.RenderSize.Width:0.#}x{e.RenderSize.Height:0.#} in {clip.Width:0.#}x{clip.Height:0.#}");
            if (e is TextBlock { Text.Length: > 0 } text && text.TextTrimming != TextTrimming.None && TextLines.IsTrimmed(text) && !HasToolTip(text, root))
                cut.Add($"{what}: trimmed at {text.ActualWidth:0.#}");
        }
        Assert.True(cut.Count == 0, string.Join(Environment.NewLine, cut));
    }

    private static bool HasToolTip(DependencyObject e, DependencyObject root)
    {
        for (var at = e; at is not null && at != root; at = VisualTreeHelper.GetParent(at))
            if (at is FrameworkElement { ToolTip: not null }) return true;
        return false;
    }

    private static bool InTextBox(DependencyObject e, DependencyObject root)
    {
        for (var at = VisualTreeHelper.GetParent(e); at is not null && at != root; at = VisualTreeHelper.GetParent(at))
            if (at is TextBoxBase) return true;
        return false;
    }

    private static bool Shows(DependencyObject e, DependencyObject root)
    {
        for (var at = e; at is not null && at != root; at = VisualTreeHelper.GetParent(at))
            if (at is UIElement { Visibility: not Visibility.Visible }) return false;
        return true;
    }

    private sealed class NoSink : ICaptureSink
    {
        public Task SaveAsync(SourceMessage message, CaptureOrigin origin, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class Voice(bool fails) : IVoiceInput
    {
        public string ModelSizeText => "488 MB";
        public TimeSpan MaxRecording => TimeSpan.FromMinutes(1);
        public Task<bool> IsModelInstalledAsync(CancellationToken cancellationToken) => Task.FromResult(false);
        public Task InstallModelAsync(IProgress<double> progress, CancellationToken cancellationToken) =>
            fails ? Task.FromException(new IOException("test")) : Task.CompletedTask;
        public void Begin() { }
        public Task<string> EndAsync(CancellationToken cancellationToken) => Task.FromResult("");
        public void Cancel() { }
    }

    private sealed class Gone : IMailOpener
    {
        public Task<MailOpenResult> OpenAsync(string entryId, CancellationToken cancellationToken) => Task.FromResult(MailOpenResult.NotFound);
    }

    private sealed class Peek : IMailPreview
    {
        public Task<MailPreview?> GetAsync(string entryId, CancellationToken cancellationToken) =>
            Task.FromResult<MailPreview?>(new("Alexandra Fictional-Longsurname", DateTimeOffset.UtcNow.AddHours(-1), ["Could you send the numbers?"]));
    }

    /// <summary>Wednesday 10 December 2025, moved back to seed what was done on other days.</summary>
    private sealed class Clock : TimeProvider
    {
        public static readonly DateTimeOffset Now = new(2025, 12, 10, 9, 0, 0, TimeSpan.Zero);
        public DateTimeOffset At = Now;
        public override DateTimeOffset GetUtcNow() => At;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private sealed class Stage
    {
        private readonly Clock _clock = new();
        private readonly TaskStore _store = TaskStore.InMemory();
        private readonly TaskService _service;
        private int _mail;

        public Stage()
        {
            _service = new TaskService(_store, new CoreOptions(), _clock);
            _service.Options = _service.Options with { TrackWaiting = true, OfferDoneOnReply = true };
            Seed();
            var core = new CoreGateway(_service);
            Triage = new TriageViewModel(core);
            Triage.UseMail(_ => "Budget review for the fictional quarter", new Gone());
            Triage.UsePreview(new Peek());
            AllTasks = new AllTasksViewModel(core, clock: _clock);
            var start = Clock.Now.AddHours(2);
            Plan = new PlanViewModel(core, _ => Task.FromResult<IReadOnlyList<CalendarMeeting>>(
                [new CalendarMeeting("c1", "Fictional design review", start, start.AddHours(1)) { HasAttendees = true }]),
                () => new TimeOnly(17, 0), _clock, copyToClipboard: _ => true);
            Window = new MainWindow(new NowViewModel(core, _clock), Triage, new EndOfDayViewModel(core), AllTasks,
                new WeekViewModel(core, _clock, TimeSpan.Zero), "Ctrl+Alt+Space", ViewLoadTests.Status())
            {
                WindowStartupLocation = WindowStartupLocation.Manual, Left = -32000, Top = -32000,
                ShowActivated = false, ShowInTaskbar = false, AllowClose = true,
            };
            Window.SetPlan(Plan);
            var detail = new TaskDetailViewModel(core, _clock);
            Window.SetDetail(detail); // wide All tasks: the task stands beside the list
        }

        public MainWindow Window { get; }
        public TriageViewModel Triage { get; }
        public AllTasksViewModel AllTasks { get; }
        public PlanViewModel Plan { get; }

        private TaskItem Add(string summary, string from = "Sam Rivers", DateTimeOffset? due = null, bool keep = true)
        {
            var id = "m-" + ++_mail;
            var mail = new SourceMessage(id, SourceKind.Email, from, "sam.rivers@example.test", ["me@example.test"], [],
                summary, "Could you do this?", _clock.At.AddHours(-1), null);
            var task = _service.Ingest(mail, new ExtractedAsk(id, true, summary, from, due, Effort.Medium, 0.9)).Task!;
            return keep ? _service.Keep(task.Id) : task;
        }

        private void Seed()
        {
            _clock.At = Clock.Now.AddDays(-1);
            _service.Done(Add("Sent the fictional quarterly budget pack to the regional operations team").Id);
            _clock.At = Clock.Now.AddDays(-3);
            _service.Done(Add("Sent the fictional supplier list").Id);
            _clock.At = Clock.Now;
            _service.Done(Add("Sent the fictional minutes of the planning review to everyone who joined").Id);

            var owed = Add("Send the finance team the revised staffing numbers for the first quarter", "Alexandra Fictional-Longsurname", Clock.Now.AddDays(-1));
            var made = owed.CreatedAt.AddHours(-2); // a reply after it: "You replied…", Not yet and Show my reply
            _store.Save(owed with { CreatedAt = made, LastTouchedAt = made, RepliedAt = made.AddHours(1), ReplyId = "reply-1" }, TaskEventCause.Owner, made);
            Add("Book the room for the fictional offsite", "Jonas Berg", Clock.Now.AddHours(6));
            var asked = Add("Approve the plan", "Priya Nair");
            _store.Save(asked with { Id = Guid.NewGuid(), SourceKind = SourceKind.Sent, SourceIds = ["sent-1"], Summary = "Confirm the catering numbers for the offsite",
                Direction = TaskDirection.Waiting, ChaseAt = asked.CreatedAt.AddHours(24) }, TaskEventCause.Owner, asked.CreatedAt);

            Add("Review the fictional travel policy and say what has to change before January", keep: false);
            Add("Send the budget numbers", keep: false);
        }

        public async Task Show(int width, Screen screen)
        {
            Window.Show();
            (Window.Width, Window.Height) = (width, 1000);
            await Window.SwitchTo(screen);
            var limit = DateTime.UtcNow.AddSeconds(30);
            while (screen == Screen.Plan && !Plan.HasPlan || screen == Screen.Triage && !Triage.HasPreview)
            {
                Assert.True(DateTime.UtcNow < limit, "Still waiting for the view model: it hangs.");
                await Task.Delay(5);
            }
            await Settle();
        }

        public async Task Settle()
        {
            for (var i = 0; i < 3; i++)
            {
                await Task.Delay(40);
                await Dispatcher.Yield(DispatcherPriority.ContextIdle);
            }
        }

        public IEnumerable<T> Shown<T>() where T : FrameworkElement => All<T>(Window).Where(e => e.IsVisible);

        public T Find<T>(string id) where T : FrameworkElement => Shown<T>().First(e => AutomationProperties.GetAutomationId(e) == id);

        public Point At(FrameworkElement element) => element.TransformToAncestor(Window).Transform(default);

        public void AssertFits() => AssertNothingCut(Window);
    }

    private static void Run(double scale, Func<Stage, Task> test) => WpfHost.Run(() =>
    {
        using var size = new TextSize(WpfHost.AppResources(), scale);
        var frame = new DispatcherFrame();
        Exception? failed = null;
        Dispatcher.CurrentDispatcher.BeginInvoke(async () =>
        {
            Stage? stage = null;
            try { await test(stage = new Stage()); }
            catch (Exception e) { failed = e; }
            finally
            {
                stage?.Window.Close();
                frame.Continue = false;
            }
        });
        Dispatcher.PushFrame(frame);
        if (failed is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failed);
        return 0;
    });
}
