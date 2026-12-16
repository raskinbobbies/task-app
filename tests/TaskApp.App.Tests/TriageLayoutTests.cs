using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using TaskApp.App.Rituals;
using TaskApp.Core;
using TaskApp.Ui;
using TaskApp.Ui.Now;
using TaskApp.Ui.Rituals;
using TaskApp.Ui.Week;

namespace TaskApp.App.Tests;

/// <summary>Audit 2026-12-14 F14: the triage card's buttons stay where they are, whatever Outlook does with the mail preview,
/// and in view in a short window at a large text size. The view is laid out at the column's width and never shown; the
/// window tests use the real main window, off screen and never activated.</summary>
public class TriageLayoutTests
{
    private static readonly MailPreview Short = new("Sam Rivers", DateTimeOffset.UtcNow.AddHours(-1), ["Hello"]);
    private static readonly MailPreview Full = new("Sam Rivers", DateTimeOffset.UtcNow.AddHours(-1),
        [.. Enumerable.Range(1, 6).Select(i => $"Fictional line {i} of the budget review, long enough to wrap in the card.")]);

    public static TheoryData<string, double> Answers => new()
    {
        { "short", 1 }, { "full", 1 }, { "none", 1 }, { "closed", 1 },
        { "short", 2.25 }, { "full", 2.25 }, { "none", 2.25 }, { "closed", 2.25 },
    };

    [Theory]
    [MemberData(nameof(Answers))]
    public void The_buttons_do_not_move_when_Outlook_answers(string answer, double textScale) => Run(textScale, async t =>
    {
        t.AddMail("m-1");
        await t.Start();
        var before = t.KeepTop();

        var gate = t.Preview.Gate("m-1");
        if (answer == "closed") gate.SetException(new InvalidOperationException("Test: Outlook is closed"));
        else gate.SetResult(answer switch { "short" => Short, "full" => Full, _ => null });
        await t.Until(() => t.Vm.HasPreview || t.Vm.HasPreviewNote);

        Assert.Equal(before, t.KeepTop());
    });

    [Fact]
    public void A_task_without_a_mail_keeps_no_room_for_a_preview()
    {
        double without = 0, capture = 0;
        Run(1, async t =>
        {
            t.AddNoMail();
            await t.Start(preview: false);
            without = t.KeepTop();
        });
        Run(1, async t =>
        {
            t.AddNoMail();
            await t.Start();
            capture = t.KeepTop();
        });
        Assert.Equal(without, capture);
    }

    [Fact]
    public void The_next_card_moves_the_buttons_no_more_than_once() => Run(1, async t =>
    {
        t.AddMail("m-1");
        t.AddMail("m-2");
        await t.Start();
        t.Preview.Gate("m-1").SetResult(Full);
        await t.Until(() => t.Vm.HasPreview);
        var tops = new List<double> { t.KeepTop() };
        t.Vm.PropertyChanged += (_, _) => tops.Add(t.KeepTop()); // every step between the two cards, laid out

        await t.Vm.KeepCommand.ExecuteAsync();
        t.Preview.Gate("m-2").SetResult(Short);
        await t.Until(() => t.Vm.HasPreview);
        tops.Add(t.KeepTop());

        Assert.Single(tops.Distinct());
    });

    public static TheoryData<int, double, bool> Windows
    {
        get
        {
            var cases = new TheoryData<int, double, bool>();
            foreach (var closed in new[] { false, true })
            {
                foreach (var scale in new[] { 1, 1.25, 1.5, 2 }) cases.Add(600, scale, closed);
                foreach (var scale in new[] { 1, 1.25, 1.5, 2 }) cases.Add(420, scale, closed);
            }
            return cases;
        }
    }

    [Theory]
    [MemberData(nameof(Windows))]
    public void The_buttons_are_in_view_in_the_window(int height, double textScale, bool closed) => Run(textScale, async t =>
    {
        await t.Show(height, closed);

        foreach (var id in new[] { "Triage.Keep", "Triage.Snooze", "Triage.NotForMe", "Triage.Done" })
            t.AssertInView(t.Find<Button>(id));
    });

