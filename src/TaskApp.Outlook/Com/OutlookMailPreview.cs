using System.Runtime.InteropServices;
using TaskApp.Core;
using TaskApp.Outlook.Mapping;

namespace TaskApp.Outlook.Com;

/// <summary>
/// Reads the sender, the received time and the plain <c>Body</c> of one mail (<c>Namespace.GetItemFromID(entryId)</c>) on
/// the connection's STA thread, for the triage card. Read-only: it never shows or changes the mail, never reads the HTML
/// body or attachments, and never starts Outlook (see <see cref="OutlookConnection"/>). The guarded members (sender, body)
/// are read only as <see cref="PreviewReader"/> allows under the connection's <see cref="GuardGate"/>. The body goes through
/// <see cref="MailPreviewText.Clean"/> on that thread and only the cleaned lines leave it. Any miss (Outlook closed, no
/// such mail, busy, slower than <see cref="DefaultTimeout"/>, a COM error) is null; the app log gets the error type or
/// HRESULT, never mail data.
/// </summary>
public sealed class OutlookMailPreview : IMailPreview
{
    /// <summary>The card shows at once; a slow Outlook gives the quiet line instead of making it wait.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMilliseconds(1500);

    private readonly Func<Func<object, MailPreview?>, CancellationToken, TimeSpan, Task<MailPreview?>> _run;
    private readonly GuardGate _gate;
    private readonly TimeSpan _timeout;
    private readonly Action<string> _log;

    public OutlookMailPreview(OutlookConnection outlook, TimeSpan? timeout = null, Action<string>? log = null)
        : this((work, ct, limit) => outlook.InvokeAsync(app => work((object)app), ct, limit, urgent: true), outlook.Guard, timeout, log)
    {
    }

    /// <summary>For tests: <paramref name="run"/> stands in for the Outlook thread.</summary>
    public OutlookMailPreview(Func<Func<object, MailPreview?>, CancellationToken, TimeSpan, Task<MailPreview?>> run,
        GuardGate? gate = null, TimeSpan? timeout = null, Action<string>? log = null)
    {
        _run = run;
        _gate = gate ?? new GuardGate();
        _timeout = timeout ?? DefaultTimeout;
        _log = log ?? (_ => { });
    }

    public async Task<MailPreview?> GetAsync(string entryId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(entryId)) return null;
        try { return await _run(app => Read(app, entryId), cancellationToken, _timeout).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (OutlookUnavailableException) { return null; } // not running, busy, timed out: nothing to log
        catch (Exception e)
        {
            Log($"outlook preview: failed ({e.GetType().Name})");
            return null;
        }
    }

    /// <summary>STA thread only.</summary>
    private MailPreview? Read(dynamic app, string entryId)
    {
        object? ns = null, item = null;
        try
        {
            ns = app.GetNamespace("MAPI");
            try { item = ((dynamic)ns!).GetItemFromID(entryId); }
            catch (Exception e) when (Com.IsLookupError(e))
            {
                Log($"outlook preview: lookup failed 0x{e.HResult:X8}");
                return null;
            }
            return item is null ? null : PreviewReader.Read(new ComPreviewItem(item), _gate);
        }
        catch (COMException e) when (!Com.IsFatal(e) && !Com.IsGuard(e))
        {
            Log($"outlook preview: read failed 0x{e.HResult:X8}");
            return null;
        }
        finally { Com.Release(item); Com.Release(ns); }
    }

    /// <summary>An Outlook MailItem as <see cref="IPreviewItem"/>. STA thread only; does not release the item.</summary>
    private sealed class ComPreviewItem(object item) : IPreviewItem
    {
        private readonly dynamic m = item;
        public DateTime ReceivedLocal => (DateTime)m.ReceivedTime;
        public string? SenderName => (string?)m.SenderName;
        public string? Body => (string?)m.Body;
        public bool IsRestricted
        {
            get
            {
                // Unreadable Permission: treat as restricted, so nothing guarded is read.
                try { return GuardRules.IsRestrictedItem((int)m.Permission, (string?)m.MessageClass); }
                catch (Exception e) when (!Com.IsFatal(e)) { return true; }
            }
        }
    }

    private void Log(string line)
    {
        try { _log(line); }
        catch (Exception) { } // logging never decides the outcome
    }
}
