namespace TaskApp.Core;

public enum IngestOutcome
{
    Created,
    /// <summary>A follow-up in a conversation that already has an open task.</summary>
    Updated,
    /// <summary>This source message was already ingested.</summary>
    AlreadySeen,
    NotAnAsk,
    LowConfidence,
    /// <summary>Legacy outcome (no longer returned): marking a task "not mine" no longer mutes future replies on the conversation.</summary>
    NotMine,
    /// <summary>Sent before the conversation's task was closed, but ingested after: attached to it, no new task.</summary>
    AttachedToClosed,
    /// <summary>The owner flagged the mail of a task they had closed (done, dropped or not mine): it is active again.</summary>
    Reopened,
    /// <summary>A sent mail the owner didn't send as themselves (F7 owner check): no waiting task.</summary>
    NotOwner,
    /// <summary>A sent mail's ask whose person matched no To/Cc recipient (F7): dropped, never a contact from the text.</summary>
    Unresolved,
}

public sealed record IngestResult(IngestOutcome Outcome, TaskItem? Task);

public enum FocusCreateOutcome
{
    Created,
    Existing,
    Reopened,
}

public sealed record FocusCreateResult(FocusCreateOutcome Outcome, TaskItem Task);

/// <summary>A contact with active tasks: <paramref name="Active"/> the owner owes them, <paramref name="Waiting"/> waiting
/// on them (docs/SENT-ITEMS.md, F7).</summary>
/// <param name="OwnWaiting">How many of <paramref name="Active"/> the owner marked "Waiting on someone" (<see cref="TaskProgress.Waiting"/>).</param>
public sealed record ContactActiveTasks(Contact Contact, int Active, string? Address = null, int Waiting = 0, int OwnWaiting = 0);

/// <summary>A contact with every key it is known by, for naming contacts on screen.</summary>
public sealed record ContactWithKeys(Contact Contact, IReadOnlyList<ContactKey> Keys)
{
    /// <summary>The first address, if any.</summary>
    public string? Address => Keys.FirstOrDefault(k => k.Kind == ContactKeyKind.Address)?.Value;
}

/// <summary>One open task a search found. <paramref name="Explanation"/> is the ranker's line for an active task, else null.</summary>
public sealed record SearchHit(TaskItem Item, string? Explanation);

/// <summary>One page of closed (done or dropped) tasks a search found, newest closed first.</summary>
public sealed record ClosedSearch(IReadOnlyList<TaskItem> Items, bool HasMore);

/// <summary>What the Now card shows: one task and the next two.</summary>
public sealed record NowView(RankedTask? Top, IReadOnlyList<RankedTask> Next);

/// <summary>
/// The app's core: turns asks into tasks, ranks them, and applies owner actions. All times come from the
/// injected <see cref="TimeProvider"/>. Every public operation runs atomically (<see cref="TaskStore.Atomic"/>), so
/// the background pipeline and the UI can call it from different threads.
/// </summary>
/// <param name="log">Gets counts and error types only (contacts), never names, addresses or task text.</param>
public sealed partial class TaskService(TaskStore store, CoreOptions options, TimeProvider clock, Action<string>? log = null)
{
    private CoreOptions _options = options.Validate();

    private readonly ContactResolver _contacts = new(store, clock, log);

    /// <summary>Raised after a committed save changes a task's <see cref="TaskState"/> (outside the store lock).</summary>
    public event Action<Guid, TaskState, TaskState>? TaskStateChanged
    {
        add => store.TaskStateChanged += value;
        remove => store.TaskStateChanged -= value;
    }

    /// <summary>Raised after a committed save inserts a new task (outside the store lock).</summary>
    public event Action<TaskItem>? TaskCreated
    {
        add => store.TaskCreated += value;
        remove => store.TaskCreated -= value;
    }

    /// <summary>The clock this service uses for all timestamps and snooze/morning calculations.</summary>
    public TimeProvider Clock => clock;

    /// <summary>Runs <paramref name="work"/> under the store lock in one transaction.</summary>
    public T Atomic<T>(Func<T> work) => store.Atomic(work);

    /// <summary>Setting it updates the owner contact when the owner's name, aliases or addresses changed.</summary>
    public CoreOptions Options
    {
        get => _options;
        set
        {
            var before = _options;
            _options = value.Validate();
            if (!before.SameOwner(_options)) _contacts.SyncOwner(_options);
        }
    }

    private readonly ContactStore _contactStore = new(store);
    private readonly ContactEditor _contactEditor = new(store, clock, log);

    private Ranker Ranker => new(Options, clock, _contactStore.Get);
    private DateTimeOffset UtcNow => clock.GetUtcNow();

    /// <summary>
    /// Makes or updates the owner contact and, once per database, gives old tasks their contacts. Call it off the UI
    /// thread at start-up; the first ingest runs it otherwise. Only the first call does anything.
    /// </summary>
    public void StartContacts() => _contacts.Start(Options);

    // ---- Ingest ----

    /// <summary>Creates or updates a task from an extracted ask. Rules: <c>docs/CORE.md</c>, "Ingest rules".</summary>
    public IngestResult Ingest(SourceMessage message, ExtractedAsk ask)
    {
        if (message.SourceId != ask.SourceId)
            throw new ArgumentException("Ask and message have different source ids.", nameof(ask));
        if (TracksSent(message)) return IngestSent(message, [ask]).Single();
        return store.Atomic(() => ChaseIfNoAsk(message, WithReplies(IngestCore(message, ask, message.SourceId, mergeByConversation: true))));
    }

    /// <summary>
    /// Ingests every ask an extractor found in one message, atomically. Only <see cref="ExtractionStatus.Completed"/>
    /// results belong here; retrying and failures are the pipeline's job. With several asks (a Teams digest), each
    /// ask is keyed <c>SourceId</c>, <c>SourceId#1</c>, <c>SourceId#2</c>… by position, and none merges by
    /// conversation, since one message's conversation id would lump unrelated asks together.
    /// </summary>
    /// <param name="ownerFlagged">
    /// The owner flagged this message, so it always ends as an open task: one they had closed (done, dropped or
    /// "not mine") is reopened instead of the message being ignored.
    /// </param>
    /// <param name="bodyOfSubjectTask">
    /// The pipeline made a task from this message's subject while its body was withheld, and this is the body's read:
    /// that task takes the real ask (see "Subject-only tasks" in docs/CORE.md).
    /// </param>
    public IReadOnlyList<IngestResult> Ingest(SourceMessage message, ExtractionResult result, bool ownerFlagged = false,
        bool bodyOfSubjectTask = false)
    {
        if (result.SourceId != message.SourceId)
            throw new ArgumentException("Result and message have different source ids.", nameof(result));
        if (result.Status != ExtractionStatus.Completed)
            throw new ArgumentException($"Only completed extractions can be ingested, not {result.Status}.", nameof(result));
        if (result.Asks.Any(a => a.SourceId != message.SourceId && !a.SourceId.StartsWith(message.SourceId + "#", StringComparison.Ordinal)))
            throw new ArgumentException("An ask and the message have different source ids.", nameof(result));
        if (TracksSent(message)) return IngestSent(message, result.Asks, ownerFlagged);

        // An empty forward's text was written by someone else (EmptyForward): the forwarder asks, and its ask never
        // merges into an open task of the thread (which would put it in Now), so a new one waits in triage.
        var forward = EmptyForward.Is(message);
        if (forward) result = result with { Asks = result.Asks.Select(a => a.IsAsk ? a with { Requester = message.From } : a).ToList() };
        // A digest's one chat ask (its own SourceId#chat id) is no follow-up of an earlier digest: no merge.
        var single = result.Asks.Count == 1 && result.Asks[0].SourceId == message.SourceId;
        var results = store.Atomic(() => WaitingFromMail(message.SourceId) is { } waiting && (waiting.IsOpen || !ownerFlagged)
            // Sent mail that made a waiting task while waiting was on, read as ordinary mail now it's off: the owner is
            // waiting on it, not owing it, so it makes no owed task (the mirror of IngestSent's OwedFromMail). A closed
            // waiting task flagged again is not that: waiting tasks show nowhere with waiting off, so a flag (which
            // always ends as an open task) takes the owed path.
            ? [new IngestResult(IngestOutcome.AlreadySeen, waiting)]
            : result.Asks
            .Select((ask, i) => WithReplies(IngestCore(message, ask, Key(message, ask, i), mergeByConversation: single,
                ownerFlagged, bodyOfSubjectTask, hold: forward)))
            .ToList());
        // No ask found (or none worth a task): a short bump ("Any update?") on an open owed thread is still a chase.
        return results.All(r => r.Outcome is IngestOutcome.NotAnAsk or IngestOutcome.LowConfidence)
            ? NoteChase(message) is { } chased ? [new IngestResult(IngestOutcome.Updated, chased)] : results
            : results;
    }

