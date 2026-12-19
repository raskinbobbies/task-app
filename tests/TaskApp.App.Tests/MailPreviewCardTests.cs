using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using TaskApp.Core;
using TaskApp.Extraction;
using TaskApp.Ui;
using TaskApp.Ui.Now;

namespace TaskApp.App.Tests;

/// <summary>
/// <see cref="TaskApp.App.Now.MailPreviewCard"/> wired into <see cref="TaskApp.App.Now.NowView"/> and
/// <see cref="TaskApp.App.Now.TaskDetailView"/>: stays collapsed until a preview or quiet miss arrives, shows header and
/// read-only body, and collapses again when cleared or focusing. Nothing is shown: views are built on the shared STA
/// thread without opening a window.
/// </summary>
public sealed class MailPreviewCardTests
{
    private static readonly DateTimeOffset Wed10am = new(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private sealed class FakePreviewer(Dictionary<string, MailPreview?> answers) : IMailPreview
    {
        public Task<MailPreview?> GetAsync(string mailId, CancellationToken ct) =>
            Task.FromResult(answers.TryGetValue(mailId, out var p) ? p : null);
    }

    private sealed class FakeSummarizer(Func<bool, Task<string?>> handle) : IMailSummarizer
    {
        public Task<string?> SummarizeAsync(string subject, string sender, string body, CancellationToken ct, bool loadModelIfNeeded = false) =>
            handle(loadModelIfNeeded);
    }

    private static (CoreGateway Core, TaskStore Store, TimeProvider Clock) MakeCore()
    {
        var clock = new FixedClock(Wed10am);
        var store = TaskStore.InMemory();
        var service = new TaskService(store, new CoreOptions { TrackWaiting = true }, clock);
        return (new CoreGateway(service), store, clock);
    }

    private static void RunAsync(Func<Task> test) => WpfHost.Run(() =>
    {
        WpfHost.AppResources();
        var frame = new DispatcherFrame();
        Exception? failed = null;
        Dispatcher.CurrentDispatcher.BeginInvoke(async () =>
        {
            try { await test(); }
            catch (Exception e) { failed = e; }
            finally { frame.Continue = false; }
        });
        Dispatcher.PushFrame(frame);
        if (failed is not null) ExceptionDispatchInfo.Throw(failed);
        return 0;
    });

    private static async Task Until(Func<bool> ready, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!ready())
        {
            if (Environment.TickCount64 >= deadline)
                throw new TimeoutException("Timed out waiting for the WPF binding to settle.");
            await Task.Delay(15);
        }
        await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
    }

    [Fact]
    public void NowView_shows_the_live_mail_preview_when_idle_and_collapses_while_focusing() => RunAsync(async () =>
    {
        var (core, store, clock) = MakeCore();
        var t = new TaskItem
        {
            Id = Guid.NewGuid(), Summary = "Approve the invoice", Requester = "Jordan Lee",
            SourceKind = SourceKind.Email, SourceIds = ["AAA1"],
            Direction = TaskDirection.Owed, State = TaskState.Active,
            CreatedAt = Wed10am.AddHours(-2), AskedAt = Wed10am.AddHours(-2), LastTouchedAt = Wed10am.AddHours(-2),
        };
        store.Save(t, TaskEventCause.Owner, Wed10am.AddHours(-2));

        var vm = new NowViewModel(core, clock);
        vm.UsePreview(new FakePreviewer(new()
        {
            ["AAA1"] = new MailPreview("Jordan Lee", Wed10am.AddHours(-2), ["Please approve by Friday."]),
        }));
        var view = new TaskApp.App.Now.NowView { DataContext = vm };
        var card = (TaskApp.App.Now.MailPreviewCard)view.FindName("PreviewCard");
        var header = (TextBlock)card.FindName("PreviewHeader");
        var body = (TextBox)card.FindName("PreviewText");

        Assert.Equal(Visibility.Collapsed, card.Visibility);

        await vm.RefreshAsync();
        await Until(() => vm.Preview.HasPreview && card.Visibility == Visibility.Visible);

        // Sender matches requester ("Jordan Lee"), so header deduplicates to "Original mail · <time>".
        Assert.StartsWith("Original mail · ", header.Text);
        Assert.Equal("Please approve by Friday.", body.Text);
        Assert.True(body.IsReadOnly);

        await vm.StartFocusCommand.ExecuteAsync();
        await Until(() => !vm.Preview.IsShown && card.Visibility == Visibility.Collapsed);

        Assert.Equal(string.Empty, body.Text);
    });

