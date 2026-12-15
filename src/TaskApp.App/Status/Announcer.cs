using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;

namespace TaskApp.App.Status;

/// <summary>
/// The status lines' screen-reader announcer: a live region that is never seen. A zero-height TextBlock still reports
/// the bounds of its text to UI Automation (a clip doesn't change that), so a screen reader could reach an old
/// announcement as if it were on the screen. Its peer reports no bounds; the name and live-region events are unchanged.
/// </summary>
public sealed class Announcer : TextBlock
{
    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed class Peer(TextBlock owner) : TextBlockAutomationPeer(owner)
    {
        protected override Rect GetBoundingRectangleCore() => Rect.Empty;
    }
}
