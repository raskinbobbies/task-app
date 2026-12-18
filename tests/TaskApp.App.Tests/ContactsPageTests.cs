using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using TaskApp.App.Contacts;
using TaskApp.Core;
using TaskApp.Ui;
using TaskApp.Ui.Contacts;
using TaskApp.Ui.Now;
using TaskApp.Ui.Rituals;
using TaskApp.Ui.Week;

namespace TaskApp.App.Tests;

/// <summary>Contacts sidebar page in the real MainWindow, off screen.</summary>
public class ContactsPageTests
{
    [Fact]
    public void ContactsView_lists_contacts_saves_plain_English_priority_and_jumps_to_All_tasks_filtered() => Run(async t =>
    {
        var sam = t.AddContact("Sam Rivers", "sam@example.test", weight: 1.5);
        var jo = t.AddContact("Jo Park", "jo@example.test", weight: null);
        t.AddTaskFor(sam, "Send budget draft");
        t.AddTaskFor(jo, "Review timeline");

        t.Nav("Nav.Contacts").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await t.Settle();

        Assert.Equal(Screen.Contacts, t.Window.Screen);
        Assert.Equal(Visibility.Visible, t.Window.ContactsView.Visibility);
        var rowList = Assert.IsType<ItemsControl>(t.Window.ContactsView.FindName("RowList"));
        Assert.True(VirtualizingPanel.GetIsVirtualizing(rowList));
        Assert.Single(Descendants(rowList).OfType<VirtualizingStackPanel>());
        Assert.Null(Descendants(rowList).OfType<ScrollViewer>().Single(s => s.Name == "ListScroll").FocusVisualStyle);

        // Legacy 1.5 weight selects High cleanly.
        var samHigh = t.Find<RadioButton>($"Contacts.Priority.{sam.Id:N}.High");
        Assert.True(samHigh.IsChecked);

        // Clicking Top saves 3.0 immediately via TaskService.SetContactWeight.
        var samTop = t.Find<RadioButton>($"Contacts.Priority.{sam.Id:N}.Top");
        samTop.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await t.Settle();
        Assert.Equal(3.0, t.Service.ContactsWithKeys().Single(c => c.Contact.Id == sam.Id).Contact.Weight);

        // Clicking Low saves 0.5 immediately.
        var joLow = t.Find<RadioButton>($"Contacts.Priority.{jo.Id:N}.Low");
        joLow.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await t.Settle();
        Assert.Equal(0.5, t.Service.ContactsWithKeys().Single(c => c.Contact.Id == jo.Id).Contact.Weight);

        // Clicking View tasks jumps to All tasks filtered to Sam.
        var viewTasks = t.Find<Button>($"Contacts.ViewTasks.{sam.Id:N}");
        ((IInvokeProvider)new ButtonAutomationPeer(viewTasks).GetPattern(PatternInterface.Invoke)).Invoke();
        await t.Settle();
        Assert.Equal(Screen.AllTasks, t.Window.Screen);
        Assert.Equal(sam.Id, t.AllTasks.ContactId);
        Assert.Equal(["Send budget draft"], t.AllTasks.Rows.Select(r => r.Summary));
    });

    [Fact]
    public void ContactsView_filter_pills_and_sort_button_update_list() => Run(async t =>
    {
        var zoe = t.AddContact("Zoe Lin", "zoe@example.test", weight: 3.0);
        var alex = t.AddContact("Alex Kim", "alex@example.test", weight: 1.0);
        t.AddTaskFor(alex, "Send quarterly notes");

        t.Nav("Nav.Contacts").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await t.Settle();

        var vm = (ContactsPageViewModel)t.Window.ContactsView.DataContext;
        Assert.Equal([zoe.Id, alex.Id], vm.Rows.Select(r => r.Id));
        Assert.Equal("Sort: Priority", vm.SortLabel);

        var hasTasks = t.Find<Button>("Contacts.Filter.HasTasks");
        ((IInvokeProvider)new ButtonAutomationPeer(hasTasks).GetPattern(PatternInterface.Invoke)).Invoke();
        await t.Settle();
        Assert.Equal([alex.Id], vm.Rows.Select(r => r.Id));
        Assert.Equal("Active", hasTasks.Tag);

        var highPriority = t.Find<Button>("Contacts.Filter.HighPriority");
        ((IInvokeProvider)new ButtonAutomationPeer(highPriority).GetPattern(PatternInterface.Invoke)).Invoke();
        await t.Settle();
        Assert.Equal([zoe.Id], vm.Rows.Select(r => r.Id));
        Assert.Equal("Active", highPriority.Tag);

        var all = t.Find<Button>("Contacts.Filter.All");
        ((IInvokeProvider)new ButtonAutomationPeer(all).GetPattern(PatternInterface.Invoke)).Invoke();
        await t.Settle();
        Assert.Equal([zoe.Id, alex.Id], vm.Rows.Select(r => r.Id));

        var sortBtn = t.Find<Button>("Contacts.Sort");
        Assert.NotNull(sortBtn);
        await vm.SetSortModeCommand.ExecuteAsync(ContactSortMode.Name);
        await t.Settle();
        Assert.Equal([alex.Id, zoe.Id], vm.Rows.Select(r => r.Id));
        Assert.Equal("Sort: Name", vm.SortLabel);

        Assert.NotNull(t.Find<Button>("Contacts.Group"));
        vm.GroupMode = ContactGroupMode.Topic;
        await t.Settle();
        Assert.Equal(["Uncategorized", null], vm.Rows.Select(r => r.Header?.Name));
    });

