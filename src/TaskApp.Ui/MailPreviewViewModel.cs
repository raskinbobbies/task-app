using TaskApp.Core;
using TaskApp.Ui.Now;

namespace TaskApp.Ui;

/// <summary>
/// The live mail preview under a task (Triage, Now, the task page): sender, time and first lines of the task's mail, read
/// from Outlook when the task shows. Held in memory for that one task only: never stored, written to the database, a log
/// or settings. Another task, or <see cref="Clear"/>, drops it and cancels any read still on its way.
/// </summary>
public sealed class MailPreviewViewModel(string what, TimeProvider? clock = null) : Observable
{
    /// <summary>A backstop for a previewer that ignores its own limit: the Outlook one gives up after 1.5 s of its own (which
    /// includes any wait behind other Outlook work), so this only matters for a seam that doesn't.</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(3);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private IMailPreview? _previewer;
    private Guid? _for;            // the task the preview below was asked for
    private string? _mailId;
    private MailPreview? _preview;
    private bool _missed;          // asked and got nothing: the quiet line shows
    private CancellationTokenSource? _limit;

    /// <summary>Wires the reader. Null (a fake-mail run) shows neither the preview nor the quiet line. Drops what is held;
    /// the owner calls <see cref="Load"/> again.</summary>
    public void UsePreview(IMailPreview? previewer)
    {
        _previewer = previewer;
        Clear();
    }

    /// <summary>A reader is wired, so a task with a mail will get a preview or the quiet line.</summary>
    public bool IsEnabled => _previewer is not null;

    /// <summary>The task the held preview (or the read on its way) is for; null when none.</summary>
    public Guid? For => _for;

    /// <summary>"Jordan Lee · Today 10:42": who sent the mail and when; empty until a preview is read.</summary>
    public string PreviewHeader => _preview is { } p
        ? string.Join(" · ", new[] { p.From, p.Received is { } at ? TaskText.When(at, _clock) : "" }.Where(x => x.Length > 0))
        : string.Empty;

    /// <summary>The first lines of the new text of the mail, one per line; empty when there are none.</summary>
    public string PreviewText => _preview is { } p ? string.Join('\n', p.Lines) : string.Empty;

    public bool HasPreview => PreviewHeader.Length > 0 || PreviewText.Length > 0;

    /// <summary>Quiet line when the mail couldn't be read from Outlook (not running, moved, busy, slow); never an error dialog.</summary>
    public string PreviewNote => _missed && _for is not null ? "Couldn't show this mail here" : string.Empty;
    public bool HasPreviewNote => PreviewNote.Length > 0;

    /// <summary>The preview or its quiet line has something to show.</summary>
    public bool IsShown => HasPreview || HasPreviewNote;

    /// <summary>
    /// Reads <paramref name="mailId"/> for <paramref name="taskId"/>, once: asking again for the same task and mail does
    /// nothing (a refresh must not read the mail again). The answer lands when it comes, and only if this is still the task
    /// asked about. A null mail id, or no reader, clears. Nothing is logged but the error type.
    /// </summary>
    public void Load(Guid taskId, string? mailId)
    {
        if (_previewer is not { } previewer || mailId is null)
        {
            Clear();
            return;
        }
        if (_for == taskId && _mailId == mailId) return;
        Clear();
        (_for, _mailId) = (taskId, mailId);
        var limit = _limit = new CancellationTokenSource(Limit);
        var token = limit.Token; // taken now: the source is disposed when the read ends
        _ = Fetch();

        async Task Fetch()
        {
            MailPreview? got = null;
            try { got = await Task.Run(() => previewer.GetAsync(mailId, token), token); }
            catch (OperationCanceledException) { } // the task moved on, or the limit passed: not a failure to log
            catch (Exception ex) { UiLog.Info($"{what} preview: failed ({ex.GetType().Name})"); }
            finally { limit.Dispose(); }
            // The task moved on (another one, closed) while Outlook answered: this body is not for the one on show.
            if (!ReferenceEquals(_limit, limit) || _for != taskId) return;
            _preview = got;
            _missed = got is null;
            RaiseAll();
        }
    }

    /// <summary>Drops the preview held in memory and any read still on its way.</summary>
    public void Clear()
    {
        try { _limit?.Cancel(); }
        catch (ObjectDisposedException) { } // its read already ended and disposed it
        var had = _for is not null || _preview is not null || _missed;
        (_limit, _preview, _missed, _for, _mailId) = (null, null, false, null, null);
        if (had) RaiseAll();
    }

    private void RaiseAll()
    {
        foreach (var name in new[] { nameof(PreviewHeader), nameof(PreviewText), nameof(HasPreview), nameof(PreviewNote), nameof(HasPreviewNote), nameof(IsShown), nameof(For) })
            Raise(name);
    }
}
