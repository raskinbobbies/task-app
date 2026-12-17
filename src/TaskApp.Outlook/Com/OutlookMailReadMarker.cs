using System.Runtime.InteropServices;
using Microsoft.CSharp.RuntimeBinder;
using TaskApp.Core;
using TaskApp.Outlook.Mapping;

namespace TaskApp.Outlook.Com;

/// <summary>
/// Best-effort marks Outlook mail items as Read (<c>UnRead = false; Save()</c>) on the connection's STA thread when
/// the owner opts into marking mail read on triage/action. Runs at normal (non-urgent) priority with a short timeout,
/// never starts Outlook if closed, and catches lookup errors, <see cref="OutlookUnavailableException"/>, and non-fatal
/// COM errors silently (logging only error types or HRESULTs, never mail content).
/// </summary>
public sealed class OutlookMailReadMarker : IMailReadMarker
{
    /// <summary>Short budget so a busy or dialog-blocked Outlook never holds up background work.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(3);

    private readonly Func<Func<object, CancellationToken, bool>, CancellationToken, TimeSpan, Task<bool>> _run;
    private readonly TimeSpan _timeout;
    private readonly Action<string> _log;

    public OutlookMailReadMarker(OutlookConnection outlook, TimeSpan? timeout = null, Action<string>? log = null)
        : this((work, ct, limit) => outlook.InvokeAsync((app, token) => work((object)app, token), ct, limit, urgent: false), timeout, log)
    {
    }

    /// <summary>For tests: <paramref name="run"/> stands in for the Outlook STA thread.</summary>
    public OutlookMailReadMarker(Func<Func<object, CancellationToken, bool>, CancellationToken, TimeSpan, Task<bool>> run,
        TimeSpan? timeout = null, Action<string>? log = null)
    {
        _run = run;
        _timeout = timeout ?? DefaultTimeout;
        _log = log ?? (_ => { });
    }

    public async Task MarkReadAsync(IReadOnlyList<string> entryIds, CancellationToken cancellationToken = default)
    {
        var ids = MailReadMarker.NormalizeIds(entryIds);
        if (ids.Count == 0) return;

        try
        {
            await _run((app, ct) => MarkAll(app, ids, ct), cancellationToken, _timeout).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { } // timed out: best-effort, stay silent
        catch (OutlookUnavailableException) { } // not running, busy, or timed out: never start Outlook
        catch (COMException e) when (!Com.IsFatal(e))
        {
            Log($"outlook mark read: failed 0x{e.HResult:X8}");
        }
        catch (Exception e)
        {
            Log($"outlook mark read: failed ({e.GetType().Name})");
        }
    }

    /// <summary>STA thread only.</summary>
    private bool MarkAll(dynamic app, IReadOnlyList<string> ids, CancellationToken cancellationToken)
    {
        object? ns = null;
        try
        {
            ns = app.GetNamespace("MAPI");
            if (ns is null) return false;
            foreach (var entryId in ids)
            {
                cancellationToken.ThrowIfCancellationRequested();
                object? item = null;
                try
                {
                    try { item = ((dynamic)ns).GetItemFromID(entryId); }
                    catch (Exception e) when (Com.IsLookupError(e))
                    {
                        Log($"outlook mark read: lookup failed 0x{e.HResult:X8}");
                        continue;
                    }
                    if (item is null) continue;
                    MailReadMarker.MarkIfUnread(new ComReadItem(item));
                }
                catch (COMException e) when (!Com.IsFatal(e) && !Com.IsGuard(e))
                {
                    Log($"outlook mark read: update failed 0x{e.HResult:X8}");
                }
                catch (Exception e) when (e is RuntimeBinderException or MissingMemberException)
                {
                    Log($"outlook mark read: unsupported item ({e.GetType().Name})");
                }
                finally { Com.Release(item); }
            }
            return true;
        }
        catch (COMException e) when (!Com.IsFatal(e) && !Com.IsGuard(e))
        {
            Log($"outlook mark read: namespace failed 0x{e.HResult:X8}");
            return false;
        }
        finally { Com.Release(ns); }
    }

    private sealed class ComReadItem(object item) : IMailReadItem
    {
        private readonly dynamic m = item;
        public bool UnRead
        {
            get => m.UnRead is true;
            set => m.UnRead = value;
        }
        public void Save() => m.Save();
    }

    private void Log(string line)
    {
        try { _log(line); }
        catch (Exception) { } // logging never decides the outcome
    }
}
