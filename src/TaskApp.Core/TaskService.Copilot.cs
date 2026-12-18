using System.Globalization;
using TaskApp.Core.Copilot;

namespace TaskApp.Core;

/// <summary>Items pasted from Copilot: de-dup, proposals and the owner's decisions (<c>docs/COPILOT.md</c>, F11).
/// Nothing becomes a task without Keep or Same as; de-dup only reads contacts, never makes one.</summary>
public sealed partial class TaskService
{
    /// <summary>Tasks closed this many days ago or less still take a Same as.</summary>
    public const int CopilotClosedDays = 14;

    /// <summary>Decided proposals are deleted after this many days (the import range is at most 14).</summary>
    public const int CopilotKeepDays = 60;

    /// <param name="Name">The folded name; empty when none was given.</param>
    private sealed record Who(bool Owner, Guid? Contact, string Name, HashSet<string> Words)
    {
        /// <summary>The words of the name with its initials, in order, "Last, First" turned round: "avery", "q".</summary>
        public List<string> Tokens { get; } = Ordered(Name);

        private static List<string> Ordered(string name)
        {
            var comma = name.IndexOf(',');
            var turned = comma < 0 ? name : name[(comma + 1)..] + " " + name[..comma];
            return turned.Split([' ', '.', '-', '_', '"', '\'', '(', ')', '\t'], StringSplitOptions.RemoveEmptyEntries)
                .SelectMany(AskedOfMatch.NameTokens).Distinct(StringComparer.Ordinal).ToList();
        }
    }

