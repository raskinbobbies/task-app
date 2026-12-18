using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using TaskApp.Core;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using TaskApp.Extraction;
using TaskApp.Ui;
using TaskApp.Ui.Capture;
using TaskApp.Ui.Meetings;

namespace TaskApp.App;

/// <summary>
/// Small always-on-top capture box (behaviour ported from Drop). Enter or "Add task" saves, Shift+Enter adds a line,
/// Esc or clicking away hides it. The window is reused, so an unsaved draft survives until the app quits;
/// "Discard" is the one thing that throws the draft away.
/// <para>
/// Push-to-talk (local Whisper, the app's one <see cref="IVoiceInput"/> shared with the meeting prompt): hold the mic
/// button, or hold Space while the box is empty; release writes it down after the draft. Esc cancels a recording first
/// (the next Esc hides); hiding or clicking away cancels it too, so nothing records once the box is gone.
/// </para>
/// </summary>
public partial class QuickCaptureWindow : Window
{
    private readonly ICaptureSink _sink;
    private readonly Action _notSavedWhileHidden;
    private readonly TimeProvider _clock;
    private readonly QuickCaptureViewModel _vm;
    private bool _saving;
    private bool _clipboardMode;
    private CaptureOrigin _origin = CaptureOrigin.Teams;
    private bool _spaceTalk;
    private ContextMenu? _originMenu;

    private readonly DispatcherTimer _notActivatedTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly DispatcherTimer _elapsed = new() { Interval = TimeSpan.FromSeconds(1) };

    /// <param name="notSavedWhileHidden">Called when a save fails after the box was hidden (Esc or click-away
    /// mid-save), so the owner still hears about it; the app shows a tray balloon.</param>
    /// <param name="clock">Stamps the saved capture (the app's clock, so a test clock reaches it).</param>
    /// <param name="voice">Push-to-talk; null hides the mic.</param>
    /// <param name="clipboardExtractor">Optional local Qwen distiller for long/multi-line clipboard pastes.</param>
    public QuickCaptureWindow(
        ICaptureSink sink,
        Action notSavedWhileHidden,
        TimeProvider? clock = null,
        IVoiceInput? voice = null,
        IClipboardTaskExtractor? clipboardExtractor = null)
    {
        _sink = sink;
        _notSavedWhileHidden = notSavedWhileHidden;
        _clock = clock ?? TimeProvider.System;
        _vm = new QuickCaptureViewModel(voice, _clock, clipboardExtractor);
        DataContext = _vm;
        InitializeComponent();
        _elapsed.Tick += (_, _) => _vm.RefreshElapsed();
        _vm.PropertyChanged += OnVmChanged;
        ScreenCapture.ScreenCaptureStyles.Apply(this);
        HintsHost.Child = ScreenCapture.ScreenCaptureStyles.Hints(
            ("Enter", "add"), ("Esc", "hide"));
        _notActivatedTimer.Tick += OnNotActivatedTimeout;
        Activated += (_, _) => _notActivatedTimer.Stop();
        // A clipboard draft cleared by hand is over: what is typed next is a typed note, not "from Teams".
        CaptureText.TextChanged += (_, _) =>
        {
            UpdateAddButton(); // as in the other two boxes
            if (_clipboardMode && IsVisible && CaptureText.Text.Length == 0) ResetToTyping();
        };
    }

    /// <summary>Set by the app on quit so closing really closes instead of hiding.</summary>
    public bool AllowClose { get; set; }

    /// <summary>The draft and the mic.</summary>
    internal QuickCaptureViewModel Voice => _vm;

    /// <summary>The recorder stopped by itself (time limit or device lost); called on the UI thread.</summary>
    public void OnRecordingStopped() => _ = _vm.ReleaseMicAsync();

