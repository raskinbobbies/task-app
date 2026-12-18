using TaskApp.Core;

namespace TaskApp.Outlook.Mapping;

/// <summary>
/// One row of an Outlook conversation table, or one item of a folder searched by conversation id: what the thread
/// reader read (no body). <paramref name="Timestamp"/> is UTC (<see cref="DateTime.MinValue"/> when unknown).
/// </summary>
/// <param name="Unsent">A draft (PR_MESSAGE_FLAGS has MSGFLAG_UNSENT, or <c>Sent</c> is false).</param>
/// <param name="ParentEntryId">The folder it sits in, when the table gave it (hex for a binary id).</param>
/// <param name="FromSentFolder">Read from Sent Items: the owner sent it.</param>
public sealed record ThreadCandidate(
    string? EntryId, string? StoreId, DateTime Timestamp, string? MessageClass = null, bool Unsent = false,
    string? ParentEntryId = null, string? Sender = null, string? Subject = null, bool FromSentFolder = false);

/// <summary>
/// Picks from what the thread reader read: the newest mail (for "Latest in thread") and the thread's mails in time order
/// (for the task timeline). COM-free so it is unit-tested; <c>OutlookMailOpener</c> does the reading.
/// </summary>
public static class ThreadSelection
{
    /// <summary>How deep under the Inbox the conversation-id fallback looks.</summary>
    public const int MaxSubfolderDepth = 4;

    /// <summary>How many Inbox subfolders the conversation-id fallback reads at most.</summary>
    public const int MaxSubfolders = 100;

    /// <summary>A real mail of the thread: has an id, is a note (not a meeting or a report), not a draft, not in Deleted Items.</summary>
    public static bool IsThreadMail(ThreadCandidate c, string? deletedItemsEntryId) =>
        !string.IsNullOrWhiteSpace(c.EntryId)
        && (string.IsNullOrEmpty(c.MessageClass) || c.MessageClass.StartsWith("IPM.Note", StringComparison.OrdinalIgnoreCase))
        && !c.Unsent
        && !(!string.IsNullOrEmpty(deletedItemsEntryId) && c.ParentEntryId is { } parent
             && string.Equals(parent, deletedItemsEntryId, StringComparison.OrdinalIgnoreCase));

    /// <summary>The newest thread mail; on a tie the first read wins. Null when there is none.</summary>
    public static ThreadCandidate? Latest(IEnumerable<ThreadCandidate> candidates, string? deletedItemsEntryId)
    {
        ThreadCandidate? best = null;
        foreach (var c in candidates)
        {
            if (!IsThreadMail(c, deletedItemsEntryId)) continue;
            if (best is null || c.Timestamp > best.Timestamp) best = c;
        }
        return best;
    }

    /// <summary>
    /// The thread's mails, oldest first, one per EntryID (the first copy read gives the store, sender and subject). A mail
    /// is the owner's when any copy came from Sent Items or sits in the folder <paramref name="sentItemsEntryId"/> names.
    /// </summary>
    public static IReadOnlyList<ThreadEmail> Emails(IEnumerable<ThreadCandidate> candidates, string? deletedItemsEntryId, string? sentItemsEntryId)
    {
        var byId = new Dictionary<string, (ThreadCandidate First, DateTime At, bool Sent)>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();
        foreach (var c in candidates)
        {
            if (!IsThreadMail(c, deletedItemsEntryId)) continue;
            var id = c.EntryId!;
            var sent = c.FromSentFolder
                || (!string.IsNullOrEmpty(sentItemsEntryId) && c.ParentEntryId is { } parent
                    && string.Equals(parent, sentItemsEntryId, StringComparison.OrdinalIgnoreCase));
            if (byId.TryGetValue(id, out var seen))
            {
                var at = seen.At == DateTime.MinValue ? c.Timestamp : seen.At;
                byId[id] = (seen.First, at, seen.Sent || sent);
            }
            else
            {
                byId[id] = (c, c.Timestamp, sent);
                order.Add(id);
            }
        }

        return order
            .Select(id => byId[id])
            .Select(e => new ThreadEmail(e.First.EntryId!, e.First.StoreId, e.First.Sender?.Trim() ?? string.Empty,
                e.First.Subject?.Trim() ?? string.Empty, new DateTimeOffset(DateTime.SpecifyKind(e.At, DateTimeKind.Utc)), e.Sent))
            .OrderBy(e => e.ReceivedAt) // stable: equal times keep the order read
            .ToList();
    }

    /// <summary>
    /// Visits the folders under <paramref name="root"/> breadth first, at most <paramref name="maxDepth"/> levels and
    /// <paramref name="maxCount"/> folders. Every child is released once (visited or not, even when a visit throws);
    /// the root is the caller's. A child list that can't be read counts as empty. Throws on cancellation.
    /// </summary>
    /// <returns>How many folders were visited.</returns>
    public static int Walk<T>(T root, Func<T, IReadOnlyList<T>> children, Action<T> visit, Action<T> release,
        int maxDepth, int maxCount, CancellationToken cancellationToken) where T : class
    {
        var queue = new Queue<(T Node, int Depth)>();
        var visited = 0;
        try
        {
            if (maxDepth < 1 || maxCount < 1) return 0;
            foreach (var child in children(root)) queue.Enqueue((child, 1));
            while (queue.Count > 0)
            {
                var (node, depth) = queue.Dequeue();
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (visited >= maxCount) continue;
                    visited++;
                    visit(node);
                    if (depth < maxDepth)
                        foreach (var child in children(node)) queue.Enqueue((child, depth + 1));
                }
                finally { release(node); }
            }
            return visited;
        }
        finally
        {
            while (queue.Count > 0) release(queue.Dequeue().Node);
        }
    }
}
