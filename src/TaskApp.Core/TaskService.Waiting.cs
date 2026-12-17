using System.Security.Cryptography;
using System.Text;

namespace TaskApp.Core;

// Waiting on others (docs/SENT-ITEMS.md, F7 "Ingest" and "How a reply closes or updates it"): a sent mail's asks
// become waiting tasks, and a reply from the person asked sets AnsweredAt. All of it is off unless
// CoreOptions.TrackWaiting is on.
public sealed partial class TaskService
{
    /// <summary>A waiting task's first chase: this many working days after the ask, when it has no due date.</summary>
    public const int ChaseAfterWorkingDays = 3;

    /// <summary>
    /// The sender an Inbox read gives when Outlook's guard kept the sender back (the Outlook source's degraded mail; there
    /// is no flag on <see cref="SourceMessage"/> for it). A sent mail's unread sender is empty instead.
    /// </summary>
    public const string UnknownSender = "Unknown sender";

    /// <summary>Why the pipeline skips a sent mail before the model: not the owner's (<see cref="SentSkip"/>).</summary>
    public const string NotOwnerReason = "Not sent by you as yourself (a delegate, a shared mailbox, or for someone else)";

    /// <summary>Why the pipeline skips a sent mail before the model: nothing of the owner's own to read.</summary>
    public const string NoOwnTextReason = "Sent mail with no text of your own (a plain forward)";

    private bool TracksSent(SourceMessage message) => Options.TrackWaiting && message.Kind == SourceKind.Sent;

    /// <summary>
    /// Why a sent mail whose sender was read goes no further, checked before the model runs (no inference for mail that
    /// can't make a waiting task), or null to go on. Not the owner's (<see cref="SentByOwner"/>: a delegate's, send-as,
    /// for a manager, or no <see cref="CoreOptions.OwnerAddresses"/> set); or, unflagged, nothing left in the body (a
    /// plain forward, whose text <c>BodyCleaner</c> cuts). Null for anything but a <see cref="SourceKind.Sent"/> mail
    /// with <see cref="CoreOptions.TrackWaiting"/> on.
    /// </summary>
    public string? SentSkip(SourceMessage message, bool flagged) =>
        !TracksSent(message) ? null
        : !SentByOwner(message, Options) ? NotOwnerReason
        : !flagged && string.IsNullOrWhiteSpace(message.Body) ? NoOwnTextReason
        : null;

    /// <summary>
    /// A flagged sent mail with no body text left (empty, or only what <c>BodyCleaner</c> cut): it never goes to the
    /// model and takes the subject-only waiting task (docs/SENT-ITEMS.md, F7 "Ingest"). False with
    /// <see cref="CoreOptions.TrackWaiting"/> off, for unflagged mail, and for anything but <see cref="SourceKind.Sent"/>.
    /// </summary>
    public bool SentSubjectOnly(SourceMessage message, bool flagged) =>
        flagged && TracksSent(message) && string.IsNullOrWhiteSpace(message.Body);

    /// <summary>
    /// A sent mail's asks, with <see cref="CoreOptions.TrackWaiting"/> on. The owner must have sent it as themselves,
    /// else nothing (<see cref="IngestOutcome.NotOwner"/>). Each ask is for the To/Cc recipient its
    /// <see cref="ExtractedAsk.AskedOf"/> names (<see cref="AskedRecipient"/>); one that names none is dropped
    /// (<see cref="IngestOutcome.Unresolved"/>). Requester and contact come from that recipient, never from
    /// <c>From</c>. An open waiting task on the same thread for the same person takes the ask as a follow-up; a task the
    /// owner owes is never touched. A <paramref name="flagged"/> mail (the owner flagged it: "I'm waiting on this") always
    /// ends with a waiting task: when no ask made or found one, one from the subject on the To recipient, or on all of
    /// them as "To: Sam, Jo" with no contact (<see cref="FlaggedPerson"/>); and a closed waiting task of its own is reopened.
    /// </summary>
    private IReadOnlyList<IngestResult> IngestSent(SourceMessage message, IReadOnlyList<ExtractedAsk> asks, bool flagged = false)
    {
        if (!SentByOwner(message, Options))
        {
            log?.Invoke("waiting: a sent mail not sent by the owner as themselves, skipped");
            return [new(IngestOutcome.NotOwner, null)];
        }
        var recipients = Recipients(message, Options);
        return store.Atomic(() =>
        {
            // Flagged sent mail was an owed task through the mail source while waiting was off. Turning it on must not make
            // a second, waiting task from the same mail: the task the owner already has stands.
            if (OwedFromMail(message.SourceId) is { } owed) return [new IngestResult(IngestOutcome.AlreadySeen, owed)];
            var results = asks.Select(ask => IngestWaiting(message, ask, recipients, flagged)).ToList();
            if (flagged && results.All(r => r.Task is null))
            {
                var subject = new ExtractedAsk(message.SourceId, true, SubjectSummary(message), null, null, Effort.Unknown, 1.0);
                var (person, group) = FlaggedPerson(recipients);
                results.Add(IngestFor(message, subject, person, flagged, contact: !group));
            }
            return (IReadOnlyList<IngestResult>)results;
        });
    }

