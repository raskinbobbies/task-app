using TaskApp.Outlook.Mapping;

namespace TaskApp.Outlook.Com;

public sealed record GuardProbeResult(string Member, GuardOutcome? Outcome, TimeSpan Elapsed, string? Error);

/// <summary>For the OutlookProbe tool: tries each guarded member once and reports how the guard answered. Reads no content.</summary>
public static class OutlookDiagnostics
{
    private const int OlFolderInbox = 6, OlFolderCalendar = 9, OlMail = 43, OlAppointment = 26, Scan = 20;
    private const string PrSenderSmtp = "http://schemas.microsoft.com/mapi/proptag/0x5D01001F";
    private const string PrRepresentingSmtp = "http://schemas.microsoft.com/mapi/proptag/0x5D02001F";

    /// <summary>
    /// Tries the guarded members on the first Inbox mail and the first calendar item. Values are discarded. After the
    /// first slow (prompted) result the rest are skipped (<c>Outcome</c> null) so the owner sees at most one prompt. When
    /// the guard gate is already closed, SenderEmailAddress (already checked by <c>CheckAsync</c>) is not tried again,
    /// and after a prompt nothing is tried.
    /// Returns the probed mail's subject for the caller to redact.
    /// </summary>
    public static Task<(string? Subject, IReadOnlyList<GuardProbeResult> Results)> ProbeGuardedMembersAsync(OutlookConnection outlook, CancellationToken ct) =>
        outlook.InvokeAsync(app =>
        {
            var results = new List<GuardProbeResult>();
            var prompted = outlook.Guard.Status == OutlookStatus.GuardPrompting;
            var checkedSender = !outlook.Guard.IsOpen;
            void Try(string member, object? item, Func<dynamic, object?> read)
            {
                if (item is null) { results.Add(new(member, null, TimeSpan.Zero, "no item to try")); return; }
                if (prompted) { results.Add(new(member, null, TimeSpan.Zero, "skipped to avoid more prompts")); return; }
                if (checkedSender && member == "MailItem.SenderEmailAddress")
                {
                    results.Add(new(member, null, TimeSpan.Zero, $"already checked: {outlook.Guard.Status}"));
                    return;
                }
                var (_, baseline) = outlook.Guard.Time(() => (string?)((dynamic)item).Subject);
                var (outcome, elapsed, value, error) = outlook.Guard.Measure(() => read(item), baseline);
                Com.Release(value); // AddressEntry / Recipients collections
                prompted = outcome is GuardOutcome.Prompted or GuardOutcome.PromptDenied;
                results.Add(new(member, outcome, elapsed, error is null ? null : $"0x{error.HResult:X8} {error.GetType().Name}"));
            }

            object? ns = null, mail = null, meeting = null;
            string? subject = null;
            try
            {
                ns = app.GetNamespace("MAPI");
                mail = First(ns!, OlFolderInbox, OlMail);
                meeting = First(ns!, OlFolderCalendar, OlAppointment);
                subject = mail is null ? null : (string?)((dynamic)mail).Subject;
                Try("MailItem.SenderEmailAddress", mail, m => m.SenderEmailAddress);
                Try("MailItem.SenderName", mail, m => m.SenderName);
                Try("MailItem.Sender", mail, m => m.Sender);
                Try("MailItem.Sender.GetExchangeUser()", mail, m => Com.ExchangeSmtp((object?)m.Sender));
                Try("MailItem.PropertyAccessor (sender SMTP)", mail, m => Com.Prop(m, PrSenderSmtp));
                Try("MailItem.SentOnBehalfOfName", mail, m => m.SentOnBehalfOfName);
                Try("MailItem.PropertyAccessor (represented SMTP)", mail, m => Com.Prop(m, PrRepresentingSmtp));
                Try("MailItem.To", mail, m => m.To);
                Try("MailItem.CC", mail, m => m.CC);
                Try("MailItem.Recipients", mail, m => m.Recipients);
                Try("MailItem.ReplyRecipients", mail, m => m.ReplyRecipients);
                Try("MailItem.Body", mail, m => m.Body is null ? null : 0);
                Try("MailItem.HTMLBody", mail, m => m.HTMLBody is null ? null : 0);
                Try("AppointmentItem.Organizer", meeting, a => a.Organizer);
                Try("AppointmentItem.Recipients", meeting, a => a.Recipients);
            }
            finally { Com.Release(meeting); Com.Release(mail); Com.Release(ns); }
            return (subject, (IReadOnlyList<GuardProbeResult>)results);
        }, ct);

    /// <summary>The diagnostics line for the Sent Items read: counts and time, no subjects (see <see cref="SentItems.Line"/>).</summary>
    public static string SentLine(SentReadStats? stats) => SentItems.Line(stats);

    /// <summary>First item of the given class in a default folder (unguarded reads only), or null.</summary>
    private static object? First(object ns, int folderId, int itemClass)
    {
        object? folder = null, items = null, item = null;
        try
        {
            folder = ((dynamic)ns).GetDefaultFolder(folderId);
            items = ((dynamic)folder!).Items;
            var all = (dynamic)items!;
            var n = 0;
            for (item = all.GetFirst(); item is not null && n++ < Scan; item = all.GetNext())
            {
                if ((int)((dynamic)item).Class == itemClass) { var found = item; item = null; return found; }
                Com.Release(item);
            }
            return null;
        }
        finally { Com.Release(item); Com.Release(items); Com.Release(folder); }
    }
}
