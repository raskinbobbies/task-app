using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using TaskApp.Ui.Contacts;
using TaskApp.Ui.Now;

namespace TaskApp.App.Contacts;

/// <summary>The contacts page. Logic lives in <see cref="ContactsViewModel"/>; this holds keys and focus.</summary>
public partial class ContactsWindow : Window
{
    private readonly ContactsViewModel _vm;
    private Guid? _shown;
    private ContactsPane _pane;
    private bool _ownerConfirm;
    private bool _hadUndo;
    private string? _lastAnnounced;
    private string? _lastTitle;
    private string? _lastNotice;

    public ContactsWindow(ContactsViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
        Shell.ScreenPlacement.FitToWorkArea(this);
        vm.PropertyChanged += OnVmChanged;
        Closed += (_, _) => vm.PropertyChanged -= OnVmChanged;
        Loaded += (_, _) => Keyboard.Focus(this);
    }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        Announce();
        // Focus starts on Back, which doesn't say whose page this is.
        if (_vm.IsDetail && _vm.Title.Length > 0 && _vm.Title != _lastTitle)
        {
            _lastTitle = _vm.Title;
            Say(_vm.Title);
        }
        else if (_vm.IsList) _lastTitle = null;
        var (before, now) = (_shown, _vm.SelectedId);
        var (paneBefore, ownerBefore) = (_pane, _ownerConfirm);
        (_shown, _pane, _ownerConfirm) = (now, _vm.Pane, _vm.IsOwnerConfirm);
        if (before != now || paneBefore != _pane) Scroll.ScrollToTop();
        if (_vm.HasUndo && !_hadUndo) Say(_vm.UndoText + " Undo is available.");
        _hadUndo = _vm.HasUndo;
        if (_vm.Notice is { } notice && notice != _lastNotice) Say(_lastNotice = notice);
        else if (_vm.Notice is null) _lastNotice = null;
        // After layout: the rows and the other panel's controls aren't there to focus until then.
        Shell.DeferredFocus.InActiveWindow(this, () =>
        {
            // A confirm opens on its safe button; the pairs page on Back (its buttons are per row).
            if (paneBefore != _pane || ownerBefore != _ownerConfirm)
                if (_pane is ContactsPane.Merge or ContactsPane.Split or ContactsPane.Delete or ContactsPane.Duplicates)
                {
                    Keyboard.Focus(_pane switch
                    {
                        ContactsPane.Merge => _vm.IsOwnerConfirm ? OwnerCancel : MergeCancel,
                        ContactsPane.Split => SplitCancel,
                        ContactsPane.Delete => DeleteCancel,
                        _ => BackButton,
                    });
                    return;
                }
            // Back on the list, start on the contact just left; elsewhere only repair focus a rebuilt row took with it.
            if (before != now && now is null) FocusRow(before);
            else if (before != now) Keyboard.Focus(BackButton);
            else if (Keyboard.FocusedElement is null || Keyboard.FocusedElement == this)
            {
                // The pairs page: the row just dismissed or merged took focus with it.
                if (_pane == ContactsPane.Duplicates) Keyboard.Focus(BackButton);
                else if (now is null) FocusRow(null);
                else Keyboard.Focus(AddressBox);
            }
        }, DispatcherPriority.Background);
    }

    private void FocusRow(Guid? id)
    {
        var row = _vm.Rows.FirstOrDefault(r => r.Id == id) ?? _vm.Rows.FirstOrDefault();
        if (row is not null && RowList.ItemContainerGenerator.ContainerFromItem(row) is FrameworkElement container)
        {
            container.BringIntoView();
            container.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
        }
    }

    /// <summary>LiveSetting alone never announces.</summary>
    private void Announce()
    {
        var said = _vm.Status;
        if (said == _lastAnnounced) return;
        _lastAnnounced = said;
        if (said is null) return;
        Say(said, StatusText);
    }

    private void Say(string text, UIElement? from = null) =>
        Dispatcher.BeginInvoke(() => UIElementAutomationPeer.CreatePeerForElement(from ?? Scroll)?.RaiseNotificationEvent(
            AutomationNotificationKind.Other, AutomationNotificationProcessing.MostRecent, text, "Contacts"),
            DispatcherPriority.Background);

    private static void Run(KeyEventArgs e, ICommand command)
    {
        if (e.Key != Key.Enter) return;
        command.Execute(null);
        e.Handled = true;
    }

    private void OnNameKey(object sender, KeyEventArgs e) => Run(e, _vm.RenameCommand);
    private void OnAddressKey(object sender, KeyEventArgs e) => Run(e, _vm.AddAddressCommand);
    private void OnAliasKey(object sender, KeyEventArgs e) => Run(e, _vm.AddAliasCommand);
    private void OnNameBlur(object sender, KeyboardFocusChangedEventArgs e) => _vm.RenameCommand.Execute(null);
    /// <summary>
    /// A waiting row's button. Chase and Not yet leave the row on the page, so focus stays on that button (Not yet hides
    /// itself, so it goes to the row's Still waiting); Done, Drop and Still waiting may move or remove the row, so focus
    /// goes to Back. Looked up after the refresh: the row may be a new one.
    /// </summary>
    private void OnWaitingActionClick(object sender, RoutedEventArgs e)
    {
        var keep = sender is Button { DataContext: TaskRow row } button && _vm is { } vm &&
            (button.Command == vm.Waiting.ChaseCommand || button.Command == vm.Waiting.OpenLatestCommand || button.Command == vm.Waiting.NotYetCommand)
            ? (row.Id, AutomationProperties.GetAutomationId(button)) : ((Guid, string)?)null;
        Shell.DeferredFocus.InActiveWindow(this, () =>
        {
            var target = keep is { } k ? FindWaitingButton(k.Item1, k.Item2) ?? FindWaitingButton(k.Item1, "Contacts.Waiting.StillWaiting") : null;
            Keyboard.Focus(target ?? BackButton);
        }, DispatcherPriority.Background);
    }

    private Button? FindWaitingButton(Guid id, string automationId)
    {
        var item = WaitingList.Items.OfType<TaskRow>().FirstOrDefault(r => r.Id == id);
        return item is not null && WaitingList.ItemContainerGenerator.ContainerFromItem(item) is { } container
            ? Descendants(container).OfType<Button>().FirstOrDefault(b =>
                AutomationProperties.GetAutomationId(b) == automationId && b.IsVisible && b.IsEnabled)
            : null;
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var d in Descendants(child)) yield return d;
        }
    }

    private void OnWeightClick(object sender, RoutedEventArgs e) =>
        _vm.SetWeightCommand.Execute(((FrameworkElement)sender).DataContext);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || e.Key != Key.Escape) return;
        e.Handled = true;
        if (!_vm.IsList) _vm.BackCommand.Execute(null);
        else Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        _vm.RenameCommand.Execute(null); // a name still being typed
        base.OnClosing(e);
    }
}