    /// <summary>A task the owner owes that this mail already made (its source id, or one of the mail's later asks).</summary>
    private TaskItem? OwedFromMail(string sourceId) =>
        Enumerable.Range(0, 4).Select(i => store.FindBySourceId(AskKey(sourceId, i)))
            .FirstOrDefault(t => t is { Direction: TaskDirection.Owed });

    /// <summary>
    /// A waiting task this sent mail made (a key <c>sourceId#to-…</c>, <see cref="WaitingKey"/>), found whatever
    /// <see cref="CoreOptions.TrackWaiting"/> is now: one prefix lookup on the source key index.
    /// </summary>
    private TaskItem? WaitingFromMail(string sourceId) =>
        store.FindBySourceIdPrefix(sourceId + "#to-") is { Direction: TaskDirection.Waiting } t ? t : null;

    /// <summary>
    /// Who a flagged sent mail's subject task waits on: its one To recipient; else every To recipient (every recipient
    /// when none is on To) as one "To: Sam, Jo", which is <paramref name="Group"/> and gets no contact.
    /// </summary>
    internal static (Recipient Person, bool Group) FlaggedPerson(IReadOnlyList<Recipient> recipients)
    {
        var to = recipients.Where(r => r.IsTo).ToList();
        if (to.Count == 1) return (to[0], false);
        var names = (to.Count > 0 ? to : recipients).Select(r => r.Name).ToList();
        return (new Recipient(names.Count > 0 ? "To: " + string.Join(", ", names) : "", null, true), true);
    }

    private IngestResult IngestWaiting(SourceMessage message, ExtractedAsk ask, IReadOnlyList<Recipient> recipients, bool flagged)
    {
        if (!ask.IsAsk) return new(IngestOutcome.NotAnAsk, null);
        if (ask.Confidence < Options.MinConfidence) return new(IngestOutcome.LowConfidence, null);
        if (AskedRecipient(ask.AskedOf, message, recipients, Options) is not { } person)
        {
            log?.Invoke("waiting: an ask named no recipient of its mail, dropped");
            return new(IngestOutcome.Unresolved, null);
        }
        return IngestFor(message, ask, person, flagged, contact: true);
    }

    private IngestResult IngestFor(SourceMessage message, ExtractedAsk ask, Recipient person, bool flagged, bool contact)
    {
        // Keyed by the person, not the ask's position: the model's list can come back in another order or longer, and
        // the same person still finds the same task. Two asks of one person in one mail are one waiting task.
        var key = WaitingKey(message.SourceId, person);
        if (store.FindBySourceId(key) is { } seen)
            return flagged && !seen.IsOpen ? Reopen(seen, key, receivedAt: message.ReceivedAt) : new(IngestOutcome.AlreadySeen, seen);

        StartContacts();
        Guid? contactId = contact ? _contacts.ResolveRecipient(person.Name, person.Address, Options) : null;
        var conversation = string.IsNullOrEmpty(message.ConversationId) ? null : message.ConversationId;
        var open = conversation is null ? null
            : store.FindByConversation(conversation, TaskDirection.Waiting)
                .Where(t => t.IsOpen && SamePerson(t, contactId, person)).OrderBy(t => t.AskedAt).ThenBy(t => t.Id)
                .FirstOrDefault();
        if (open is not null)
        {
            var late = IsLate(open, message);
            // A newer ask is asked again (a manual chase): the wait starts over from it, as a new task's does, and an
            // answer before it no longer counts. An older mail read late changes neither.
            var again = !late && message.ReceivedAt > open.AskedAt;
            var clearAnswer = again && !(open.AnsweredAt > message.ReceivedAt);
            var merged = WithSource(open, key, message.ReceivedAt) with
            {
                DueAt = ask.DueAt is { } due && (open.DueAt is null || (!late && due < open.DueAt)) ? due : open.DueAt,
                Effort = open.Effort == Effort.Unknown ? ask.Effort : open.Effort,
                AskedAt = again ? message.ReceivedAt : open.AskedAt,
                AnsweredAt = clearAnswer ? null : open.AnsweredAt,
                AnsweredId = clearAnswer ? null : open.AnsweredId,
                ChaseAt = again ? FirstChase(ask, message) : open.ChaseAt,
                // A fresh ask earns the full run of comebacks again.
                Chases = again ? 0 : open.Chases,
            };
            Save(merged, TaskEventCause.Mail, key, message.ReceivedAt);
            return new(IngestOutcome.Updated, merged);
        }

        var now = UtcNow;
        var task = new TaskItem
        {
            Id = Guid.NewGuid(),
            Summary = Summarise(ask, message),
            Requester = person.Name.Length > 0 ? person.Name : null,
            RequesterAddress = person.Address,
            ContactId = contactId,
            Direction = TaskDirection.Waiting,
            SourceKind = SourceKind.Sent,
            SourceIds = [key],
            ConversationId = conversation,
            CreatedAt = now,
            AskedAt = message.ReceivedAt,
            NewestSourceAt = message.ReceivedAt,
            DueAt = ask.DueAt,
            Effort = ask.Effort,
            // The owner wrote it, so triage doesn't ask again.
            State = TaskState.Active,
            LastTouchedAt = now,
            ChaseAt = FirstChase(ask, message),
        };
        Save(task, TaskEventCause.Mail);
        return new(IngestOutcome.Created, task);
    }