    private IngestResult ChaseIfNoAsk(SourceMessage message, IngestResult r) =>
        r.Outcome is IngestOutcome.NotAnAsk or IngestOutcome.LowConfidence && NoteChase(message) is { } chased
            ? new IngestResult(IngestOutcome.Updated, chased) : r;

    /// <summary>
    /// A message from someone else (not the owner's, not automated or bulk) on the thread of an open owed task, newer than
    /// the task's ask and its last chase, is a chase on it even when it holds no ask ("Any update?", "?"): the task
    /// gets <see cref="TaskItem.ChasedAt"/> and a history line, no new task. A snoozed task wakes, as with any chaser.
    /// Returns the task, or null when nothing applied. Safe to repeat.
    /// </summary>
    [System.Text.RegularExpressions.GeneratedRegex(
        @"^(automatic reply|auto[- ]?reply|autoreply|out of office|accepted|declined|tentative|tentatively accepted|undeliverable|delivery (status notification|has failed)|mail delivery (failed|subsystem)|returned mail|failure notice)\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex NotAChase { get; }

    public TaskItem? NoteChase(SourceMessage message)
    {
        if (message.Kind != SourceKind.Email || string.IsNullOrWhiteSpace(message.ConversationId)) return null;
        if (message.FromAddress is { Length: > 0 } from && Options.OwnerAddresses.Contains(from.Trim(), StringComparer.OrdinalIgnoreCase)) return null;
        if (AutomatedSender.IsAutomated(message.FromAddress ?? message.From) || MailNoise.BulkKinds(message.Body) >= 2) return null;
        // Auto-replies, calendar responses and bounces are no one asking again.
        if (NotAChase.IsMatch(message.Subject.Trim()) || MailNoise.IsLeaveNotice(message.Body)) return null;
        return store.Atomic(() =>
        {
            var task = store.FindByConversation(message.ConversationId, TaskDirection.Owed)
                .Where(t => t.IsOpen && t.Direction == TaskDirection.Owed && !t.NotMine && message.ReceivedAt > t.AskedAt
                    && message.ReceivedAt > (t.NewestSourceAt ?? t.AskedAt) && message.ReceivedAt > t.LastTouchedAt
                    && !(t.ChasedAt >= message.ReceivedAt))
                .OrderByDescending(t => t.AskedAt).ThenBy(t => t.Id).FirstOrDefault();
            if (task is null) return null;
            var snoozed = task.State == TaskState.Snoozed;
            var chased = task with
            {
                ChasedAt = message.ReceivedAt,
                Progress = task.Progress == TaskProgress.Waiting ? TaskProgress.None : task.Progress,
                State = snoozed ? TaskState.Active : task.State,
                SnoozedUntil = snoozed ? null : task.SnoozedUntil,
                CarriedOverTo = snoozed ? null : task.CarriedOverTo,
            };
            Save(chased, TaskEventCause.Mail, message.SourceId, message.ReceivedAt);
            return chased;
        });
    }

    /// <summary>Whether a task, open or closed, has this message as a source (any of its asks).</summary>
    public bool HasTaskFrom(string sourceId) =>
        store.FindBySourceId(sourceId) is not null || store.FindBySourceIdPrefix(sourceId + "#") is not null;

    /// <summary>The stored source key for the <paramref name="index"/>th ask of a message.</summary>
    public static string AskKey(string sourceId, int index) => index == 0 ? sourceId : $"{sourceId}#{index}";

    /// <summary>
    /// An ask with its own id (a digest chat: <c>SourceId#chat</c>) is keyed by it, so it is the same task however
    /// many of the digest's other chats the model found asks in this time; others by position (<see cref="AskKey"/>).
    /// </summary>
    private static string Key(SourceMessage message, ExtractedAsk ask, int index) =>
        ask.SourceId != message.SourceId ? ask.SourceId : AskKey(message.SourceId, index);

    /// <param name="cause">Who a new task's history says made it: <see cref="TaskEventCause.Mail"/>, or
    /// <see cref="TaskEventCause.Owner"/> for an item the owner kept from Copilot.</param>
    /// <param name="hold">An ask that must wait in triage (an empty forward): it keeps its thread but never merges into
    /// an open task of it. The closed-late rule still applies.</param>
    private IngestResult IngestCore(SourceMessage message, ExtractedAsk ask, string key, bool mergeByConversation,
        bool flagged = false, bool bodyOfSubjectTask = false, TaskEventCause cause = TaskEventCause.Mail, bool hold = false)
    {
        if (store.FindBySourceId(key) is { } seen)
        {
            if (flagged && !seen.IsOpen) return Reopen(seen, key, receivedAt: message.ReceivedAt);
            if (bodyOfSubjectTask && ask.IsAsk && key == message.SourceId && seen.IsOpen)
            {
                if (IsSubjectOnly(seen, message)) return FromBody(seen, message, ask);
                // The subject task had merged into its conversation's task: the body's ask merges in as a follow-up.
                if (seen.SourceIds.Count > 1)
                {
                    var merged = MergeFollowUp(seen, message, ask, key) with { SourceIds = seen.SourceIds };
                    if (merged == seen) return new(IngestOutcome.AlreadySeen, seen);
                    Save(merged, TaskEventCause.Mail, key, message.ReceivedAt);
                    return new(IngestOutcome.Updated, merged);
                }
            }
            return new(IngestOutcome.AlreadySeen, seen);
        }
        if (!ask.IsAsk) return new(IngestOutcome.NotAnAsk, null);
        if (ask.Confidence < Options.MinConfidence) return new(IngestOutcome.LowConfidence, null);

        var conversation = mergeByConversation && !string.IsNullOrEmpty(message.ConversationId)
            ? message.ConversationId
            : null;
        // Each thing the owner adds at the meeting prompt is its own task: the meeting id is kept (HasMeetingTask),
        // but actions from one meeting never merge or attach to a closed one.
        // Incoming mail is about tasks the owner owes: it never merges into, attaches to or is blocked by a task waiting
        // on someone else on the same thread (docs/SENT-ITEMS.md, F7 "Ingest").
        var thread = conversation is null || message.Kind == SourceKind.Meeting ? []
            : store.FindByConversation(conversation, direction: null).Where(t => t.Direction == TaskDirection.Owed).ToList();
        var open = thread.FirstOrDefault(t => t.IsOpen);

        if (open is not null && !hold)
        {
            var updated = MergeFollowUp(open, message, ask, key);
            Save(updated, TaskEventCause.Mail, key, message.ReceivedAt);
            return new(IngestOutcome.Updated, updated);
        }

        // Sent before the owner closed the task, but ingested late (pipeline backlog): it was part of what they
        // closed, so don't reopen or duplicate.
        if (thread.Where(t => t.ClosedAt >= message.ReceivedAt).MaxBy(t => t.ClosedAt) is { } closed)
        {
            if (flagged) return Reopen(closed, key, message, ask);
            var attached = WithSource(closed, key, message.ReceivedAt);
            Save(attached, TaskEventCause.Mail, key, message.ReceivedAt);
            return new(IngestOutcome.AttachedToClosed, attached);
        }

        // Rule 6: a new ask on a thread whose earlier owed task was marked Done links to the newest closed Done task.
        // Dropped tasks don't link (the owner chose not to do them, rather than having finished them).
        var follows = open is null
            ? thread.Where(t => t.State == TaskState.Done && t.ClosedAt is not null)
                .OrderByDescending(t => t.ClosedAt)
                .ThenByDescending(t => t.CreatedAt)
                .ThenBy(t => t.Id)
                .FirstOrDefault()?.Id
            : null;
        var summary = Summarise(ask, message);
        var now = UtcNow; // one read: a new task's LastTouchedAt equals its CreatedAt, which is how "never acted on" shows
        var task = new TaskItem
        {
            Id = Guid.NewGuid(),
            Summary = summary,
            Requester = Requester(ask, message),
            SourceKind = message.Kind,
            SourceIds = [key],
            ConversationId = conversation,
            CreatedAt = now,
            AskedAt = message.ReceivedAt,
            NewestSourceAt = message.ReceivedAt,
            DueAt = ask.DueAt,
            Effort = ask.Effort,
            State = TaskState.New,
            // Starts at the ask's own time (never in the future), so a chaser that came before Task ran still reads as one.
            // OwnerHasActed stays false: it needs LastTouchedAt past CreatedAt.
            LastTouchedAt = message.ReceivedAt < now ? message.ReceivedAt : now,
            Notes = CapturedNotes(message, summary),
            FollowsTaskId = follows,
        };
        task = WithContact(task, message, ask);
        Save(task, cause);
        return new(IngestOutcome.Created, task);
    }

    /// <summary>
    /// A flag on the mail of a closed task brings it back as Active, marked "Flagged again" (the owner's last action
    /// stays as it was, so the mark shows until they act on it). When the flagged mail is a new message in the
    /// conversation (<paramref name="message"/> and <paramref name="ask"/> given), the task takes that message's ask:
    /// its summary, due date, requester and effort, since the old ask is the one the owner closed.
    /// </summary>
    private IngestResult Reopen(TaskItem closed, string key, SourceMessage? message = null, ExtractedAsk? ask = null,
        DateTimeOffset? receivedAt = null)
    {
        // A flagged mail older than the task's newest message reopens it but doesn't carry its ask: the later one stands.
        var late = message is not null && IsLate(closed, message);
        var reopened = (closed.SourceIds.Contains(key) ? closed : WithSource(closed, key, message?.ReceivedAt)) with
        {
            State = TaskState.Active,
            ClosedAt = null,
            NotMine = false,
            SnoozedUntil = null,
            CarriedOverTo = null,
            FlaggedAt = UtcNow,
        };
        // A waiting task flagged again waits afresh from the flag: an earlier answer no longer counts, and chases start over.
        if (closed.Direction == TaskDirection.Waiting)
            reopened = reopened with
            {
                AnsweredAt = null,
                AnsweredId = null,
                Chases = 0,
                ChaseAt = AddWorkingDays(UtcNow, ChaseAfterWorkingDays, clock.LocalTimeZone),
            };
        if (message is not null && ask is not null && !late)
            reopened = reopened with
            {
                Summary = Summarise(ask, message),
                Requester = Requester(ask, message) ?? closed.Requester,
                DueAt = ask.DueAt,
                Effort = ask.Effort == Effort.Unknown ? closed.Effort : ask.Effort,
                // A correction was about the closed ask: it says nothing about this one's words or size.
                ModelEffort = null,
                AskedAt = message.ReceivedAt,
                ChasedAt = null,
                // A reply to the closed ask says nothing about this one; replies kept since it came are matched again.
                RepliedAt = null,
                ReplyId = null,
            };
        if (message is not null && ask is not null && !late) reopened = WithContact(reopened, message, ask);
        Save(reopened, TaskEventCause.Mail, key, message?.ReceivedAt ?? receivedAt);
        return new(IngestOutcome.Reopened, reopened);
    }

    /// <summary>
    /// The task the pipeline made from a flagged mail's subject alone (its body was withheld), untouched since:
    /// only this message, still new, no due date or effort, and the owner hasn't acted on it.
    /// </summary>
    private static bool IsSubjectOnly(TaskItem task, SourceMessage message) =>
        task is { State: TaskState.New, DueAt: null, Effort: Effort.Unknown, Notes: null } &&
        task.SourceIds.Count == 1 && task.LastTouchedAt <= task.CreatedAt &&
        task.Summary == SubjectSummary(message);

    /// <summary>The summary of a task made from a flagged mail's subject alone (the pipeline's fallback ask).</summary>
    public static string SubjectSummary(SourceMessage message) =>
        string.IsNullOrWhiteSpace(message.Subject) ? "Flagged mail" : message.Subject.Trim();

    /// <summary>The body was read after all: the subject-only task takes the real ask (summary, requester, due, effort, notes).</summary>
    private IngestResult FromBody(TaskItem task, SourceMessage message, ExtractedAsk ask)
    {
        var summary = Summarise(ask, message);
        var updated = task with
        {
            Summary = summary,
            Requester = Requester(ask, message) ?? task.Requester,
            DueAt = ask.DueAt,
            Effort = ask.Effort,
            Notes = CapturedNotes(message, summary),
        };
        updated = WithContact(updated, message, ask);
        if (updated == task) return new(IngestOutcome.AlreadySeen, task);
        Save(updated, TaskEventCause.Mail, message.SourceId, message.ReceivedAt);
        return new(IngestOutcome.Updated, updated);
    }

    /// <summary>
    /// The contact of a task that takes this message's ask (created, reopened with it, or a subject task taking the
    /// body's ask). An ask with no requester of its own keeps the task's contact. Merges keep theirs, unless the task
    /// had no requester before.
    /// </summary>
    private TaskItem WithContact(TaskItem task, SourceMessage message, ExtractedAsk ask)
    {
        if (Requester(ask, message) is null) return task;
        StartContacts();
        var (contact, address) = _contacts.Resolve(message, ask, task.Requester, Options, task.ContactId);
        // The same contact keeps the address it was seen with when this ask names it without one.
        return task with
        {
            ContactId = contact,
            RequesterAddress = address ?? (contact is not null && contact == task.ContactId ? task.RequesterAddress : null),
        };
    }

    /// <summary>The task already has a newer message than this one (it arrived late, e.g. from the late sweep or "Read older mail").</summary>
    private static bool IsLate(TaskItem task, SourceMessage message) =>
        message.ReceivedAt < (task.NewestSourceAt ?? task.AskedAt);

    /// <summary>
    /// Adds a source id keeping the newest message's id last: a message older than the newest goes in before it.
    /// <paramref name="receivedAt"/> null (no message known) appends.
    /// </summary>
    private static TaskItem WithSource(TaskItem task, string key, DateTimeOffset? receivedAt)
    {
        var newest = task.NewestSourceAt ?? task.AskedAt;
        var ids = task.SourceIds.ToList();
        if (receivedAt is { } at && at < newest && ids.Count > 0) ids.Insert(ids.Count - 1, key);
        else ids.Add(key);
        return task with { SourceIds = ids, NewestSourceAt = receivedAt is { } r && r > newest ? r : newest };
    }

    private TaskItem MergeFollowUp(TaskItem task, SourceMessage message, ExtractedAsk ask, string key)
    {
        // A message older than the task's newest one adds nothing to how urgent the task is now: its due date, chaser
        // and summary are stale next to the later ones. It is recorded as a source and only fills what is still
        // unknown (a missing due date, effort, requester); that never wakes a snoozed task.
        var late = IsLate(task, message);
        var urgencyRaised = !late && ask.DueAt is { } due && (task.DueAt is null || due < task.DueAt);
        // A message newer than the owner's last action is a chaser ("any update?").
        var chaser = !late && message.ReceivedAt > task.LastTouchedAt;
        var merged = WithSource(task, key, message.ReceivedAt) with
        {
            AskedAt = message.ReceivedAt < task.AskedAt ? message.ReceivedAt : task.AskedAt,
            DueAt = urgencyRaised || (late && task.DueAt is null) ? ask.DueAt : task.DueAt,
            Effort = task.Effort == Effort.Unknown ? ask.Effort : task.Effort,
            Requester = task.Requester ?? Requester(ask, message),
            ChasedAt = chaser && !(task.ChasedAt >= message.ReceivedAt) ? message.ReceivedAt : task.ChasedAt,
        };
        if (task.Requester is null && merged.Requester is not null) merged = WithContact(merged, message, ask);
        // A mail received after the owner's last action (so after they set Waiting), not the owner's own, ends the wait.
        if (merged.Progress == TaskProgress.Waiting && chaser && message.Kind != SourceKind.Sent)
            merged = merged with { Progress = TaskProgress.None };
        // A snoozed task that was chased, or whose deadline moved closer, comes back now.
        return (urgencyRaised || chaser) && merged.State == TaskState.Snoozed
            ? merged with { State = TaskState.Active, SnoozedUntil = null, CarriedOverTo = null }
            : merged;
    }

    private static string Summarise(ExtractedAsk ask, SourceMessage message) =>
        !string.IsNullOrWhiteSpace(ask.Summary) ? ask.Summary.Trim()
        : !string.IsNullOrWhiteSpace(message.Subject) ? message.Subject.Trim()
        : "(no summary)";

    /// <summary>
    /// Text the owner captured themselves (typed, pasted, spoken, from a meeting or the screen) is kept whole as the
    /// task's note: the summary is one line of it. Mail and Teams digests stay in Outlook and are not copied.
    /// </summary>
    private static string? CapturedNotes(SourceMessage message, string summary)
    {
        if (message.Kind is not (SourceKind.ManualCapture or SourceKind.Meeting or SourceKind.Voice or SourceKind.ScreenCapture or SourceKind.Copilot))
            return null;
        var body = message.Body.Replace("\r\n", "\n").Trim();
        var text = ScreenCapture.ScreenSource.StripContextLine(body);
        // A one-line screen capture keeps only its "[Screen: …]" line, not the title again.
        if (text.Length < body.Length && CaptureText.Notes(text, summary) is null) return body.Split('\n', 2)[0].Trim();
        return CaptureText.Notes(body, summary);
    }

    private static string? Requester(ExtractedAsk ask, SourceMessage message) =>
        !string.IsNullOrWhiteSpace(ask.Requester) ? ask.Requester.Trim()
        : !string.IsNullOrWhiteSpace(message.From) ? message.From.Trim()
        : null;

    // ---- Owner replies (F6: close on reply) ----

    /// <summary>
    /// Records a mail the owner sent (<see cref="SourceKind.Sent"/>, from the pipeline's <c>OnRead</c>, repeats included)
    /// and matches it against the open tasks of its thread (docs/SENT-ITEMS.md, F6 rules 1 to 5): the winning task's
    /// <see cref="TaskItem.RepliedAt"/> and <see cref="TaskItem.ReplyId"/> are set and a <see cref="TaskEventKind.Replied"/>
    /// timeline line ("You replied") is appended, while nothing else on the task changes (not state, rank, snooze or
    /// <see cref="TaskItem.LastTouchedAt"/>). Returns how many tasks it reached. Idempotent: an entry id already kept
    /// does nothing. Mail that isn't the owner's reply is not kept: a forward (rule 3) or one from another sender
    /// (rule 4), one with no thread, one older than <see cref="ReplyRules.Keep"/>. Does nothing while
    /// <see cref="CoreOptions.OfferDoneOnReply"/> is off.
    /// </summary>
    public int NoteOwnerReply(SourceMessage sent)
    {
        if (!Options.OfferDoneOnReply || sent.Kind != SourceKind.Sent) return 0;
        if (string.IsNullOrWhiteSpace(sent.SourceId) || string.IsNullOrWhiteSpace(sent.ConversationId)) return 0;
        if (ReplyRules.IsForward(sent.Subject) || !ReplyRules.FromOwner(sent, Options)) return 0;
        if (Options.TrackWaiting && Options.OfferDoneOnReplySince is { } since && sent.ReceivedAt < since) return 0;
        return store.Atomic(() =>
        {
            PurgeReplies(force: true);
            if (sent.ReceivedAt < UtcNow - ReplyRules.Keep) return 0;
            var to = string.Join("; ", sent.To.Where(n => !string.IsNullOrWhiteSpace(n)).Select(ReplyRules.RecipientName)
                .Where(n => n.Length > 0));
            var kept = store.AddOwnerReply(new OwnerReply(sent.SourceId, sent.ConversationId, sent.ReceivedAt,
                to.Length == 0 ? null : to, UtcNow));
            return kept ? Rematch(sent.ConversationId).Count : 0;
        });
    }

    private DateTimeOffset _lastPurge = DateTimeOffset.MinValue;

    /// <summary>
    /// Deletes the replies older than <see cref="ReplyRules.Keep"/>. Not gated by the switch: replies kept while it was
    /// on still expire after it goes off. Runs with every reply read and, at most once an hour, from
    /// <see cref="WakeSnoozed"/> (every list the UI loads), so a quiet or switched-off app still clears them.
    /// </summary>
    private void PurgeReplies(bool force = false)
    {
        var now = UtcNow;
        if (!force && now - _lastPurge < TimeSpan.FromHours(1)) return;
        _lastPurge = now;
        store.PurgeOwnerReplies(now - ReplyRules.Keep);
    }

    /// <summary>
    /// Matches every reply kept for a thread against its open tasks (rules 1, 2 and 5): a reply goes to the open
    /// email task asked at or before it, the one asked latest (ties: the lowest id). A task takes a reply only when it
    /// is newer than the one it has, so running this again changes nothing. Returns the tasks that changed.
    /// </summary>
    private HashSet<Guid> Rematch(string conversationId)
    {
        var changed = new HashSet<Guid>();
        if (!Options.OfferDoneOnReply) return changed;
        var replies = store.OwnerRepliesIn(conversationId);
        if (replies.Count == 0) return changed;
        var open = store.FindByConversation(conversationId, direction: null)
            .Where(t => t.IsOpen && t.SourceKind == SourceKind.Email && t.Direction == TaskDirection.Owed).ToList();
        var matched = new List<(Guid TaskId, OwnerReply Reply)>();
        foreach (var reply in replies)
        {
            var target = open.Where(t => reply.SentAt >= t.AskedAt)
                .OrderByDescending(t => t.AskedAt).ThenBy(t => t.Id).FirstOrDefault();
            if (target is null || target.RepliedAt is { } had && had >= reply.SentAt) continue;
            open[open.FindIndex(t => t.Id == target.Id)] = target with { RepliedAt = reply.SentAt, ReplyId = reply.EntryId };
            changed.Add(target.Id);
            matched.Add((target.Id, reply));
        }
        foreach (var id in changed) Save(open.Single(t => t.Id == id), TaskEventCause.Mail);
        if (matched.Count > 0)
        {
            var seenByTask = new Dictionary<Guid, HashSet<string>>();
            foreach (var (taskId, reply) in matched)
            {
                if (!seenByTask.TryGetValue(taskId, out var seen))
                {
                    seen = store.Events(taskId)
                        .Where(e => e.Kind == TaskEventKind.Replied && e.SourceId is not null)
                        .Select(e => e.SourceId!)
                        .ToHashSet(StringComparer.Ordinal);
                    seenByTask[taskId] = seen;
                }
                if (!seen.Add(reply.EntryId)) continue;
                store.AppendEvent(new TaskEvent
                {
                    TaskId = taskId,
                    At = UtcNow,
                    Kind = TaskEventKind.Replied,
                    Cause = TaskEventCause.Mail,
                    SourceId = reply.EntryId,
                    SourceAt = reply.SentAt,
                    Text = reply.ToText,
                });
            }
        }
        return changed;
    }

    /// <summary>A task an ingest made, changed or reopened takes the replies already kept for its thread.</summary>
    private IngestResult WithReplies(IngestResult result) =>
        result.Task is { ConversationId: { Length: > 0 } conversation } task && Rematch(conversation).Contains(task.Id)
            ? result with { Task = store.Get(task.Id) }
            : result;

    /// <summary>
    /// Whether to offer Done on <paramref name="task"/> now: <see cref="TaskItem.ReplyOffered"/> with the switch on.
    /// Wherever the task shows (Now, lists, triage); it never changes rank or wakes a snooze.
    /// </summary>
    public bool ReplyOffered(TaskItem task) => Options.OfferDoneOnReply && task.ReplyOffered;

    /// <summary>
    /// The To recipients' names the offered reply was read with, when they were (the guarded read; with the guard closed
    /// none are read, so this is null), as "Sam Rivers; Pat Lee". Null for a task with no reply or a reply already purged.
    /// </summary>
    public string? ReplyRecipients(TaskItem task) =>
        task is { ConversationId: { Length: > 0 } conversation, ReplyId: { Length: > 0 } entry }
            ? store.OwnerRepliesIn(conversation).FirstOrDefault(r => r.EntryId == entry)?.ToText
            : null;

    /// <summary>
    /// Finds the open owed email task on <paramref name="sent"/>'s conversation that should receive an auto timeline
    /// and status update, or null when the sent mail is ineligible, already processed, or has no matching task.
    /// </summary>
    public TaskItem? FindSentUpdateTarget(SourceMessage sent)
    {
        if ((!Options.OfferDoneOnReply && !Options.TrackWaiting) || sent.Kind != SourceKind.Sent) return null;
        if (string.IsNullOrWhiteSpace(sent.SourceId) || string.IsNullOrWhiteSpace(sent.Body) || string.IsNullOrWhiteSpace(sent.ConversationId))
            return null;
        if (!ReplyRules.FromOwner(sent, Options)) return null;
        if (!Options.TrackWaiting && Options.OfferDoneOnReplySince is { } since && sent.ReceivedAt < since) return null;
        if (store.HasSentUpdate(sent.SourceId)) return null;

        return store.FindByConversation(sent.ConversationId, TaskDirection.Owed)
            .Where(t => t.IsOpen && t.SourceKind == SourceKind.Email && sent.ReceivedAt >= t.AskedAt)
            .OrderByDescending(t => t.AskedAt)
            .ThenBy(t => t.Id)
            .FirstOrDefault();
    }

    /// <summary>
    /// Applies a classified sent-mail update to <paramref name="taskId"/> inside a single transaction: optionally
    /// advances <see cref="TaskItem.Progress"/> (without touching <see cref="TaskItem.LastTouchedAt"/>), appends a
    /// mail-sourced comment when <paramref name="summary"/> is non-empty, and marks <c>sent_updates</c> so repeat
    /// sweeps (or deleting the comment) never re-apply it. Returns true if progress changed or a comment was appended.
    /// </summary>
    public bool ApplySentUpdate(Guid taskId, SourceMessage sent, TaskProgress? newProgress, string? summary)
    {
        if (string.IsNullOrWhiteSpace(sent.SourceId)) return false;
        return store.Atomic(() =>
        {
            if (store.HasSentUpdate(sent.SourceId)) return false;

            var task = store.Get(taskId);
            if (task is null || !task.IsOpen)
            {
                store.MarkSentUpdate(sent.SourceId, null, UtcNow);
                return false;
            }

            var nextProgress = (task.Progress, newProgress) switch
            {
                (TaskProgress.None, TaskProgress.InProgress) => TaskProgress.InProgress,
                (TaskProgress.None, TaskProgress.Waiting) => TaskProgress.Waiting,
                (TaskProgress.InProgress, TaskProgress.Waiting) => TaskProgress.Waiting,
                (TaskProgress.Waiting, TaskProgress.InProgress) => TaskProgress.InProgress,
                _ => (TaskProgress?)null,
            };

            var changed = false;
            if (nextProgress is { } p)
            {
                Save(task with { Progress = p }, TaskEventCause.Mail, sent.SourceId, sent.ReceivedAt);
                changed = true;
            }

            if (!string.IsNullOrWhiteSpace(summary))
            {
                store.AppendEvent(new TaskEvent
                {
                    TaskId = task.Id,
                    At = UtcNow,
                    Kind = TaskEventKind.Comment,
                    Cause = TaskEventCause.Mail,
                    SourceId = sent.SourceId,
                    SourceAt = sent.ReceivedAt,
                    Text = CaptureText.Cut(summary.Trim(), CaptureText.NotesLength, CaptureText.CutMarker),
                });
                changed = true;
            }

            store.MarkSentUpdate(sent.SourceId, taskId, UtcNow);
            return changed;
        });
    }

    // ---- Queries ----

    /// <summary>The top active task and the next two. Wakes any snooze that has run out first.</summary>
    public NowView Now(bool energyLow = false)
    {
        if (Options.TrackWaiting) return store.Atomic(() => NowWithWaiting(RankActive(energyLow)));
        var ranked = RankActive(energyLow);
        return new NowView(ranked.FirstOrDefault(), ranked.Skip(1).Take(2).ToList());
    }

    /// <summary>All active tasks, ranked.</summary>
    public IReadOnlyList<RankedTask> RankActive(bool energyLow = false) => store.Atomic(() =>
    {
        WakeSnoozed();
        return NewRanker().Rank(store.ListByState(TaskDirection.Owed, TaskState.Active), energyLow);
    });

    /// <summary>The active tasks of one contact, ranked as in the full list.</summary>
    public IReadOnlyList<RankedTask> RankActive(Guid contactId, bool energyLow = false) =>
        RankActive(energyLow).Where(r => r.Item.ContactId == contactId).ToList();

    /// <summary>
    /// Contacts with active tasks, most first, then by name. Each count is what <see cref="RankActive(Guid, bool)"/>
    /// lists for that contact.
    /// </summary>
    public IReadOnlyList<ContactActiveTasks> ActiveTasksByContact() => store.Atomic(() =>
    {
        WakeSnoozed();
        var byContact = store.ListByState(direction: null, TaskState.Active)
            .Where(t => t.ContactId is not null)
            .ToLookup(t => t.ContactId!.Value);
        var keys = _contactStore.AllKeys();
        return _contactStore.All()
            .Where(c => byContact.Contains(c.Id))
            .Select(c => new ContactActiveTasks(c, byContact[c.Id].Count(t => t.Direction == TaskDirection.Owed),
                keys.GetValueOrDefault(c.Id)?.FirstOrDefault(k => k.Kind == ContactKeyKind.Address)?.Value,
                byContact[c.Id].Count(t => t.Direction == TaskDirection.Waiting),
                byContact[c.Id].Count(t => t.Direction == TaskDirection.Owed && t.Progress == TaskProgress.Waiting)))
            .OrderByDescending(c => c.Active)
            .ThenBy(c => c.Contact.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    });

    /// <summary>Every contact, with its keys, in no particular order.</summary>
    public IReadOnlyList<ContactWithKeys> ContactsWithKeys() => store.Atomic(() =>
    {
        var keys = _contactStore.AllKeys();
        return (IReadOnlyList<ContactWithKeys>)_contactStore.All()
            .Select(c => new ContactWithKeys(c, keys.GetValueOrDefault(c.Id) ?? [])).ToList();
    });

    /// <summary>Each contact's most frequent category on its open tasks, where it has one.</summary>
    public IReadOnlyDictionary<Guid, string> PrimaryCategoriesByContact() => _contactStore.PrimaryCategories();

    /// <summary>Caches what an address book lookup found for a contact (null: nothing), stamped now. False if it is gone.</summary>
    public bool SetContactOrgInfo(Guid contactId, ContactOrgInfo? info) => _contactStore.SetOrgInfo(
        contactId, info?.Department, info?.JobTitle, info?.Company, info?.ManagerAddress, clock.GetUtcNow());

    /// <summary>
    /// Caches what an address book lookup for <paramref name="address"/> found, stamped now, only while the contact
    /// still holds that address (a split or edit since the lookup began must not get another person's details).
    /// </summary>
    public bool SetContactOrgInfo(Guid contactId, string address, ContactOrgInfo? info) => store.Atomic(() =>
        _contactStore.FindByKey(ContactKeyKind.Address, address).Any(c => c.Id == contactId)
        && SetContactOrgInfo(contactId, info));

    /// <summary>Sets or clears the owner's short personal memo on a contact. False if it is gone.</summary>
    public bool SetContactMemo(Guid contactId, string? memo) => _contactStore.SetMemo(contactId, memo);

    /// <summary>The weights the owner can give a contact.</summary>
    public static IReadOnlyList<double> ContactWeights { get; } = [0.5, 1, 1.5, 2, 3];

    /// <summary>Sets a contact's ranking weight, one of <see cref="ContactWeights"/> (1 is stored as unset). False if
    /// the contact is gone.</summary>
    public bool SetContactWeight(Guid contactId, double weight)
    {
        if (!ContactWeights.Contains(weight))
            throw new ArgumentOutOfRangeException(nameof(weight), "Not one of the contact weights.");
        return store.Atomic(() => _contactStore.Get(contactId) is { } c && _contactStore.Update(
            c with { Weight = weight == 1 ? null : weight, Confirmed = true, UpdatedAt = clock.GetUtcNow() }));
    }

    /// <summary>Proactively adds a contact with optional email and priority weight (1 is stored as unset), in one
    /// transaction. Validates name, email, owner identity, and duplicate emails.</summary>
    public AddContactResult AddContact(string name, string? email = null, double weight = 1.0) =>
        _contactEditor.AddContact(name, email, weight, Options);

    /// <summary>
    /// Open tasks (new, active, snoozed) matching every word of <paramref name="text"/> (see <see cref="TaskStore.Search"/>),
    /// optionally one contact's: the active ones first, ranked as in the full list, then the others, last touched first.
    /// Tasks the owner owes only: the open waiting tasks (F7) are <see cref="SearchWaiting"/>'s.
    /// </summary>
    public IReadOnlyList<SearchHit> SearchOpen(string? text, Guid? contactId = null, bool energyLow = false, Guid? categoryId = null) => store.Atomic(() =>
    {
        var ranked = RankActive(energyLow); // wakes snoozed tasks first
        var found = store.Search(text, contactId, closed: false, TaskDirection.Owed, categoryId: categoryId);
        var ids = found.Select(t => t.Id).ToHashSet();
        return (IReadOnlyList<SearchHit>)ranked.Where(r => ids.Contains(r.Item.Id)).Select(r => new SearchHit(r.Item, r.Explanation))
            .Concat(found.Where(t => t.State != TaskState.Active).OrderByDescending(t => t.LastTouchedAt).ThenBy(t => t.Id)
                .Select(t => new SearchHit(t, null)))
            .ToList();
    });

    /// <summary>A page of done and dropped tasks matching <paramref name="text"/>, newest closed first. With
    /// <see cref="CoreOptions.TrackWaiting"/> on, the waiting tasks the owner closed are among them (S9b); off, owed tasks only.</summary>
    public ClosedSearch SearchClosed(string? text, Guid? contactId, int limit, int offset = 0, Guid? categoryId = null) => store.Atomic(() =>
    {
        var rows = store.Search(text, contactId, closed: true, Options.TrackWaiting ? null : TaskDirection.Owed, limit + 1, offset, categoryId);
        return new ClosedSearch(rows.Take(limit).ToList(), rows.Count > limit);
    });

    /// <summary>Every task in every state, for export.</summary>
    public IReadOnlyList<TaskItem> AllTasks() => store.Atomic(() => store.All(direction: null));

    /// <summary>Tasks waiting for morning triage: asked again first, then oldest ask first.</summary>
    public IReadOnlyList<TaskItem> TriageQueue() =>
        store.ListByState(TaskDirection.Owed, TaskState.New)
            // Chased and Mail-after-Done asks first (newest chase first), then the rest oldest first.
            .OrderBy(t => t.AskedAgain ? 0 : 1).ThenByDescending(t => t.AskedAgainAt ?? DateTimeOffset.MinValue)
            .ThenBy(t => t.AskedAt).ThenBy(t => t.CreatedAt).ThenBy(t => t.Id).ToList();

    /// <summary>What carries over: active tasks still open at the end of the day, ranked.</summary>
    public IReadOnlyList<RankedTask> EndOfDay() => RankActive();

    /// <summary>Snoozed tasks due back at the next morning (what "carries over" after end of day).</summary>
    public IReadOnlyList<TaskItem> WaitingForMorning()
    {
        var morning = NextMorning();
        return store.ListByState(TaskDirection.Owed, TaskState.Snoozed).Where(t => t.SnoozedUntil == morning).ToList();
    }

    /// <summary>
    /// The part of <see cref="WaitingForMorning"/> that an end-of-day <see cref="CarryOverToTomorrow"/> moved there,
    /// not tasks the owner snoozed to the same morning themselves. Stored, so it survives a restart.
    /// </summary>
    public IReadOnlyList<TaskItem> CarriedOverToMorning() =>
        WaitingForMorning().Where(t => t.CarriedOverTo == t.SnoozedUntil).ToList();

    /// <summary>Tasks finished today (local day), most recent first.</summary>
    public IReadOnlyList<TaskItem> DoneToday() =>
        store.ListByState(TaskDirection.Owed, TaskState.Done)
            .Where(t => t.ClosedAt is { } c && Ranker.CalendarDays(c, UtcNow) == 0)
            .OrderByDescending(t => t.ClosedAt).ToList();

    /// <summary>The weekly review: the seven local days ending today, or <paramref name="weeksBack"/> weeks earlier
    /// (see <see cref="WeeklyReview"/> for each rule). Wakes snoozes that ran out first, like the other lists.</summary>
    public WeeklyReview Review(int weeksBack = 0) => store.Atomic(() =>
    {
        WakeSnoozed();
        // Only what the review reads: done tasks closed in the week (the bounds are a day wider each side, and
        // Build picks by local day) and the open ones. Never the whole table.
        var week = ReviewWeek.Ending(WeeklyReview.LocalDay(UtcNow, clock), weeksBack);
        static DateTimeOffset Utc(DateOnly d) => new(d.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        // Owed tasks only: the review is what the owner did and owes (waiting on others is F7's own list).
        var tasks = store.ClosedBetween(Utc(week.First.AddDays(-1)), Utc(week.Last.AddDays(2)))
            .Where(t => t.Direction == TaskDirection.Owed)
            .Concat(store.ListByState(TaskDirection.Owed, TaskState.New, TaskState.Active, TaskState.Snoozed)).ToList();
        return WeeklyReview.Build(tasks, _contactStore.All().ToDictionary(c => c.Id), weeksBack, clock, store.OldestTaskTime());
    });

    /// <summary>Moves every snoozed task whose time has come back to Active. Returns how many woke.</summary>
    public int WakeSnoozed() => store.Atomic(() =>
    {
        PurgeReplies();
        var woke = 0;
        foreach (var t in store.ListByState(direction: null, TaskState.Snoozed))
        {
            if (t.SnoozedUntil is { } until && until > UtcNow) continue;
            Save(t with { State = TaskState.Active, SnoozedUntil = null, CarriedOverTo = null }, TaskEventCause.Sweep);
            woke++;
        }
        return woke;
    });

    /// <summary>When the next snoozed task wakes; null if nothing is snoozed with a time.</summary>
    public DateTimeOffset? NextSnoozeWake() =>
        store.ListByState(direction: null, TaskState.Snoozed).Select(t => t.SnoozedUntil).Where(u => u is not null).Min();

    // ---- Categories ----

    public IReadOnlyList<TaskCategory> ListCategories() => store.ListCategories();
    public TaskCategory AddCategory(string name) => store.AddCategory(name, UtcNow);
    public TaskCategory RenameCategory(Guid id, string newName) => store.RenameCategory(id, newName);
    public bool DeleteCategory(Guid id) => store.DeleteCategory(id);
    public TaskItem SetCategory(Guid taskId, Guid? categoryId) => store.SetCategory(taskId, categoryId, UtcNow);

    /// <summary>Caches the model's gist of the task's first mail (<see cref="TaskStore.SetMailGist"/>); no owner action.</summary>
    public bool SetMailGist(Guid taskId, string gist) => store.SetMailGist(taskId, gist);

    /// <summary>The kept model summary of a mail (<see cref="TaskStore.GetMailSummary"/>), or null.</summary>
    public string? GetMailSummary(string mailId) => store.GetMailSummary(mailId);

    /// <summary>Keeps the model's short summary of a mail, dated now (<see cref="TaskStore.SetMailSummary"/>).</summary>
    public void SetMailSummary(string mailId, string summary) => store.SetMailSummary(mailId, summary, clock.GetUtcNow());
    public IReadOnlyList<CategorizedTaskExample> RecentCategorizedExamples(int limit = 12) => store.RecentCategorizedExamples(limit);

    /// <summary>
    /// Non-destructively assigns an auto-classified category to an open, uncategorized task.
    /// Returns false if the task is missing, closed, already categorized, or the category no longer exists.
    /// </summary>
    public bool TryAssignAutoCategory(Guid taskId, Guid categoryId) => store.Atomic(() =>
    {
        var task = store.Get(taskId);
        if (task is null || !task.IsOpen || task.CategoryId is not null || task.CategoryManual) return false;
        if (store.GetCategory(categoryId) is null) return false;
        Save(task with { CategoryId = categoryId }, TaskEventCause.Mail);
        return true;
    });

    public TaskItem? Get(Guid id) => store.Get(id);

    /// <summary>True when a task was already captured from this meeting occurrence (the meeting prompt stores the
    /// meeting id as the conversation id), in any state. Lets the meeting-end prompt skip it after a restart.</summary>
    public bool HasMeetingTask(string meetingId) =>
        store.FindByConversation(meetingId, direction: null).Any(t => t.SourceKind == SourceKind.Meeting);

    /// <summary>The store has held at least one task, in any state (Now's first-run empty state is for when not).</summary>
    public bool HasAnyTask() => store.Any();

    /// <summary>The ranking line for one task (any state), e.g. "Due in 5 days · from Jordan · asked today".</summary>
    public string Explain(TaskItem task) => Ranker.Score(task).Explanation;

    // ---- Actions ----

    /// <summary>Triage "Keep": the task becomes active.</summary>
    public TaskItem Keep(Guid id) => store.Atomic(() =>
    {
        // Keeping a chased (or Mail-after-Done) task in triage is not acting on the chase: the mark stays until Start, a reply or another action.
        var t = Require(id);
        var kept = t with { State = TaskState.Active, SnoozedUntil = null, CarriedOverTo = null, NotMine = false, ClosedAt = null };
        if (!(t.State == TaskState.New && t.AskedAgain)) kept = kept with { LastTouchedAt = UtcNow };
        Save(kept, TaskEventCause.Owner);
        return kept;
    });

    /// <summary>The owner started work on an open task (a focus session): an owner action, so "Asked again" clears.</summary>
    public TaskItem Touch(Guid id) => store.Atomic(() => Require(id) is { IsOpen: true } ? Act(id, t => t) : Require(id));

    /// <summary>
    /// Direct-creates a task from Focus ("Make this a task") straight into <see cref="TaskState.Active"/>.
    /// When <paramref name="mailId"/> (an Outlook EntryId) is given and a task already holds that source, an open task
    /// is returned untouched (<see cref="FocusCreateOutcome.Existing"/>) and a closed task is reopened to Active
    /// (<see cref="FocusCreateOutcome.Reopened"/>).
    /// </summary>
    public FocusCreateResult CreateFromFocus(string title, string? mailId = null) =>
        CreateFromFocusCore(title, mailId, null);

    private FocusCreateResult CreateFromFocusCore(string title, string? mailId, CheckedEmail? email)
    {
        if (string.IsNullOrWhiteSpace(title))
            throw new ArgumentException("A task needs a title.", nameof(title));
        var cleanTitle = title.Trim();
        var cleanMail = email?.MailId ?? (string.IsNullOrWhiteSpace(mailId) ? null : mailId.Trim());

        return store.Atomic(() =>
        {
            if (cleanMail is not null)
            {
                var existing = store.FindBySourceId(cleanMail) ?? store.FindBySourceIdPrefix(cleanMail + "#");
                if (existing is not null)
                {
                    if (existing.IsOpen) return new FocusCreateResult(FocusCreateOutcome.Existing, existing);
                    var reopened = Act(existing.Id, t =>
                    {
                        var r = t with
                        {
                            State = TaskState.Active,
                            ClosedAt = null,
                            NotMine = false,
                            SnoozedUntil = null,
                            CarriedOverTo = null,
                            FlaggedAt = UtcNow,
                        };
                        if (t.Direction == TaskDirection.Waiting)
                            r = r with
                            {
                                AnsweredAt = null,
                                AnsweredId = null,
                                Chases = 0,
                                ChaseAt = AddWorkingDays(UtcNow, ChaseAfterWorkingDays, clock.LocalTimeZone),
                            };
                        return r;
                    });
                    return new FocusCreateResult(FocusCreateOutcome.Reopened, reopened);
                }
            }

            var now = UtcNow;
            var sourceId = cleanMail ?? $"focus-{Guid.NewGuid():N}";
            var kind = cleanMail is not null ? SourceKind.Email : SourceKind.ManualCapture;
            var sender = email?.SenderName ?? ContactResolver.Self;
            var message = new SourceMessage(sourceId, kind, sender, email?.SenderAddress, [], [], cleanTitle,
                email is null ? cleanTitle : "", email?.ReceivedAt ?? now, null);
            var ask = new ExtractedAsk(sourceId, IsAsk: true, Summary: cleanTitle, Requester: sender,
                DueAt: null, Effort: Effort.Unknown, Confidence: 1.0);
            var ingested = IngestCore(message, ask, sourceId, mergeByConversation: false, cause: TaskEventCause.Owner);
            var task = ingested.Task ?? throw new InvalidOperationException($"Focus task not created ({ingested.Outcome}).");
            if (ingested.Outcome == IngestOutcome.Created)
                task = Act(task.Id, t => t with { State = TaskState.Active });
            return new FocusCreateResult(FocusCreateOutcome.Created, task);
        });
    }

    public TaskItem Snooze(Guid id, DateTimeOffset until)
    {
        if (until <= UtcNow) throw new ArgumentOutOfRangeException(nameof(until), "Snooze time must be in the future.");
        return Act(id, t => t with
        {
            State = TaskState.Snoozed, SnoozedUntil = until, CarriedOverTo = null, NotMine = false, ClosedAt = null, OwnerSnoozes = t.OwnerSnoozes + 1,
        });
    }

    /// <summary>
    /// "Not yet" on the reply offer: an owner action that changes nothing else, so the offer ends (the reply is no longer
    /// newer than the last action) and stays gone until a later reply. Like any owner action it resets the nudge clock.
    /// </summary>
    public TaskItem NotYet(Guid id) => Act(id, t => t);

    public TaskItem SnoozeUntilNextMorning(Guid id) => Snooze(id, NextMorning());

    /// <summary>Triage "Snooze till tomorrow": always the next calendar day's morning, even before today's.</summary>
    public TaskItem SnoozeUntilTomorrowMorning(Guid id) => Snooze(id, TomorrowMorning());

    /// <summary>
    /// End of day "carry over": snoozes every active task to the next morning. It's one sweep, not an action on each
    /// task, so it doesn't count as a touch (like <see cref="MarkSurfaced"/>): nudges and chasers still fire.
    /// Returns each moved task as it was before, so Undo can <see cref="Restore"/> it.
    /// </summary>
    public IReadOnlyList<TaskItem> CarryOverToTomorrow() => store.Atomic(() =>
    {
        var morning = NextMorning();
        var before = EndOfDay().Select(r => r.Item).ToList();
        foreach (var t in before)
            Save(t with { State = TaskState.Snoozed, SnoozedUntil = morning, CarriedOverTo = morning }, TaskEventCause.Sweep);
        return (IReadOnlyList<TaskItem>)before;
    });

    public TaskItem Done(Guid id) => Act(id, t => t with
    {
        State = TaskState.Done, SnoozedUntil = null, ClosedAt = UtcNow, CarriedOverTo = null, Progress = TaskProgress.None, NotMine = false,
    });

    public TaskItem Drop(Guid id) => Act(id, t => t with
    {
        State = TaskState.Dropped, SnoozedUntil = null, ClosedAt = UtcNow, CarriedOverTo = null, Progress = TaskProgress.None, NotMine = false,
    });

    /// <summary>Drops the task and marks it not mine so Reflect can learn to skip similar asks.</summary>
    public TaskItem NotMine(Guid id) =>
        Act(id, t => t with
        {
            State = TaskState.Dropped, SnoozedUntil = null, ClosedAt = UtcNow, NotMine = true, CarriedOverTo = null,
            Progress = TaskProgress.None,
        });

    /// <summary>
    /// The owner corrects the effort. The first correction keeps the model's value in
    /// <see cref="TaskItem.ModelEffort"/>; later ones leave it, and picking that value again clears it (no longer a
    /// correction). Does nothing for the effort the task already has, or a closed task.
    /// </summary>
    public TaskItem SetEffort(Guid id, Effort effort)
    {
        if (effort is not (Effort.Quick or Effort.Medium or Effort.Large))
            throw new ArgumentOutOfRangeException(nameof(effort), effort, "Must be Quick, Medium or Large.");
        return store.Atomic(() =>
        {
            var task = Require(id);
            return task.Effort == effort || !task.IsOpen
                ? task
                : Act(id, t => t with
                {
                    Effort = effort, ModelEffort = effort == t.ModelEffort ? null : t.ModelEffort ?? t.Effort,
                });
        });
    }

    public TaskItem SetNotes(Guid id, string? notes) =>
        Act(id, t => t with { Notes = string.IsNullOrWhiteSpace(notes) ? null : CaptureText.Cut(notes, CaptureText.NotesLength, CaptureText.CutMarker) });

    /// <summary>
    /// The owner sets an open task's status (None, In progress, Waiting on someone): one <c>progress</c> history line.
    /// Does nothing for the status the task already has, or a closed task (closing resets it to None).
    /// </summary>
    public TaskItem SetProgress(Guid id, TaskProgress progress)
    {
        if (!Enum.IsDefined(progress)) throw new ArgumentOutOfRangeException(nameof(progress), progress, null);
        return store.Atomic(() =>
        {
            var task = Require(id);
            return task.Progress == progress || !task.IsOpen ? task : Act(id, t => t with { Progress = progress });
        });
    }

    /// <summary>
    /// Adds the owner's comment to a task's history (open or closed), cut to <see cref="CaptureText.NotesLength"/>, and
    /// counts as an owner action (resets nudges). Comment text stays on this device: the model never reads it.
    /// Returns the stored line. Throws for blank text.
    /// </summary>
    public TaskEvent AddComment(Guid id, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new ArgumentException("A comment needs some text.", nameof(text));
        return store.Atomic(() =>
        {
            var t = Act(id, t => t);
            var comment = new TaskEvent
            {
                TaskId = t.Id, At = UtcNow, Kind = TaskEventKind.Comment, Cause = TaskEventCause.Owner,
                Text = CaptureText.Cut(text.Trim(), CaptureText.NotesLength, CaptureText.CutMarker),
            };
            return comment with { Seq = store.AppendEvent(comment) };
        });
    }

    /// <summary>Deletes one of a task's comments for good. False: no such comment.</summary>
    public bool DeleteComment(Guid id, long seq) => store.DeleteComment(id, seq);

    /// <summary>
    /// Rewrites one of the owner's own comments in place (same seq, time and place), cut to
    /// <see cref="CaptureText.NotesLength"/> like <see cref="AddComment"/>, and counts as an owner action. Throws for blank
    /// text. False: no such comment on that task, or it isn't the owner's (mail-sourced comments and system lines stay).
    /// </summary>
    public bool EditComment(Guid id, long seq, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new ArgumentException("A comment needs some text.", nameof(text));
        var cut = CaptureText.Cut(text.Trim(), CaptureText.NotesLength, CaptureText.CutMarker);
        return store.Atomic(() =>
        {
            if (!store.UpdateComment(id, seq, cut)) return false;
            Act(id, t => t);
            return true;
        });
    }

    /// <summary>Undo of <see cref="DeleteComment"/>: puts back a copy read before it, with the same text, time and place.
    /// False: it is there already. Not an owner action on the task (deleting wasn't one).</summary>
    public bool RestoreComment(TaskEvent comment) => store.RestoreComment(comment);

    /// <summary>A task's history, newest first by the order it was written (<see cref="TaskEvent.Seq"/>), not by
    /// <see cref="TaskEvent.At"/>: backfilled lines can carry older times than ones written before them.</summary>
    public IReadOnlyList<TaskEvent> History(Guid id) => store.Events(id).Reverse().ToList();

    /// <summary>
    /// Undo: puts back the owner-controlled fields (state, status, snooze and its count, close, not-mine, last touched,
    /// carried over, a corrected effort, a waiting task's next chase and chase count) from a copy taken before an action.
    /// A comeback swept after that action (<see cref="AdvanceComebacks"/>) stays: its count is added to the copy's and its
    /// next chase is kept. Anything else ingest changed since (a
    /// chaser, a new source, the effort of a task the owner never corrected, the effort of a new ask, a reply:
    /// <see cref="TaskItem.RepliedAt"/> and <see cref="TaskItem.ReplyId"/>, which a copy would roll back, and an answer:
    /// <see cref="TaskItem.AnsweredAt"/>) is kept; the
    /// status is not, so Undo can bring back a Waiting that a mail cleared. Undo of Done puts back the old
    /// <see cref="TaskItem.LastTouchedAt"/>, which brings a reply offer back by itself.
    /// </summary>
    public TaskItem Restore(TaskItem before) => store.Atomic(() =>
    {
        var now = Require(before.Id);
        // A changed summary means a new ask took over since: the copy's effort was about the old one.
        var sameAsk = now.Summary == before.Summary;
        var corrected = sameAsk && (now.ModelEffort is not null || before.ModelEffort is not null);
        // A comeback swept after the action being undone is not the owner's to undo: the action set LastTouchedAt to its
        // own time and a sweep leaves it alone, so the sweep's chases lines after that time are the ones to keep.
        var comebacks = now.Direction == TaskDirection.Waiting
            ? store.Events(now.Id).Count(e => e is { Cause: TaskEventCause.Sweep, Kind: TaskEventKind.Chases } && e.At > now.LastTouchedAt)
            : 0;
        var t = now with
        {
            Effort = corrected ? before.Effort : now.Effort,
            ModelEffort = sameAsk ? before.ModelEffort : now.ModelEffort,
            OwnerSnoozes = before.OwnerSnoozes,
            State = before.State, SnoozedUntil = before.SnoozedUntil, ClosedAt = before.ClosedAt,
            NotMine = before.NotMine, LastTouchedAt = before.LastTouchedAt, CarriedOverTo = before.CarriedOverTo,
            Progress = before.Progress,
            ChaseAt = comebacks > 0 ? now.ChaseAt : before.ChaseAt, Chases = before.Chases + comebacks,
        };
        Save(t, TaskEventCause.Undo);
        // Undo of a Done or Drop: replies read while the task was closed were not matched; they are now.
        return !now.IsOpen && t.IsOpen ? WithReplies(new IngestResult(IngestOutcome.Updated, t)).Task! : t;
    });

    /// <summary>
    /// Undoes an end-of-day carry-over: restores each task from <paramref name="before"/> that the sweep still holds
    /// (snoozed, with <see cref="TaskItem.CarriedOverTo"/> equal to its snooze). A task the owner has acted on since
    /// (done, dropped, snoozed elsewhere), or that already woke, is left alone. Returns how many were restored.
    /// </summary>
    public int UndoCarryOver(IReadOnlyList<TaskItem> before) => store.Atomic(() =>
    {
        var restored = 0;
        foreach (var b in before)
        {
            if (store.Get(b.Id) is not { State: TaskState.Snoozed, CarriedOverTo: { } to } now || now.SnoozedUntil != to)
                continue;
            Restore(b);
            restored++;
        }
        return restored;
    });

    /// <summary>Records that the UI showed this task on the Now card. Not an owner action: doesn't reset nudges.</summary>
    public TaskItem MarkSurfaced(Guid id) => store.Atomic(() =>
    {
        var t = Require(id) with { LastSurfacedAt = UtcNow };
        Save(t, TaskEventCause.Owner); // writes no history: last surfaced isn't diffed
        return t;
    });

    /// <summary>
    /// The next <see cref="CoreOptions.MorningHour"/> o'clock local time: this morning if it hasn't come yet
    /// (e.g. at 00:30), otherwise tomorrow's.
    /// </summary>
    public DateTimeOffset NextMorning() => Morning(tomorrow: false);

    /// <summary>
    /// <see cref="CoreOptions.MorningHour"/> o'clock local time on the next calendar day, whatever the time is now.
    /// The same as <see cref="NextMorning"/> once today's morning hour has passed.
    /// </summary>
    public DateTimeOffset TomorrowMorning() => Morning(tomorrow: true);

    private DateTimeOffset Morning(bool tomorrow)
    {
        var tz = clock.LocalTimeZone;
        var localNow = TimeZoneInfo.ConvertTime(UtcNow, tz);
        var morning = localNow.Date.AddHours(Options.MorningHour);
        if (tomorrow || localNow.DateTime >= morning) morning = morning.AddDays(1);
        // Step past a DST gap rather than throwing.
        while (tz.IsInvalidTime(morning)) morning = morning.AddMinutes(30);
        return new DateTimeOffset(morning, tz.GetUtcOffset(morning));
    }

    private TaskItem Act(Guid id, Func<TaskItem, TaskItem> change) => store.Atomic(() =>
    {
        var t = change(Require(id)) with { LastTouchedAt = UtcNow };
        Save(t, TaskEventCause.Owner);
        return t;
    });

    /// <summary>Saves with its history lines, at the service's now; a mail change names the mail behind it and when it
    /// was received.</summary>
    private void Save(TaskItem task, TaskEventCause cause, string? sourceId = null, DateTimeOffset? sourceAt = null) =>
        store.Save(task, cause, UtcNow, sourceId, sourceAt);

    private TaskItem Require(Guid id) =>
        store.Get(id) ?? throw new KeyNotFoundException($"No task {id}.");
}
