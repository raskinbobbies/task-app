using TaskApp.Core;
using TaskApp.Outlook.Mapping;

namespace TaskApp.Outlook.Com;

/// <summary>
/// "Schedule meeting…": a new Outlook meeting (<c>CreateItem(olAppointmentItem)</c>, <c>MeetingStatus = olMeeting</c>)
/// with the task's subject, the owner's notes and the task mail's people as required attendees, shown in front with
/// <c>Display(false)</c>. Never sent and never saved by Task: the owner sends or closes it in Outlook. Runs on the
/// connection's STA thread as urgent work, like <see cref="OutlookMailOpener"/>, and never starts Outlook. Reading the
/// mail's addresses is guarded by the Object Model Guard: while the connection's <see cref="GuardGate"/> is closed only
/// the fallback address is used, and any failed read just leaves that person out.
/// </summary>
public sealed class OutlookMeetingScheduler : IMeetingScheduler
{
    private const int OlAppointmentItem = 1, OlMeeting = 1, OlRequired = 1;
    private const string PrSenderSmtp = "http://schemas.microsoft.com/mapi/proptag/0x5D01001F";
    private const string PrSmtpAddress = "http://schemas.microsoft.com/mapi/proptag/0x39FE001F";

    private readonly Func<Func<object, CancellationToken, MailOpenResult>, CancellationToken, TimeSpan, bool, Task<MailOpenResult>> _run;
    private readonly Action _allowForeground;
    private readonly Func<bool> _guardOpen;
    private readonly TimeSpan _timeout;
    private readonly Action<string> _log; // error types only, never mail data

    public OutlookMeetingScheduler(OutlookConnection outlook, TimeSpan? timeout = null, Action<string>? log = null)
        : this((work, ct, limit, urgent) => outlook.InvokeAsync((app, token) => work((object)app, token), ct, limit, urgent),
            OutlookMailOpener.AllowForeground, () => outlook.Guard.IsOpen, timeout, log)
    {
    }

    /// <summary>For tests: <paramref name="run"/> stands in for the Outlook thread (work, caller's token, limit, urgent).</summary>
    internal OutlookMeetingScheduler(Func<Func<object, CancellationToken, MailOpenResult>, CancellationToken, TimeSpan, bool, Task<MailOpenResult>> run,
        Action? allowForeground, Func<bool>? guardOpen = null, TimeSpan? timeout = null, Action<string>? log = null)
    {
        _run = run;
        _allowForeground = allowForeground ?? (() => { });
        _guardOpen = guardOpen ?? (() => true);
        _timeout = timeout ?? OutlookMailOpener.DefaultTimeout;
        _log = log ?? (_ => { });
    }