    [Fact]
    public void Where_it_all_fits_the_buttons_follow_the_content_and_nothing_scrolls() => Run(1, async t =>
    {
        await t.Show(900, closed: false);

        var scroll = t.Scroll;
        Assert.Equal(0, scroll.ScrollableHeight);
        Assert.False(scroll.Focusable);
        var keep = t.Find<Button>("Triage.Keep");
        Assert.InRange(t.Top(keep) - t.Top(scroll) - scroll.ActualHeight, 15, 17); // directly under the content
        Assert.True(t.Top(keep) < 600, $"Keep is pinned to the bottom: {t.Top(keep)}");
    });

    [Fact(Skip = NarrowGone.Reason)]
    public void In_a_short_window_the_content_scrolls_by_keyboard_and_by_the_wheel_over_the_preview() => Run(1, async t =>
    {
        await t.Show(420, closed: false);
        var scroll = t.Scroll;
        Assert.True(scroll.ScrollableHeight > 0, "nothing to scroll");
        Assert.True(scroll.Focusable && KeyboardNavigation.GetIsTabStop(scroll), "the scrolling part is no tab stop");

        var preview = t.Find<TextBox>("Triage.PreviewText");
        preview.ScrollToEnd(); // the box itself has nothing more to give
        await t.Settle();
        // Where the pointer is over the text: inside the box's own ScrollViewer, which must not swallow the wheel.
        var text = (UIElement)preview.InputHitTest(new Point(20, 8));
        text.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -120) { RoutedEvent = UIElement.MouseWheelEvent });
        await t.Settle();
        Assert.True(scroll.VerticalOffset > 0, "the wheel stopped at the preview");

        scroll.ScrollToTop();
        await t.Vm.OpenInOutlookCommand.ExecuteAsync(); // no mail there: a line appears under the link, below what shows
        await t.Settle();
        var line = t.Find<TextBlock>(null, "OpenLine");
        Assert.InRange(t.Top(line) + line.ActualHeight, t.Top(scroll), t.Top(scroll) + scroll.ActualHeight + 1);

