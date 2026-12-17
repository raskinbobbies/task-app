using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using TaskApp.App.Now;
using TaskApp.Core;
using TaskApp.Ui;
using TaskApp.Ui.Now;

namespace TaskApp.App.Tests;

public sealed class DoneForNowViewTests
{
    private static readonly DateTimeOffset Wed10am = new(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private static (CoreGateway Core, TaskStore Store, TimeProvider Clock) MakeCore()
    {
        var clock = new FixedClock(Wed10am);
        var store = TaskStore.InMemory();
        return (new CoreGateway(new TaskService(store, new CoreOptions(), clock)), store, clock);
    }

    private static TaskItem SaveTask(TaskStore store, string summary, int offsetHours = -1)
    {
        var at = Wed10am.AddHours(offsetHours);
        var item = new TaskItem
        {
            Id = Guid.NewGuid(), Summary = summary, Requester = "Sam Rivers", SourceKind = SourceKind.Email,
            SourceIds = [Guid.NewGuid().ToString("N")], Direction = TaskDirection.Owed, State = TaskState.Active,
            CreatedAt = at, AskedAt = at, LastTouchedAt = at,
        };
        store.Save(item, TaskEventCause.Owner, at);
        return item;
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

    private static T? FindOrNull<T>(DependencyObject root, string id) where T : FrameworkElement
    {
        if (root is T match && AutomationProperties.GetAutomationId(match) == id) return match;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (FindOrNull<T>(VisualTreeHelper.GetChild(root, i), id) is { } found) return found;
        return null;
    }

    private static T FindById<T>(DependencyObject root, string id) where T : FrameworkElement =>
        FindOrNull<T>(root, id) ?? throw new InvalidOperationException($"Control '{id}' not found.");

    private static void Measure(FrameworkElement view)
    {
        view.Measure(new Size(680, 900));
        view.Arrange(new Rect(0, 0, 680, 900));
        view.UpdateLayout();
    }

    private static KeyEventArgs SendEsc(FrameworkElement view)
    {
        var esc = new KeyEventArgs(Keyboard.PrimaryDevice, new FakeSource(view), 0, Key.Escape) { RoutedEvent = UIElement.PreviewKeyDownEvent };
        view.RaiseEvent(esc);
        return esc;
    }

    [Fact]
    public void NowView_toggles_cancels_on_Esc_and_submits_Done_for_now_strip() => RunAsync(async () =>
    {
        var (core, store, clock) = MakeCore();
        var first = SaveTask(store, "First owed task", -2);
        var second = SaveTask(store, "Second owed task", -1);
        var vm = new NowViewModel(core, clock);
        var view = new TaskApp.App.Now.NowView { DataContext = vm };
        await vm.RefreshAsync();
        Measure(view);

        var strip = (DoneForNowStrip)view.FindName("DoneForNowStrip");
        Assert.Equal(Visibility.Collapsed, strip.Visibility);
        Assert.NotNull(FindById<Button>(view, "Now.RunningDoneForNow"));
        Assert.NotNull(FindById<Button>(view, "Now.EndedDoneForNow"));

        FindById<Button>(view, "Now.DoneForNow").Command.Execute(null);
        Measure(view);
        Assert.Equal(Visibility.Visible, strip.Visibility);

        Assert.True(SendEsc(view).Handled);
        Measure(view);
        Assert.Equal(Visibility.Collapsed, strip.Visibility);

        FindById<Button>(view, "Now.DoneForNow").Command.Execute(null);
        vm.DoneForNow.Note = "Pushed to tomorrow";
        await ((AsyncCommand)FindById<Button>(strip, "DoneForNow.Confirm").Command).ExecuteAsync(null);
        Assert.Equal(second.Id, vm.TopId);
        Assert.Equal(TaskState.Snoozed, core.Service.Get(first.Id)!.State);
    });

    [Fact]
    public void TaskDetailView_Done_for_now_Esc_and_Not_for_me_work() => RunAsync(async () =>
    {
        var (core, store, clock) = MakeCore();
        var item = SaveTask(store, "Owed detail task");
        var vm = new TaskDetailViewModel(core, clock);
        var closed = false;
        vm.Closed += () => closed = true;
        var view = new TaskDetailView { DataContext = vm };
        await vm.OpenAsync(item.Id);
        Measure(view);

        var strip = (DoneForNowStrip)view.FindName("DoneForNowStrip");
        FindById<Button>(view, "Detail.DoneForNow").Command.Execute(null);
        Measure(view);
        Assert.Equal(Visibility.Visible, strip.Visibility);

        Assert.True(SendEsc(view).Handled);
        Assert.False(vm.DoneForNow.IsOpen);
        Assert.False(closed);

        Assert.Equal(Visibility.Visible, FindById<Button>(view, "Detail.More").Visibility);
        await vm.DismissCommand.ExecuteAsync(null);
        Assert.Equal((TaskState.Dropped, false), (core.Service.Get(item.Id)!.State, core.Service.Get(item.Id)!.NotMine));
        Assert.Equal("Dismissed · ", vm.UndoText);
        await vm.UndoCommand.ExecuteAsync(null);
        Assert.Equal(TaskState.Active, core.Service.Get(item.Id)!.State);

        await ((AsyncCommand)FindById<Button>(view, "Detail.NotForMe").Command).ExecuteAsync(null);
        Assert.True(core.Service.Get(item.Id)!.NotMine);
        Assert.Equal("Not for me · ", vm.UndoText);
    });

    [Fact]
    public void TaskDetailView_More_menu_flattens_Snooze_choices_without_submenu() => RunAsync(async () =>
    {
        var (core, store, clock) = MakeCore();
        var item = SaveTask(store, "Owed detail task");
        var vm = new TaskDetailViewModel(core, clock);
        var view = new TaskDetailView { DataContext = vm };
        await vm.OpenAsync(item.Id);
        Measure(view);

        var more = FindById<Button>(view, "Detail.More");
        more.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        var menuField = typeof(TaskDetailView).GetField("_moreMenu", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var menu = Assert.IsType<ContextMenu>(menuField.GetValue(view));
        try
        {
            Assert.Contains(menu.Items.OfType<Separator>(), s => Equals(s.Tag, "Snooze"));
            var snoozeItems = menu.Items.OfType<MenuItem>().Where(m => ReferenceEquals(m.Command, vm.SnoozeCommand)).ToList();
            Assert.Equal(vm.SnoozeChoices.Count, snoozeItems.Count);
            Assert.All(menu.Items.OfType<MenuItem>(), m => Assert.Empty(m.Items));
        }
        finally
        {
            menu.IsOpen = false;
        }
    });

    private sealed class FakeSource(Visual root) : PresentationSource
    {
        public override Visual RootVisual { get => root; set { } }
        public override bool IsDisposed => false;
        protected override CompositionTarget GetCompositionTargetCore() => throw new NotSupportedException();
    }
}
