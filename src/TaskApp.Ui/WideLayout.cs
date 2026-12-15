namespace TaskApp.Ui;

/// <summary>
/// Wide mode's breakpoint (docs/ui/WIDE-MODE.md): the window is wide from 900 units times the Windows text size, by width
/// only. A view asks <see cref="IsWide"/> and hears <see cref="Observable.PropertyChanged"/> when it changes.
/// </summary>
public sealed class WideLayout : Observable
{
    public const double Breakpoint = 900;
    /// <summary>The left navigation rail shown at and above <see cref="Breakpoint"/>.</summary>
    public const double Sidebar = 220;
    /// <summary>The column below the breakpoint: the 440 px window less its padding.</summary>
    public const double Narrow = 392;
    public const double Column = 560;
    /// <summary>Centered content column inside wide Now's raised workspace canvas.</summary>
    public const double NowCanvas = 680;
    public const double TaskPage = 680;
    /// <summary>Triage's card and mail together.</summary>
    public const double Triage = 1000;
    /// <summary>Plan my day's two sides together.</summary>
    public const double Plan = 1032;
    /// <summary>Week's day columns, and Slipped beside Who you owe most.</summary>
    public const double Week = 1240;

    /// <summary>How wide All tasks' list side is in a workspace this wide (window width less the sidebar): 32 %, 280 to 440.</summary>
    public static double ListSide(double workspace) => Math.Clamp(Math.Round(workspace * 0.32), 280, 440);

    private double _width, _textScale = 1;
    private bool _isWide;

    public double WindowWidth
    {
        get => _width;
        set { _width = value; Update(); }
    }

    public double TextScale
    {
        get => _textScale;
        set { _textScale = value; Update(); }
    }

    public bool IsWide => _isWide;

    private void Update() => Set(ref _isWide, _width >= Breakpoint * _textScale, nameof(IsWide));
}
