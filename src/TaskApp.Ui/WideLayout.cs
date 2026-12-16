namespace TaskApp.Ui;

/// <summary>
/// Wide mode's layout sizes (docs/ui/WIDE-MODE.md). Task is always wide: <see cref="IsWide"/> is always true, and the
/// window opens at least <see cref="Breakpoint"/> units wide where the monitor allows.
/// </summary>
public sealed class WideLayout : Observable
{
    public const double Breakpoint = 900;
    /// <summary>The left navigation rail shown at and above <see cref="Breakpoint"/>.</summary>
    public const double Sidebar = 220;
    /// <summary>The column below the breakpoint: the 440 px window less its padding.</summary>
    public const double Narrow = 392;
    public const double Column = 560;
    /// <summary>Centered content inside wide Now's raised workspace canvas: the task card (55 %) and Today's plan (45 %) side by side.</summary>
    public const double NowCanvas = 1080;
    public const double TaskPage = 680;
    /// <summary>Triage's card and mail together.</summary>
    public const double Triage = 1000;
    /// <summary>Plan my day's two sides together.</summary>
    public const double Plan = 1032;
    /// <summary>Week's day columns, and Slipped beside Who you owe most.</summary>
    public const double Week = 1240;

    /// <summary>How wide All tasks' list side is in a workspace this wide (window width less the sidebar): 32 %, 280 to 440.</summary>
    public static double ListSide(double workspace) => Math.Clamp(Math.Round(workspace * 0.32), 280, 440);

    public double WindowWidth { get; set; }

    public double TextScale { get; set; } = 1;

    /// <summary>Always true (owner decision 2026-12-16): Task is always wide, whatever the window's width or the text
    /// size, so the sidebar and wide screens are never hidden. A small display's fit may still make the window narrower
    /// than <see cref="Breakpoint"/>; it stays wide.</summary>
    public bool IsWide => true;
}