    [Fact]
    public void TaskDetailView_shows_owed_and_waiting_previews_the_quiet_miss_and_collapses_on_Clear() => RunAsync(async () =>
    {
        var (core, store, clock) = MakeCore();
        var asked = Wed10am.AddDays(-3);
        var waiting = new TaskItem
        {
            Id = Guid.NewGuid(), Summary = "Confirm catering numbers", Requester = "Pat Lee",
            SourceKind = SourceKind.Sent, SourceIds = ["SENT1#to-ab12"],
            Direction = TaskDirection.Waiting, State = TaskState.Active,
            CreatedAt = asked, AskedAt = asked, LastTouchedAt = asked, ChaseAt = Wed10am.AddDays(1),
        };
        var missed = new TaskItem
        {
            Id = Guid.NewGuid(), Summary = "Send the slides", Requester = "Pat Lee",
            SourceKind = SourceKind.Sent, SourceIds = ["SENT2#to-cd34"],
            Direction = TaskDirection.Waiting, State = TaskState.Active,
            CreatedAt = asked, AskedAt = asked, LastTouchedAt = asked, ChaseAt = Wed10am.AddDays(1),
        };
        store.Save(waiting, TaskEventCause.Owner, asked);
        store.Save(missed, TaskEventCause.Owner, asked);

        var vm = new TaskDetailViewModel(core, clock);
        vm.UsePreview(new FakePreviewer(new()
        {
            ["SENT1"] = new MailPreview("Me", asked, ["Could you confirm the numbers by Thursday?"]),
        }));
        var view = new TaskApp.App.Now.TaskDetailView { DataContext = vm };
        var card = (TaskApp.App.Now.MailPreviewCard)view.FindName("PreviewCard");
        var body = (TextBox)card.FindName("PreviewText");
        var note = (TextBlock)card.FindName("PreviewNote");

        Assert.Equal(Visibility.Collapsed, card.Visibility);

        await vm.OpenAsync(waiting.Id);
        await Until(() => vm.Preview.HasPreview && card.Visibility == Visibility.Visible);

        Assert.Equal("Could you confirm the numbers by Thursday?", body.Text);
        Assert.Equal(Visibility.Collapsed, note.Visibility);

        await vm.OpenAsync(missed.Id);
        await Until(() => vm.Preview.HasPreviewNote && card.Visibility == Visibility.Visible);

        Assert.Equal(Visibility.Collapsed, body.Visibility);
        Assert.Equal(Visibility.Visible, note.Visibility);
        Assert.Equal("Couldn't show this mail here", note.Text);

        vm.Clear();
        await Until(() => !vm.Preview.IsShown && card.Visibility == Visibility.Collapsed);
    });