    /// <summary>When an ask is first chased: its due date, else <see cref="ChaseAfterWorkingDays"/> working days after it.</summary>
    private DateTimeOffset FirstChase(ExtractedAsk ask, SourceMessage message) =>
        ask.DueAt ?? AddWorkingDays(message.ReceivedAt, ChaseAfterWorkingDays, clock.LocalTimeZone);

    /// <summary>
    /// Records an incoming mail against the open waiting tasks of its thread (the <c>mail</c> source's <c>OnRead</c>,
    /// repeats included): a mail newer than the ask from the person owing, by address or contact, sets
    /// <see cref="TaskItem.AnsweredAt"/>. With the sender unknown (a degraded read: <see cref="UnknownSender"/> or none,
    /// and no address) any new mail on the thread counts.
    /// Never closes a task. Returns how many tasks changed; nothing while <see cref="CoreOptions.TrackWaiting"/> is off.
    /// </summary>
    public int NoteIncoming(SourceMessage incoming)
    {
        if (!Options.TrackWaiting || incoming.Kind != SourceKind.Email) return 0;
        if (string.IsNullOrWhiteSpace(incoming.ConversationId)) return 0;
        // Every polled mail comes here: one read first, and a transaction only on a thread with something to mark.
        if (Waiting(incoming).Count == 0) return 0;
        return store.Atomic(() =>
        {
            var waiting = Waiting(incoming);
            if (waiting.Count == 0) return 0;
            var address = ContactKeys.NormalizeAddress(incoming.FromAddress ?? "");
            var name = string.IsNullOrWhiteSpace(incoming.From) || incoming.From.Trim() == UnknownSender
                ? null : incoming.From.Trim();
            var unknown = address is null && name is null;
            var senders = address is not null ? _contactStore.FindByKey(ContactKeyKind.Address, address) : [];
            if (senders.Count == 0 && name is not null)
                senders = _contactStore.FindByKey(ContactKeyKind.Name, name);
            var ids = senders.Select(c => c.Id).ToHashSet();
            var changed = 0;
            foreach (var task in waiting)
            {
                var owing = unknown
                    || (address is not null && ContactKeys.NormalizeAddress(task.RequesterAddress ?? "") == address)
                    || (task.ContactId is { } c && ids.Contains(c));
                if (!owing) continue;
                Save(task with { AnsweredAt = incoming.ReceivedAt, AnsweredId = incoming.SourceId },
                    TaskEventCause.Mail, incoming.SourceId, incoming.ReceivedAt);
                changed++;
            }
            return changed;
        });

        List<TaskItem> Waiting(SourceMessage m) => store.FindByConversation(m.ConversationId!, TaskDirection.Waiting)
            .Where(t => t.IsOpen && m.ReceivedAt > t.AskedAt && !(t.AnsweredAt >= m.ReceivedAt)).ToList();
    }

    /// <summary>A To or Cc recipient of a sent mail, as its header names them; <paramref name="IsTo"/> for the To line.</summary>
    internal sealed record Recipient(string Name, string? Address, bool IsTo);

    private static IReadOnlyList<string> EffectiveOwnerAddresses(CoreOptions o) =>
        o.OwnerAddresses.Count > 0 ? o.OwnerAddresses : o.LastOwnerAddresses;

