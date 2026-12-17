using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Microsoft.Win32;
using ThemeMode = TaskApp.Ui.Settings.ThemeMode;

namespace TaskApp.App.Theme;

/// <summary>
/// Follows Windows: light or dark app mode, high contrast, and the accessibility text size. Theme colors live in
/// <c>Theme/Tokens.xaml</c> as <c>Light.*</c> and <c>Dark.*</c> colors; this publishes the current set as
/// <c>Brush.*</c> and the scaled type sizes and line heights as <c>Font.*</c> and <c>Line.*</c>, which every style uses as a DynamicResource.
/// </summary>
public static class ThemeManager
{
    public static readonly string[] BrushKeys =
        ["Bg", "Card", "Ink", "Muted", "Faint", "Line", "Stroke", "ButtonBg", "ButtonBorder", "SubtleFill", "SubtleFillHover", "SegmentBg", "SegmentActiveBg", "MeetingBg", "MeetingBorder", "MeetingInk", "MeetingAccent", "ControlFill", "Accent", "AccentInk", "AccentSoft", "AccentBorder", "Nudge", "NudgeSoft", "Done", "DoneSoft", "Dropped", "DroppedSoft", "Focus", "Error", "UrgencyHigh", "UrgencyMedium", "CaptionClose", "CaptionCloseInk", "Scrim"];

    /// <summary>Type scale at 100 % Windows text size, in WPF units: (size, line height). Roles in
    /// docs/ui/DESIGN.md: Display = Title and Heading, Title = Subtitle, Label = Small, Numeral = Timer.</summary>
    public static readonly IReadOnlyDictionary<string, (double Size, double Line)> TypeScale =
        new Dictionary<string, (double, double)>
        {
            ["Caption"] = (12, 16),
            ["Small"] = (13, 18),
            ["Label"] = (13, 18),
            ["Body"] = (14, 20),
            ["Subtitle"] = (17, 24),
            ["Heading"] = (22, 28),
            ["Title"] = (22, 28),
            ["Display"] = (22, 28),
            ["Hero"] = (25, 32),
            ["Timer"] = (44, 48),
        };

    private static Application? _app;

    /// <summary>Raised after <see cref="Apply"/> republishes the active brushes and type sizes, so open windows can refresh DWM frames.</summary>
    public static event Action? Applied;

    /// <summary>TASK_THEME (a test seam, see TestSeams): light or dark whatever Windows says; null follows Windows.</summary>
    public static bool? ForceDark { get; set; }

    /// <summary>User's Appearance setting (System / Light / Dark). <see cref="ForceDark"/> wins when set.</summary>
    public static ThemeMode Mode { get; set; } = ThemeMode.System;

    /// <summary>Updates <see cref="Mode"/> and republishes the active brushes.</summary>
    public static void SetMode(ThemeMode mode)
    {
        if (Mode == mode) return;
        Mode = mode;
        Reapply();
    }

    public static void Start(Application app)
    {
        _app = app;
        Apply(app.Resources);
        SystemEvents.UserPreferenceChanged += OnPreferenceChanged;
        SystemParameters.StaticPropertyChanged += OnSystemParameterChanged;
    }

    public static void Stop()
    {
        SystemEvents.UserPreferenceChanged -= OnPreferenceChanged;
        SystemParameters.StaticPropertyChanged -= OnSystemParameterChanged;
    }

    public static void Apply(ResourceDictionary resources)
    {
        var highContrast = SystemParameters.HighContrast;
        var dark = ForceDark ?? Mode switch
        {
            ThemeMode.Dark => true,
            ThemeMode.Light => false,
            _ => AppsUseDarkMode(),
        };
        var prefix = dark ? "Dark." : "Light.";
        foreach (var key in BrushKeys)
        {
            var brush = highContrast ? HighContrastBrush(key) : new SolidColorBrush((Color)resources[prefix + key]);
            brush.Freeze();
            resources["Brush." + key] = brush;
        }

        // Shadows: soft and low in light, deeper in dark so cards still lift off the background; none in high contrast.
        resources["Shadow.Card"] = highContrast ? null : Shadow(blur: 24, depth: 6, opacity: dark ? 0.45 : 0.08);
        resources["Shadow.Popup"] = highContrast ? null : Shadow(blur: 18, depth: 6, opacity: dark ? 0.55 : 0.16);

        var scale = TextScale();
        resources["TextScale"] = scale; // the main window's wide breakpoint grows with it
        foreach (var (key, (size, line)) in TypeScale)
        {
            resources["Font." + key] = Math.Round(size * scale, 1);
            resources["Line." + key] = Math.Round(line * scale, 1);
        }

        Applied?.Invoke();
    }

    private static DropShadowEffect Shadow(double blur, double depth, double opacity)
    {
        var effect = new DropShadowEffect
        {
            BlurRadius = blur, ShadowDepth = depth, Direction = 270, Opacity = opacity, Color = Colors.Black,
            RenderingBias = RenderingBias.Quality,
        };
        effect.Freeze();
        return effect;
    }

    /// <summary>High contrast uses the owner's chosen system colors only.</summary>
    private static SolidColorBrush HighContrastBrush(string key) => new(key switch
    {
        "ControlFill" => Colors.Transparent,
        "Bg" or "Card" or "ButtonBg" or "SubtleFill" or "SubtleFillHover" or "SegmentBg" or "MeetingBg" or "NudgeSoft" or "AccentSoft" or "DoneSoft" or "DroppedSoft" or "Scrim" => SystemColors.WindowColor,
        "Accent" or "AccentBorder" or "Focus" or "CaptionClose" or "SegmentActiveBg" or "MeetingAccent" => SystemColors.HighlightColor,
        "AccentInk" or "CaptionCloseInk" => SystemColors.HighlightTextColor,
        _ => SystemColors.WindowTextColor,
    });

    private static bool AppsUseDarkMode()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int light && light == 0;
        }
        catch (Exception) { return false; }
    }

    /// <summary>Settings › Accessibility › Text size (1.0–2.25). WPF doesn't apply it by itself.</summary>
    private static double TextScale()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Accessibility");
            return key?.GetValue("TextScaleFactor") is int percent ? Math.Clamp(percent, 100, 225) / 100.0 : 1;
        }
        catch (Exception) { return 1; }
    }

    private static void OnPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e) => Reapply();

    private static void OnSystemParameterChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.HighContrast)) Reapply();
    }

    private static void Reapply()
    {
        var app = _app ?? Application.Current;
        app?.Dispatcher.BeginInvoke(() => Apply(app.Resources));
    }
}
