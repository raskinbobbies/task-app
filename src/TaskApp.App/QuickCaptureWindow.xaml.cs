using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using TaskApp.Ui;

namespace TaskApp.App;

/// <summary>
/// Small always-on-top capture box (behaviour ported from Drop). Enter or "Add task" saves, Shift+Enter adds a line,
/// Esc or clicking away hides it. The window is reused, so an unsaved draft survives until the app quits;
/// "Discard" is the one thing that throws the draft away.
/// </summary>
public partial class QuickCaptureWindow : Window
{
    private readonly ICaptureSink _sink;
    private readonly Action _notSavedWhileHidden;
    private readonly TimeProvider _clock;
    private bool _saving;
    private bool _clipboardMode;

    private readonly DispatcherTimer _notActivatedTimer = new() { Interval = TimeSpan.FromSeconds(5) };

    /// <param name="notSavedWhileHidden">Called when a save fails after the box was hidden (Esc or click-away
    /// mid-save), so the owner still hears about it; the app shows a tray balloon.</param>
    /// <param name="clock">Stamps the saved capture (the app's clock, so a test clock reaches it).</param>
    public QuickCaptureWindow(ICaptureSink sink, Action notSavedWhileHidden, TimeProvider? clock = null)
    {
        _sink = sink;
        _notSavedWhileHidden = notSavedWhileHidden;
        _clock = clock ?? TimeProvider.System;
        InitializeComponent();
        ScreenCapture.ScreenCaptureStyles.Apply(this);
        HintsHost.Child = ScreenCapture.ScreenCaptureStyles.Hints(
            ("Enter", "add"), ("Shift+Enter", "new line"), ("Esc", "hide"));
        _notActivatedTimer.Tick += OnNotActivatedTimeout;
        Activated += (_, _) => _notActivatedTimer.Stop();
        // A clipboard draft cleared by hand is over: what is typed next is a typed note, not "from Teams".
        CaptureText.TextChanged += (_, _) =>
        {
            AddButton.IsEnabled = !string.IsNullOrWhiteSpace(CaptureText.Text); // as in the other two boxes
            if (_clipboardMode && IsVisible && CaptureText.Text.Length == 0) ResetToTyping();
        };
    }

    /// <summary>Set by the app on quit so closing really closes instead of hiding.</summary>
    public bool AllowClose { get; set; }

    /// <summary>Opens for typing. A "from clipboard" box that was hidden with Esc doesn't stay in that mode (typed
    /// notes were saved as from Teams), unless its draft is still there: then the From choice stays with it.</summary>
    public void ShowForTyping()
    {
        if (_clipboardMode && !IsVisible && string.IsNullOrWhiteSpace(CaptureText.Text)) ResetToTyping();
        ShowAndFocus();
    }

    /// <summary>Shows the box pre-filled with clipboard text and the From choice (Teams by default).</summary>
    public void ShowForClipboard(string clipboardText)
    {
        // Keeps any unsaved draft (the clipboard text goes after it), and never adds the same text twice.
        var text = CaptureDraft.WithClipboard(CaptureText.Text, clipboardText);
        if (text != CaptureText.Text) CaptureText.Text = text;
        if (!_clipboardMode) TeamsOrigin.IsChecked = true;
        _clipboardMode = true;
        OriginPanel.Visibility = Visibility.Visible;
        Heading.Text = "Capture from clipboard";
        ShowAndFocus();
    }

    /// <summary>Opens for typing with <paramref name="text"/> filled in for the owner to edit (From Copilot's "Add as task" on a line
    /// Task couldn't read). An unsaved draft is kept and the text goes after it; nothing is saved until Add task.</summary>
    public void ShowWithText(string text)
    {
        if (_clipboardMode && !IsVisible && string.IsNullOrWhiteSpace(CaptureText.Text)) ResetToTyping();
        var joined = CaptureDraft.WithClipboard(CaptureText.Text, text);
        if (joined != CaptureText.Text) CaptureText.Text = joined;
        ShowAndFocus();
    }

    private void ShowAndFocus()
    {
        ShowError(null);
        if (!IsVisible)
        {
            // Reused window: its old place may be on a monitor that is gone (undocked). Open where the owner is.
            Shell.ScreenPlacement.CenterAtCursor(this);
            Show();
        }
        Activate();
        var hwnd = new WindowInteropHelper(this).Handle;
        if (!SetForegroundWindow(hwnd)) ForceForeground(hwnd);
        CaptureText.Focus();
        CaptureText.CaretIndex = CaptureText.Text.Length;

        // If Windows still refused focus, Esc and click-away can't reach us. Hide after a grace period unless the
        // owner clicks in (which activates the window). The draft is kept either way.
        if (!IsActive) _notActivatedTimer.Start();
    }

