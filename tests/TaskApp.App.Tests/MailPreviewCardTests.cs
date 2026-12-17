using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using TaskApp.Core;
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
}
