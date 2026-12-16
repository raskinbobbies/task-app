using System.Windows.Controls;

namespace TaskApp.App.Now;

/// <summary>The live mail preview card on Now and the task page; DataContext is a <c>MailPreviewViewModel</c>.</summary>
public partial class MailPreviewCard : UserControl
{
    public MailPreviewCard() => InitializeComponent();
}
