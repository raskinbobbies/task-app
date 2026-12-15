namespace TaskApp.Ui.Settings;

/// <summary>A parsed global shortcut such as "Ctrl+Alt+Space", in RegisterHotKey terms.</summary>
public readonly record struct HotkeyGesture(uint Modifiers, uint VirtualKey)
{
    public const uint ModAlt = 0x0001, ModControl = 0x0002, ModShift = 0x0004, ModWin = 0x0008;

    /// <summary>Parses "Ctrl+Alt+Space" style text. Needs at least one modifier and exactly one key.</summary>
    public static bool TryParse(string? text, out HotkeyGesture gesture)
    {
        gesture = default;
        if (string.IsNullOrWhiteSpace(text)) return false;

        var tokens = text.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length < 2) return false;

        uint modifiers = 0;
        foreach (var token in tokens[..^1])
        {
            var flag = token.ToLowerInvariant() switch
            {
                "ctrl" or "control" => ModControl,
                "alt" => ModAlt,
                "shift" => ModShift,
                "win" => ModWin,
                _ => 0u,
            };
            if (flag == 0 || (modifiers & flag) != 0) return false;
            modifiers |= flag;
        }

        var key = KeyCode(tokens[^1]);
        if (key == 0) return false;
        gesture = new HotkeyGesture(modifiers, key);
        return true;
    }

    /// <summary>
    /// Why this combo shouldn't be a global shortcut (it would break typing or a system/editing key), or null.
    /// Needs Ctrl, Alt or Win; Shift alone only with F1–F24.
    /// </summary>
    public string? Problem()
    {
        var isF = VirtualKey is >= 0x70 and <= 0x87;
        if ((Modifiers & (ModControl | ModAlt | ModWin)) == 0 && !isF)
            return "Add Ctrl, Alt or Win (Shift alone would block typing).";
        return Blocked.Contains((Modifiers, VirtualKey)) ? "That combo belongs to Windows or editing. Try another." : null;
    }

    /// <summary>
    /// Why a shortcut read from settings.json shouldn't be registered (it doesn't parse, or <see cref="Problem"/>
    /// refuses it, e.g. a hand-edited "Shift+A"), or null. "" (off) is fine.
    /// </summary>
    public static string? ProblemWithSaved(string text)
    {
        if (text.Length == 0) return null;
        if (!TryParse(text, out var gesture)) return $"{text} isn't a shortcut Task understands.";
        return gesture.Problem() is { } why ? $"{text} can't be a shortcut. {why}" : null;
    }

    /// <summary>Ctrl+Alt with a letter or digit: on many layouts that is AltGr, which types characters (€, @).</summary>
    public bool MayBlockAltGr => (Modifiers & (ModControl | ModAlt)) == (ModControl | ModAlt) && (Modifiers & ModWin) == 0
        && VirtualKey is (>= 'A' and <= 'Z') or (>= '0' and <= '9');

    private static readonly HashSet<(uint, uint)> Blocked =
    [
        .. "CVXZYASPFW".Select(c => (ModControl, (uint)c)),
        (ModAlt, 0x73u), (ModAlt, 0x09u), (ModAlt, 0x20u), (ModControl | ModAlt, 0x2Eu),
        .. "LDERIXAS".Select(c => (ModWin, (uint)c)), (ModWin, 0x09u),
    ];

    /// <summary>
    /// Builds shortcut text such as "Ctrl+Shift+K" from a key press. <paramref name="key"/> is the WPF key name
    /// (Key.ToString(): "K", "D5", "F12", "Space", "Return", "Next"). Null when the key can't be a shortcut key.
    /// </summary>
    public static string? TextFor(bool ctrl, bool alt, bool shift, bool win, string key)
    {
        var name = KeyName(key);
        if (name is null) return null;
        var parts = new List<string>(5);
        if (ctrl) parts.Add("Ctrl");
        if (alt) parts.Add("Alt");
        if (shift) parts.Add("Shift");
        if (win) parts.Add("Win");
        parts.Add(name);
        return string.Join('+', parts);
    }

    /// <summary>True for a key that is only a modifier (the owner is still holding the combo down).</summary>
    public static bool IsModifierKey(string key) => key is "LeftCtrl" or "RightCtrl" or "LeftAlt" or "RightAlt"
        or "LeftShift" or "RightShift" or "LWin" or "RWin" or "System";

    private static string? KeyName(string key)
    {
        if (key.Length == 2 && key[0] == 'D' && char.IsAsciiDigit(key[1])) return key[1..];
        var name = key switch
        {
            "Return" => "Enter",
            "Prior" => "PageUp",
            "Next" => "PageDown",
            _ => key,
        };
        return KeyCode(name) == 0 ? null : name;
    }

    private static uint KeyCode(string key)
    {
        var upper = key.ToUpperInvariant();
        if (upper.Length == 1 && upper[0] is (>= 'A' and <= 'Z') or (>= '0' and <= '9')) return upper[0];
        if (upper.Length is 2 or 3 && upper[0] == 'F' && int.TryParse(upper[1..], out var f) && f is >= 1 and <= 24)
            return (uint)(0x70 + f - 1);
        return upper switch
        {
            "SPACE" => 0x20,
            "ENTER" => 0x0D,
            "TAB" => 0x09,
            "INSERT" => 0x2D,
            "DELETE" => 0x2E,
            "HOME" => 0x24,
            "END" => 0x23,
            "PAGEUP" => 0x21,
            "PAGEDOWN" => 0x22,
            _ => 0,
        };
    }
}
