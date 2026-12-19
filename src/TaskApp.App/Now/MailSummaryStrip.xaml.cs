using System.Windows.Controls;

namespace TaskApp.App.Now;

/// <summary>The AI summary of a task's mail on Now, the task page and the preview card; DataContext is a
/// <c>MailPreviewViewModel</c>.</summary>
public partial class MailSummaryStrip : UserControl
{
    public MailSummaryStrip() => InitializeComponent();
}
