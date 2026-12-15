namespace TaskApp.Ui;

/// <summary>
/// Keeps the tray icon there. Windows can refuse an add while Explorer is busy (a sign-in with much starting at once),
/// so a refused add is tried again every <see cref="Every"/>, <see cref="Tries"/> times (about a minute). A later change
/// that fails means the icon is gone: it is added again, with the same tries.
/// </summary>
/// <param name="add">Adds the icon; false when Windows refused.</param>
/// <param name="again">Starts (true) or stops (false) the timer that calls <see cref="Tick"/> every <see cref="Every"/>.</param>
public sealed class TrayIconKeeper(Func<bool> add, Action<bool> again, Action<string>? log = null)
{
    public static readonly TimeSpan Every = TimeSpan.FromSeconds(3);
    public const int Tries = 20;
    private int _left; // tries to go; 0 when not trying

    /// <summary>Adds the icon now, with a fresh set of tries. True when it is there.</summary>
    public bool Add()
    {
        _left = Tries;
        if (Try()) return true;
        log?.Invoke("tray icon: Windows refused it; trying again for a minute");
        return false;
    }

    /// <summary>The timer's tick: one more try.</summary>
    public void Tick()
    {
        if (_left == 0) { again(false); return; }
        _left--;
        if (!Try() && _left == 0) log?.Invoke("tray icon: gave up until the next change to it");
    }

    /// <summary>A change to the icon went through or failed. True when the icon is there (added again if need be).
    /// While tries are running a failure changes nothing: the next try adds the icon as it is by then.</summary>
    public bool Changed(bool ok) => ok || (_left == 0 && Add());

    private bool Try()
    {
        var added = add();
        if (added) _left = 0;
        again(_left > 0);
        return added;
    }
}
