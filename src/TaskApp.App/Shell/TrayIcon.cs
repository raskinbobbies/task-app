using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using Microsoft.Win32;
using TaskApp.Ui;
using TaskApp.Ui.Sync;
using DrawingIcon = System.Drawing.Icon;
using WpfContextMenu = System.Windows.Controls.ContextMenu;

namespace TaskApp.App.Shell;

/// <summary>Which mark the tray shows: the plain one, a dot while Task reads mail, two bars while reading is paused.</summary>
public enum TrayState { Normal, Reading, Paused }

/// <summary>
/// The notification-area icon, on <c>Shell_NotifyIcon</c> version 4 directly (WinForms NotifyIcon stays on version 0,
/// which has no keyboard events), with the app's own mark and a WPF menu in the app's theme and type.
/// <list type="bullet">
/// <item>Click, Enter or Space on the icon opens the app (NIN_SELECT / NIN_KEYSELECT).</item>
/// <item>Right-click, Shift+F10 or the Menu key opens the menu at the icon (WM_CONTEXTMENU); Esc returns focus to the
/// notification area.</item>
/// <item>The mark follows the taskbar theme (a light glyph on a dark taskbar, a dark one on a light taskbar) and is
/// reloaded at the small-icon size for the taskbar's DPI when the DPI or display changes.</item>
/// <item>The icon comes back when Explorer restarts (TaskbarCreated), and an add or change Windows refuses is tried
/// again (<see cref="TrayIconKeeper"/>).</item>
/// <item>Balloons: a warning, or a gentle one (no icon, no sound) whose click runs an action
/// (NIN_BALLOONUSERCLICK). One at a time: a second waits until the first is gone.</item>
/// </list>
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private const int CallbackMessage = WM_APP + 1;
    private const int IconId = 1;
    private static readonly int TaskbarCreated = RegisterWindowMessage("TaskbarCreated");

    private readonly HwndSource _window;
    private readonly IntPtr _hwnd;
    private Action? _balloonClicked;
    private readonly TrayNoticeQueue _notices = new();
    private long _balloonShownAt;
    // Windows doesn't always say a balloon went away (quiet hours, focus assist): move on anyway once the time
    // Windows shows notifications for has passed (see BalloonWait).
    private readonly System.Windows.Threading.DispatcherTimer _balloonTimeout = new();
    private readonly System.Windows.Threading.DispatcherTimer _addAgain = new() { Interval = TrayIconKeeper.Every };
    private readonly TrayIconKeeper _keeper;
    private long _lastSelect;
    private readonly WpfContextMenu _menu;
    private readonly Action _open;
    private MenuItem? _meetingActions;
    private readonly MenuItem _addTask;
    private Window? _menuOwner;
    private DrawingIcon? _mark;
    private string _tip = "Task";
    private TrayState _state;
    private string? _triageBadge;
    private List<MenuItem> _whileReading = [];
    private MenuItem? _resume;
    private bool _sawRightClick, _menuFromKeyboard, _itemChosen, _disposed;

    public TrayIcon(Action open, Action quickCapture, Action screenCapture, Action endOfDay, Action settings, Action quit)
    {
        _open = open;
        _menu = new WpfContextMenu { Placement = PlacementMode.AbsolutePoint };
        foreach (var item in FixedItems(Item, open, quickCapture, screenCapture, endOfDay, settings, quit)) _menu.Items.Add(item);
        _addTask = _menu.Items.OfType<MenuItem>().ElementAt(1);
        _menu.Closed += (_, _) =>
        {
            _menuOwner?.Hide();
            if (_menuFromKeyboard && !_itemChosen) Notify(NIM_SETFOCUS, 0);
        };

        // A hidden top-level window (not message-only, which would miss the TaskbarCreated broadcast).
        _window = new HwndSource(new HwndSourceParameters("Task tray")
        {
            WindowStyle = 0, ExtendedWindowStyle = WS_EX_TOOLWINDOW, Width = 0, Height = 0,
        });
        _window.AddHook(WndProc);
        _hwnd = _window.Handle;
        _balloonTimeout.Tick += (_, _) => NextBalloon();

        _keeper = new TrayIconKeeper(TryAdd, again => _addAgain.IsEnabled = again, AppLog.Write);
        _addAgain.Tick += (_, _) => _keeper.Tick();

        _mark = LoadMark();
        _keeper.Add();
        SystemEvents.UserPreferenceChanged += OnPreferenceChanged;
        SystemEvents.DisplaySettingsChanged += OnDisplayChanged;
    }

    /// <summary>A tray icon for one message only (a launch that is about to exit): its menu is a single disabled
    /// line, so it offers nothing that wouldn't work.</summary>
    public static TrayIcon MessageOnly(string menuText)
    {
        var tray = new TrayIcon(() => { }, () => { }, () => { }, () => { }, () => { }, () => { });
        tray._menu.Items.Clear();
        var item = new MenuItem { Header = menuText, IsEnabled = false };
        System.Windows.Automation.AutomationProperties.SetAutomationId(item, "Tray.StillClosing");
        tray._menu.Items.Add(item);
        return tray;
    }

    /// <summary>The entries the menu always has, top to bottom. Static, so tests can read the names without putting an icon
    /// in the notification area.</summary>
    internal static Control[] FixedItems(Func<string, string, Action, MenuItem> item, Action open, Action quickCapture,
        Action screenCapture, Action endOfDay, Action settings, Action quit) =>
    [
        item("Open", "Open", open),
        item("QuickCapture", "Add a task", quickCapture), // the header menu's name for it; the id is the UI tests'
        item("CaptureScreenRegion", "Capture screen region", screenCapture),
        item("EndOfDay", "End of day", endOfDay),
        item("Settings", "Settings", settings),
        new Separator(),
        item("Quit", "Quit", quit),
    ];

    /// <summary>The quick-capture shortcut beside "Add a task", as in the header menu; "" while none is registered.</summary>
    public void SetCaptureHint(string hotkey) => _addTask.InputGestureText = hotkey;

    private MenuItem Item(string id, string header, Action action)
    {
        var item = new MenuItem { Header = header };
        // The UI tests find items by this id, so a new label doesn't break them.
        System.Windows.Automation.AutomationProperties.SetAutomationId(item, "Tray." + id);
        // The menu closes (Closed) before Click runs, so note the choice as it is made.
        item.PreviewMouseUp += (_, _) => _itemChosen = true;
        item.PreviewKeyDown += (_, e) => { if (e.Key is System.Windows.Input.Key.Enter or System.Windows.Input.Key.Space) _itemChosen = true; };
        item.Click += (_, _) => action();
        return item;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == CallbackMessage)
        {
            // Version 4: LOWORD(lParam) is the event; wParam holds the anchor point (screen pixels) for menus.
            switch ((int)(lParam.ToInt64() & 0xFFFF))
            {
                case NIN_SELECT:
                case NIN_KEYSELECT:
                    // Enter can arrive as two NIN_KEYSELECTs (and a click as NIN_SELECT after one): act once.
                    var now = Environment.TickCount64;
                    if (now - _lastSelect > 500) _open();
                    _lastSelect = now;
                    break;
                case NIN_BALLOONUSERCLICK:
                    var clicked = _balloonClicked;
                    _balloonClicked = null;
                    clicked?.Invoke();
                    BalloonGone();
                    break;
                case NIN_BALLOONHIDE:
                case NIN_BALLOONTIMEOUT:
                    BalloonGone();
                    break;
                case WM_RBUTTONUP:
                    _sawRightClick = true;
                    break;
                case WM_CONTEXTMENU:
                    var anchor = wParam.ToInt64();
                    ShowMenu((short)(anchor & 0xFFFF), (short)((anchor >> 16) & 0xFFFF), fromKeyboard: !_sawRightClick);
                    _sawRightClick = false;
                    break;
            }
            handled = true;
        }
        else if (msg == TaskbarCreated)
        {
            _keeper.Add();  // Explorer restarted (or the taskbar was rebuilt after a DPI change).
        }
        else if (msg is WM_DPICHANGED or WM_DISPLAYCHANGE)
        {
            RefreshMark();
        }
        return IntPtr.Zero;
    }

    /// <summary>A menu opened from the tray only closes on a click elsewhere if one of our windows is in the
    /// foreground, so it opens from a tiny invisible owner window brought to the front first.</summary>
    private void ShowMenu(int x, int y, bool fromKeyboard)
    {
        _menuOwner ??= new Window
        {
            WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = true, ResizeMode = ResizeMode.NoResize,
            Width = 1, Height = 1, Left = -32000, Top = -32000, Opacity = 0, AllowsTransparency = true, Title = "Task menu",
        };
        _menuOwner.Show();
        // On the anchor's monitor, so the pixel-to-unit scale below is that monitor's (parked off-screen it took
        // the scale of whichever monitor was nearest, and the menu opened away from the icon on mixed-scale setups).
        SetWindowPos(new WindowInteropHelper(_menuOwner).Handle, IntPtr.Zero, x, y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
        _menuOwner.Activate();
        SetForegroundWindow(new WindowInteropHelper(_menuOwner).Handle);

        // The anchor is in screen pixels; the menu is placed in device-independent units.
        var toDip = PresentationSource.FromVisual(_menuOwner)?.CompositionTarget?.TransformFromDevice ?? System.Windows.Media.Matrix.Identity;
        var at = toDip.Transform(new Point(x, y));
        _menuFromKeyboard = fromKeyboard;
        _itemChosen = false;
        _menu.PlacementTarget = _menuOwner;
        _menu.HorizontalOffset = at.X;
        _menu.VerticalOffset = at.Y;
        _menu.IsOpen = true;
        if (fromKeyboard && _menu.Items.OfType<MenuItem>().FirstOrDefault(i => i.Visibility == Visibility.Visible) is { } first)
            _menu.Dispatcher.BeginInvoke(() => first.Focus(), System.Windows.Threading.DispatcherPriority.Input);
    }

    /// <summary>
    /// "Meeting actions…" at the top of the menu while the meeting-end prompt is up (it never takes focus by itself,
    /// so this is a keyboard and screen-reader way to it). Null hides the entry.
    /// </summary>
    public void SetMeetingActions(Action? open)
    {
        if (open is null)
        {
            if (_meetingActions is not null) _meetingActions.Visibility = Visibility.Collapsed;
            return;
        }
        if (_meetingActions is null)
        {
            _meetingActions = Item("MeetingActions", "Meeting actions…", () => _meetingOpen?.Invoke());
            _menu.Items.Insert(0, _meetingActions);
        }
        _meetingOpen = open;
        _meetingActions.Visibility = Visibility.Visible;
    }

    private Action? _meetingOpen;

    /// <summary>
    /// "Check mail now", the three "Pause reading mail" lengths and "Resume reading mail" (shown only while paused),
    /// between Settings and Quit. The menu has no sub-menus, so each length is an item.
    /// </summary>
    public void UseReadingMenu(Action checkNow, Action<PauseLength> pause, Action resume)
    {
        var at = _menu.Items.IndexOf(_menu.Items.OfType<Separator>().Last());
        _whileReading =
        [
            Item("CheckMailNow", "Check mail now", checkNow),
            Item("PauseReadingHour", "Pause reading mail for 1 hour", () => pause(PauseLength.OneHour)),
            Item("PauseReadingTomorrow", "Pause reading mail until tomorrow", () => pause(PauseLength.UntilTomorrow)),
            Item("PauseReadingUntilResumed", "Pause reading mail until I resume", () => pause(PauseLength.UntilResumed)),
        ];
        _resume = Item("ResumeReading", "Resume reading mail", resume);
        _resume.Visibility = Visibility.Collapsed;
        _menu.Items.Insert(at, new Separator());
        foreach (var item in _whileReading.Append(_resume)) _menu.Items.Insert(++at, item);
    }

    /// <summary>The resume item's text ("Resume reading mail (paused until 14:00)").</summary>
    public void SetResumeText(string text)
    {
        if (_resume is not null) _resume.Header = text;
    }

    /// <summary>The icon's mark and the reading items follow the state: paused swaps the pause choices for "Resume".</summary>
    public void SetState(TrayState state)
    {
        if (_disposed || state == _state) return;
        _state = state;
        var paused = state == TrayState.Paused;
        foreach (var item in _whileReading) item.Visibility = paused ? Visibility.Collapsed : Visibility.Visible;
        if (_resume is not null) _resume.Visibility = paused ? Visibility.Visible : Visibility.Collapsed;
        RefreshMark();
    }

    /// <summary>Shows a compact triage count badge ("1"–"9", "9+") on the tray icon, or restores the clean mark at 0.</summary>
    public void SetTriageCount(int count)
    {
        if (_disposed) return;
        var badge = TriageBadge.FormatCount(count);
        if (badge == _triageBadge) return;
        _triageBadge = badge;
        RefreshMark();
    }

    /// <summary>Tooltip: the current Now task (and the time left while a focus runs), so a hover answers
    /// "what was I doing?". Built by <see cref="TaskApp.Ui.TrayText"/>.</summary>
    public void SetTooltip(string text)
    {
        if (_disposed || text == _tip) return;
        _tip = text;
        _keeper.Changed(Notify(NIM_MODIFY, NIF_TIP | NIF_SHOWTIP));
    }

    public void ShowWarning(string title, string text) => Show(new TrayNotice(title, text, Warning: true));

    /// <summary>A quiet balloon (no icon, no sound, never takes focus); clicking it runs <paramref name="clicked"/>.</summary>
    public void ShowGentle(string title, string text, Action? clicked = null) =>
        Show(new TrayNotice(title, text, Warning: false, clicked));

    /// <summary>Shows the balloon now, or after the one that is up (UI thread).</summary>
    public void Show(TrayNotice notice)
    {
        if (!_disposed && _notices.Add(notice) is { } now) Balloon(now);
    }

    /// <summary>Windows says the balloon is gone. A click can be followed by a timeout for the same balloon, so an
    /// event right after the next one went up is ignored.</summary>
    private void BalloonGone()
    {
        if (Environment.TickCount64 - _balloonShownAt > 1000) NextBalloon();
    }

    private void NextBalloon()
    {
        _balloonTimeout.Stop();
        _balloonClicked = null;
        if (!_disposed && _notices.Next() is { } next) Balloon(next);
    }

    private void Balloon(TrayNotice notice)
    {
        _balloonClicked = notice.Clicked;
        _balloonShownAt = Environment.TickCount64;
        var data = Data(NIF_INFO);
        data.szInfoTitle = Clip(notice.Title, 63);
        data.szInfo = Clip(notice.Text, 255);
        data.dwInfoFlags = notice.Warning ? NIIF_WARNING : NIIF_NONE | NIIF_NOSOUND;
        // No icon to hang it on: the icon is added again first, and the balloon gets its one more try.
        if (!Shell_NotifyIcon(NIM_MODIFY, ref data) && _keeper.Changed(false)) Shell_NotifyIcon(NIM_MODIFY, ref data);
        _balloonTimeout.Stop();
        _balloonTimeout.Interval = BalloonWait();
        _balloonTimeout.Start();
    }

    /// <summary>How long to wait for Windows to say the balloon is gone: the owner's "show notifications for"
    /// setting (5 s to 5 min) plus a margin, so a waiting balloon never replaces one that is still up.</summary>
    private static TimeSpan BalloonWait()
    {
        var seconds = SystemParametersInfo(SPI_GETMESSAGEDURATION, 0, out var shown, 0) && shown > 0 ? shown : 5;
        return TimeSpan.FromSeconds(Math.Clamp(seconds, 5, 300) + 5);
    }

    /// <summary>False when Windows refused it (Explorer is busy or not up yet). Deletes first: a refused add can still
    /// have put the icon there, and a second add would then fail every time.</summary>
    private bool TryAdd()
    {
        if (_disposed) return true;
        Notify(NIM_DELETE, 0);
        if (!Notify(NIM_ADD, NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP)) return false;
        var data = Data(0);
        data.uVersionOrTimeout = NOTIFYICON_VERSION_4;
        return Shell_NotifyIcon(NIM_SETVERSION, ref data);
    }

    private void OnPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e) => RefreshMark();

    private void OnDisplayChanged(object? sender, EventArgs e) => RefreshMark();

    /// <summary>Reloads the mark for the taskbar theme and DPI (cheap; called on any related change).</summary>
    private void RefreshMark()
    {
        if (_disposed) return;
        var old = _mark;
        _mark = LoadMark();
        _keeper.Changed(Notify(NIM_MODIFY, NIF_ICON));
        old?.Dispose();
    }

    private bool Notify(int message, int flags)
    {
        var data = Data(flags);
        return Shell_NotifyIcon(message, ref data);
    }

    private NOTIFYICONDATA Data(int flags) => new()
    {
        cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
        hWnd = _hwnd,
        uID = IconId,
        uFlags = flags,
        uCallbackMessage = CallbackMessage,
        hIcon = _mark?.Handle ?? IntPtr.Zero,
        szTip = Clip(_tip, 127),
        szInfo = string.Empty,
        szInfoTitle = string.Empty,
    };

    private static string Clip(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";

    /// <summary>The tray mark for the taskbar's theme (SystemUsesLightTheme, not the apps setting), at the
    /// small-icon size for the DPI of the primary monitor, where the notification area is.</summary>
    private DrawingIcon LoadMark()
    {
        var suffix = _state switch { TrayState.Reading => "-Reading", TrayState.Paused => "-Paused", _ => "" };
        var name = (TaskbarIsLight() ? "Tray-Dark" : "Tray-Light") + suffix + ".ico";
        var resource = System.Windows.Application.GetResourceStream(new Uri($"pack://application:,,,/Assets/Icons/{name}"));
        using var stream = resource!.Stream;
        var size = SmallIconSize();
        var baseIcon = new DrawingIcon(stream, size, size);
        if (_triageBadge is not { } label) return baseIcon;
        using (baseIcon) return TriageBadge.CreateTrayIcon(baseIcon, label);
    }

    private static int SmallIconSize()
    {
        try
        {
            var monitor = MonitorFromPoint(new POINT(), MONITOR_DEFAULTTOPRIMARY);
            if (GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, out var dpi, out _) == 0)
                return GetSystemMetricsForDpi(SM_CXSMICON, dpi);
        }
        catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException) { }
        return GetSystemMetrics(SM_CXSMICON);
    }

    private static bool TaskbarIsLight()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("SystemUsesLightTheme") is int light && light == 1;
        }
        catch (Exception) { return false; }
    }

    /// <summary>Removes the icon first (safe from any thread, so a fatal-error handler leaves no ghost icon), then
    /// closes the menu and window on the UI thread.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Notify(NIM_DELETE, 0);
        SystemEvents.UserPreferenceChanged -= OnPreferenceChanged;
        SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
        if (_window.Dispatcher.CheckAccess()) CloseUi();
        else _window.Dispatcher.BeginInvoke(CloseUi);
    }

    private void CloseUi()
    {
        _balloonTimeout.Stop();
        _addAgain.Stop();
        _menu.IsOpen = false;
        _menuOwner?.Close();
        _window.RemoveHook(WndProc);
        _window.Dispose();
        _mark?.Dispose();
    }

    private const int WM_APP = 0x8000, WM_USER = 0x0400;
    private const int WM_CONTEXTMENU = 0x007B, WM_RBUTTONUP = 0x0205, WM_DISPLAYCHANGE = 0x007E, WM_DPICHANGED = 0x02E0;
    private const int NIN_SELECT = WM_USER, NIN_KEYSELECT = WM_USER + 1, NIN_BALLOONUSERCLICK = WM_USER + 5;
    private const int NIN_BALLOONHIDE = WM_USER + 3, NIN_BALLOONTIMEOUT = WM_USER + 4;
    private const uint SPI_GETMESSAGEDURATION = 0x2016;
    private const uint SWP_NOSIZE = 0x0001, SWP_NOZORDER = 0x0004, SWP_NOACTIVATE = 0x0010;
    private const int NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2, NIM_SETFOCUS = 3, NIM_SETVERSION = 4;
    private const int NIF_MESSAGE = 0x01, NIF_ICON = 0x02, NIF_TIP = 0x04, NIF_INFO = 0x10, NIF_SHOWTIP = 0x80;
    private const int NIIF_NONE = 0x00, NIIF_WARNING = 0x02, NIIF_NOSOUND = 0x10, NOTIFYICON_VERSION_4 = 4;
    private const int WS_EX_TOOLWINDOW = 0x80, SM_CXSMICON = 49, MONITOR_DEFAULTTOPRIMARY = 1, MDT_EFFECTIVE_DPI = 0;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public int uID;
        public int uFlags;
        public int uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public int dwState;
        public int dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public int uVersionOrTimeout;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public int dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIcon(int message, ref NOTIFYICONDATA data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegisterWindowMessage(string name);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfo(uint action, uint param, out uint value, uint flags);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT point, int flags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int index, uint dpi);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);
}
