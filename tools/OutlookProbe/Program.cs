// Windows-only check tool: prints Outlook's version and bitness, the connection status, how the Object Model Guard
// answers each guarded member (no content), then the last 20 mapped messages, the Sent Items read's count and time,
// and today's/tomorrow's meetings.
// Bodies are cut to 80 characters. Run it unelevated. Usage: OutlookProbe [--days N] [--launch] [--full-teams]
using System.Text.RegularExpressions;
using Microsoft.Win32;
using TaskApp.Core;
using TaskApp.Outlook.Com;
using TaskApp.Outlook.Mapping;

var days = args.SkipWhile(a => a != "--days").Skip(1).Select(int.Parse).FirstOrDefault(2);
using var outlook = new OutlookConnection(launchIfNotRunning: args.Contains("--launch"));
Console.WriteLine($"Outlook bitness (registry): {OutlookBitness()}; this probe: {(Environment.Is64BitProcess ? "x64" : "x86")}");
var (status, message) = await outlook.CheckAsync();
Console.WriteLine($"Outlook: {status} — {message}");
if (!status.CanSync()) return 1;
try { Console.WriteLine($"Outlook version: {await outlook.InvokeAsync(app => (string)app.Version, CancellationToken.None)}"); }
catch (OutlookUnavailableException e) { Console.WriteLine($"Outlook version: unknown ({e.Message})"); }

var (probedSubject, guardResults) = await OutlookDiagnostics.ProbeGuardedMembersAsync(outlook, CancellationToken.None);
Console.WriteLine($"\nGuard: {outlook.Guard.Status} (guarded reads {(outlook.Guard.IsOpen ? "on" : outlook.Guard.ClosedUntil == DateTimeOffset.MaxValue ? "off until Try again" : $"off until {outlook.Guard.ClosedUntil:HH:mm}")})");
Console.WriteLine($"Guard probe on mail \"{Redact(probedSubject)}\" (slow = prompt was shown):");
foreach (var r in guardResults)
{
    var verdict = r.Outcome switch
    {
        GuardOutcome.Allowed => "ok",
        GuardOutcome.Prompted => "SLOW (prompted, allowed)",
        GuardOutcome.PromptDenied => "DENIED after prompt",
        GuardOutcome.Denied => "DENIED (policy or quick Deny)",
        GuardOutcome.OtherError => "error (not the guard)",
        GuardOutcome.Inconclusive => "inconclusive (Outlook busy)",
        _ => "not tried",
    };
    Console.WriteLine($"  {r.Member,-42} {verdict,-26} {r.Elapsed.TotalMilliseconds,7:0} ms {r.Error}");
}

try
{
    var since = DateTimeOffset.Now.AddDays(-days);
    var locale = WindowsLocale.UserCulture();
    Console.WriteLine($"Windows locale: {locale.Name}\nInbox filter: {MailMapper.ReceivedFilter(since, locale)}\nFlagged filter: {MailMapper.FlaggedFilter}");
    var source = new OutlookMailSource(outlook);
    var last = new Queue<SourceMessage>();
    await foreach (var m in source.ReadSinceAsync(since, CancellationToken.None))
    {
        last.Enqueue(m);
        if (last.Count > 20) last.Dequeue();
    }
    Console.WriteLine($"\nLast {last.Count} messages (Inbox from the past {days} day(s) + all flagged):");
    foreach (var reason in source.Skipped) Console.WriteLine($"  Skipped an unreadable item: {reason}");
    Console.WriteLine($"  Degraded (subject and time only): {source.DegradedCount}");
    if (source.PartialNote is { } partial) Console.WriteLine($"  Partial: {partial}");
    foreach (var m in last)
    {
        var full = m.Kind == SourceKind.TeamsDigest && args.Contains("--full-teams");
        var body = full ? m.Body : Cut(m.Body.ReplaceLineEndings(" ⏎ "), 80);
        if (m.From == RawMail.UnknownSender) Console.Write("\n(degraded: unguarded fields only)");
        Console.WriteLine($"\n[{m.ReceivedAt:yyyy-MM-dd HH:mm zzz}] {m.Kind} from {m.From} <{m.FromAddress ?? "UNRESOLVED"}>");
        Console.WriteLine($"  Subject: {m.Subject}\n  To: {m.To.Count}  Cc: {m.Cc.Count}  Conversation: {(m.ConversationId is null ? "none" : "yes")}");
        Console.WriteLine($"  Body: {body}");
    }

    var sent = new OutlookSentSource(outlook);
    var sentCount = 0;
    await foreach (var _ in sent.ReadSinceAsync(since, CancellationToken.None)) sentCount++;
    Console.WriteLine($"\nSent filter: {SentItems.SentFilter(since, locale)}");
    Console.WriteLine($"{OutlookDiagnostics.SentLine(sent.LastRead)} (returned {sentCount})");
    foreach (var reason in sent.Skipped) Console.WriteLine($"  Skipped: {reason}");
    if (sent.PartialNote is { } sentPartial) Console.WriteLine($"  Partial: {sentPartial}");

    var calendar = new OutlookCalendarSource(outlook);
    var meetings = await calendar.GetTodayAndTomorrowAsync(CancellationToken.None);
    Console.WriteLine($"\nMeetings today and tomorrow ({meetings.Count}):");
    foreach (var reason in calendar.Skipped) Console.WriteLine($"  Skipped an unreadable item: {reason}");
    foreach (var m in meetings.OrderBy(m => m.Start))
        Console.WriteLine($"  {m.Start:ddd HH:mm}-{m.End:HH:mm zzz} {m.Subject} | organiser {m.Organizer} | {m.AttendeeCount} attendees | {(m.IsRecurring ? "recurring" : "single")} | {m.Response}");
    return 0;
}
catch (OutlookUnavailableException e)
{
    Console.WriteLine($"Outlook: {e.Status} — {e.Message}");
    return 2;
}

static string Cut(string s, int n) => s.Length <= n ? s : s[..n] + "…";

// Subject for the guard line: email addresses and digits masked, cut to 80 characters.
static string Redact(string? subject) => subject is null ? "(none)"
    : Cut(Regex.Replace(Regex.Replace(subject, @"\S+@\S+", "[address]"), @"\d", "#"), 80);

// Click-to-Run records the platform; MSI installs record Outlook\Bitness.
static string OutlookBitness() =>
    Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Office\ClickToRun\Configuration", "Platform", null) as string
    ?? Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Office\16.0\Outlook", "Bitness", null) as string
    ?? "unknown";