        await t.Vm.KeepCommand.ExecuteAsync();
        await t.Settle();
        Assert.Equal(0, scroll.VerticalOffset); // the next card starts at its title
    });

    internal sealed class Gated : IMailPreview
    {
        public int Asked;
        private readonly Dictionary<string, TaskCompletionSource<MailPreview?>> _gates = [];

        public TaskCompletionSource<MailPreview?> Gate(string id)
        {
            lock (_gates)
                return _gates.TryGetValue(id, out var gate) ? gate
                    : _gates[id] = new TaskCompletionSource<MailPreview?>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public Task<MailPreview?> GetAsync(string entryId, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Asked);
            return Gate(entryId).Task;
        }
    }

    private sealed class Stage
    {
        private readonly TaskService _service = new(TaskStore.InMemory(), new CoreOptions(), TimeProvider.System);
        private readonly TriageView _view = new();
        private readonly CoreGateway _core;
        private MainWindow? _window;

        public Stage() => Vm = new TriageViewModel(_core = new CoreGateway(_service));

        public TriageViewModel Vm { get; }
        public Gated Preview { get; } = new();

        public void AddMail(string id, SourceKind kind = SourceKind.Email)
        {
            var mail = new SourceMessage(id, kind, "Sam Rivers", "sam.rivers@example.test", ["me@example.test"], [],
                "Budget numbers", "Could you do this?", DateTimeOffset.UtcNow.AddHours(-1), null);
            _service.Ingest(mail, new ExtractedAsk(id, true, "Send the budget numbers " + id, "Sam Rivers", null, Effort.Medium, 0.9));
        }

        public void AddNoMail() => AddMail("chat-1", SourceKind.TeamsDigest);

        public async Task Start(bool preview = true)
        {
            _view.DataContext = Vm;
            if (preview) Vm.UsePreview(Preview);
            await Vm.StartAsync();
            await Until(() => Vm.HasCurrent);
        }

        /// <summary>The real window at 440 wide on triage, with a long summary, a subject line and a full or missed preview.</summary>
        public async Task Show(int height, bool closed)
        {
            AddMail("m-1");
            AddMail("m-2");
            foreach (var id in new[] { "m-1", "m-2" })
                if (closed) Preview.Gate(id).SetException(new InvalidOperationException("Test: Outlook is closed"));
                else Preview.Gate(id).SetResult(Full);
            Vm.UseMail(_ => "Budget review for the fictional quarter", new NoMail());
            Vm.UsePreview(Preview);
            _window = new MainWindow(new NowViewModel(_core, TimeProvider.System), Vm, new EndOfDayViewModel(_core),
                new AllTasksViewModel(_core), new WeekViewModel(_core, TimeProvider.System, TimeSpan.Zero), "Ctrl+Alt+Space", ViewLoadTests.Status())
            {
                WindowStartupLocation = WindowStartupLocation.Manual, Left = -32000, Top = -32000,
                ShowActivated = false, ShowInTaskbar = false, AllowClose = true,
            };
            _window.Show();
            (_window.Width, _window.Height) = (440, height);
            await _window.SwitchTo(Screen.Triage);
            await Until(() => Vm.HasPreview || Vm.HasPreviewNote);
            await Settle();
        }

        public void Close() => _window?.Close();

        public ScrollViewer Scroll => Find<ScrollViewer>(null, "CardScroll");

        public T Find<T>(string? id, string? name = null) where T : FrameworkElement => Descendants(_window!).OfType<T>()
            .First(e => e.IsVisible && (id is null ? e.Name == name : AutomationProperties.GetAutomationId(e) == id));

        public double Top(FrameworkElement element) => element.TransformToAncestor(_window!).Transform(default).Y;

        /// <summary>Nothing cuts it off: a click just inside its top and its bottom edge reaches it.</summary>
        public void AssertInView(Button button)
        {
            foreach (var y in new[] { 2, button.ActualHeight - 2 })
            {
                var at = button.TransformToAncestor(_window!).Transform(new Point(button.ActualWidth / 2, y));
                var hit = _window!.InputHitTest(at) as DependencyObject;
                while (hit is not null && hit != button) hit = VisualTreeHelper.GetParent(hit);
                Assert.True(hit == button, $"{AutomationProperties.GetAutomationId(button)} is cut off at y {at.Y:0} of {_window.ActualHeight:0}");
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

        public double KeepTop()
        {
            _view.Measure(new Size(392, 2000));
            _view.Arrange(new Rect(0, 0, 392, 2000));
            _view.UpdateLayout();
            var keep = Descendants(_view).OfType<Button>().Single(b => AutomationProperties.GetAutomationId(b) == "Triage.Keep");
            return keep.TransformToAncestor(_view).Transform(default).Y;
        }

        public async Task Until(Func<bool> condition)
        {
            var limit = DateTime.UtcNow.AddSeconds(30);
            while (!condition())
            {
                Assert.True(DateTime.UtcNow < limit, "Still waiting for the view model: it hangs.");
                await Task.Delay(5);
            }
            await Dispatcher.Yield(DispatcherPriority.ContextIdle);
        }

        private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
        {
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                yield return child;
                foreach (var inner in Descendants(child)) yield return inner;
            }
        }
    }

    internal sealed class NoMail : IMailOpener
    {
        public Task<MailOpenResult> OpenAsync(string entryId, CancellationToken cancellationToken) => Task.FromResult(MailOpenResult.NotFound);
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
                stage?.Close();
                frame.Continue = false;
            }
        });
        Dispatcher.PushFrame(frame);
        if (failed is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failed);
        return 0;
    });
}
