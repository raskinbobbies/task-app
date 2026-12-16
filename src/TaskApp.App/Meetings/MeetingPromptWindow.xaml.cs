using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using TaskApp.App.Shell;
using TaskApp.App.Controls;
using TaskApp.Ui.Meetings;

namespace TaskApp.App.Meetings;

/// <summary>
/// "Any actions from &lt;subject&gt;?" in the corner of the tray monitor's work area next to the tray. Shown without taking
/// focus; <see cref="ActivateForTyping"/> (tray menu or the quick-capture shortcut) brings it forward. Enter adds,
/// Esc cancels a recording, then is Nothing. Push-to-talk: hold the mic button, or hold Space while the box is empty;
/// it stops on release, or when the window or the control loses focus (Alt+Tab, a click elsewhere). Hides by itself
/// after <see cref="AutoHideAfter"/> unless the owner is using it.
/// </summary>
public partial class MeetingPromptWindow : Window, IMeetingPromptHost
{
    public static readonly TimeSpan AutoHideAfter = TimeSpan.FromMinutes(15);
    private readonly MeetingPromptViewModel _vm;
    private readonly DispatcherTimer _autoHide = new() { Interval = AutoHideAfter };
    private readonly DispatcherTimer _elapsed = new() { Interval = TimeSpan.FromSeconds(1) };
    private bool _spaceTalk;

    public MeetingPromptWindow(MeetingPromptViewModel vm)
    {
        _vm = vm;
        DataContext = vm;
        InitializeComponent();
        // The same keycap hints as the quick-capture and screen-capture boxes.
        ScreenCapture.ScreenCaptureStyles.Apply(this);
        HintsHost.Child = ScreenCapture.ScreenCaptureStyles.Hints(("Enter", "add"), ("Shift+Enter", "new line"), ("Esc", "dismiss"));
        _autoHide.Tick += OnAutoHide;
        _elapsed.Tick += (_, _) => _vm.RefreshElapsed();
        vm.Closed += () =>
        {
            _autoHide.Stop();
            _spaceTalk = false;
            Hide();
            Dispatcher.BeginInvoke(() => PromptClosed?.Invoke());
        };
        vm.PropertyChanged += OnVmChanged;
        SizeChanged += (_, _) => PlaceNearTray();
    }

    /// <summary>Raised on the UI dispatcher right after the prompt hides so a queued meeting can open immediately.</summary>
    public event Action? PromptClosed;

    /// <summary>Set by the app on quit so closing really closes instead of hiding.</summary>
    public bool AllowClose { get; set; }

    /// <summary>False when a prompt is already open: it is kept, and the watcher shows this one once it closes.</summary>
    public async Task<bool> ShowForAsync(MeetingEnded meeting)
    {
        if (!await _vm.ShowAsync(meeting)) return false;
        if (!IsVisible)
        {
            // Placed while still hidden, so it never shows on the monitor it was on last. The first time it has no
            // height yet (no layout before it shows); the SizeChanged on showing places it again, on that monitor.
            new WindowInteropHelper(this).EnsureHandle();
            PlaceNearTray();
            Show();
        }
        PlaceNearTray();
        _autoHide.Stop();
        _autoHide.Start();
        return true;
    }

    /// <summary>Tray "Meeting actions…" or the quick-capture shortcut while the prompt is up: take focus, caret in
    /// the box.</summary>
    public void ActivateForTyping()
    {
        if (!IsVisible) return;
        Activate();
        ActionsText.Focus();
        ActionsText.CaretIndex = ActionsText.Text.Length;
    }

    /// <summary>The recorder stopped by itself (time limit or device lost); called on the UI thread.</summary>
    public void OnRecordingStopped() => _ = _vm.ReleaseMicAsync();

    // The tray's monitor in its own scale, not SystemParameters.WorkArea (the primary monitor at the start-up scale).
    private void PlaceNearTray() => ScreenPlacement.PlaceNearTray(this);

    internal TimeSpan AutoHideInterval => _autoHide.Interval;

    private void OnAutoHide(object? sender, EventArgs e) => TryAutoHide();

    internal void TryAutoHide()
    {
        if (_vm.IsBusy || IsKeyboardFocusWithin) return; // try again after another interval
        _autoHide.Stop();
        _vm.Dismiss();
    }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MeetingPromptViewModel.Mic):
                if (_vm.Mic == MicState.Recording) _elapsed.Start(); else _elapsed.Stop();
                if (_vm.Mic != MicState.Recording) _spaceTalk = false;
                LiveRegion.Raise(MicHintText); // state changes only; per-percent download updates stay quiet
                if (_vm.Mic == MicState.Ready && IsActive) { ActionsText.Focus(); ActionsText.CaretIndex = ActionsText.Text.Length; }
                break;
            case nameof(MeetingPromptViewModel.Error) when _vm.HasError:
                LiveRegion.Raise(ErrorText);
                break;
        }
    }

    // U1: never keep recording once the owner has moved away (Alt+Tab, click elsewhere, Tab off the control).
    private void OnDeactivated(object? sender, EventArgs e) => StopTalking();

    private void OnTalkFocusLost(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (ReferenceEquals(sender, ActionsText) && !_spaceTalk) return;
        StopTalking();
    }

    private void StopTalking()
    {
        _spaceTalk = false;
        if (MicButton.IsMouseCaptured) MicButton.ReleaseMouseCapture(); // its LostMouseCapture releases too
        _ = _vm.ReleaseMicAsync();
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

    private async void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { e.Handled = true; _spaceTalk = false; _vm.Escape(); return; }
        if (Keyboard.FocusedElement != ActionsText) return;
        if (e.Key == Key.Space && (_spaceTalk || ActionsText.Text.Length == 0))
        {
            e.Handled = true; // hold Space in the empty box to talk; no space is typed
            if (e.IsRepeat || _spaceTalk) return;
            _spaceTalk = true;
            await _vm.PressMicAsync();
            return;
        }
        if (e.Key == Key.Enter && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            e.Handled = true;
            await _vm.AddAsync();
        }
    }

    private async void OnPreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Space || !_spaceTalk) return;
        e.Handled = true;
        _spaceTalk = false;
        await _vm.ReleaseMicAsync();
    }

    private async void OnAdd(object sender, RoutedEventArgs e) => await _vm.AddAsync();

    private void OnNothing(object sender, RoutedEventArgs e) => _vm.Dismiss();

    private void OnCancelDownload(object sender, RoutedEventArgs e) => _vm.CancelDownload();

    private async void OnRetryDownload(object sender, RoutedEventArgs e) => await _vm.DownloadModelAsync();

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (AllowClose) return;
        e.Cancel = true;
        _vm.Dismiss();
    }
}