    /// <summary>Fallback when Windows blocks SetForegroundWindow: briefly share the foreground thread's input
    /// queue so the call is allowed.</summary>
    private static void ForceForeground(IntPtr hwnd)
    {
        var foregroundThread = GetWindowThreadProcessId(GetForegroundWindow(), IntPtr.Zero);
        var ourThread = GetCurrentThreadId();
        if (foregroundThread == 0 || foregroundThread == ourThread)
        {
            SetForegroundWindow(hwnd);
            return;
        }

        if (!AttachThreadInput(ourThread, foregroundThread, true)) return;
        try
        {
            BringWindowToTop(hwnd);
            SetForegroundWindow(hwnd);
        }
        finally
        {
            AttachThreadInput(ourThread, foregroundThread, false);
        }
    }

    private void OnNotActivatedTimeout(object? sender, EventArgs e)
    {
        _notActivatedTimer.Stop();
        if (!IsActive && !_saving && IsVisible) Hide();
    }

    private CaptureOrigin SelectedOrigin =>
        !_clipboardMode ? CaptureOrigin.Typed
        : EmailOrigin.IsChecked == true ? CaptureOrigin.Email
        : OtherOrigin.IsChecked == true ? CaptureOrigin.Other
        : CaptureOrigin.Teams;

    private async void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Hide();
            return;
        }

        if (e.Key != Key.Enter || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) return;
        // Enter on a focused button presses that button (Discard must not save). Only real buttons: with a From
        // chip focused (a RadioButton, after clicking "Email") Enter still saves.
        if (Keyboard.FocusedElement is System.Windows.Controls.Button) return;
        e.Handled = true;
        await SaveAsync();
    }

    private async void OnAddClick(object sender, RoutedEventArgs e) => await SaveAsync();

    private void OnDiscardClick(object sender, RoutedEventArgs e)
    {
        if (_saving) return;
        ResetToTyping();
        ShowError(null);
        Hide();
    }

    private void ShowError(string? text)
    {
        StatusText.Text = text ?? string.Empty;
        StatusText.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible;
        if (text is not null) Controls.LiveRegion.Post(StatusText);
    }

    internal async Task SaveAsync()
    {
        if (_saving) return;

        var savedText = CaptureText.Text;
        var origin = SelectedOrigin;
        var message = CaptureMessageFactory.Create(savedText, origin, _clock.GetLocalNow());
        if (message is null)
        {
            CaptureText.Focus(); // nothing to add yet
            return;
        }

        // Lock the box while saving: the saved text is exactly what's in it, so nothing can be saved twice
        // (editing part of the saved text mid-save used to leave all of it in the box).
        _saving = true;
        ShowError(null);
        CaptureText.IsReadOnly = true;
        var failed = false;
        try
        {
            await _sink.SaveAsync(message, origin, CancellationToken.None);
            ResetToTyping();
            Hide();
        }
        catch (Exception ex)
        {
            // Keep the text so nothing is lost.
            failed = true;
            AppLog.Error("quick capture save", ex);
            ShowError(TaskApp.Ui.Now.NowViewModel.SaveErrorText); // the same words as the Now card; the reason is in the log
            CaptureText.Focus();
        }
        finally
        {
            _saving = false;
            CaptureText.IsReadOnly = false;
            // Clicked away during the save: Deactivated was ignored then, so hide now (the draft is kept) rather
            // than leave an unfocused box with no way to dismiss it.
            if (IsVisible && !IsActive) Hide();
        }
        // The box is gone (Esc or click-away during the save), so the error line above can't be seen.
        if (failed && !IsVisible) _notSavedWhileHidden();
    }

    private void ResetToTyping()
    {
        CaptureText.Clear();
        _clipboardMode = false;
        OriginPanel.Visibility = Visibility.Collapsed;
        Heading.Text = "What needs doing?";
    }

    private void OnDeactivated(object? sender, EventArgs e)
    {
        if (!_saving && IsVisible) Hide();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (AllowClose) return;
        e.Cancel = true;
        Hide();
    }

    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, IntPtr processId);
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint attach, uint attachTo, bool doAttach);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
}
