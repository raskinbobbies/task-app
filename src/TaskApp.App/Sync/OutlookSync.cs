using System.Runtime.CompilerServices;
using TaskApp.Core;
using TaskApp.Outlook.Com;
using TaskApp.Outlook.Mapping;
using TaskApp.Pipeline;
using TaskApp.Ui.Sync;

namespace TaskApp.App.Sync;

/// <summary>Outlook mail (Teams digests included) as a pipeline source.</summary>
internal static class OutlookSync
{
    /// <param name="flaggedSent">Flagged sent mail handed to the sent source (waiting on others on), else null.</param>
    public static PipelineSource Mail(OutlookConnection outlook, OutlookMailSource mail, FlaggedSentMail? flaggedSent) => new(
        PipelineHost.MailSource, new CheckedSource(outlook, mail), PipelineOptions.MailInterval,
        Classify: e => e is OutlookUnavailableException u ? new SourceReport(State(u.Status), u.Message) : null,
        // Guard closed: the read ran degraded (subjects and times only); say why.
        Report: () => outlook.Guard.IsOpen ? null : new SourceReport(State(outlook.Guard.Status), outlook.Guard.Message),
        // Not in the set means "not flagged" only when the flagged read was whole; otherwise unknown.
        // Flagged but unreadable (IRM, corrupt) is unknown too, never "unflagged".
        // Flagged as sent mail is the sent source's to say.
        IsFlagged: m => FlaggedSentMail.FlagState(m.SourceId, mail.FlaggedIds, flaggedSent?.Ids, mail.FlagsKnown, mail.UnreadableFlaggedIds),
        // Stopped at the time budget: mail it didn't reach still exists.
        ReadComplete: () => !mail.Partial,
        // What a cut-short read left out (the "over 5,000 mails in one minute" give-up included), for the status line.
        Note: () => mail.PartialNote,
        // Where the least-read folder got to: mail being tried again is only called gone before it.
        ReadHorizon: () => mail.ReadHorizon,
        // Before a sweep marks a "Try again" row gone: Outlook by id. Only not found (or Deleted Items) is gone.
        ProveGone: mail.ProveGoneAsync);

    /// <summary>
    /// Outlook's Sent Items as a pipeline source (docs/SENT-ITEMS.md): it reads whenever Outlook can sync, the guard
    /// refused or not, and has the Inbox's guard report, so a sweep reaches back for mail withheld while the gate was closed.
    /// <see cref="SentReplies"/> sets how it is queued and where it starts, and drops the report for close on reply alone
    /// (which needs only unguarded members). With <paramref name="flagged"/> (waiting on others on) a sent mail is flagged
    /// when the mail source's last To-Do read found it there, with the same "can't tell" rules as flagged Inbox mail.
    /// </summary>
    public static PipelineSource Sent(OutlookConnection outlook, OutlookSentSource sent, OutlookMailSource mail,
        FlaggedSentMail? flagged) => new(
        PipelineHost.SentSource, new CheckedSource(outlook, sent), PipelineOptions.MailInterval,
        Classify: e => e is OutlookUnavailableException u ? new SourceReport(State(u.Status), u.Message) : null,
        Report: () => outlook.Guard.IsOpen ? null : new SourceReport(State(outlook.Guard.Status), outlook.Guard.Message),
        IsFlagged: flagged is null ? null
            : m => FlaggedSentMail.FlagState(m.SourceId, flagged.Ids, mail.FlaggedIds, mail.FlagsKnown, mail.UnreadableFlaggedIds),
        ReadComplete: () => !sent.Partial,
        Note: () => sent.PartialNote,
        ReadHorizon: () => sent.ReadHorizon);

    private static SourceState State(OutlookStatus status) => status switch
    {
        OutlookStatus.Ready => SourceState.Ok,
        OutlookStatus.NotRunning => SourceState.NotRunning,
        _ => new SourceState(status.ToString(), Healthy: false),
    };

    /// <summary>Checks the connection before each read and reads whenever it can sync, degraded included.</summary>
    private sealed class CheckedSource(OutlookConnection outlook, IMessageSource mail) : IMessageSource
    {
        public async IAsyncEnumerable<SourceMessage> ReadSinceAsync(DateTimeOffset since, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var (status, message) = await outlook.CheckAsync(cancellationToken);
            if (!status.CanSync()) throw new OutlookUnavailableException(status, message);
            await foreach (var m in mail.ReadSinceAsync(since, cancellationToken)) yield return m;
        }
    }
}
