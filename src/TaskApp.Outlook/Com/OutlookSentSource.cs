using System.Diagnostics;
using System.Runtime.CompilerServices;
using TaskApp.Core;
using TaskApp.Outlook.Mapping;

namespace TaskApp.Outlook.Com;

/// <summary>
/// Mail the owner sent (Outlook's Sent Items, <c>GetDefaultFolder(5)</c> of the default store) after a watermark, as
/// <see cref="SourceKind.Sent"/> messages, oldest first, capped at <c>maxItems</c> per read. Unguarded members (Class,
/// EntryID, Subject, SentOn, ConversationID) always; sender, "on behalf of", To/CC recipients and body only through
/// <see cref="GuardedMailReader.ReadSent"/> and the connection's one <see cref="OutlookConnection.Guard"/>, the Inbox's
/// gate, so the cap of two unattended prompts holds across both folders. With the gate closed an item is its unguarded
/// members only, as before the guarded read (F6 works the same). <c>owner</c> says who the owner is, for F6 rule 4
/// (<see cref="SentItems.FromWhom"/>). Read like the Inbox: one restricted STA call (Restrict on the sent time,
/// sorted by SentOn, GetFirst/GetNext), every COM object released before anything is yielded, the same
/// <see cref="OutlookMailSource.ReadTimeout"/>, <see cref="OutlookConnection.Yield"/> between items, no writes.
/// A missing Sent Items folder reads as empty with a skip note (<see cref="OptionalRead"/>). See docs/SENT-ITEMS.md.
/// With <c>flagged</c> (waiting on others on), flagged sent mail the mail source's To-Do read found is returned too,
/// whatever its folder or age (<see cref="FlaggedSentMail.Add"/>).
/// </summary>
/// <exception cref="OutlookUnavailableException">When Outlook can't be read.</exception>
public sealed class OutlookSentSource(OutlookConnection outlook, TimeZoneInfo? zone = null, int maxItems = 200, TimeProvider? clock = null,
    Func<OwnerKeys>? owner = null, FlaggedSentMail? flagged = null)
    : IMessageSource
{
    private const int OlFolderSentMail = 5;
    private readonly ReadCursor _cursor = new();

    /// <summary>Why items were skipped in the last read (unreadable, or the folder couldn't be read), with the reason.</summary>
    public IReadOnlyList<string> Skipped { get; private set; } = [];

    /// <summary>The last read stopped early (time budget, cap, a skipped minute, or no folder): the rest comes in the next sync.</summary>
    public bool Partial { get; private set; }
    public string? PartialNote { get; private set; }

    /// <summary>The last read's proof horizon, as <see cref="OutlookMailSource.ReadHorizon"/>. Null: read through.</summary>
    public DateTimeOffset? ReadHorizon { get; private set; }

    /// <summary>The last read's count and time, for the diagnostics line (<see cref="OutlookDiagnostics.SentLine"/>). Null before the first read.</summary>
    public SentReadStats? LastRead { get; private set; }

    public async IAsyncEnumerable<SourceMessage> ReadSinceAsync(DateTimeOffset since, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var tz = zone ?? TimeZoneInfo.Local;
        var culture = WindowsLocale.UserCulture();
        var skipped = new List<string>();
        var time = (clock ?? TimeProvider.System).GetTimestamp();
        var from = _cursor.FilterFrom(since);
        var none = new FolderRead([], true); // the stand-in for a folder that couldn't be read
        // More than maxItems in one minute: a capped read can't move the watermark, so it is read again with a bigger cap.
        var (read, cap, gaveUp) = await MailMerge.ReadAdvancingAsync(c =>
        {
            skipped.Clear(); // skip notes once per item, not per re-read
            var filter = SentItems.SentFilter(from, culture);
            // The filter (a date, no mail data) goes in the skip note, so a Restrict that fails in some locale can be seen.
            return outlook.InvokeAsync<FolderRead>((app, ct) => OptionalRead.Run(
                () => ReadFolder(app, filter, c, tz, outlook, OutlookMailSource.Owner(owner), skipped, ct),
                none, Com.IsFatal, skipped, $"{SentItems.UnavailableNote} (filter {filter})"),
                cancellationToken, OutlookMailSource.CallTimeout);
        }, since, tz, maxItems);
        var unavailable = ReferenceEquals(read, none);
        var done = SentItems.Finish(read, unavailable, gaveUp, cap, since, from, tz, _cursor, OutlookMailSource.ReadTimeout);
        Skipped = skipped;
        (Partial, ReadHorizon, PartialNote) = (done.Partial, done.Horizon, done.Note);
        if (PartialNote is not null) Trace.TraceWarning(PartialNote); // local only
        LastRead = new SentReadStats(read.Items.Count, (clock ?? TimeProvider.System).GetElapsedTime(time), Partial, skipped.Count, unavailable);
        var messages = flagged is null ? done.Messages
            : FlaggedSentMail.Add(done.Messages, flagged.Items, done.Partial, done.Horizon, since, tz);
        foreach (var message in messages) yield return message;
    }

    /// <summary>STA thread only. Reads up to <paramref name="cap"/> sent mail items, releasing every COM object.</summary>
    private static FolderRead ReadFolder(dynamic app, string filter, int cap, TimeZoneInfo tz, OutlookConnection outlook, OwnerKeys keys,
        List<string> skipped, CancellationToken ct)
    {
        object? ns = null, folder = null, all = null, restricted = null;
        try
        {
            ns = app.GetNamespace("MAPI");
            folder = ((dynamic)ns!).GetDefaultFolder(OlFolderSentMail);
            all = ((dynamic)folder!).Items;
            restricted = ((dynamic)all!).Restrict(filter);
            ((dynamic)restricted!).Sort("[SentOn]", false);
            var guard = outlook.Guard; // the Inbox's gate: one guard state for every folder
            return FolderScan.Run(OutlookMailSource.Enumerate(restricted!),
                item => SentItems.Read(new ComSentItem(item), tz,
                    raw => GuardedMailReader.ReadSent(new OutlookMailSource.ComMailItem(item), guard, raw, Com.IsFatal, keys), keys),
                item => SentItems.ReadThrough(new ComSentItem(item), tz), cap, FolderScan.MaxExamined(cap),
                new ReadBudget(OutlookMailSource.ReadTimeout), skipped, Com.IsFatal, Com.Release, ct, outlook.Yield);
        }
        finally
        {
            Com.Release(restricted); Com.Release(all); Com.Release(folder); Com.Release(ns);
        }
    }

    /// <summary>An Outlook MailItem in Sent Items as <see cref="ISentItem"/>. STA thread only; does not own (release) the item.</summary>
    internal sealed class ComSentItem(object item) : ISentItem
    {
        private readonly dynamic m = item;
        public int Class => (int)m.Class;
        public string EntryId => (string)m.EntryID;
        public string? Subject => (string?)m.Subject;
        public DateTime SentLocal => (DateTime)m.SentOn;
        public string? ConversationId => (string?)m.ConversationID;
    }
}
