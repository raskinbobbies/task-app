using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using TaskApp.App.Copilot;

namespace TaskApp.App.Shell;

/// <summary>
/// The panel for a message that ends the start: there is no main window or tray to say it in. It is in the taskbar,
/// so it can be found again, and Ctrl+C copies the message as a MessageBox would.
/// </summary>
public partial class NoticeWindow : Window, INotice
{
    public NoticeWindow(string title, string message)
    {
        InitializeComponent();
        Title = title;
        Message.Text = message;
        // Focus lands on OK: without this Narrator may read only the title and "OK".
        AutomationProperties.SetHelpText(OkButton, message);
        CommandBindings.Add(new CommandBinding(ApplicationCommands.Copy,
            (_, _) => PrivateClipboard.SetText($"{title}\n{message}")));
        ContentRendered += (_, _) => Rendered = true;
        Loaded += (_, _) => Activate();
    }

    /// <summary>True once the window has been drawn: until then the owner has not seen the message.</summary>
    public bool Rendered { get; private set; }

    /// <summary>
    /// Shows the window from <paramref name="create"/> and waits until it is closed. <paramref name="fallBack"/> runs if
    /// it was never drawn (it can't be made or shown, or closes first), so the message reaches the owner, and once.
    /// </summary>
    internal static void ShowOrFallBack(Func<NoticeWindow> create, Action fallBack, Action<Exception> failed)
    {
        NoticeWindow? window = null;
        try
        {
            window = create();
            window.ShowDialog();
        }
        catch (Exception ex)
        {
            failed(ex);
            try { window?.Close(); }
            catch (Exception closing) { failed(closing); }
        }
        if (window is not { Rendered: true }) fallBack();
    }

    private void OnOk(object sender, RoutedEventArgs e) => Close();
}
