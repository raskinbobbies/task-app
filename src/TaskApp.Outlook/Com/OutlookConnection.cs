using System.Diagnostics;
using System.Runtime.InteropServices;
using TaskApp.Outlook.Mapping;

namespace TaskApp.Outlook.Com;

public sealed class OutlookUnavailableException(OutlookStatus status, string message, Exception? inner = null)
    : Exception(message, inner)
{
    public OutlookStatus Status { get; } = status;
}

/// <summary>
/// Late-bound connection to classic Outlook (no Office PIA). All COM calls run on one dedicated STA thread.
/// Attaches to the running Outlook (Outlook is single-instance, so CreateInstance attaches; the ROT is not used because
/// Outlook may be missing from it, KB 238610); launches it only when <c>launchIfNotRunning</c> is set. Read-only by convention:
/// callers must never modify, move or mark items. Never starts processes itself and never asks for elevation; only
/// <c>launchIfNotRunning</c> lets COM activation start Outlook.
/// </summary>
public sealed class OutlookConnection : IDisposable
{
    private const int OlFolderInbox = 6, OlMail = 43, ProbeItems = 10;
    private const int RpcDisconnected = unchecked((int)0x80010108), RpcServerUnavailable = unchecked((int)0x800706BA),
        RpcCallFailed = unchecked((int)0x800706BE), RpcCallFailedDne = unchecked((int)0x800706BF),
        RpcServerDied = unchecked((int)0x80010007), RpcServerDiedDne = unchecked((int)0x80010012), CoEServerExecFailure = unchecked((int)0x80080005);

    private readonly StaQueue _queue = new();
    private readonly Thread _thread;
    private readonly bool _launchIfNotRunning;
    private readonly object _lifecycleGate = new();
    private readonly OutlookProcessTracker _processes;
    private object? _app;
    private Action<dynamic>? _onAttached;
    private Action? _onDetaching;

    /// <summary>Registers STA-thread lifecycle hooks invoked when Outlook attaches/reconnects and before detaching/disposing.</summary>
    internal void OnConnectionLifecycle(Action<dynamic> onAttached, Action onDetaching)
    {
        lock (_lifecycleGate)
        {
            _onAttached += onAttached;
            _onDetaching += onDetaching;
        }
    }

