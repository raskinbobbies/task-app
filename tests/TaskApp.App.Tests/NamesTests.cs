using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using TaskApp.App.Shell;
using TaskApp.Ui;
using Stage = TaskApp.App.Tests.FocusAfterActionsTests.Stage;

namespace TaskApp.App.Tests;

/// <summary>One name per action (audit F22, F23, F25, F26), on the real main window off screen, wide. The
/// timeline's wording (F24) is in <c>TaskDetailViewModelTests</c>.</summary>
public class NamesTests
{
    private const double Wide = 1280;

    [SkippableTheory]
    [InlineData(Wide)]
    public void Each_button_has_its_one_name(double width) => FocusAfterActionsTests.Run(async t =>
    {
        await At(t, width);

        Assert.Equal(["Menu"], Buttons(t, "Header.Menu").Select(AutomationProperties.GetName));
        // The card's and the ended timer's More: one id, two buttons.
        Assert.Equal(["More actions", "More actions"], Buttons(t, "Now.More").Concat(Buttons(t, "Now.EndedMore"))
            .Select(AutomationProperties.GetName));
        Assert.Equal("Launch in Focus", One(t, "Now.Start").Content);
        Assert.Equal("Launch in Focus", One(t, "Now.Start.WithReply").Content);
        Assert.Equal("Keep going", One(t, "Now.KeepGoing").Content);
        Assert.Equal("Launch in Focus", One(t, "Detail.Start").Content);
        Assert.Equal("Launch in Focus", AutomationProperties.GetName(One(t, "Detail.Start")));
        Assert.Equal("Ask Copilot", One(t, "Detail.Ask").Content);
        Assert.Equal("Ask Copilot about this", One(t, "Detail.Ask").ToolTip);
        Assert.Equal(("Copy", "Copy for Copilot"), (One(t, "Detail.Ask.Copy").Content, AutomationProperties.GetName(One(t, "Detail.Ask.Copy"))));
        Assert.Equal(("Paste", "Paste from Copilot"), (One(t, "Detail.Ask.Paste").Content, AutomationProperties.GetName(One(t, "Detail.Ask.Paste"))));
        Assert.Equal("Not for me", One(t, "Copilot.Card.Dismiss").Content);
        Assert.Equal("Keep anyway", One(t, "Copilot.Card.AddAnyway").Content);
        Assert.Equal("Skip the rest", One(t, "Copilot.DismissRest").Content);
        Assert.Equal("Back to tasks", One(t, "Copilot.BackToProposals").Content);

        foreach (var (id, name, tip) in new[]
        {
            ("Now.OpenInOutlook", "Open in Outlook", "Open in Outlook"),
            ("Now.OpenLatest", "Open the latest email in this thread in Outlook", "Latest in thread"),
            ("Now.Details", "Details", "Details"),
            ("Now.AskCopilot", "Ask Copilot about this", "Ask Copilot about this"),
            ("Now.Waiting.OpenLatest", "Open the latest email in this thread in Outlook", "Latest in thread"),
            ("Now.Reply.Close", "Close", "Close (Esc)"),
            ("Detail.OpenTaskMail", "Open this task's mail in Outlook", "Open in Outlook"),
            ("Detail.OpenLatest", "Open the latest email in this thread in Outlook", "Latest in thread"),
            ("Triage.OpenInOutlook", "Open in Outlook", "Open in Outlook (O)"),
            ("Triage.OpenLatest", "Open the latest email in this thread in Outlook", "Latest in thread"),
        })
        {
            var icon = One(t, id);
            Assert.Null(icon.Content);
            Assert.Equal(name, AutomationProperties.GetName(icon));
            Assert.Equal(tip, icon.ToolTip);
        }

        foreach (var (id, tip) in new[]
        {
            ("Now.Start", "Launch in Focus (F or Enter)"), ("Now.Start.WithReply", "Launch in Focus (F)"),
            ("Now.KeepGoing", "Keep going (F or Enter)"), ("Detail.Start", "Launch this task in Focus"),
            ("Now.NotForMe", "Drop this task, mute future asks on this thread, and teach Task"),
            ("Detail.Dismiss", "Drop just this task (keeps watching this thread)"),
            ("Detail.NotForMe", "Drop this task, mute future asks on this thread, and teach Task"),
            ("Triage.Undo", "Undo (U)"), ("Triage.OpenInOutlook", "Open in Outlook (O)"), ("Triage.Keep", "Keep (K or Enter)"),
            ("Triage.Snooze", "Snooze till tomorrow (S)"),
            ("Triage.Dismiss", "Drop just this task (keeps watching this thread)"),
            ("Triage.NotForMe", "Drop this task, mute future asks on this thread, and teach Task"),
            ("Triage.Done", "Already done (D)"),
            ("Triage.KeepGoing", "Keep going (G)"), ("EndOfDay.Carry", "Carry over (C or Enter)"), ("EndOfDay.Undo", "Undo (U)"),
            ("Copilot.Card.Dismiss", "Not for me"), ("Copilot.DismissRest", "Skip every task still waiting"),
        })
            Assert.Equal(tip, One(t, id).ToolTip);
    });