    [Fact]
    public void ContactsView_inline_memo_adds_displays_pill_and_clears() => Run(async t =>
    {
        var sam = t.AddContact("Sam Rivers", "sam@example.test", weight: 2.0);
        t.Nav("Nav.Contacts").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await t.Settle();

        var addBtn = t.Find<Button>($"Contacts.AddMemo.{sam.Id:N}");
        Assert.Equal(Visibility.Visible, addBtn.Visibility);
        ((IInvokeProvider)new ButtonAutomationPeer(addBtn).GetPattern(PatternInterface.Invoke)).Invoke();
        await t.Settle();

        var input = t.Find<TextBox>($"Contacts.MemoInput.{sam.Id:N}");
        Assert.Equal(Visibility.Visible, input.Visibility);
        input.Text = "Prefers brief bullet points";
        var saveBtn = t.Find<Button>($"Contacts.MemoSave.{sam.Id:N}");
        ((IInvokeProvider)new ButtonAutomationPeer(saveBtn).GetPattern(PatternInterface.Invoke)).Invoke();
        await t.Settle();

        var pill = t.Find<Button>($"Contacts.Memo.{sam.Id:N}");
        Assert.Equal(Visibility.Visible, pill.Visibility);
        Assert.Equal("Prefers brief bullet points", t.Service.ContactsWithKeys().Single(c => c.Contact.Id == sam.Id).Contact.Memo);

        // Clicking the pill opens the editor; clearing and saving deletes the memo.
        ((IInvokeProvider)new ButtonAutomationPeer(pill).GetPattern(PatternInterface.Invoke)).Invoke();
        await t.Settle();
        input.Text = "";
        ((IInvokeProvider)new ButtonAutomationPeer(saveBtn).GetPattern(PatternInterface.Invoke)).Invoke();
        await t.Settle();
        Assert.Equal(Visibility.Visible, addBtn.Visibility);
        Assert.Null(t.Service.ContactsWithKeys().Single(c => c.Contact.Id == sam.Id).Contact.Memo);
    });