    public async Task<MailOpenResult> OpenMeetingDraftAsync(MeetingDraftRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        try
        {
            try { _allowForeground(); } // now, while the click still gives Task the foreground
            catch (Exception e) when (e is not OperationCanceledException) { }
            return await _run((app, ct) => ShowDraft(app, request, ct), cancellationToken, _timeout, true).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (OutlookUnavailableException e)
        {
            return e.Status == OutlookStatus.NotRunning ? MailOpenResult.NotRunning : MailOpenResult.Unavailable;
        }
        catch (Exception e)
        {
            Log($"outlook meeting: failed ({e.GetType().Name}) -> {MailOpenResult.Unavailable}");
            return MailOpenResult.Unavailable;
        }
    }

    /// <summary>STA thread only.</summary>
    private MailOpenResult ShowDraft(dynamic app, MeetingDraftRequest request, CancellationToken cancellationToken)
    {
        object? ns = null, appt = null, recipients = null, inspector = null;
        try
        {
            ns = app.GetNamespace("MAPI");
            var fromMail = new List<string?>();
            var owner = new List<string?>(request.OwnerAddresses);
            if (_guardOpen())
            {
                if (!string.IsNullOrWhiteSpace(request.MailEntryId)) ReadMailPeople(ns!, request.MailEntryId, fromMail);
                owner.Add(CurrentUserSmtp(ns!));
            }
            var attendees = MeetingAttendees.Pick(fromMail, request.FallbackAttendeeEmail, owner);
            cancellationToken.ThrowIfCancellationRequested();

            appt = app.CreateItem(OlAppointmentItem);
            var a = (dynamic)appt!;
            a.MeetingStatus = OlMeeting;
            a.Subject = request.Subject;
            if (!string.IsNullOrWhiteSpace(request.Body)) a.Body = request.Body;
            if (attendees.Count > 0)
            {
                recipients = a.Recipients;
                foreach (var address in attendees)
                {
                    object? recipient = null;
                    try
                    {
                        recipient = ((dynamic)recipients!).Add(address);
                        ((dynamic)recipient!).Type = OlRequired;
                    }
                    catch (Exception e) when (!Com.IsFatal(e)) { Log($"outlook meeting: attendee skipped ({e.GetType().Name})"); }
                    finally { Com.Release(recipient); }
                }
                try { ((dynamic)recipients!).ResolveAll(); }
                catch (Exception e) when (!Com.IsFatal(e)) { } // unresolved names stay as typed: Outlook checks on send
            }

            cancellationToken.ThrowIfCancellationRequested(); // timed out already: no window afterwards
            a.Display(false); // modeless; never Send()
            try
            {
                inspector = a.GetInspector;
                ((dynamic)inspector!).Activate();
            }
            catch (Exception e) when (!Com.IsFatal(e)) { } // shown, only not raised
            return MailOpenResult.Opened;
        }
        finally { Com.Release(inspector); Com.Release(recipients); Com.Release(appt); Com.Release(ns); }
    }

    /// <summary>STA thread only: the mail's sender and To/Cc SMTP addresses; a missing mail or a failed read adds nothing.</summary>
    private void ReadMailPeople(object ns, string entryId, List<string?> into)
    {
        object? item = null, recipients = null;
        try
        {
            try { item = ((dynamic)ns).GetItemFromID(entryId); }
            catch (Exception e) when (Com.IsLookupError(e)) { return; } // moved or deleted: the fallback stands in
            if (item is null) return;
            var m = (dynamic)item;
            Try(() => into.Add(SmtpResolver.Resolve((string?)m.SenderEmailAddress,
                () => Com.Prop(m, PrSenderSmtp), () => Com.ExchangeSmtp((object?)m.Sender))));
            Try(() => recipients = m.Recipients);
            if (recipients is null) return;
            var all = (dynamic)recipients;
            int count = 0;
            Try(() => count = (int)all.Count);
            for (var i = 1; i <= count && i <= RecipientReader.MaxRead; i++)
            {
                object? recipient = null;
                try
                {
                    recipient = all.Item(i);
                    var r = (dynamic)recipient!;
                    if ((int)r.Type == (int)RecipientType.Bcc) continue;
                    into.Add(SmtpResolver.Resolve((string?)r.Address,
                        () => Com.Prop(r, PrSmtpAddress), () => Com.ExchangeSmtp((object?)r.AddressEntry)));
                }
                catch (Exception e) when (!Com.IsFatal(e)) { }
                finally { Com.Release(recipient); }
            }
        }
        finally { Com.Release(recipients); Com.Release(item); }
    }

    /// <summary>STA thread only: the signed-in user's SMTP address, or null.</summary>
    private static string? CurrentUserSmtp(object ns)
    {
        object? user = null;
        try
        {
            user = ((dynamic)ns).CurrentUser;
            if (user is null) return null;
            var u = (dynamic)user;
            return SmtpResolver.Resolve((string?)u.Address, () => Com.ExchangeSmtp((object?)u.AddressEntry));
        }
        catch (Exception e) when (!Com.IsFatal(e)) { return null; }
        finally { Com.Release(user); }
    }

    private static void Try(Action read)
    {
        try { read(); }
        catch (Exception e) when (!Com.IsFatal(e)) { }
    }

    private void Log(string line)
    {
        try { _log(line); }
        catch (Exception e) when (e is not OperationCanceledException) { }
    }
}