    /// <summary>
    /// Owner check: the sender read and one of <see cref="CoreOptions.OwnerAddresses"/>. The Sent Items source puts in
    /// <c>FromAddress</c> whoever fails rule 4 (the "on behalf of" person when the owner sent for someone else), so this
    /// checks both halves. No sender read, or no owner address set (and none before, see <see cref="CoreOptions.LastOwnerAddresses"/>), fails it.
    /// </summary>
    internal static bool SentByOwner(SourceMessage message, CoreOptions options) =>
        ContactKeys.NormalizeAddress(message.FromAddress ?? "") is { } from &&
        EffectiveOwnerAddresses(options).Any(a => ContactKeys.NormalizeAddress(a) == from);

    /// <summary>The mail's To and Cc recipients, the owner left out (by address, name or alias), each person once.</summary>
    internal static IReadOnlyList<Recipient> Recipients(SourceMessage message, CoreOptions options)
    {
        var owner = new[] { options.OwnerName }.Concat(options.OwnerAliases)
            .Select(n => ContactKeys.NormalizeName(n ?? "")).OfType<string>().ToHashSet();
        var ownerAddresses = EffectiveOwnerAddresses(options).Select(ContactKeys.NormalizeAddress).OfType<string>().ToHashSet();
        return message.To.Select(r => (r, true)).Concat(message.Cc.Select(r => (r, false)))
            .Where(x => !string.IsNullOrWhiteSpace(x.r))
            .Select(x => Parse(x.r, x.Item2))
            .Where(r => r.Name.Length > 0)
            .Where(r => !(r.Address is { } a && ownerAddresses.Contains(a))
                && !(ContactKeys.NormalizeName(r.Name) is { } n && owner.Contains(n)))
            .DistinctBy(Key)
            .ToList();
    }

    private static Recipient Parse(string text, bool isTo)
    {
        text = text.Trim();
        var open = text.LastIndexOf('<');
        var inner = open >= 0 && text.EndsWith('>') ? text[(open + 1)..^1] : text;
        var address = ContactKeys.NormalizeAddress(inner);
        return new Recipient(ReplyRules.RecipientName(text), address, isTo);
    }

    /// <summary>
    /// The recipient an ask is for: the one To/Cc entry <paramref name="askedOf"/> names by <see cref="AskedOfMatch"/>,
    /// the rule the extraction parser keeps it by (any of the person's name words, or their address's local part). With
    /// no one named and a single To recipient, that recipient. Anything else (no match, several, the owner) is null: the
    /// ask is dropped.
    /// </summary>
    internal static Recipient? AskedRecipient(string? askedOf, SourceMessage message, IReadOnlyList<Recipient> recipients,
        CoreOptions options)
    {
        if (string.IsNullOrWhiteSpace(askedOf))
            return recipients.Count(r => r.IsTo) == 1 ? recipients.Single(r => r.IsTo) : null;
        var entry = AskedOfMatch.Recipient(askedOf, message.To.Concat(message.Cc),
            options.OwnerAliases.Append(options.OwnerName), EffectiveOwnerAddresses(options));
        if (entry is null) return null;
        var key = Key(Parse(entry, isTo: false));
        return recipients.FirstOrDefault(r => Key(r) == key);
    }

    private static string Key(Recipient r) => r.Address ?? ContactKeys.NormalizeName(r.Name) ?? r.Name;

    /// <summary>
    /// A waiting task's source key: the mail's id and a short hash of the person, so a later run of the model that
    /// numbers its asks differently still finds the same task (the S5 note on <c>SourceId#n</c>). Keeps the
    /// <c>SourceId#…</c> shape everything that opens a mail by id expects.
    /// </summary>
    internal static string WaitingKey(string sourceId, Recipient person)
    {
        var who = person.Address ?? ContactKeys.NormalizeName(person.Name) ?? person.Name;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(who)))[..12].ToLowerInvariant();
        return $"{sourceId}#to-{hash}";
    }

    private static bool SamePerson(TaskItem task, Guid? contact, Recipient person) =>
        contact is { } c ? task.ContactId == c
        : person.Address is { } a ? ContactKeys.NormalizeAddress(task.RequesterAddress ?? "") == a
        : task.ContactId is null && ContactKeys.NormalizeName(task.Requester ?? "") == ContactKeys.NormalizeName(person.Name);

    /// <summary><paramref name="from"/> plus <paramref name="days"/> working days (Monday to Friday), same local time.</summary>
    internal static DateTimeOffset AddWorkingDays(DateTimeOffset from, int days, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(from, zone).DateTime;
        while (days > 0)
        {
            local = local.AddDays(1);
            if (local.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)) days--;
        }
        return new DateTimeOffset(local, zone.GetUtcOffset(local));
    }
}