    /// <summary>
    /// Proposes a pasted answer's items after de-dup, in order (first hit decides): already in Task by key, or a
    /// dismissed key, or such an item's link, person and text: skipped; a pending proposal with the key: updated; like a dismissed item: a new card marked so;
    /// like a pending card: that card updated; like an open task or one closed in the last 14 days: a card with Same
    /// as; else a new card. Lines Task couldn't read are kept for the owner to add or ignore.
    /// </summary>
    public CopilotImportSummary ProposeFromCopilot(CopilotAnswer answer, DateTimeOffset pastedAt) => store.Atomic(() =>
    {
        var now = UtcNow;
        store.PurgeProposals(now.AddDays(-CopilotKeepDays));
        int created = 0, likeTasks = 0, likeClosed = 0, inTask = 0, likeDismissed = 0, waiting = 0, dismissed = 0, unreadable = 0, joined = 0;
        var ownerId = _contactStore.Owner()?.Id;
        var dismissedCards = store.Proposals(CopilotProposalStatus.Dismissed)
            .Where(p => p.Item is not null).Select(p => (Card: p, Who: WhoOf(p.Item!, ownerId))).ToList();
        var since = now.AddDays(-CopilotClosedDays);
        var tasks = store.ListByState(TaskDirection.Owed)
            .Where(t => t.IsOpen || t.ClosedAt >= since)
            .Select(t => (Task: t, Who: WhoOf(t, ownerId))).ToList();

        foreach (var item in answer.Items)
        {
            var key = CopilotKeys.Item(item);
            var known = store.ProposalHolding(key);
            if (store.FindBySourceId(key) is not null) { inTask++; continue; }
            if (known?.Status == CopilotProposalStatus.Dismissed) { dismissed++; continue; }
            if (known?.Status == CopilotProposalStatus.Pending)
            {
                // Its own key: Copilot's newer line refreshes the card (a due date it has now). A line it absorbed
                // earlier only fills what the card still lacks, and says what differs.
                store.PutProposal(known.Key == key ? Refresh(known, item) : Join(known, item));
                waiting++;
                continue;
            }

            var who = WhoOf(item, ownerId);
            var words = Words(item.What);
            // Only the same text is skipped without a card; a line that is only like a stored item on its link is shown below.
            var linked = SameLink(item, who, words, ownerId);
            var dismissedOnLink = linked?.Card is { Status: CopilotProposalStatus.Dismissed } d1 ? d1 : null;
            var pendingOnLink = linked?.Card is { Status: CopilotProposalStatus.Pending } p1 ? p1 : null;
            if (linked is { Exact: true, Task: not null }) { inTask++; continue; }
            if (linked is { Exact: true } && dismissedOnLink is not null) { dismissed++; continue; }
            // The same words on a card stored under the link alone: its own line, so it refreshes the card.
            if (pendingOnLink is not null && pendingOnLink.Key == CopilotKeys.Link(item) && SameText(pendingOnLink.Item!.What, item.What))
            {
                store.PutProposal(Refresh(pendingOnLink, item));
                waiting++;
                continue;
            }
            // 3(b) before 3(a): a line like a card already waiting joins it, even when both look like a dismissed
            // item, so one ask Copilot split or reworded shows as one card. The card keeps its text; the line's key
            // is kept with it and fills only what the card lacks.
            var pending = store.Proposals(CopilotProposalStatus.Pending).Select(p => (Card: p, Who: WhoOf(p.Item!, ownerId))).ToList();
            // An item on the same link comes before one that is only alike.
            var like = linked?.Task is not null ? null : dismissedOnLink ?? Best(dismissedCards, who, words, d => d.Who, d => d.Card.Item!.What, d => d.Card.DecidedAt ?? d.Card.CreatedAt).Card;
            var open = pendingOnLink ?? Best(pending, who, words, p => p.Who, p => p.Card.Item!.What, p => p.Card.CreatedAt).Card
                // The card already pointing at that same dismissed proposal (by its key: "Dismiss the rest" gives many
                // the same time and text can repeat across people), and from the same person.
                ?? (like is null ? null : pending
                    .FirstOrDefault(p => p.Card.LikeKey == like.Key && SamePerson(who, p.Who)).Card);
            if (open is not null)
            {
                store.PutProposal(Join(open, item) with { Absorbed = [.. open.Absorbed, key] });
                joined++;
                continue;
            }
            var card = new CopilotProposal(key, CopilotProposalStatus.Pending, item, pastedAt);
            if (like is not null)
            {
                // Never hidden: a reworded ask from the same person may be new.
                store.PutProposal(card with { LikeSummary = like.Item!.What, LikeDismissedAt = like.DecidedAt, LikeKey = like.Key });
                likeDismissed++;
                continue;
            }
            var match = linked?.Task ?? Best(tasks, who, words, t => t.Who, t => t.Task.Summary, t => t.Task.AskedAt).Task;
            store.PutProposal(card with { MatchTaskId = match?.Id });
            if (match is null) created++;
            else if (match.IsOpen) likeTasks++;
            else likeClosed++;
        }

        foreach (var line in answer.Unreadable)
        {
            unreadable++;
            var key = CopilotKeys.Raw(line.Line);
            if (store.Proposal(key) is null)
                store.PutProposal(new CopilotProposal(key, CopilotProposalStatus.Unreadable, null, pastedAt, Raw: line.Line));
        }
        return new CopilotImportSummary(answer, created, likeTasks, inTask, likeDismissed, waiting, dismissed, unreadable, joined, likeClosed);
    });

    /// <summary>Proposals waiting for the owner, oldest first (the header row counts them).</summary>
    public IReadOnlyList<CopilotProposal> PendingProposals() => store.Atomic(() => store.Proposals(CopilotProposalStatus.Pending));

    /// <summary>How many proposals wait: the header row's count, without loading them.</summary>
    public int PendingProposalCount() => store.Atomic(() => store.CountProposals(CopilotProposalStatus.Pending));

    /// <summary>Lines Task couldn't read that the owner hasn't added or ignored yet, oldest first.</summary>
    public IReadOnlyList<CopilotProposal> UnreadableLines() => store.Atomic(() => store.Proposals(CopilotProposalStatus.Unreadable));

    /// <summary>
    /// Keep: a new task through ingest (kind Copilot, source id the item key, cause Owner, so history reads "added by
    /// you"), straight to Active. A promise gets the owner as requester; a name resolves by name only, as a capture.
    /// </summary>
    public TaskItem KeepProposal(string key) => store.Atomic(() =>
    {
        var p = Pending(key);
        var item = p.Item!;
        var from = item.FromOwner ? ContactResolver.Self : item.From;
        var asked = item.Asked is { } d ? StartOfDay(d) : p.CreatedAt;
        var message = new SourceMessage(key, SourceKind.Copilot, from, item.FromAddress, [], [], "", item.What, asked, null);
        var ask = new ExtractedAsk(key, true, item.What, from, item.DueAt(clock.LocalTimeZone), Effort.Unknown, 1.0);
        var result = IngestCore(message, ask, key, mergeByConversation: false, cause: TaskEventCause.Owner);
        var task = result.Task ?? throw new InvalidOperationException($"Copilot item not kept ({result.Outcome}).");
        if (result.Outcome == IngestOutcome.Created) task = Act(task.Id, t => t with { State = TaskState.Active });
        task = WithAbsorbed(task, p);
        if (p.AlsoSaid.Count > 0) Comment(task.Id, AlsoSaid(p)!);
        store.PutProposal(p with { Status = CopilotProposalStatus.Kept, DecidedAt = UtcNow, MatchTaskId = task.Id });
        return task;
    });

