using System.Runtime.InteropServices;
using Microsoft.CSharp.RuntimeBinder;
using TaskApp.Core;
using TaskApp.Outlook.Mapping;

namespace TaskApp.Outlook.Com;

/// <summary>
/// Best-effort marks Outlook mail items as Read (<c>UnRead = false; Save()</c>) on the connection's STA thread when
/// the owner opts into marking mail read on triage/action. Uses urgent batches for explicit actions,
/// never starts Outlook if closed, and catches lookup errors, <see cref="OutlookUnavailableException"/>, and non-fatal
/// COM errors silently (logging only error types or HRESULTs, never mail content).
/// </summary>
public sealed class OutlookMailReadMarker : IMailReadMarker
{
    /// <summary>Short budget so a busy or dialog-blocked Outlook never holds up background work.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(3);

    private readonly Func<Func<object, CancellationToken, bool>, CancellationToken, TimeSpan, bool, Task<bool>> _run;
    private readonly TimeSpan _timeout;
    private readonly Action<string> _log;

    public OutlookMailReadMarker(OutlookConnection outlook, TimeSpan? timeout = null, Action<string>? log = null)
        : this((work, ct, limit, urgent) => outlook.InvokeAsync((app, token) => work((object)app, token), ct, limit, urgent: urgent), timeout, log)
    {
    }

    public OutlookMailReadMarker(Func<Func<object, CancellationToken, bool>, CancellationToken, TimeSpan, bool, Task<bool>> run,
        TimeSpan? timeout = null, Action<string>? log = null)
    {
        _run = run;
        _timeout = timeout ?? DefaultTimeout;
        _log = log ?? (_ => { });
    }

    /// <summary>For tests: <paramref name="run"/> stands in for the Outlook STA thread.</summary>
    public OutlookMailReadMarker(Func<Func<object, CancellationToken, bool>, CancellationToken, TimeSpan, Task<bool>> run,
        TimeSpan? timeout = null, Action<string>? log = null)
        : this((work, ct, limit, _) => run(work, ct, limit), timeout, log)
    {
    }

    public async Task MarkReadAsync(IReadOnlyList<string> entryIds, CancellationToken cancellationToken = default)
    {
        var ids = MailReadMarker.NormalizeIds(entryIds);
        if (ids.Count == 0) return;

        try
        {
            await _run((app, ct) => MarkAll(app, ids, ct), cancellationToken, _timeout, false).ConfigureAwait(false);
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

    public Task<MailReadResult> MarkReadWithResultAsync(IReadOnlyList<string> entryIds, CancellationToken cancellationToken = default)
        => ChangeAsync(entryIds, false, cancellationToken);

    public Task<MailReadResult> MarkUnreadAsync(IReadOnlyList<string> entryIds, CancellationToken cancellationToken = default)
        => ChangeAsync(entryIds, true, cancellationToken);

    private sealed class Outcomes
    {
        public readonly List<string> Changed = [];
        public readonly List<string> Already = [];
        public readonly List<string> Missing = [];
    }

    private async Task<MailReadResult> ChangeAsync(IReadOnlyList<string> entryIds, bool unread, CancellationToken cancellationToken)
    {
        var ids = MailReadMarker.NormalizeIds(entryIds);
        var outcomes = new Outcomes();
        var status = MailReadStatus.Unavailable;
        try
        {
            foreach (var chunk in ids.Chunk(20))
            {
                // A timeout can abandon queued work or interrupt a Save. Close the gate to
                // late starts and wait for a running callback before reading its outcomes.
                var startedOrClosed = 0;
                var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                bool Run(object app, CancellationToken ct)
                {
                    if (Interlocked.Exchange(ref startedOrClosed, 1) != 0) return false;
                    try { return MarkAll(app, chunk, ct, unread, outcomes); }
                    finally { finished.SetResult(); }
                }

                try
                {
                    await _run(Run, cancellationToken, TimeSpan.FromSeconds(Math.Max(5, chunk.Length)), true)
                        .ConfigureAwait(false);
                }
                finally
                {
                    if (Interlocked.Exchange(ref startedOrClosed, 1) != 0)
                        await finished.Task.ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (OutlookUnavailableException e) when (e.Status == OutlookStatus.NotRunning)
        {
            status = MailReadStatus.NotRunning;
        }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
            Log($"outlook change read state: {e.GetType().Name} 0x{e.HResult:X8}");
        }
        var failed = ids.Except(outcomes.Changed).Except(outcomes.Already).Except(outcomes.Missing).ToArray();
        return new(failed.Length == 0 ? MailReadStatus.Ok : status, outcomes.Changed, outcomes.Already, outcomes.Missing, failed);
    }

    /// <summary>STA thread only.</summary>
    private bool MarkAll(dynamic app, IReadOnlyList<string> ids, CancellationToken cancellationToken,
        bool unread = false, Outcomes? outcomes = null)
    {
        object? ns = null;
        try
        {
            ns = app.GetNamespace("MAPI");
            if (ns is null) return false;
            var success = true;
            foreach (var entryId in ids)
            {
                cancellationToken.ThrowIfCancellationRequested();
                object? item = null;
                try
                {
                    item = ((dynamic)ns).GetItemFromID(entryId);
                    if (item is null) outcomes?.Missing.Add(entryId);
                    else if (MailReadMarker.SetUnread(new ComReadItem(item), unread)) outcomes?.Changed.Add(entryId);
                    else outcomes?.Already.Add(entryId);
                }
                catch (COMException e) when (e.HResult is unchecked((int)0x8004010F) or unchecked((int)0x80040107))
                {
                    outcomes?.Missing.Add(entryId);
                    Log($"outlook mark read: missing 0x{e.HResult:X8}");
                }
                catch (Exception e) when (Com.IsLookupError(e))
                {
                    success = false;
                    Log($"outlook mark read: update failed 0x{e.HResult:X8}");
                }
                catch (Exception e) when (e is RuntimeBinderException or MissingMemberException)
                {
                    success = false;
                    Log($"outlook mark read: unsupported item ({e.GetType().Name})");
                }
                finally { Com.Release(item); }
            }
            return success;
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
