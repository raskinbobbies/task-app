namespace TaskApp.Ui;

/// <summary>
/// Wide mode's breakpoint (docs/ui/WIDE-MODE.md): the window is wide from 900 units times the Windows text size, by width
/// only. A view asks <see cref="IsWide"/> and hears <see cref="Observable.PropertyChanged"/> when it changes.
/// </summary>
public sealed class WideLayout : Observable
{
    public const double Breakpoint = 900;
    /// <summary>The column below the breakpoint: the 440 px window less its padding.</summary>
    public const double Narrow = 392;
    public const double Column = 560;
    /// <summary>Now's card column and "Up next" beside it, together.</summary>
    public const double NowPair = 1040;
    /// <summary>Between Now's card and "Up next".</summary>
    public const double NowGap = 40;
    public const double TaskPage = 680;
    /// <summary>Triage's card and mail together.</summary>
    public const double Triage = 1000;
    /// <summary>Plan my day's two sides together.</summary>
    public const double Plan = 1032;
    /// <summary>Week's day columns, and Slipped beside Who you owe most.</summary>
    public const double Week = 1240;

    /// <summary>How wide All tasks' list side is in a window this wide: 32 %, 340 to 440.</summary>
    public static double ListSide(double window) => Math.Clamp(Math.Round(window * 0.32), 340, 440);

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