    /// <summary>
    /// Same as: the item key joins the task's sources (a source_added line, cause Owner) and a comment records what
    /// Copilot said. No field changes and a closed task stays closed; the owner sets a differing due date by hand.
    /// </summary>
    public TaskItem MergeProposal(string key, Guid taskId) => store.Atomic(() =>
    {
        var p = Pending(key);
        var task = Require(taskId);
        if (store.FindBySourceId(key) is { } holder && holder.Id != taskId)
            throw new InvalidOperationException("That Copilot item already belongs to another task.");
        if (!task.SourceIds.Contains(key))
        {
            task = WithSource(task, key, receivedAt: null);
            Save(task, TaskEventCause.Owner, key);
        }
        task = WithAbsorbed(task, p);
        var item = p.Item!;
        var due = item.Due is { } d ? $" (due {d.ToString("ddd d MMM", CultureInfo.InvariantCulture)})"
            : item.DueText is { } said ? $" (Copilot said due: {said})" : "";
        Comment(taskId, $"From Copilot: {item.What}{due}" + (AlsoSaid(p) is { } also ? $". {also}" : ""));
        store.PutProposal(p with { Status = CopilotProposalStatus.Merged, DecidedAt = UtcNow, MatchTaskId = taskId });
        return task;
    });

    /// <summary>
    /// Done: completes a Copilot proposal directly from triage. If it matches an already-closed task, dismisses the
    /// proposal without creating a duplicate; if it matches an open task, merges and marks it Done; otherwise keeps it
    /// as a new task and immediately marks it Done so it logs under Done today and This week.
    /// </summary>
    public TaskItem DoneProposal(string key) => store.Atomic(() =>
    {
        var p = Pending(key);
        if (p.MatchTaskId is { } matchId && Get(matchId) is { } existing)
        {
            if (!existing.IsOpen)
            {
                DismissProposal(key);
                return existing;
            }
            MergeProposal(key, matchId);
            return Done(matchId);
        }
        var task = KeepProposal(key);
        return Done(task.Id);
    });

    /// <summary>"Copilot also said: …; …" for the lines that joined a card, or null.</summary>
    private static string? AlsoSaid(CopilotProposal p) =>
        p.AlsoSaid.Count == 0 ? null : "Copilot also said: " + string.Join("; ", p.AlsoSaid);

    private void Comment(Guid taskId, string text) => store.AppendEvent(new TaskEvent
    {
        TaskId = taskId, At = UtcNow, Kind = TaskEventKind.Comment, Cause = TaskEventCause.Owner,
        Text = CaptureText.Cut(text, CaptureText.NotesLength, CaptureText.CutMarker),
    });

    /// <summary>Dismiss: the same item (same key) is never proposed again; a reworded one shows as "like one you dismissed".</summary>
    public void DismissProposal(string key) => store.Atomic(() =>
    {
        store.PutProposal(Pending(key) with { Status = CopilotProposalStatus.Dismissed, DecidedAt = UtcNow });
        return 0;
    });

    /// <summary>Dismisses every waiting proposal. Returns how many.</summary>
    public int DismissPendingProposals() => store.Atomic(() =>
    {
        var pending = store.Proposals(CopilotProposalStatus.Pending);
        foreach (var p in pending)
            store.PutProposal(p with { Status = CopilotProposalStatus.Dismissed, DecidedAt = UtcNow });
        return pending.Count;
    });

