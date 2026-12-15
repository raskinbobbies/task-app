using System.Runtime.InteropServices;
using TaskApp.Core;
using TaskApp.Outlook.Mapping;

namespace TaskApp.Outlook.Com;

/// <summary>
/// Shows one mail in an Outlook window (<c>Namespace.GetItemFromID(entryId).Display()</c>, then the inspector's
/// <c>Activate()</c>) on the connection's STA thread. Reads no mail content and changes nothing. <c>GetItemFromID</c>
/// without a store id resolves only in the default store, and an EntryID changes when a mail moves to a PST or archive
/// or is filed in another store: a miss shows up as a COM error. Only the "no such mail" errors (<see cref="ForLookupError"/>) are
/// <see cref="MailOpenResult.NotFound"/>; any other lookup error is <see cref="MailOpenResult.Unavailable"/>, and its
/// HRESULT is written to the app log (no mail data) so a surprising one can be reported and added.
/// Uses the running Outlook only: the connection never starts it (see <see cref="OutlookConnection"/>).
/// Windows keeps a background process from raising its windows, and Outlook is one when the owner clicks in Task, so
/// Task first lets any process take the foreground (it has it at the click), then Outlook raises the window itself.
/// </summary>
public sealed class OutlookMailOpener : IMailOpener
{
    /// <summary>A click must not leave the owner waiting: Outlook busy or on a dialog gives up after this.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    private const int AsfwAny = -1;
    private readonly Func<Func<object, MailOpenResult>, CancellationToken, TimeSpan, Task<MailOpenResult>> _run;
    private readonly Action _allowForeground;
    private readonly TimeSpan _timeout;
    private readonly Action<string> _log; // the app log: HRESULTs and error types only, never mail data

    public OutlookMailOpener(OutlookConnection outlook, TimeSpan? timeout = null, Action<string>? log = null)
        : this((work, ct, limit) => outlook.InvokeAsync(app => work((object)app), ct, limit, urgent: true), AllowForeground, timeout, log)
    {
    }

    /// <summary>For tests: <paramref name="run"/> stands in for the Outlook thread (it gets the work, the token and the limit).</summary>
    public OutlookMailOpener(Func<Func<object, MailOpenResult>, CancellationToken, TimeSpan, Task<MailOpenResult>> run,
        Action? allowForeground = null, TimeSpan? timeout = null, Action<string>? log = null)
    {
        _run = run;
        _allowForeground = allowForeground ?? (() => { });
        _timeout = timeout ?? DefaultTimeout;
        _log = log ?? (_ => { });
    }

    public async Task<MailOpenResult> OpenAsync(string entryId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(entryId)) return MailOpenResult.NotFound;
        try
        {
            try { _allowForeground(); } // now, while the click still gives Task the foreground, not after the queue
            catch (Exception e) when (e is not OperationCanceledException) { } // only a raised window is lost
            // Urgent: runs between the items of a long mail read instead of behind it.
            return await _run(app => Display(app, entryId), cancellationToken, _timeout).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (OutlookUnavailableException e)
        {
            return e.Status == OutlookStatus.NotRunning ? MailOpenResult.NotRunning : MailOpenResult.Unavailable;
        }
        catch (Exception e)
        {
            Log($"outlook open: failed ({e.GetType().Name}) -> {MailOpenResult.Unavailable}");
            return MailOpenResult.Unavailable;
        }
    }

    /// <summary>STA thread only.</summary>
    private MailOpenResult Display(dynamic app, string entryId)
    {
        object? ns = null, item = null, inspector = null;
        try
        {
            ns = app.GetNamespace("MAPI");
            try { item = ((dynamic)ns!).GetItemFromID(entryId); }
            // A lost Outlook (fatal) and a guard refusal go on to the caller; any other COM error is classified.
            catch (Exception e) when (Com.IsLookupError(e))
            {
                var result = ForLookupError(e.HResult);
                Log($"outlook open: lookup failed 0x{e.HResult:X8} -> {result}");
                return result;
            }
            if (item is null) return MailOpenResult.NotFound;
            ((dynamic)item).Display(false); // modeless: returns at once
            try
            {
                inspector = ((dynamic)item).GetInspector;
                ((dynamic)inspector!).Activate();
            }
            catch (COMException e) when (!Com.IsFatal(e)) { } // shown, only not raised: still opened
            return MailOpenResult.Opened;
        }
        finally { Com.Release(inspector); Com.Release(item); Com.Release(ns); }
    }

    private void Log(string line)
    {
        try { _log(line); }
        catch (Exception) { } // logging never decides the outcome
    }

    /// <summary>What a COM error from <c>GetItemFromID</c> means: only "no such mail" errors are NotFound (the hint
    /// says moved or deleted); anything else (a store that is offline, access denied, ...) is just Unavailable.</summary>
    public static MailOpenResult ForLookupError(int hresult) =>
        GoneProof.IsNoSuchMail(hresult) ? MailOpenResult.NotFound : MailOpenResult.Unavailable;

    /// <summary>Lets any process set the foreground window (the click gave Task the right to).</summary>
    private static void AllowForeground()
    {
        try { AllowSetForegroundWindow(AsfwAny); }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
    }

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);
}
