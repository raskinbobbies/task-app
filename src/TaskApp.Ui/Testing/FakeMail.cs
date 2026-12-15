using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using TaskApp.Core;
using TaskApp.Pipeline;
using TaskApp.Ui.Meetings;
using TaskApp.Ui.Sync;

namespace TaskApp.Ui.Testing;

/// <summary>
/// <c>--fake-mail &lt;folder&gt;</c>: mail, flags, sent mail and calendar from <c>mail.json</c>, <c>sent.json</c> and
/// <c>calendar.json</c> in a folder, read again on every poll (a test can add mail while Task runs). A missing file
/// means none. Never touches Outlook.
/// The format is in docs/WINDOWS-TEST-PLAN.md ("Fake mail fixtures").
/// <paramref name="cleanSent"/> is the app's sent-mail cut (<c>BodyCleaner.CleanSent</c>, Outlook, which Ui can't
/// reference): the body and <c>plainText</c> go through it as <c>SentItems.Select</c> sends them. Null leaves bodies as written.
/// </summary>
public sealed class FakeMail(string folder, TimeProvider clock, Func<string?, bool, string>? cleanSent = null)
{
    public const string MailFile = "mail.json";
    public const string SentFile = "sent.json";
    public const string CalendarFile = "calendar.json";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private volatile HashSet<string> _flagged = [];

    public string Folder { get; } = folder;

    public sealed record MailFixture(
        string Id, string Subject, string Body, DateTimeOffset ReceivedAt, string From = "", string? FromAddress = null,
        string[]? To = null, string[]? Cc = null, bool Flagged = false, string? ConversationId = null,
        SourceKind Kind = SourceKind.Email, bool PlainText = false);

    public sealed record MeetingFixture(
        string Id, string Subject, DateTimeOffset Start, DateTimeOffset End,
        MeetingAttendance Attendance = MeetingAttendance.Accepted, bool HasAttendees = true);

    /// <summary>The mail source, under the same name (watermark key) as Outlook's.</summary>
    public PipelineSource Source() => new(PipelineHost.MailSource, new MailReader(this), PipelineOptions.MailInterval,
        IsFlagged: m => _flagged.Contains(m.SourceId));

    /// <summary>
    /// The sent-mail source, under the same name (watermark key) as Outlook's. <c>Extract</c> is off: sent mail is
    /// read and watermarked but never queued for the model (docs/SENT-ITEMS.md). Nothing registers it yet: the Sent
    /// Items PRs that follow the read do. No <c>IsFlagged</c>: flagged sent mail is S6's.
    /// </summary>
    public PipelineSource SentSource() => new(PipelineHost.SentSource, new SentReader(this), PipelineOptions.MailInterval,
        Extract: false);

    public IReadOnlyList<SourceMessage> ReadMail()
    {
        var mail = Read<MailFixture>(MailFile);
        _flagged = mail.Where(m => m.Flagged).Select(m => m.Id).ToHashSet();
        return mail.Select(m => ToMessage(m, m.Kind)).ToList();
    }

    /// <summary>
    /// <c>sent.json</c>: the same shape as <c>mail.json</c>, <c>receivedAt</c> being the time sent. The kind is always
    /// <see cref="SourceKind.Sent"/> whatever the file says, as the kind comes from the folder, never from the text.
    /// Everything comes through as the guarded read (S6) gives it with the guard open: <c>from</c> and
    /// <c>fromAddress</c> are who the real read says it is from (the owner, or the person the owner wrote for), then
    /// <c>to</c>, <c>cc</c> and <c>body</c>. Leave them out for a guard-refused read. <c>flagged</c> is ignored.
    /// <c>plainText</c> (default false, as in the app when the format is HTML or unknown) is the mail's format, which
    /// decides the body cut's inline rule.
    /// </summary>
    public IReadOnlyList<SourceMessage> ReadSent() =>
        Read<MailFixture>(SentFile).Select(m => ToMessage(m, SourceKind.Sent) is var s && cleanSent is not null
            ? s with { Body = cleanSent(m.Body, m.PlainText) } : s).ToList();

    private static SourceMessage ToMessage(MailFixture m, SourceKind kind) => new(m.Id, kind, m.From, m.FromAddress, m.To ?? [], m.Cc ?? [],
        m.Subject, m.Body, m.ReceivedAt, m.ConversationId);

    /// <summary>Meetings that ended within <paramref name="window"/> of the (possibly fake) clock.</summary>
    public IReadOnlyList<CalendarMeeting> EndedWithin(TimeSpan window)
    {
        var now = clock.GetUtcNow();
        return Read<MeetingFixture>(CalendarFile)
            .Where(m => m.End <= now && m.End > now - window)
            .Select(m => new CalendarMeeting(m.Id, m.Subject, m.Start, m.End, m.Attendance, HasAttendees: m.HasAttendees))
            .ToList();
    }

    /// <summary>Every meeting in calendar.json, for Plan my day (it keeps what is still to come).</summary>
    public IReadOnlyList<CalendarMeeting> Today() => Read<MeetingFixture>(CalendarFile)
        .Select(m => new CalendarMeeting(m.Id, m.Subject, m.Start, m.End, m.Attendance, HasAttendees: m.HasAttendees))
        .ToList();

    private List<T> Read<T>(string name)
    {
        var path = Path.Combine(Folder, name);
        if (!File.Exists(path)) return [];
        try
        {
            using var stream = File.OpenRead(path);
            return JsonSerializer.Deserialize<List<T>>(stream, Json) ?? [];
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Fake mail fixture {path} isn't valid: {ex.Message}", ex);
        }
    }

    /// <summary>Like Outlook: mail received after <c>since</c>, and flagged mail of any age.</summary>
    private sealed class MailReader(FakeMail mail) : IMessageSource
    {
        public async IAsyncEnumerable<SourceMessage> ReadSinceAsync(DateTimeOffset since,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var all = await Task.Run(mail.ReadMail, cancellationToken).ConfigureAwait(false);
            foreach (var m in all)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (m.ReceivedAt > since || mail._flagged.Contains(m.SourceId)) yield return m;
            }
        }
    }

    /// <summary>Sent mail sent after <c>since</c> (not flagged mail of any age: that is the later guarded read's).</summary>
    private sealed class SentReader(FakeMail mail) : IMessageSource
    {
        public async IAsyncEnumerable<SourceMessage> ReadSinceAsync(DateTimeOffset since,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var all = await Task.Run(mail.ReadSent, cancellationToken).ConfigureAwait(false);
            foreach (var m in all)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (m.ReceivedAt > since) yield return m;
            }
        }
    }
}