    [Fact]
    public void ContactsView_Map_toggle_renders_nodes_ghost_manager_and_inspector() => Run(async t =>
    {
        var sam = t.AddContact("Sam Rivers", "sam@example.test", weight: 3.0);
        t.SetOrg(sam, "Finance", "dana.lee@example.test");
        t.Nav("Nav.Contacts").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await t.Settle();

        var column = (Grid)t.Window.FindName("Column");
        Assert.Equal(WideLayout.TaskPage, column.MaxWidth);

        t.Invoke("Contacts.View.Map");
        await t.Settle();
        Assert.Equal(double.PositiveInfinity, column.MaxWidth);
        Assert.Equal(Visibility.Collapsed, ((UIElement)t.Window.ContactsView.FindName("ListHost")).Visibility);
        var personBtn = t.Find<Button>($"Contacts.Map.Person.{sam.Id:N}");
        var groupBtn = t.Find<Button>("Contacts.Map.Group.Finance");
        Assert.True(personBtn.IsVisible);
        Assert.True(groupBtn.IsVisible);
        Assert.Equal(Cursors.Hand, personBtn.Cursor);
        Assert.NotEqual(Cursors.Hand, groupBtn.Cursor);
        Assert.True(t.Find<Button>("Contacts.Map.Ghost.ghost:dana.lee@example.test").IsVisible);
        var inspector = t.Find<Border>("Contacts.Map.Inspector");
        Assert.False(inspector.IsVisible);

        t.Invoke($"Contacts.Map.Person.{sam.Id:N}");
        await t.Settle();
        Assert.True(inspector.IsVisible);
        Assert.True(t.Find<RadioButton>("Contacts.Map.Priority.Top").IsChecked);
        t.Find<TextBox>("Contacts.Map.MemoInput").Text = "Prefers mornings";
        t.Invoke("Contacts.Map.MemoSave");
        await t.Settle();
        Assert.Equal("Prefers mornings", t.Service.ContactsWithKeys().Single(c => c.Contact.Id == sam.Id).Contact.Memo);

        t.Invoke("Contacts.Map.Track.ghost:dana.lee@example.test");
        await t.Settle();
        Assert.Contains(t.Service.ContactsWithKeys(), c => c.Contact.DisplayName == "Dana Lee");
        Assert.True(t.Find<Button>("Contacts.Map.ViewTasks").IsVisible);

        t.Invoke("Contacts.View.List");
        await t.Settle();
        Assert.Equal(WideLayout.TaskPage, column.MaxWidth);
        Assert.False(inspector.IsVisible);
        Assert.Equal(Visibility.Visible, ((UIElement)t.Window.ContactsView.FindName("ListHost")).Visibility);
    });

    [Fact]
    public void ContactsView_MapScroll_loads_and_filters_pan_sources() => Run(async t =>
    {
        var sam = t.AddContact("Sam Rivers", "sam@example.test", weight: 3.0);
        t.SetOrg(sam, "Finance", "dana.lee@example.test");
        t.Nav("Nav.Contacts").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await t.Settle();

        t.Invoke("Contacts.View.Map");
        await t.Settle();

        var mapScroll = Assert.IsType<ScrollViewer>(t.Window.ContactsView.FindName("MapScroll"));
        Assert.True(mapScroll.IsVisible);
        Assert.Equal(Brushes.Transparent, mapScroll.Background);

        var mapSections = Assert.IsType<ItemsControl>(t.Window.ContactsView.FindName("MapSections"));
        Assert.False(mapSections.IsHitTestVisible);
        var sectionBorder = Assert.Single(Descendants(mapSections).OfType<Border>(), b => b.DataContext is MapSection);
        Assert.False(sectionBorder.IsHitTestVisible);

        var mapNodes = Assert.IsType<ItemsControl>(t.Window.ContactsView.FindName("MapNodes"));
        var canvas = Descendants(mapNodes).OfType<Canvas>().Single();
        Assert.Equal(Brushes.Transparent, canvas.Background);

        var groupBtn = t.Find<Button>("Contacts.Map.Group.Finance");
        var personBtn = t.Find<Button>($"Contacts.Map.Person.{sam.Id:N}");
        var trackBtn = t.Find<Button>("Contacts.Map.Track.ghost:dana.lee@example.test");
        var scrollBars = Descendants(mapScroll).OfType<ScrollBar>().ToList();
        var vBar = scrollBars.Single(b => b.Orientation == Orientation.Vertical);
        var hBar = scrollBars.Single(b => b.Orientation == Orientation.Horizontal);
        Assert.Equal(8, vBar.Width);
        Assert.Equal(8, hBar.Height);
        Assert.Equal(Brushes.Transparent, vBar.Background);
        Assert.Equal(Brushes.Transparent, hBar.Background);
        Assert.All(scrollBars, bar =>
        {
            bar.ApplyTemplate();
            var thumb = Descendants(bar).OfType<Thumb>().Single();
            thumb.ApplyTemplate();
            var thumbBar = Descendants(thumb).OfType<Border>().Single(b => b.Name == "Bar");
            Assert.Equal(new CornerRadius(3), thumbBar.CornerRadius);
            Assert.Equal(new Thickness(1), thumbBar.Margin);
        });

        Assert.True(ContactsView.CanPanFrom(canvas, mapScroll));
        Assert.True(ContactsView.CanPanFrom(groupBtn, mapScroll));
        Assert.False(ContactsView.CanPanFrom(personBtn, mapScroll));
        Assert.False(ContactsView.CanPanFrom(trackBtn, mapScroll));
        Assert.False(ContactsView.CanPanFrom(vBar, mapScroll));
        Assert.False(ContactsView.CanPanFrom(hBar, mapScroll));

        var mapScale = Assert.IsType<ScaleTransform>(t.Window.ContactsView.FindName("MapScale"));
        Assert.Equal(1.0, mapScale.ScaleX);
        t.Invoke("Contacts.Map.ZoomIn");
        await t.Settle();
        Assert.Equal(1.1, mapScale.ScaleX, precision: 2);
        Assert.Equal("110%", t.Find<Button>("Contacts.Map.ZoomReset").Content);
        t.Invoke("Contacts.Map.ZoomReset");
        await t.Settle();
        Assert.Equal(1.0, mapScale.ScaleX, precision: 2);
        Assert.Equal("100%", t.Find<Button>("Contacts.Map.ZoomReset").Content);
    });