    private void UpdateAddButton() =>
        AddButton.IsEnabled = !string.IsNullOrWhiteSpace(CaptureText.Text) && !_vm.IsVoiceBusy;

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(QuickCaptureViewModel.Mic):
                if (_vm.Mic == MicState.Recording) _elapsed.Start(); else _elapsed.Stop();
                if (_vm.Mic != MicState.Recording) _spaceTalk = false;
                UpdateAddButton();
                if (IsVisible) Controls.LiveRegion.Raise(MicHintText); // state changes only, not each download percent
                if (_vm.Mic == MicState.Ready && IsActive) { CaptureText.Focus(); CaptureText.CaretIndex = CaptureText.Text.Length; }
                break;
            case nameof(QuickCaptureViewModel.Error) when _vm.HasError && IsVisible:
                Controls.LiveRegion.Raise(MicErrorText);
                break;
            case nameof(QuickCaptureViewModel.DistillHint) when _vm.ShowDistillBar && IsVisible:
                Controls.LiveRegion.Raise(DistillHintText);
                break;
        }
    }

    // Nothing records once the box is gone: Esc, click-away, Discard, a save, the not-activated timeout or the app.
    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible) return;
        if (_originMenu is not null) _originMenu.IsOpen = false;
        CancelTalking();
        _vm.CancelDistillation();
    }

    private void CancelTalking()
    {
        _spaceTalk = false;
        _vm.CancelRecording(); // first, so the mic's LostMouseCapture below finds nothing to write down
        if (MicButton.IsMouseCaptured) MicButton.ReleaseMouseCapture();
    }

    private void OnTalkFocusLost(object sender, KeyboardFocusChangedEventArgs e)
    {
        // Leaving the window (Alt+Tab, a click elsewhere) cancels; a focus move inside it stops and writes it down.
        if (e.NewFocus is null || !IsActive) { CancelTalking(); return; }
        if (ReferenceEquals(sender, CaptureText) && !_spaceTalk) return;
        _spaceTalk = false;
        if (MicButton.IsMouseCaptured) MicButton.ReleaseMouseCapture();
        _ = _vm.StopTalking();
    }

    private async void OnMicDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (_vm.Mic == MicState.NeedsModel) { await _vm.DownloadModelAsync(); return; } // a click, never Space
        MicButton.CaptureMouse();
        await _vm.PressMicAsync();
    }

    private async void OnMicUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        MicButton.ReleaseMouseCapture();
        await _vm.ReleaseMicAsync();
    }

    private void OnMicLostCapture(object sender, MouseEventArgs e) => _ = _vm.ReleaseMicAsync();

    // Keyboard: Space or Enter held on the focused mic button talks too.
    private async void OnMicKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Space or Key.Enter)) return;
        e.Handled = true;
        if (e.IsRepeat) return;
        if (_vm.Mic == MicState.NeedsModel) await _vm.DownloadModelAsync(); // keyboard "click" on the focused mic
        else await _vm.PressMicAsync();
    }

    private async void OnMicKeyUp(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Space or Key.Enter)) return;
        e.Handled = true;
        await _vm.ReleaseMicAsync();
    }

    private void OnCancelDownload(object sender, RoutedEventArgs e) => _vm.CancelDownload();

    private async void OnRetryDownload(object sender, RoutedEventArgs e) => await _vm.RetryDownload();

    private void OnUseRawClick(object sender, RoutedEventArgs e)
    {
        _vm.UseRawText();
        CaptureText.Focus();
        CaptureText.CaretIndex = CaptureText.Text.Length;
    }

    /// <summary>Opens for typing. A "from clipboard" box that was hidden with Esc doesn't stay in that mode (typed
    /// notes were saved as from Teams), unless its draft is still there: then the From choice stays with it.</summary>
    public void ShowForTyping()
    {
        if (_clipboardMode && !IsVisible && string.IsNullOrWhiteSpace(CaptureText.Text)) ResetToTyping();
        ShowAndFocus();
    }

    /// <summary>Shows the box pre-filled with clipboard text and the source pill set to <paramref name="detected"/> (the
    /// app that was in front when the hotkey was pressed; Teams when the caller has no guess). A draft already open keeps
    /// its source.</summary>
    public void ShowForClipboard(string clipboardText, CaptureOrigin detected = CaptureOrigin.Teams)
    {
        // Keeps any unsaved draft (the clipboard text goes after it), and never adds the same text twice.
        var text = CaptureDraft.WithClipboard(CaptureText.Text, clipboardText);
        if (text != CaptureText.Text) _vm.SetClipboardText(text);
        if (!_clipboardMode) SetOrigin(detected);
        _clipboardMode = true;
        OriginButton.Visibility = Visibility.Visible;
        Heading.Text = "Capture from clipboard";
        ShowAndFocus();
        if (ClipboardTaskExtractor.ShouldDistill(text))
            _ = _vm.DistillClipboardAsync(text);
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
        _ = _vm.OpenedAsync();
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

    public CaptureOrigin SelectedOrigin => _clipboardMode ? _origin : CaptureOrigin.Typed;

    public void SetOrigin(CaptureOrigin origin)
    {
        _origin = origin is CaptureOrigin.Email or CaptureOrigin.Other ? origin : CaptureOrigin.Teams;
        OriginButton.Content = $"{_origin} ▾";
        AutomationProperties.SetName(OriginButton, $"Source: {_origin}");
        AutomationProperties.SetHelpText(OriginButton, $"Source: {_origin}");
    }

    /// <summary>The pill opens a small menu, so a wrong guess is one click and no extra row in the box.</summary>
    private void OnOriginClick(object sender, RoutedEventArgs e)
    {
        var menu = _originMenu = new ContextMenu { PlacementTarget = OriginButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (var origin in new[] { CaptureOrigin.Teams, CaptureOrigin.Email, CaptureOrigin.Other })
        {
            var item = new MenuItem { Header = origin.ToString(), IsCheckable = true, IsChecked = origin == _origin };
            item.Click += (_, _) => { SetOrigin(origin); CaptureText.Focus(); };
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    private async void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            _spaceTalk = false;
            if (_vm.Escape()) return; // a recording: cancelled, the box stays; the next Esc hides
            _vm.CancelDistillation();
            Hide();
            return;
        }

        if (e.Key == Key.Space && Keyboard.FocusedElement == CaptureText && !_saving
            && (_spaceTalk || (CaptureText.Text.Length == 0 && _vm.Mic is MicState.Ready or MicState.Recording)))
        {
            e.Handled = true; // hold Space in the empty box to talk; no space is typed
            if (e.IsRepeat || _spaceTalk) return;
            _spaceTalk = true;
            await _vm.PressMicAsync();
            return;
        }

        if (e.Key != Key.Enter || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) return;
        // Enter on a focused button presses that button (Discard must not save). Picking from the Origin menu
        // returns focus to CaptureText so Enter still saves straight away.
        if (Keyboard.FocusedElement is System.Windows.Controls.Button) return;
        e.Handled = true;
        await SaveAsync();
    }

    private async void OnPreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Space || !_spaceTalk) return;
        e.Handled = true;
        _spaceTalk = false;
        await _vm.ReleaseMicAsync();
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
        if (_saving || _vm.IsVoiceBusy) return; // what's being said goes in the box first

        var savedText = CaptureText.Text;
        var origin = SelectedOrigin;
        var metadata = _vm.BuildCaptureMetadata(origin);
        var message = CaptureMessageFactory.Create(savedText, origin, _clock.GetLocalNow());
        if (message is null)
        {
            CaptureText.Focus(); // nothing to add yet
            return;
        }

        // Lock the box while saving: the saved text is exactly what's in it, so nothing can be saved twice
        // (editing part of the saved text mid-save used to leave all of it in the box).
        _saving = true;
        _vm.IsSaving = true;
        _vm.CancelDistillation();
        ShowError(null);
        CaptureText.IsReadOnly = true;
        var failed = false;
        try
        {
            await _sink.SaveAsync(message, origin, metadata, CancellationToken.None);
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
            _vm.IsSaving = false;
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
        _vm.ResetClipboardDistillation();
        CaptureText.Clear();
        _clipboardMode = false;
        OriginButton.Visibility = Visibility.Collapsed;
        Heading.Text = "What needs doing?";
    }

    private void OnDeactivated(object? sender, EventArgs e)
    {
        CancelTalking(); // never keep recording once the owner has moved away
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