    /// <summary>Ignore (or done with Add as task): an unreadable line leaves the list.</summary>
    public void IgnoreUnreadable(string key) => store.Atomic(() =>
    {
        var p = store.Proposal(key) is { Status: CopilotProposalStatus.Unreadable } u ? u
            : throw new KeyNotFoundException("No unreadable Copilot line with that key.");
        store.PutProposal(p with { Status = CopilotProposalStatus.Ignored, DecidedAt = UtcNow });
        return 0;
    });

    /// <summary>Adds the keys of the lines a card absorbed as sources (cause Owner), so their repeat is already in Task.</summary>
    private TaskItem WithAbsorbed(TaskItem task, CopilotProposal p)
    {
        foreach (var k in p.Absorbed.Where(k => !task.SourceIds.Contains(k) && store.FindBySourceId(k) is null))
        {
            task = WithSource(task, k, receivedAt: null);
            Save(task, TaskEventCause.Owner, k);
        }
        return task;
    }

    /// <summary>What a line with a link matches among the stored items with that link: a task, or else the dismissed or pending
    /// proposal; <c>Exact</c> when the text is the same, not only alike.</summary>
    private sealed record LinkHit(TaskItem? Task, CopilotProposal? Card, bool Exact);

    /// <summary>
    /// The stored item a line with a link repeats or resembles: the same link (several items of one meeting share it), the same
    /// person and the same thing; the same text wins, then the most shared words. A decided item stored under the link alone
    /// also repeats on the same text, whatever the person: that key never told two people apart. Null when none.
    /// </summary>
    private LinkHit? SameLink(CopilotItem item, Who who, HashSet<string> words, Guid? ownerId)
    {
        if (CopilotKeys.Link(item) is not { } link) return null;
        int Score(Who other, IEnumerable<string> texts, bool linkAlone)
        {
            var same = SamePersonOnLink(who, other);
            return texts.Max(t => (same || linkAlone) && SameText(t, item.What) ? int.MaxValue : same ? Shared(words, Words(t)) : 0);
        }
        var hits = store.TasksWithLink(link)
            .Select(t => (Task: (TaskItem?)t, Card: (CopilotProposal?)null, Score: Score(WhoOf(t, ownerId), [t.Summary], t.SourceIds.Contains(link))))
            .ToList();
        foreach (var p in store.ProposalsWithLink(link))
        {
            // A kept or merged proposal knows Copilot's words even after the owner rewrote the task; it counts while its task lives.
            var decided = p.Status is CopilotProposalStatus.Kept or CopilotProposalStatus.Merged;
            string[] keys = [p.Key, .. p.Absorbed];
            var task = decided ? keys.Select(store.FindBySourceId).FirstOrDefault(t => t is not null) : null;
            if (decided && task is null) continue;
            var linkAlone = p.Status != CopilotProposalStatus.Pending && keys.Contains(link);
            hits.Add((task, task is null ? p : null, Score(WhoOf(p.Item!, ownerId), [p.Item!.What, .. p.AlsoSaid], linkAlone)));
        }
        return hits.Where(h => h.Score > 0).OrderByDescending(h => h.Score)
            .Select(h => new LinkHit(h.Task, h.Card, h.Score == int.MaxValue)).FirstOrDefault();
    }

    private static bool SameText(string a, string b) => TaskSearch.Fold(a.Trim()) == TaskSearch.Fold(b.Trim());

    /// <summary>The card with a line that reads as the same item: the card keeps its text and takes only what it lacks; the
    /// line's text is kept in <see cref="CopilotProposal.AlsoSaid"/> when it differs, with its person and due date where
    /// those differ from the card's.</summary>
    private static CopilotProposal Join(CopilotProposal card, CopilotItem line)
    {
        var own = card.Item!;
        var item = FillGaps(own, line);
        var differs = new List<string>();
        if (!(line.FromOwner && item.FromOwner) && !string.IsNullOrWhiteSpace(line.From) && !SameText(line.From, item.From))
            differs.Add("from " + (line.FromOwner ? "you" : line.From));
        if (line.Due is { } due && due != own.Due) differs.Add("due " + due.ToString("ddd d MMM", CultureInfo.InvariantCulture));
        if (line.DueText is { } text && text != own.DueText) differs.Add("Copilot said due: " + text);
        if (line.Link is { } link && item.Link is { } kept && LinkCheck.Normalise(link) != LinkCheck.Normalise(kept)) differs.Add("link " + link);
        var said = line.What + (differs.Count > 0 ? $" ({string.Join(", ", differs)})" : "");
        return card with { Item = item, AlsoSaid = said == item.What || card.AlsoSaid.Contains(said) ? card.AlsoSaid : [.. card.AlsoSaid, said] };
    }