    public OutlookConnection(bool launchIfNotRunning = false, TimeProvider? clock = null)
    {
        _launchIfNotRunning = launchIfNotRunning;
        Guard = new GuardGate(clock, autoDenyPolicy: AutoDenyPolicy);
        _processes = new OutlookProcessTracker(OutlookProcessIds, clock);
        _thread = new Thread(Loop) { IsBackground = true, Name = "Outlook STA" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
    }

    /// <summary>Object Model Guard state shared by the check and the sources (see <see cref="GuardGate"/>).</summary>
    public GuardGate Guard { get; }

    /// <summary>Default limit for one call on the Outlook thread.</summary>
    public static readonly TimeSpan DefaultCallTimeout = TimeSpan.FromMinutes(2);
    /// <summary>Limit for <see cref="CheckAsync"/>: a security prompt left open must not hang the status.</summary>
    public static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Connects (if needed) and reports whether Outlook can be read. Reads SenderEmailAddress (guarded) on the first
    /// unrestricted Inbox mail, timed against an unguarded Subject read, to find out whether the Object Model Guard is
    /// denying or prompting; a denial is final (never a second prompt). While the guard gate is closed it reports the
    /// guard status without touching guarded members; while a guarded read elsewhere is stalled (a prompt, or Outlook
    /// is just busy: not known yet) it reports <see cref="OutlookStatus.Busy"/> without queueing. Urgent, so it runs
    /// between the items of a long mail read. Gives up after <see cref="CheckTimeout"/>. Throws only
    /// <see cref="OperationCanceledException"/> when <paramref name="cancellationToken"/> fires.
    /// </summary>
    public async Task<(OutlookStatus Status, string Message)> CheckAsync(CancellationToken cancellationToken = default)
    {
        if (Stalled()) return (OutlookStatus.Busy, GuardRules.StalledMessage);
        try { return await InvokeAsync(CheckGuard, cancellationToken, CheckTimeout, urgent: true); }
        catch (OutlookUnavailableException e) { return (e.Status, e.Message); }
        catch (ObjectDisposedException) { return (OutlookStatus.Failed, "The Outlook connection was closed."); }
    }

    private bool Stalled() => Guard.GuardedReadRunning >= GuardRules.PromptThreshold;

    private (OutlookStatus, string) CheckGuard(dynamic app)
    {
        object? ns = null, inbox = null, items = null, item = null;
        try
        {
            ns = app.GetNamespace("MAPI");
            inbox = ((dynamic)ns!).GetDefaultFolder(OlFolderInbox);
            if (!Guard.IsOpen) return (Guard.Status, Guard.Message);
            items = ((dynamic)inbox!).Items;
            var all = (dynamic)items!;
            var n = 0;
            for (item = all.GetFirst(); item is not null && n++ < ProbeItems; item = all.GetNext())
            {
                var mail = (dynamic)item;
                TimeSpan baseline;
                try
                {
                    // Unguarded: skip non-mail, corrupt and rights-protected items (their errors are about the item).
                    if ((int)mail.Class != OlMail || GuardRules.IsRestrictedItem((int)mail.Permission, (string?)mail.MessageClass))
                    { Com.Release(item); item = null; continue; }
                    (_, baseline) = Guard.Time(() => (string?)mail.Subject);
                }
                catch (COMException e) when (!IsDisconnected(e)) { Com.Release(item); item = null; continue; }
                var generation = Guard.Generation;
                var (outcome, _, _, _) = Guard.Measure(() => (string?)mail.SenderEmailAddress, baseline);
                Guard.RecordFirst(outcome, generation); // any denial is final: a quick user Deny looks the same as policy
                return outcome switch
                {
                    GuardOutcome.Allowed => (OutlookStatus.Ready, "Connected to Outlook."),
                    GuardOutcome.Inconclusive or GuardOutcome.OtherError => (OutlookStatus.Ready, "Connected to Outlook (security check inconclusive)."),
                    _ => (Guard.Status, Guard.Message),
                };
            }
            return (OutlookStatus.Ready, "Connected to Outlook (no mail in the Inbox to run the security check on).");
        }
        finally { Com.Release(item); Com.Release(items); Com.Release(inbox); Com.Release(ns); }
    }

    /// <inheritdoc cref="InvokeAsync{T}(Func{dynamic, CancellationToken, T}, CancellationToken, TimeSpan?)"/>
    public Task<T> InvokeAsync<T>(Func<dynamic, T> work, CancellationToken cancellationToken, TimeSpan? timeout = null, bool urgent = false) =>
        InvokeAsync<T>(new Func<dynamic, CancellationToken, T>((app, _) => work(app)), cancellationToken, timeout, urgent);

    /// <summary>
    /// Runs <paramref name="work"/> on the STA thread with the Outlook.Application object. Fails after
    /// <paramref name="timeout"/> (default <see cref="DefaultCallTimeout"/>) or on cancellation even while queued behind
    /// a stuck call; work that timed out or was cancelled before it started never runs. The token given to
    /// <paramref name="work"/> also fires on timeout, so long reads stop (and release their COM objects) between
    /// items. A timeout is reported as <see cref="OutlookStatus.Busy"/>; it never closes the guard gate, because the
    /// stalled read itself is classified when it returns. <paramref name="urgent"/> work is short work that goes
    /// first and also runs between the items of a long read (see <see cref="Yield"/>).
    /// </summary>
    /// <exception cref="OutlookUnavailableException">Outlook is missing, closed, blocked, busy or failed.</exception>
    public Task<T> InvokeAsync<T>(Func<dynamic, CancellationToken, T> work, CancellationToken cancellationToken, TimeSpan? timeout = null, bool urgent = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var limit = timeout ?? DefaultCallTimeout;
        var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.Token.Register(() =>
        {
            if (cancellationToken.IsCancellationRequested) { tcs.TrySetCanceled(cancellationToken); return; }
            tcs.TrySetException(TimedOut(limit));
        });
        linked.CancelAfter(limit);
        var queued = _queue.TryAdd(() =>
        {
            try
            {
                if (tcs.Task.IsCompleted) return; // timed out or cancelled while queued
                tcs.TrySetResult(work(App(), linked.Token));
            }
            catch (Exception e) { tcs.TrySetException(Translate(e)); }
            finally { linked.Dispose(); }
        }, urgent);
        if (!queued)
        {
            linked.Dispose();
            throw new ObjectDisposedException(nameof(OutlookConnection));
        }
        return tcs.Task;
    }

    /// <summary>
    /// STA thread only, for long work between its items: runs the urgent work that is waiting (connection check,
    /// calendar read), so it doesn't time out behind a mail read of several minutes.
    /// </summary>
    public void Yield() => _queue.RunUrgent();

    // An item's FIRST guarded read may be stuck here (a prompt, or Outlook is just slow). Nothing is recorded: when the
    // read returns it is classified by its own time, and counting the timeout too would count one stall twice.
    private OutlookUnavailableException TimedOut(TimeSpan limit) => new(OutlookStatus.Busy,
        Stalled() ? GuardRules.StalledMessage
            : $"Outlook didn't answer within {limit.TotalSeconds:0} seconds. It may be busy or showing a dialog.", new TimeoutException());

    /// <summary>
    /// True only when policy certainly auto-denies, so a denial can be retried later without a prompt. The policy
    /// PromptOOMAddressInformationAccess means 0 = prompt user, 1 = automatically approve, 2 = automatically deny,
    /// 3 = prompt based on antivirus, and applies only with AdminSecurityMode 3 (see
    /// <see cref="GuardRules.IsCertainAutoDeny"/>). Reads HKCU Office 16.0 policy only: Cloud Policy and HKLM aren't
    /// read, which is safe because a missing or unreadable value means "not certain" (no automatic retry).
    /// </summary>
    private static bool AutoDenyPolicy()
    {
        const string key = @"HKEY_CURRENT_USER\Software\Policies\Microsoft\Office\16.0\Outlook\Security";
        return GuardRules.IsCertainAutoDeny(ReadDword(key, "AdminSecurityMode"), ReadDword(key, "PromptOOMAddressInformationAccess"));
    }

    private static int? ReadDword(string key, string name)
    {
        try { return Microsoft.Win32.Registry.GetValue(key, name, null) as int?; }
        catch (Exception e) when (e is System.Security.SecurityException or IOException or UnauthorizedAccessException) { return null; }
    }

    public void Dispose()
    {
        _queue.CompleteAdding();
        _thread.Join(TimeSpan.FromSeconds(5));
    }

    private void Loop()
    {
        _queue.Run();
        ResetApp();
    }

    private object App()
    {
        if (_app is not null && _processes.StillAttached()) return _app;
        // Outlook exited or restarted (another process id), or was never attached: drop the stale proxy and reattach,
        // before the next call hits a dead proxy.
        ResetApp();
        if (CheckBeforeAttach(_launchIfNotRunning) is { } stop)
            throw new OutlookUnavailableException(stop.Status, stop.Message);
        var type = Type.GetTypeFromProgID("Outlook.Application");
        try { _app = Activator.CreateInstance(type!); }
        catch (COMException e) when (e.HResult == CoEServerExecFailure)
        {
            throw new OutlookUnavailableException(OutlookStatus.Failed,
                "Couldn't attach to Outlook. Outlook and this app may be running at different privilege levels (one as administrator).", e);
        }
        if (_app is null) throw new OutlookUnavailableException(OutlookStatus.Failed, "Outlook returned no application object.");
        _processes.Attached();
        Action<dynamic>? onAttached;
        lock (_lifecycleGate) onAttached = _onAttached;
        try { onAttached?.Invoke(_app); }
        catch (Exception e) { Trace.TraceWarning($"Outlook attach hook failed: {e.Message}"); }
        return _app;
    }

    private Exception Translate(Exception e)
    {
        switch (e)
        {
            case OutlookUnavailableException or OperationCanceledException:
                return e;
            case var g when GuardRules.IsGuardError(g):
                // The sources read guarded members only through Guard, so this is a guard refusal outside an item read.
                return new OutlookUnavailableException(OutlookStatus.GuardDenied, Guard.DenialMessage, e);
            case InvalidComObjectException:
            case COMException c when IsDisconnected(c):
                ResetApp(); // Outlook was closed; reconnect next time.
                return new OutlookUnavailableException(OutlookStatus.NotRunning, "Outlook was closed.", e);
            default:
                return new OutlookUnavailableException(OutlookStatus.Failed, $"Reading Outlook failed: {e.Message}", e);
        }
    }

    /// <summary>The "New Outlook" toggle is on (classic then hands over to the new Outlook when started).</summary>
    private static bool NewOutlookSelected() =>
        ReadDword(@"HKEY_CURRENT_USER\Software\Microsoft\Office\16.0\Outlook\Preferences", "UseNewOutlook") is { } v && v != 0;

    /// <summary>
    /// Why Outlook can't be attached to right now, or null when it can: the same answer <c>App()</c> gives before it
    /// attaches (not running, New Outlook, not installed), for callers with no connection yet. Only lists processes
    /// and reads the registry; never starts anything.
    /// </summary>
    public static (OutlookStatus Status, string Message)? CheckBeforeAttach(bool launchIfNotRunning = false) =>
        ConnectionRules.BeforeAttach(Type.GetTypeFromProgID("Outlook.Application") is not null, IsRunning("OUTLOOK"),
            IsRunning("olk"), NewOutlookSelected(), launchIfNotRunning);

    /// <summary>Only lists processes (classic is OUTLOOK.EXE, the new Outlook is olk.exe); never starts one.</summary>
    private static bool IsRunning(string name)
    {
        var processes = Process.GetProcessesByName(name);
        foreach (var p in processes) p.Dispose();
        return processes.Length > 0;
    }

    /// <summary>Classic Outlook's process ids; only lists processes.</summary>
    private static int[] OutlookProcessIds()
    {
        var processes = Process.GetProcessesByName("OUTLOOK");
        try { return Array.ConvertAll(processes, p => p.Id); }
        finally { foreach (var p in processes) p.Dispose(); }
    }

    private void ResetApp()
    {
        Action? onDetaching;
        lock (_lifecycleGate) onDetaching = _onDetaching;
        try { onDetaching?.Invoke(); }
        catch (Exception e) { Trace.TraceWarning($"Outlook detach hook failed: {e.Message}"); }
        Com.Release(_app);
        _app = null;
        _processes.Detached();
    }

    internal static bool IsDisconnected(COMException e) =>
        e.HResult is RpcDisconnected or RpcServerUnavailable or RpcCallFailed or RpcCallFailedDne or RpcServerDied or RpcServerDiedDne;
}

internal static class Com
{
    public static void Release(object? o)
    {
        if (o is null || !Marshal.IsComObject(o)) return;
        try { Marshal.ReleaseComObject(o); }
        catch (InvalidComObjectException) { } // already separated from its COM object
    }

