using System.Runtime.CompilerServices;
using TaskApp.Core;
using TaskApp.Pipeline;

namespace TaskApp.Ui.Sync;

/// <summary>
/// Close on reply (docs/SENT-ITEMS.md, F6) as the pipeline sees it: the <c>sent</c> source under the settings switch.
/// <see cref="Register"/> turns the Sent Items source Task reads into the registered one: never queued for the model
/// (<c>Extract</c> false, so sent mail makes no task and leaves no queue row), starting at switch-on
/// (<c>InitialLookback</c> zero), reading nothing at all while the switch is off, and handing every item it reads to
/// <see cref="TaskService.NoteOwnerReply"/>. Anything that goes wrong reading Sent Items (Outlook closed, the folder
/// missing, a cut-short read) returns no item, so nothing is marked replied.
/// </summary>
/// <param name="enabled">The switch as settings had it when the app started.</param>
/// <param name="resetStart">How a start-over is made; the pipeline's own <c>ResetStart</c> unless a test needs it to fail.</param>
/// <param name="startWaitingAtNow">Waiting on others is on for the first time (<c>CoreSettings.WaitingNeedsStart</c>): the
/// source starts over once, so its first read is from now and not from where the old build's last poll got to, which could be
/// weeks back. Ignored unless waiting is on. Not for a normal start with waiting already on: that reads on from the watermark.</param>
/// <param name="waitingStarted">Called (on a pool thread) once that start-over has been made, so the app can record it.</param>
public sealed class SentReplies(CoreGateway core, bool enabled, Action<IngestPipeline, string>? resetStart = null,
    bool startWaitingAtNow = false, Action? waitingStarted = null)
{
    private readonly object _gate = new();
    // _wanted is the switch; _open is the gate on the source. The gate opens only after the start-over has succeeded, so a
    // failed or late one never lets Sent Items be read from an old watermark.
    private volatile bool _wanted = enabled;
    private volatile bool _open = enabled; // on at start: the watermark was kept up to date while it was off (see StartOver)
    private IngestPipeline? _pipeline;
    // Waiting on others (F7, CoreOptions.TrackWaiting) as it was when the app started: there is no switch for it yet
    // (S9a). On, Sent Items is read and extracted whatever the reply switch says, and never started over.
    private readonly bool _waiting = core.Service.Options.TrackWaiting;
    // Waiting is on for the first time (startWaitingAtNow): Sent Items reads nothing until its start-over to now has been made (in a poll, like the
    // reply switch's, so that poll's own read-from time, worked out before the gate, is never used).
    private volatile bool _startPending = core.Service.Options.TrackWaiting && startWaitingAtNow;

    /// <summary>"Offer Done when I reply to a task" is on: Sent Items is read, and replies are kept and matched.</summary>
    public bool Enabled => _wanted;

    /// <summary>
    /// Applies the switch. Switching on starts the source over from now (owner questions 2 and 3: mail sent while it was
    /// off, or before it was ever on, is never read); the returned task ends when that is done. The gate opens in the next
    /// poll, which reads nothing, so Sent Items is read from the poll after that. If the start-over fails the source stays
    /// closed and the next poll tries again. Safe from any thread.
    /// </summary>
    public Task SetEnabled(bool on)
    {
        lock (_gate)
        {
            if (_wanted == on) return Task.CompletedTask;
            _wanted = on;
            if (!on) _open = false;
        }
        return on && !_waiting ? Task.Run(() => { StartOver(); }) : Task.CompletedTask;
    }

    /// <summary>Called by <see cref="PipelineHost"/> once its pipeline exists, so a switch-on made before that still starts over.</summary>
    internal Task Attach(IngestPipeline pipeline)
    {
        lock (_gate) _pipeline = pipeline;
        // Waiting on others reads on from where it got to: mail sent while Task was closed still counts.
        return _waiting ? Task.CompletedTask : Task.Run(() => { StartOver(); });
    }

    // The gate opens only here, inside a poll, and that poll's own read is skipped: it worked out where to read from before it
    // asked the gate, so only the poll after a start-over has a read-from time that follows it. (The sweep after it starts at
    // the first read, which the start-over moved, so it reads only mail sent since.) Opening anywhere else
    // (from the pool thread that handles the switch) could let a poll with an old read-from time through.
    private bool ReadyForPoll()
    {
        if (_open) return true;
        if (StartOver())
            lock (_gate)
                if (_wanted) _open = true;
        return false;
    }

    /// <summary>The one start-over for waiting made on by default. Always false: the poll that asks reads nothing, and the next one
    /// (once this has succeeded) reads from now; a failed one is tried again by the next poll.</summary>
    private bool StartWaitingAtNow()
    {
        if (!StartOver()) return false;
        _startPending = false;
        try { waitingStarted?.Invoke(); }
        catch (Exception ex) { UiLog.Error("sent items start over: record", ex); }
        return false;
    }

    /// <summary>
    /// Moves the source's start to now; never opens the gate. Called when the switch goes on (and once the pipeline
    /// exists), and by every poll while the gate is closed: with the switch off that keeps the start at about now, so a
    /// switch turned on while Task was closed, by editing settings, still starts from about now; with the switch on it
    /// is the retry of a start-over that failed. False if it failed or there is no pipeline yet.
    /// </summary>
    private bool StartOver()
    {
        IngestPipeline? pipeline;
        lock (_gate) pipeline = _pipeline;
        if (pipeline is null) return false;
        try
        {
            (resetStart ?? ((p, source) => p.ResetStart(source)))(pipeline, PipelineHost.SentSource);
            return true;
        }
        catch (ObjectDisposedException) { return false; } // a closed queue (quit) is not an error
        catch (Exception ex)
        {
            UiLog.Error("sent items start over", ex);
            return false;
        }
    }

    /// <summary>
    /// The source as the pipeline runs it. <paramref name="sent"/> must be named <see cref="PipelineHost.SentSource"/>; its
    /// own <c>OnRead</c> still runs first. With waiting on others on (<see cref="CoreOptions.TrackWaiting"/>) the source
    /// is always read and its mail goes to the model, so a sent ask makes a waiting task; off, it is never queued.
    /// </summary>
    internal PipelineSource Register(PipelineSource sent, Action<SourceMessage>? onSentUpdate = null)
    {
        if (sent.Name != PipelineHost.SentSource)
            throw new ArgumentException($"The sent source is named '{PipelineHost.SentSource}', not '{sent.Name}'.", nameof(sent));
        var own = sent.OnRead;
        return sent with
        {
            Extract = _waiting,
            // The guard report (the gate closed) matters only to mail that goes to the model: with it, a sweep reaches
            // back for sent mail withheld while the gate was closed. Close on reply alone reads unguarded members only.
            Report = _waiting ? sent.Report : null,
            InitialLookback = TimeSpan.Zero,
            Source = new Gate(sent.Source, () => _startPending ? StartWaitingAtNow() : _waiting || ReadyForPoll()),
            OnRead = message =>
            {
                own?.Invoke(message);
                Record(message, onSentUpdate);
            },
        };
    }

    // Idempotent: the poll's overlap and every sweep hand the same item over again, and NoteOwnerReply keeps an entry id once.
    // A short window exists on purpose: CoreOptions.OfferDoneOnReply is applied after this switch (settings save, then the
    // options update), so an item read in between is kept but not yet matched; the next sweep hands it over again.
    private void Record(SourceMessage message, Action<SourceMessage>? onSentUpdate)
    {
        if (_wanted && core.Service.NoteOwnerReply(message) > 0) core.NotifyChanged();
        if ((_waiting || _wanted) && onSentUpdate is not null && !string.IsNullOrWhiteSpace(message.Body))
            onSentUpdate(message);
    }

    /// <summary>Reads nothing until the switch is on and its start-over is done, so Sent Items is never touched before.</summary>
    private sealed class Gate(IMessageSource inner, Func<bool> ready) : IMessageSource
    {
        public async IAsyncEnumerable<SourceMessage> ReadSinceAsync(DateTimeOffset since,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (!ready()) yield break;
            await foreach (var message in inner.ReadSinceAsync(since, cancellationToken).WithCancellation(cancellationToken).ConfigureAwait(false))
                yield return message;
        }
    }
}