    /// <summary>The card's own line again: its newer fields, its due date and text as given (a later one too), keeping what the
    /// card took from lines that joined it where the line has none.</summary>
    private static CopilotProposal Refresh(CopilotProposal card, CopilotItem line) =>
        card with { Item = line.Due is not null || line.DueText is not null ? FillGaps(line, card.Item! with { Due = null, DueText = null }) : FillGaps(line, card.Item!) };

    /// <summary>The card as it is, with only what it lacks taken from a line that reads as the same item; of two due dates the
    /// earlier wins. What Copilot said instead of a date ("Friday") stays only beside a date it fits.</summary>
    private static CopilotItem FillGaps(CopilotItem card, CopilotItem line)
    {
        var (won, other) = line.Due is { } l && (card.Due is not { } c || l < c) ? (line, card) : (card, line);
        return card with
        {
            Due = won.Due,
            DueText = won.Due is not { } due ? card.DueText ?? line.DueText
                : won.DueText ?? (other.DueText is { } text && Fits(text, due) ? text : null),
            FromAddress = card.FromAddress ?? line.FromAddress,
            Asked = card.Asked ?? line.Asked,
            Link = card.Link ?? line.Link,
        };
    }

    /// <summary>Copilot's "Friday", "by Fri" or "Thurs" fits a date on that weekday.</summary>
    private static bool Fits(string text, DateOnly due)
    {
        var day = due.DayOfWeek.ToString();
        return text.Split(text.Where(ch => !char.IsLetter(ch)).Distinct().ToArray(), StringSplitOptions.RemoveEmptyEntries)
            .Any(w => (w.Length >= 3 && day.StartsWith(w, StringComparison.OrdinalIgnoreCase))
                || (due.DayOfWeek == DayOfWeek.Wednesday && w.Equals("weds", StringComparison.OrdinalIgnoreCase)));
    }

    private CopilotProposal Pending(string key) =>
        store.Proposal(key) is { Status: CopilotProposalStatus.Pending, Item: not null } p ? p
            : throw new KeyNotFoundException("No waiting Copilot proposal with that key.");

    private DateTimeOffset StartOfDay(DateOnly day)
    {
        var tz = clock.LocalTimeZone;
        var local = day.ToDateTime(TimeOnly.MinValue);
        while (tz.IsInvalidTime(local)) local = local.AddMinutes(30);
        return new DateTimeOffset(local, tz.GetUtcOffset(local));
    }

    // ---- De-dup tests (docs/COPILOT.md, "Looks like one you've seen") ----

    private Who WhoOf(CopilotItem item, Guid? ownerId)
    {
        if (item.FromOwner) return new(true, null, "", []);
        var contact = (item.FromAddress is { } a ? _contactStore.FindByKey(ContactKeyKind.Address, a).FirstOrDefault(c => !c.Shared)?.Id : null)
            ?? _contacts.Find(item.From, Options);
        return new(contact is not null && contact == ownerId, contact, Name(item.From), NameWords(item.From));
    }

    private static Who WhoOf(TaskItem task, Guid? ownerId) =>
        new(string.Equals(task.Requester?.Trim(), ContactResolver.Self, StringComparison.OrdinalIgnoreCase)
            || (ownerId is not null && task.ContactId == ownerId), task.ContactId, Name(task.Requester ?? ""), NameWords(task.Requester ?? ""));

    private static string Name(string name) => CopilotAnswer.IsNone(name) ? "" : TaskSearch.Fold(name.Trim());

    /// <summary>The words of a name, without initials.</summary>
    private static HashSet<string> NameWords(string name) =>
        AskedOfMatch.NameTokens(name).Where(w => w.Count(char.IsLetter) >= 2).ToHashSet(StringComparer.Ordinal);

    /// <summary>Same person: both the owner; else the same contact; else, only when neither has one, by <see cref="SameName"/>.</summary>
    private static bool SamePerson(Who a, Who b) =>
        a.Owner || b.Owner ? a.Owner && b.Owner
        : a.Contact is not null || b.Contact is not null ? a.Contact == b.Contact
        : SameName(a, b);