    [SkippableTheory]
    [InlineData(Wide)]
    public void Add_update_and_Draft_a_reply_are_their_own_group_in_More(double width) => FocusAfterActionsTests.Run(async t =>
    {
        t.Add("Send the deck");
        await At(t, width);
        await t.Open(Screen.Now);
        await t.Until(() => t.Now.CanDraftReply);
        await t.Press("Now.More");

        var rows = t.Menu(t.Window.NowView).Items.Cast<object>()
            .Select(i => i is MenuItem item ? (string)item.Header : (string?)((Separator)i).Tag ?? "---").ToList();
        Assert.Equal(["---", "Add update…", "Draft a reply…", "---", "Dismiss", "Not for me"], rows.TakeLast(6));
        Assert.Equal("Set status", rows[rows.FindLastIndex(rows.Count - 7, r => r == "---") + 1]);
    });

    [SkippableTheory]
    [InlineData(Wide)]
    public void Both_menus_say_Add_a_task_with_the_capture_shortcut(double width) => FocusAfterActionsTests.Run(async t =>
    {
        await At(t, width);
        await t.Open(Screen.Now);
        if (width < 900)
        {
            await t.Press("Header.Menu");
            var header = (MenuItem)t.Menu(t.Window.NowView).Items[0];
            Assert.Equal(("Add a task", "Ctrl+Alt+Space"), ((string)header.Header, header.InputGestureText));
        }
        else
        {
            var nav = t.Find<Button>("Nav.AddTask");
            Assert.Equal("Ctrl+Alt+Space", nav.ToolTip);
        }

        var tray = TrayIcon.FixedItems((id, text, _) =>
        {
            var item = new MenuItem { Header = text };
            AutomationProperties.SetAutomationId(item, id);
            return item;
        }, Nothing, Nothing, Nothing, Nothing, Nothing, Nothing);
        Assert.Equal("Add a task", tray.OfType<MenuItem>().Single(i => AutomationProperties.GetAutomationId(i) == "QuickCapture").Header);
    });

    /// <summary>Copilot's "this task is done" offer stands on the page with its Done: two buttons, two names.</summary>
    [SkippableTheory]
    [InlineData(Wide)]
    public void Copilots_done_offer_has_its_own_name(double width) => FocusAfterActionsTests.Run(async t =>
    {
        var task = t.Add("Send the deck");
        await At(t, width);
        await t.Window.ShowDetail(task.Id);
        await t.Settle();
        await t.Press("Detail.Ask");
        t.Host.Clipboard = "STATUS | done";
        await t.Press("Detail.Ask.Paste");
        await t.Until(() => t.Shown<Button>().Any(b => AutomationProperties.GetAutomationId(b) == "Detail.Ask.MarkDone"));

        Assert.Equal(("Mark this task done", "Yes, it's done"),
            (Spoken(t.Find<Button>("Detail.Done")), Spoken(t.Find<Button>("Detail.Ask.MarkDone"))));
    });

    private static string Spoken(Button button) => UIElementAutomationPeer.CreatePeerForElement(button).GetName();

    /// <summary>A day picker asked for in a window the owner has left takes no focus.</summary>
    [SkippableFact]
    public void The_day_picker_takes_no_focus_in_an_inactive_window() => FocusAfterActionsTests.Run(async t =>
    {
        t.Add("Send the deck");
        await t.Open(Screen.Now);
        await t.Press("Now.More");
        var pick = t.Menu(t.Window.NowView).Items.OfType<MenuItem>().First(i => Equals(i.Header, "Pick a day…"));
        await t.LeaveAndComeBack(async () =>
        {
            pick.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await t.Until(() => t.Picker is { IsOpen: true, Child: Calendar { IsLoaded: true } });
            Assert.False(t.Picker!.Child.IsKeyboardFocusWithin);
            t.Picker.IsOpen = false;
        });
    });

    private static void Nothing() { }

    private static async Task At(Stage t, double width)
    {
        t.Window.Width = width;
        t.Window.Height = 800;
        await t.Settle();
        Assert.Equal(width == Wide, t.Window.Layout.IsWide);
    }

    private static Button One(Stage t, string id) => Assert.Single(Buttons(t, id));

    /// <summary>Every button with that id in the window, shown or not.</summary>
    private static List<Button> Buttons(Stage t, string id) =>
        [.. Tree(t.Window).OfType<Button>().Where(b => AutomationProperties.GetAutomationId(b) == id)];

    private static IEnumerable<DependencyObject> Tree(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var inner in Tree(child)) yield return inner;
        }
    }
}
