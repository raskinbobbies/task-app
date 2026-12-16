using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace TaskApp.App.Controls;

/// <summary>Two-option segmented switcher shared by Triage ("Email (N)") and Ask Copilot.</summary>
public partial class TriageSwitcher : UserControl
{
    private bool _isCopilotActive;

    public TriageSwitcher()
    {
        InitializeComponent();
        UpdateActive();
    }

    public bool IsCopilotActive
    {
        get => _isCopilotActive;
        set
        {
            _isCopilotActive = value;
            UpdateActive();
        }
    }

    public event Action? EmailRequested;
    public event Action? CopilotRequested;

    public void SetEmailCount(int count)
    {
        EmailTab.Content = $"Email ({count})";
        AutomationProperties.SetName(EmailTab, $"Email, {count} to triage");
    }

    private void UpdateActive()
    {
        EmailTab.Tag = _isCopilotActive ? null : "Active";
        CopilotTab.Tag = _isCopilotActive ? "Active" : null;
    }

    private void OnEmailClick(object sender, RoutedEventArgs e) => EmailRequested?.Invoke();

    private void OnCopilotClick(object sender, RoutedEventArgs e) => CopilotRequested?.Invoke();
}
