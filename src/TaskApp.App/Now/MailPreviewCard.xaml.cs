using System.Windows;
using System.Windows.Controls;

namespace TaskApp.App.Now;

/// <summary>The live mail preview card on Now and the task page; DataContext is a <c>MailPreviewViewModel</c>.</summary>
public partial class MailPreviewCard : UserControl
{
    /// <summary>False where a <see cref="MailSummaryStrip"/> shows the summary elsewhere on the page.</summary>
    public static readonly DependencyProperty ShowSummaryProperty = DependencyProperty.Register(
        nameof(ShowSummary), typeof(bool), typeof(MailPreviewCard), new PropertyMetadata(true));

    public MailPreviewCard() => InitializeComponent();

    public bool ShowSummary
    {
        get => (bool)GetValue(ShowSummaryProperty);
        set => SetValue(ShowSummaryProperty, value);
    }
}
