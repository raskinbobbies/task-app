using TaskApp.Ui.Settings;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace TaskApp.App.Shell;

/// <summary>Registers system-wide hotkeys on a hidden message window (ported from Drop's GlobalHotkey).</summary>
public sealed class GlobalHotkeys : IDisposable
{
    private const int WmHotkey = 0x0312;
    private const uint ModNoRepeat = 0x4000;
    private const int ErrorHotkeyAlreadyRegistered = 1409;
    private readonly HwndSource _source;
    private readonly Dictionary<int, Held> _held = [];
    private bool _suspended;

    private sealed class Held(string text, uint modifiers, uint key, Action onPressed)
    {
        public string Text => text;
        public uint Modifiers => modifiers;
        public uint Key => key;
        public Action OnPressed => onPressed;
        /// <summary>Registered with Windows right now (false while suspended).</summary>
        public bool Live { get; set; }
    }
    private int _nextId = 0x7A01;

    public GlobalHotkeys()
    {
        // HWND_MESSAGE-style hidden window: zero size, WS_POPUP, never shown.
        _source = new HwndSource(new HwndSourceParameters("TaskApp.Hotkeys")
        {
            Width = 0, Height = 0, WindowStyle = unchecked((int)0x80000000),
        });
        _source.AddHook(WndProc);
    }

    /// <summary>Registers <paramref name="hotkey"/> and returns its id (for <see cref="Unregister"/>). Throws if it
    /// can't be parsed or is taken by another app.</summary>
    public int Register(string hotkey, Action onPressed)
    {
        if (!HotkeyGesture.TryParse(hotkey, out var gesture))
            throw new ArgumentException($"'{hotkey}' is not a valid shortcut.", nameof(hotkey));

        var id = _nextId++;
        if (!RegisterHotKey(_source.Handle, id, gesture.Modifiers | ModNoRepeat, gesture.VirtualKey))
        {
            var error = Marshal.GetLastWin32Error();
            throw new Win32Exception(error, Reason(hotkey, error));
        }
        var held = _held[id] = new Held(hotkey, gesture.Modifiers | ModNoRepeat, gesture.VirtualKey, onPressed) { Live = true };
        // Registered to prove it is free, then let go again until Suspended ends.
        if (_suspended)
        {
            UnregisterHotKey(_source.Handle, id);
            held.Live = false;
        }
        return id;
    }

    private static string Reason(string hotkey, int error) => error == ErrorHotkeyAlreadyRegistered
        ? $"{hotkey} is already in use by another app."
        : $"{hotkey} could not be registered (Windows error {error}).";

    /// <summary>A shortcut couldn't be registered again when <see cref="Suspended"/> ended (another app took it
    /// meanwhile): its id, which is no longer valid, and why.</summary>
    public event Action<int, string>? Lost;

    /// <summary>
    /// True while the Settings window records a shortcut: every shortcut is released, so the keys reach the
    /// recorder (Windows otherwise swallows a held shortcut and runs it). Setting it back registers them again.
    /// </summary>
    public bool Suspended
    {
        get => _suspended;
        set
        {
            if (_suspended == value) return;
            _suspended = value;
            foreach (var (id, held) in _held.ToList())
            {
                if (value)
                {
                    if (held.Live) UnregisterHotKey(_source.Handle, id);
                    held.Live = false;
                }
                else if (!held.Live)
                {
                    held.Live = RegisterHotKey(_source.Handle, id, held.Modifiers, held.Key);
                    if (held.Live) continue;
                    var reason = Reason(held.Text, Marshal.GetLastWin32Error());
                    _held.Remove(id);
                    Lost?.Invoke(id, reason);
                }
            }
        }
    }

    /// <summary>Releases a shortcut from <see cref="Register"/>, so another one (or another app) can use it.</summary>
    public void Unregister(int id)
    {
        if (_held.Remove(id, out var held) && held.Live) UnregisterHotKey(_source.Handle, id);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey && _held.TryGetValue(wParam.ToInt32(), out var held))
        {
            handled = true;
            if (!_suspended) held.OnPressed();
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        foreach (var (id, held) in _held) if (held.Live) UnregisterHotKey(_source.Handle, id);
        _held.Clear();
        _source.RemoveHook(WndProc);
        _source.Dispose();
    }

    [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint key);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool UnregisterHotKey(IntPtr hwnd, int id);
}
