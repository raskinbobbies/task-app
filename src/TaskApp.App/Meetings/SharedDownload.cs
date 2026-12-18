namespace TaskApp.App.Meetings;

/// <summary>
/// One in-flight download shared by several callers (the quick-capture box and the meeting prompt). Callers join the
/// running download; one caller's cancel only leaves, and the download itself is cancelled when the last waiter has
/// left. The stop source is disposed only once the download task has finished, so no caller ever observes a disposed one.
/// </summary>
internal sealed class SharedDownload<T>(Func<CancellationToken, Task<T>> start, CancellationToken exit)
{
    private readonly object _gate = new();
    private Run? _run;

    private sealed class Run(Task<T> task, CancellationTokenSource stop)
    {
        public Task<T> Task { get; } = task;
        public CancellationTokenSource Stop { get; } = stop;
        public int Waiters;
    }

    /// <summary>True while a download is running (or being cancelled but not finished).</summary>
    public bool IsRunning { get { lock (_gate) return _run is not null; } }

    public async Task<T> RunAsync(CancellationToken cancellationToken)
    {
        Run run;
        Run? created = null;
        lock (_gate)
        {
            if (_run is null)
            {
                var stop = CancellationTokenSource.CreateLinkedTokenSource(exit);
                var token = stop.Token;
                var task = Task.Run(() => start(token), token);
                created = _run = new Run(task, stop);
            }
            run = _run;
            run.Waiters++;
        }
        if (created is not null)
        {
            _ = created.Task.ContinueWith(t =>
            {
                _ = t.Exception; // observe faults if all waiters already left
                lock (_gate) { if (ReferenceEquals(_run, created)) _run = null; }
                created.Stop.Dispose();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        try { return await run.Task.WaitAsync(cancellationToken).ConfigureAwait(false); }
        finally { Leave(run); }
    }

    private void Leave(Run run)
    {
        CancellationTokenSource? toCancel = null;
        lock (_gate)
        {
            if (--run.Waiters > 0 || run.Task.IsCompleted) return;
            // The last waiter is gone and the download is still running: stop it, and let the next caller start afresh.
            if (ReferenceEquals(_run, run)) _run = null;
            toCancel = run.Stop;
        }
        try { toCancel.Cancel(); }
        catch (ObjectDisposedException) { }
    }
}