    /// <summary><see cref="SamePerson"/> for two items with one link: the same contact, or else the same name, also when one
    /// side or both have a contact (Copilot may write "Avery" for "Avery Quinn", and "Avery" can have a contact of its own).
    /// Two missing names are the same, unless their contacts say otherwise.</summary>
    private static bool SamePersonOnLink(Who a, Who b) =>
        a.Owner || b.Owner ? a.Owner && b.Owner
        : a.Contact is { } x && b.Contact is { } y && (x == y || a.Name.Length == 0 || b.Name.Length == 0) ? x == y
        : a.Name == b.Name || SameName(a, b);

    /// <summary>
    /// The same name. When both have two parts or more, initials included, they share a whole word and: as many parts, in
    /// any order ("Wu Li"), each part of one is a part of the other, an initial standing only for a word starting with it
    /// ("Avery S." is "Avery Smith", not "Avery Quinn" or "Avery Q."); fewer parts, in order ("Quinn, Avery" turned round),
    /// each part of the shorter is its own word of the longer, only an initial standing for a word ("Avery Q." is "Avery
    /// Jane Quinn", "Avery Quinn" is not "Stone, Avery Q.", "Avery S." not "Sam Avery Quinn"), or in reverse order when
    /// the shorter has no initial ("Quinn Avery" without its comma is "Avery Jane Quinn"). Else a shared word of 3+
    /// letters ("Avery" is "Avery Q.").
    /// </summary>
    private static bool SameName(Who a, Who b)
    {
        var (x, y) = (a.Tokens, b.Tokens);
        if (x.Count < 2 || y.Count < 2) return a.Words.Any(w => w.Length >= 3 && b.Words.Contains(w));
        static bool Part(string t, string u) => t == u || (t.Length == 1 && u.StartsWith(t, StringComparison.Ordinal))
            || (u.Length == 1 && t.StartsWith(u, StringComparison.Ordinal));
        // Of a shorter name, only an initial stands for a word ("Avery Quinn" is not "Stone, Avery Q."); as long, both ways.
        static bool Stands(string t, string u) => t == u || (t.Length == 1 && u.StartsWith(t, StringComparison.Ordinal));
        // One word of the longer name for each part, in order (the earliest that fits leaves the most for the rest).
        static bool In(List<string> parts, List<string> name)
        {
            var j = 0;
            foreach (var t in parts)
            {
                while (j < name.Count && !Stands(t, name[j])) j++;
                if (j++ == name.Count) return false;
            }
            return true;
        }
        // Surname first without a comma. Whole words only: turned round, "Avery S." would fit "Sam Avery Quinn".
        static bool Either(List<string> parts, List<string> name) =>
            In(parts, name) || (parts.All(t => t.Length > 1) && In(Enumerable.Reverse(parts).ToList(), name));
        static bool Both(List<string> parts, List<string> name) => parts.All(t => name.Any(u => Part(t, u)));
        return a.Words.Overlaps(b.Words) && (x.Count < y.Count ? Either(x, y) : x.Count > y.Count ? Either(y, x) : Both(x, y) && Both(y, x));
    }

    private static HashSet<string> Words(string text) => ReflectCheck.ContentWords(text).ToHashSet(StringComparer.Ordinal);

    /// <summary>Same thing: at least 2 content words shared, and at least half of the shorter set.</summary>
    private static int Shared(HashSet<string> a, HashSet<string> b)
    {
        var shared = a.Count(b.Contains);
        return shared >= 2 && 2 * shared >= Math.Min(a.Count, b.Count) ? shared : 0;
    }

    /// <summary>The candidate that is the same person and the same thing with the most shared words, then the newest;
    /// default when none.</summary>
    private static T? Best<T>(IEnumerable<T> candidates, Who who, HashSet<string> words, Func<T, Who> whoOf,
        Func<T, string> text, Func<T, DateTimeOffset> at) =>
        candidates.Where(c => SamePerson(who, whoOf(c)))
            .Select(c => (C: c, Shared: Shared(words, Words(text(c)))))
            .Where(x => x.Shared > 0)
            .OrderByDescending(x => x.Shared).ThenByDescending(x => at(x.C))
            .Select(x => x.C).FirstOrDefault();
}