    [Fact]
    public void ContactsView_map_pan_and_wheel_offsets_clamp_and_route_horizontally()
    {
        Assert.Equal((150, 80), ContactsView.PanOffset(100, 100, dx: -50, dy: 20, scrollableWidth: 400, scrollableHeight: 300));
        Assert.Equal((0, 300), ContactsView.PanOffset(100, 100, dx: 250, dy: -500, scrollableWidth: 400, scrollableHeight: 300));
        Assert.Equal((0, 0), ContactsView.PanOffset(10, 10, dx: -20, dy: -20, scrollableWidth: 0, scrollableHeight: 0));

        Assert.True(ContactsView.ShouldScrollHorizontally(ModifierKeys.Shift, scrollableWidth: 200, scrollableHeight: 150));
        Assert.True(ContactsView.ShouldScrollHorizontally(ModifierKeys.None, scrollableWidth: 200, scrollableHeight: 0));
        Assert.False(ContactsView.ShouldScrollHorizontally(ModifierKeys.None, scrollableWidth: 200, scrollableHeight: 150));
        Assert.False(ContactsView.ShouldScrollHorizontally(ModifierKeys.Shift, scrollableWidth: 0, scrollableHeight: 150));

        Assert.Equal(220, ContactsView.WheelHorizontalOffset(100, delta: -120, scrollableWidth: 400));
        Assert.Equal(0, ContactsView.WheelHorizontalOffset(80, delta: 120, scrollableWidth: 400));
        Assert.Equal(400, ContactsView.WheelHorizontalOffset(350, delta: -120, scrollableWidth: 400));
    }

    [Fact]
    public void ContactsView_map_zoom_clamps_steps_and_computes_fit_scale()
    {
        Assert.Equal(0.4, ContactsView.ClampZoom(0.1));
        Assert.Equal(1.0, ContactsView.ClampZoom(1.0));
        Assert.Equal(1.5, ContactsView.ClampZoom(2.2));

        Assert.Equal(1.1, ContactsView.StepZoom(1.0, 1));
        Assert.Equal(0.9, ContactsView.StepZoom(1.0, -1));
        Assert.Equal(1.5, ContactsView.StepZoom(1.5, 1));
        Assert.Equal(0.4, ContactsView.StepZoom(0.4, -1));

        Assert.Equal(0.5, ContactsView.FitScale(2000, 400, viewportWidth: 1000, viewportHeight: 800), precision: 3);
        Assert.Equal(0.5, ContactsView.FitScale(600, 1600, viewportWidth: 1000, viewportHeight: 800), precision: 3); // height limits
        Assert.Equal(1.5, ContactsView.FitScale(300, 200, viewportWidth: 1000, viewportHeight: 800), precision: 3);
        Assert.Equal(0.4, ContactsView.FitScale(4000, 400, viewportWidth: 1000, viewportHeight: 800), precision: 3);
        Assert.Equal(0.66, ContactsView.FitScale(1500, 100, viewportWidth: 1000, viewportHeight: 800), precision: 3); // never rounds up past fit
        Assert.Equal(1.0, ContactsView.FitScale(0, 400, viewportWidth: 1000, viewportHeight: 800));
        Assert.Equal(1.0, ContactsView.FitScale(1000, 400, viewportWidth: 0, viewportHeight: 800));

        Assert.Equal((130, 70), ContactsView.AnchoredOffset(100, 50, new Vector(30, 20), scrollableWidth: 400, scrollableHeight: 300));
        Assert.Equal((0, 300), ContactsView.AnchoredOffset(10, 290, new Vector(-40, 40), scrollableWidth: 400, scrollableHeight: 300));
    }

