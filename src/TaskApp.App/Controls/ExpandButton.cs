using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;

namespace TaskApp.App.Controls;

/// <summary>
/// A button that opens and closes something ("Show them" / "Hide"). With <see cref="IsExpanded"/> set, screen readers
/// get the expand/collapse state and are told when it changes; null, it is a plain button.
/// </summary>
public sealed class ExpandButton : Button
{
    public static readonly DependencyProperty IsExpandedProperty = DependencyProperty.Register(
        nameof(IsExpanded), typeof(bool?), typeof(ExpandButton), new PropertyMetadata(null, OnIsExpandedChanged));

    public bool? IsExpanded
    {
        get => (bool?)GetValue(IsExpandedProperty);
        set => SetValue(IsExpandedProperty, value);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private static void OnIsExpandedChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is bool was && e.NewValue is bool now && UIElementAutomationPeer.FromElement((UIElement)d) is Peer peer)
            peer.RaisePropertyChangedEvent(ExpandCollapsePatternIdentifiers.ExpandCollapseStateProperty, State(was), State(now));
    }

    private static ExpandCollapseState State(bool expanded) =>
        expanded ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed;

    private sealed class Peer(ExpandButton owner) : ButtonAutomationPeer(owner), IExpandCollapseProvider
    {
        public override object? GetPattern(PatternInterface patternInterface) =>
            patternInterface == PatternInterface.ExpandCollapse && owner.IsExpanded is not null
                ? this
                : base.GetPattern(patternInterface);

        public ExpandCollapseState ExpandCollapseState => State(owner.IsExpanded == true);

        public void Expand()
        {
            if (owner.IsExpanded == false) ((IInvokeProvider)this).Invoke();
        }

        public void Collapse()
        {
            if (owner.IsExpanded == true) ((IInvokeProvider)this).Invoke();
        }
    }
}