    [Fact]
    public void MailPreviewCard_shows_Summarize_button_when_passive_is_unloaded_and_renders_summary_or_note_on_demand() => RunAsync(async () =>
    {
        var (_, _, clock) = MakeCore();
        var longBody = new string('x', MailPreviewViewModel.MinSummaryBodyChars + 20);
        var answerOnDemand = true;
        using var vm = new MailPreviewViewModel("test", clock);
        vm.UsePreview(new FakePreviewer(new()
        {
            ["MAIL1"] = new MailPreview("Jordan Lee", Wed10am.AddHours(-1), [longBody]),
            ["MAIL2"] = new MailPreview("Sam Rivers", Wed10am.AddHours(-1), [longBody]),
        }));
        vm.UseSummarizer(new FakeSummarizer(loadIfNeeded =>
            Task.FromResult<string?>(loadIfNeeded && answerOnDemand ? "Jordan needs approval by Friday." : null)));

        var card = new TaskApp.App.Now.MailPreviewCard { DataContext = vm };
        var strip = (TaskApp.App.Now.MailSummaryStrip)card.FindName("CardSummary");
        var button = (Button)strip.FindName("SummarizePreviewButton");
        var summaryBlock = (Border)strip.FindName("PreviewSummaryBlock");
        var summaryText = (TextBlock)strip.FindName("PreviewSummary");
        var summaryNote = (TextBlock)strip.FindName("PreviewSummaryNote");

        vm.Load(Guid.NewGuid(), "MAIL1", "Budget");
        await Until(() => vm.HasPreview && !vm.IsSummarizing && button.Visibility == Visibility.Visible);
        Assert.Equal(Visibility.Collapsed, summaryBlock.Visibility);
        Assert.Equal(Visibility.Collapsed, summaryNote.Visibility);

        await vm.SummarizeCommand.ExecuteAsync();
        await Until(() => vm.HasSummary && summaryBlock.Visibility == Visibility.Visible);
        Assert.Equal("Jordan needs approval by Friday.", summaryText.Text);
        Assert.Equal(Visibility.Collapsed, button.Visibility);
        Assert.Equal(Visibility.Collapsed, summaryNote.Visibility);

        answerOnDemand = false;
        vm.Load(Guid.NewGuid(), "MAIL2", "Contract");
        await Until(() => vm.HasPreview && !vm.IsSummarizing && button.Visibility == Visibility.Visible);

        await vm.SummarizeCommand.ExecuteAsync();
        await Until(() => vm.HasSummaryNote && summaryNote.Visibility == Visibility.Visible);
        Assert.Equal(MailPreviewViewModel.SummaryUnavailableNote, summaryNote.Text);
        Assert.Equal(Visibility.Collapsed, summaryBlock.Visibility);
        Assert.Equal(Visibility.Visible, button.Visibility);
    });

    [Fact]
    public void Summary_sits_above_the_actions_and_the_taller_mail_below_them() => RunAsync(async () =>
    {
        var (core, _, clock) = MakeCore();
        var now = new TaskApp.App.Now.NowView { DataContext = new NowViewModel(core, clock) };
        var detail = new TaskApp.App.Now.TaskDetailView { DataContext = new TaskDetailViewModel(core, clock) };
        foreach (var (view, actions) in new (FrameworkElement, string[])[] { (now, ["HeroOwedActions", "HeroWaitingActions"]), (detail, ["ActionBar"]) })
        {
            var order = InTreeOrder(view).ToList();
            var strip = (TaskApp.App.Now.MailSummaryStrip)view.FindName("SummaryStrip");
            var card = (TaskApp.App.Now.MailPreviewCard)view.FindName("PreviewCard");
            foreach (var bar in actions.Select(n => (DependencyObject)view.FindName(n)))
            {
                Assert.True(order.IndexOf(strip) < order.IndexOf(bar));
                Assert.True(order.IndexOf(bar) < order.IndexOf(card));
            }
            Assert.False(card.ShowSummary);
            Assert.True(((TextBox)card.FindName("PreviewText")).MaxHeight >= 260);
        }

        using var vm = new MailPreviewViewModel("test", clock);
        vm.UsePreview(new FakePreviewer(new()
        {
            ["MAIL1"] = new MailPreview("Jordan Lee", Wed10am, [new string('x', MailPreviewViewModel.MinSummaryBodyChars + 20)]),
        }));
        vm.UseSummarizer(new FakeSummarizer(_ => Task.FromResult<string?>("Jordan needs approval.")));
        var alone = new TaskApp.App.Now.MailSummaryStrip { DataContext = vm };
        var hidden = new TaskApp.App.Now.MailPreviewCard { DataContext = vm, ShowSummary = false };
        Assert.Equal(Visibility.Collapsed, alone.Visibility);

        vm.Load(Guid.NewGuid(), "MAIL1", "Budget");
        await Until(() => vm.HasSummary && alone.Visibility == Visibility.Visible);

        Assert.Equal(Visibility.Visible, ((Border)alone.FindName("PreviewSummaryBlock")).Visibility);
        Assert.Equal(Visibility.Collapsed, ((Decorator)hidden.FindName("CardSummaryHost")).Visibility);
    });

    /// <summary>Depth first over the logical tree: the order the page stacks its parts in.</summary>
    private static IEnumerable<DependencyObject> InTreeOrder(DependencyObject root)
    {
        yield return root;
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            foreach (var d in InTreeOrder(child))
                yield return d;
    }
}