    public static bool IsGuard(COMException e) => GuardRules.IsGuardError(e);

    /// <summary>
    /// Outlook's own answer to a lookup by id, to be judged by its HResult: a COM error, or the ArgumentException .NET
    /// makes of E_INVALIDARG (a malformed or stale id). Not a lost Outlook or a guard refusal. Only for a catch around
    /// the lookup call itself.
    /// </summary>
    public static bool IsLookupError(Exception e) =>
        e is (COMException or ArgumentException) && !IsFatal(e) && !GuardRules.IsGuardError(e);

    /// <summary>
    /// Errors that mean Outlook as a whole can't be read (closed, cancelled), not just one item. Guard errors are not
    /// fatal: guarded reads go through <see cref="GuardGate"/> and fall back to unguarded members.
    /// </summary>
    public static bool IsFatal(Exception e) => e switch
    {
        OperationCanceledException or OutlookUnavailableException or InvalidComObjectException => true,
        COMException c => OutlookConnection.IsDisconnected(c),
        _ => false,
    };

    /// <summary>Reads a MAPI property via PropertyAccessor; null when absent. Guard errors propagate.</summary>
    public static string? Prop(dynamic holder, string tag)
    {
        object? accessor = null;
        try
        {
            accessor = holder.PropertyAccessor;
            return ((dynamic)accessor!).GetProperty(tag) as string;
        }
        catch (COMException e) when (!IsGuard(e)) { return null; }
        finally { Release(accessor); }
    }

    /// <summary>PrimarySmtpAddress of an Exchange user or distribution list AddressEntry; null for non-Exchange entries. Releases the entry.</summary>
    public static string? ExchangeSmtp(object? entry)
    {
        if (entry is null) return null;
        object? user = null;
        try
        {
            user = ((dynamic)entry).GetExchangeUser() ?? ((dynamic)entry).GetExchangeDistributionList();
            return user is null ? null : (string?)((dynamic)user).PrimarySmtpAddress;
        }
        catch (COMException e) when (!IsGuard(e)) { return null; }
        finally { Release(user); Release(entry); }
    }
}
