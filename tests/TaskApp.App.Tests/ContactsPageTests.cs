using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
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
        Assert.Null(((ScrollViewer)t.Window.ContactsView.FindName("ListScroll")).FocusVisualStyle);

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