    [Fact]
    public void ContactsView_Manage_shows_only_when_wired_and_opens_the_manager() => Run(async t =>
    {
        t.AddContact("Sam Rivers", "sam@example.test", weight: 2.0);
        t.Nav("Nav.Contacts").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await t.Settle();

        var manage = t.Find<Button>("Contacts.Manage");
        Assert.Equal(Visibility.Collapsed, manage.Visibility);
        Assert.Equal("Merge duplicates, edit emails, or delete contacts", manage.ToolTip);

        var vm = (ContactsPageViewModel)t.Window.ContactsView.DataContext;
        var opened = 0;
        vm.ManageRequested += () => opened++;
        await t.Settle();
        Assert.Equal(Visibility.Visible, manage.Visibility);
        t.Invoke("Contacts.Manage");
        await t.Settle();
        Assert.Equal(1, opened);
    });

    private sealed class Stage : IDisposable
    {
        private readonly TaskStore _store = TaskStore.InMemory();
        private readonly CoreGateway _core;
        public TaskService Service { get; }
        public AllTasksViewModel AllTasks { get; }
        public MainWindow Window { get; }

        public Stage()
        {
            Service = new TaskService(_store, new CoreOptions { TrackWaiting = true }, TimeProvider.System);
            _core = new CoreGateway(Service);
            var now = new NowViewModel(_core, TimeProvider.System);
            var triage = new TriageViewModel(_core, TimeProvider.System);
            var eod = new EndOfDayViewModel(_core, TimeProvider.System);
            AllTasks = new AllTasksViewModel(_core, () => now.EnergyLow, TimeProvider.System, TimeSpan.Zero);
            var week = new WeekViewModel(_core, TimeProvider.System);
            Window = new MainWindow(now, triage, eod, AllTasks, week, "Ctrl+Alt+Space", ViewLoadTests.Status())
            {
                AllowClose = true,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -20000,
                Top = -20000,
                Width = 1280,
                Height = 720,
                ShowInTaskbar = false,
            };
            Window.SetDetail(new TaskDetailViewModel(_core, TimeProvider.System));
            Window.SetContacts(new ContactsPageViewModel(_core));
        }

        public Contact AddContact(string name, string email, double? weight)
        {
            var now = DateTimeOffset.UtcNow;
            var store = new ContactStore(_store);
            var c = new Contact { Id = Guid.NewGuid(), DisplayName = name, Weight = weight, CreatedAt = now, UpdatedAt = now };
            store.Add(c);
            store.AddKey(new ContactKey(c.Id, ContactKeyKind.Address, email, ContactKeyOrigin.Auto, now));
            return c;
        }

        public void SetOrg(Contact contact, string department, string manager) =>
            new ContactStore(_store).SetOrgInfo(contact.Id, department, null, null, manager, DateTimeOffset.UtcNow);

        public void Invoke(string id) =>
            ((IInvokeProvider)new ButtonAutomationPeer(Find<Button>(id)).GetPattern(PatternInterface.Invoke)).Invoke();

        public void AddTaskFor(Contact contact, string summary)
        {
            var now = DateTimeOffset.UtcNow;
            var item = new TaskItem
            {
                Id = Guid.NewGuid(), Summary = summary, Requester = contact.DisplayName, ContactId = contact.Id,
                SourceKind = SourceKind.Email, State = TaskState.Active, CreatedAt = now, AskedAt = now, LastTouchedAt = now,
            };
            _store.Save(item, TaskEventCause.Owner, now);
        }

        public Button Nav(string id) => Find<Button>(id);
        public T Find<T>(string id) where T : DependencyObject =>
            Descendants(Window).OfType<T>().Single(e => AutomationProperties.GetAutomationId(e) == id);

        public async Task Settle()
        {
            for (var i = 0; i < 4; i++)
            {
                await Task.Delay(40);
                await Dispatcher.Yield(DispatcherPriority.ContextIdle);
            }
        }

        public void Dispose()
        {
            Window.Close();
            _store.Dispose();
        }
    }

    private static void Run(Func<Stage, Task> test) => WpfHost.Run(() =>
    {
        WpfHost.AppResources();
        var frame = new DispatcherFrame();
        Exception? failed = null;
        Dispatcher.CurrentDispatcher.BeginInvoke(async () =>
        {
            using var stage = new Stage();
            try
            {
                stage.Window.Show();
                await stage.Settle();
                await test(stage);
            }
            catch (Exception e) { failed = e; }
            finally { frame.Continue = false; }
        });
        Dispatcher.PushFrame(frame);
        if (failed is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failed);
        return 0;
    });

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
