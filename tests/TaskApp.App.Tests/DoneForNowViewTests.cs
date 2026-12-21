using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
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
    public void NowView_Done_split_button_toggles_Done_for_now_strip_and_closes_menu_on_Esc() => RunAsync(async () =>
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
        Assert.NotNull(FindById<Button>(view, "Now.DoneMore"));
        Assert.NotNull(FindById<Button>(view, "Now.RunningDoneMore"));
        Assert.NotNull(FindById<Button>(view, "Now.EndedDoneMore"));
        Assert.Null(FindOrNull<Button>(view, "Now.NotForMe"));
        Assert.Null(FindOrNull<Button>(view, "Now.EndedNotForMe"));
        Assert.NotNull(FindById<Button>(view, "Now.Dismiss"));
        Assert.NotNull(FindById<Button>(view, "Now.EndedDismiss"));

        // Opening Done ▾ shows Pause & pick up later… and all defer choices; Esc closes the menu first.
        var doneMore = FindById<Button>(view, "Now.DoneMore");
        doneMore.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var menuField = typeof(TaskApp.App.Now.NowView).GetField("_doneMenu", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var menu = Assert.IsType<ContextMenu>(menuField.GetValue(view));
        Assert.Equal(["Pause & pick up later…", "Later today · 13:00", "Tomorrow morning", "Next week", "Pick a day…"], menu.Items.OfType<MenuItem>().Select(m => (string)m.Header));
        Assert.True(SendEsc(view).Handled);
        Assert.False(menu.IsOpen);

        FindById<Button>(view, "Now.EndedDoneMore").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var ended = Assert.IsType<ContextMenu>(menuField.GetValue(view));
        Assert.Equal(menu.Items.OfType<MenuItem>().Select(m => m.Header), ended.Items.OfType<MenuItem>().Select(m => m.Header));
        ended.IsOpen = false;

        FindById<Button>(view, "Now.More").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var moreField = typeof(TaskApp.App.Now.NowView).GetField("_moreMenu", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var more = Assert.IsType<ContextMenu>(moreField.GetValue(view));
        Assert.All(more.Items.OfType<MenuItem>(), item => Assert.StartsWith("MoreMenu.", AutomationProperties.GetAutomationId(item)));
        more.IsOpen = false;

        // Running split button opens menu with only Pause & pick up later….
        FindById<Button>(view, "Now.RunningDoneMore").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var runningMenu = Assert.IsType<ContextMenu>(menuField.GetValue(view));
        try
        {
            Assert.Equal(["Pause & pick up later…"], runningMenu.Items.OfType<MenuItem>().Select(m => (string)m.Header));
            Assert.Equal("Now.RunningDoneForNow", AutomationProperties.GetAutomationId(runningMenu.Items.OfType<MenuItem>().Single()));
        }
        finally
        {
            runningMenu.IsOpen = false;
        }

        // Trigger Pause & pick up later… from idle split button menu -> opens DoneForNowStrip.
        doneMore.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        menu = Assert.IsType<ContextMenu>(menuField.GetValue(view));
        try
        {
            var pause = menu.Items.OfType<MenuItem>().Single(m => AutomationProperties.GetAutomationId(m) == "Now.DoneForNow");
            pause.Command.Execute(null);
        }
        finally
        {
            menu.IsOpen = false;
        }
        Measure(view);
        Assert.Equal(Visibility.Visible, strip.Visibility);

        Assert.True(SendEsc(view).Handled);
        Measure(view);
        Assert.Equal(Visibility.Collapsed, strip.Visibility);

        vm.DoneForNow.ToggleCommand.Execute(null);
        vm.DoneForNow.Note = "Pushed to tomorrow";
        await ((AsyncCommand)FindById<Button>(strip, "DoneForNow.Confirm").Command).ExecuteAsync(null);
        Assert.Equal(second.Id, vm.TopId);
        Assert.Equal(TaskState.Snoozed, core.Service.Get(first.Id)!.State);
    });

    [Fact]
    public void TaskDetailView_Done_split_button_and_single_Dismiss_work() => RunAsync(async () =>
    {
        var (core, store, clock) = MakeCore();
        var item = SaveTask(store, "Owed detail task");
        var vm = new TaskDetailViewModel(core, clock);
        var closed = false;
        vm.Closed += () => closed = true;
        var view = new TaskDetailView { DataContext = vm };
        await vm.OpenAsync(item.Id);
        Measure(view);

        Assert.Null(FindOrNull<Button>(view, "Detail.NotForMe"));
        Assert.Null(FindOrNull<Button>(view, "Detail.DoneForNow"));

        var strip = (DoneForNowStrip)view.FindName("DoneForNowStrip");
        var doneMore = FindById<Button>(view, "Detail.DoneMore");
        doneMore.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var doneMenuField = typeof(TaskDetailView).GetField("_doneMenu", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var doneMenu = Assert.IsType<ContextMenu>(doneMenuField.GetValue(view));
        Assert.Equal(["Pause & pick up later…", "Later today", "Tomorrow", "Next week", "Pick a day…"], doneMenu.Items.OfType<MenuItem>().Select(m => (string)m.Header));
        Assert.Equal(["Detail.DoneForNow", "Detail.Snooze.LaterToday", "Detail.Tomorrow", "Detail.Snooze.NextWeek", ""], doneMenu.Items.OfType<MenuItem>().Select(AutomationProperties.GetAutomationId));
        Assert.True(SendEsc(view).Handled);
        Assert.False(doneMenu.IsOpen);
        Assert.False(closed);

        doneMore.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        doneMenu = Assert.IsType<ContextMenu>(doneMenuField.GetValue(view));
        doneMenu.Items.OfType<MenuItem>().Last().RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        doneMenu.IsOpen = false;
        var pickerField = typeof(TaskDetailView).GetField("_picker", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var picker = Assert.IsType<Popup>(pickerField.GetValue(view));
        Assert.True(picker.IsOpen);
        Assert.Equal(vm.FirstPickableDay.ToDateTime(TimeOnly.MinValue), Assert.IsType<Calendar>(picker.Child).DisplayDateStart);
        Assert.True(SendEsc(view).Handled);
        Assert.False(picker.IsOpen);
        Assert.False(closed);

        // Open Pause & pick up later… from the split-button menu.
        doneMore.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        doneMenu = Assert.IsType<ContextMenu>(doneMenuField.GetValue(view));
        try
        {
            doneMenu.Items.OfType<MenuItem>().First().Command.Execute(null);
        }
        finally
        {
            doneMenu.IsOpen = false;
        }
        Measure(view);
        Assert.Equal(Visibility.Visible, strip.Visibility);

        Assert.True(SendEsc(view).Handled);
        Assert.False(vm.DoneForNow.IsOpen);
        Assert.False(closed);

        Assert.Equal(Visibility.Visible, FindById<Button>(view, "Detail.More").Visibility);
        var dismiss = FindById<Button>(view, "Detail.Dismiss");
        Assert.Equal("Dismiss", dismiss.Content);
        await ((AsyncCommand)dismiss.Command).ExecuteAsync(null);
        Assert.Equal((TaskState.Dropped, false), (core.Service.Get(item.Id)!.State, core.Service.Get(item.Id)!.NotMine));
        Assert.Equal("Dismissed · ", vm.UndoText);
        await vm.UndoCommand.ExecuteAsync(null);
        Assert.Equal(TaskState.Active, core.Service.Get(item.Id)!.State);

        // Left half of Done split button marks Done in 1 click.
        await ((AsyncCommand)FindById<Button>(view, "Detail.Done").Command).ExecuteAsync(null);
        Assert.Equal(TaskState.Done, core.Service.Get(item.Id)!.State);
    });

    [Fact]
    public void TaskDetailView_More_menu_only_contains_task_tools() => RunAsync(async () =>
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
            Assert.Equal(["Fold into…"], menu.Items.Cast<MenuItem>().Select(m => (string)m.Header));
        }
        finally
        {
            menu.IsOpen = false;
        }
    });

    [Fact]
    public void TaskDetailView_places_utility_icons_on_action_bar_and_keeps_them_visible_on_closed_tasks() => RunAsync(async () =>
    {
        var (core, store, clock) = MakeCore();
        var item = SaveTask(store, "Mail-backed task");
        var vm = new TaskDetailViewModel(core, clock);
        vm.UseMailOpener(new StubMailOpener());
        vm.UseCopilot(new StubCopilotHost());
        var view = new TaskDetailView { DataContext = vm };
        await vm.OpenAsync(item.Id);
        Measure(view);

        var actionBar = Assert.IsType<WrapPanel>(view.FindName("ActionBar"));
        var start = FindById<Button>(view, "Detail.Start");
        var done = FindById<Button>(view, "Detail.Done");
        var dismiss = FindById<Button>(view, "Detail.Dismiss");
        var openMail = FindById<Button>(view, "Detail.OpenTaskMail");
        var openLatest = FindById<Button>(view, "Detail.OpenLatest");
        var ask = FindById<Button>(view, "Detail.Ask");
        var more = FindById<Button>(view, "Detail.More");

        Assert.True(actionBar.IsAncestorOf(start));
        Assert.True(actionBar.IsAncestorOf(done));
        Assert.True(actionBar.IsAncestorOf(dismiss));
        Assert.True(actionBar.IsAncestorOf(openMail));
        Assert.True(actionBar.IsAncestorOf(openLatest));
        Assert.True(actionBar.IsAncestorOf(ask));
        Assert.True(actionBar.IsAncestorOf(more));

        // Close the task: open-task decision buttons collapse, while utility icons stay visible on the action row.
        await vm.DoneCommand.ExecuteAsync(null);
        Measure(view);
        Assert.Equal(Visibility.Visible, actionBar.Visibility);
        Assert.Equal(Visibility.Collapsed, start.Visibility);
        Assert.Equal(Visibility.Collapsed, dismiss.Visibility);
        Assert.Equal(Visibility.Collapsed, more.Visibility);
        Assert.Equal(Visibility.Visible, openMail.Visibility);
        Assert.Equal(Visibility.Visible, openLatest.Visibility);
        Assert.Equal(Visibility.Visible, ask.Visibility);
    });

    [Fact]
    public void TaskDetailView_Category_menu_creates_new_category_inline_and_assigns_it() => RunAsync(async () =>
    {
        var (core, store, clock) = MakeCore();
        var item = SaveTask(store, "Categorize me");
        var vm = new TaskDetailViewModel(core, clock);
        var view = new TaskDetailView { DataContext = vm };
        await vm.OpenAsync(item.Id);
        Measure(view);

        var categoryButton = FindById<Button>(view, "Detail.Category");
        categoryButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var menuField = typeof(TaskDetailView).GetField("_categoryMenu", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var menu = Assert.IsType<ContextMenu>(menuField.GetValue(view));
        try
        {
            var items = menu.Items.OfType<MenuItem>().ToList();
            var newItem = Assert.Single(items, m => AutomationProperties.GetAutomationId(m) == "Detail.Category.New");
            var manageItem = Assert.Single(items, m => AutomationProperties.GetAutomationId(m) == "Detail.Category.Manage");
            Assert.True(items.IndexOf(newItem) < items.IndexOf(manageItem));
            newItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        }
        finally
        {
            menu.IsOpen = false;
        }
        Measure(view);

        var strip = Assert.IsType<StackPanel>(view.FindName("NewCategoryStrip"));
        Assert.Equal(Visibility.Visible, strip.Visibility);
        var box = FindById<TextBox>(view, "Detail.NewCategory");
        box.Text = "Legal";
        var create = FindById<Button>(view, "Detail.NewCategory.Add");
        await ((AsyncCommand)create.Command).ExecuteAsync(null);
        Measure(view);

        Assert.Equal(Visibility.Collapsed, strip.Visibility);
        Assert.Equal("Legal", vm.CategoryLabel);
        Assert.Equal("Legal", core.Service.ListCategories().Single().Name);
        Assert.Equal(core.Service.ListCategories().Single().Id, core.Service.Get(item.Id)!.CategoryId);
    });

    private sealed class StubMailOpener : IMailOpener
    {
        public Task<MailOpenResult> OpenAsync(string entryId, CancellationToken ct = default) => Task.FromResult(MailOpenResult.Opened);
    }

    private sealed class StubCopilotHost : TaskApp.Ui.Copilot.ICopilotHost
    {
        public string? ReadClipboardText() => null;
        public bool CopyToClipboard(string text) => true;
        public bool OpenInBrowser(Uri uri) => true;
        public IReadOnlyList<string> TenantHosts => [];
        public void ConfirmTenantHost(string host) { }
        public DateOnly? LastImportOn => null;
        public void RecordImport(DateOnly day) { }
    }

    private sealed class FakeSource(Visual root) : PresentationSource
    {
        public override Visual RootVisual { get => root; set { } }
        public override bool IsDisposed => false;
        protected override CompositionTarget GetCompositionTargetCore() => throw new NotSupportedException();
    }
}
