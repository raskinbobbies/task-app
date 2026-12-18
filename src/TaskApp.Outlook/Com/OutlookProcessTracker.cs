namespace TaskApp.Outlook.Com;

/// <summary>
/// Which Outlook process the connection is attached to, so a proxy left over from an Outlook that exited or restarted
/// (a new process id) is dropped before a call hits it. Lists processes at most once per <see cref="CacheFor"/>, not on
/// every call. Used on the connection's STA thread only (not thread-safe).
/// </summary>
internal sealed class OutlookProcessTracker(Func<int[]> listIds, TimeProvider? clock = null)
{
    public static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(2);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private int[]? _running;
    private long _listedAt;
    private int[] _attached = [];

    /// <summary>The ids of the running Outlook processes, listed again when the last list is older than <see cref="CacheFor"/>.</summary>
    public int[] Running()
    {
        var now = _clock.GetTimestamp();
        if (_running is null || _clock.GetElapsedTime(_listedAt, now) >= CacheFor)
        {
            _running = listIds();
            _listedAt = now;
        }
        return _running;
    }

    /// <summary>Just attached: remembers the Outlook processes running now (listed afresh).</summary>
    public void Attached()
    {
        _running = null;
        _attached = Running();
    }

    /// <summary>Detached: forgets the process, and the next check lists afresh.</summary>
    public void Detached()
    {
        _attached = [];
        _running = null;
    }

    /// <summary>
    /// True while a process that ran at attach still runs. False once it exited, or Outlook restarted under another
    /// id. When no id was known at attach, any running Outlook counts (the old check).
    /// </summary>
    public bool StillAttached()
    {
        var running = Running();
        if (_attached.Length == 0) return running.Length > 0;
        foreach (var id in running)
            if (Array.IndexOf(_attached, id) >= 0) return true;
        return false;
    }
}
