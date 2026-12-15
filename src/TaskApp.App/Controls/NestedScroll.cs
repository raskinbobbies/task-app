using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;

namespace TaskApp.App.Controls;

/// <summary>A ScrollViewer inside a scrolling page. A plain one takes the wheel and the scroll keys even with nothing to
/// scroll; this one leaves them to the page then. A screen reader finds it only while it has a name.</summary>
public sealed class NestedScroll : ScrollViewer
{
    public NestedScroll() => CommandManager.AddPreviewCanExecuteHandler(this, OnCanScroll);

    /// <summary>PageDown, Home and the like reach a ScrollViewer as commands, before OnKeyDown: with nothing to scroll,
    /// this one refuses them and the key goes on to the page.</summary>
    private void OnCanScroll(object sender, CanExecuteRoutedEventArgs e)
    {
        if (e.OriginalSource != this || ScrollableHeight > 0) return; // a prep box's own commands pass
        (e.CanExecute, e.ContinueRouting, e.Handled) = (false, true, true);
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (ScrollableHeight > 0) base.OnMouseWheel(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (ScrollableHeight > 0) base.OnKeyDown(e);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed class Peer(NestedScroll owner) : ScrollViewerAutomationPeer(owner)
    {
        protected override bool IsControlElementCore() => AutomationProperties.GetName(Owner).Length > 0;
        protected override bool IsContentElementCore() => IsControlElementCore();
    }
}
