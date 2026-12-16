using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;

namespace TaskApp.App.Controls;

/// <summary>One side of a two-column screen: a plain panel that a screen reader hears as a group while it has a name
/// (AutomationProperties.Name). Unlike a named ScrollViewer it takes neither focus nor the mouse wheel.</summary>
public sealed class NamedSide : ContentControl
{
    public NamedSide()
    {
        (Focusable, IsTabStop) = (false, false);
        FocusVisualStyle = null;
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed class Peer(NamedSide owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Group;
        protected override bool IsControlElementCore() => AutomationProperties.GetName(Owner).Length > 0;
        protected override bool IsContentElementCore() => IsControlElementCore();
    }
}
