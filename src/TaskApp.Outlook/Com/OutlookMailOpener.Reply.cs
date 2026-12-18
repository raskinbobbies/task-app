using TaskApp.Core;

namespace TaskApp.Outlook.Com;

/// <summary>
/// Reply with attachments (Focus's "attach these files to a reply"): <c>Reply()</c> or <c>ReplyAll()</c> on the newest
/// mail of the task's thread, each file added by value, then <c>Display(false)</c>. Never sent and never saved by Task:
/// the owner finishes, sends or discards the draft in Outlook. Each file is first copied (off the STA thread, shared
/// read) into a per-call temp folder and attached from there: Excel, Word and PowerPoint keep a write handle on an open
/// file, which makes <c>Attachments.Add</c> on the original fail with a share violation (0x80030020).
/// </summary>
public sealed partial class OutlookMailOpener : IMailReplyOpener
{
    private const int OlByValue = 1;
    private const int OlDiscard = 1;

    public async Task<MailReplyResult> OpenReplyWithAttachmentsAsync(MailReplyRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.FilePaths.Count == 0) return new MailReplyResult(MailOpenResult.Unavailable, 0);
        var stageDir = Path.Combine(Path.GetTempPath(), "TaskApp-reply-" + Guid.NewGuid().ToString("N"));
        try
        {
            IReadOnlyList<string> staged;
            try { staged = await StageAsync(request.FilePaths, stageDir, cancellationToken).ConfigureAwait(false); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log($"outlook reply: staging failed ({e.GetType().Name} 0x{e.HResult:X8})");
                return new MailReplyResult(MailOpenResult.Unavailable, 0);
            }

            var stagedRequest = request with { FilePaths = staged };
            var attached = 0;
            var status = await RunOpenAsync(request.MailEntryId,
                (app, ct) => ShowReply(app, stagedRequest, ct, out attached), "outlook reply", cancellationToken).ConfigureAwait(false);
            return new MailReplyResult(status, status == MailOpenResult.Opened ? attached : 0);
        }
        finally { DeleteStage(stageDir); }
    }

    /// <summary>
    /// Copies each file into <paramref name="stageDir"/> under its own name, read with every share mode so a file an
    /// Office app holds open still copies. A second file of the same name goes into a numbered subfolder.
    /// </summary>
    internal static async Task<IReadOnlyList<string>> StageAsync(IReadOnlyList<string> paths, string stageDir, CancellationToken cancellationToken)
    {
        var staged = new List<string>(paths.Count);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = Path.GetFileName(path);
            var dir = stageDir;
            for (var n = 1; !names.Add(Path.Combine(dir, name)); n++)
                dir = Path.Combine(stageDir, n.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Directory.CreateDirectory(dir);
            var target = Path.Combine(dir, name);
            await using (var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, useAsync: true))
            await using (var copy = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                await source.CopyToAsync(copy, cancellationToken).ConfigureAwait(false);
            staged.Add(target);
        }
        return staged;
    }

    /// <summary>Best effort: a leftover temp copy never changes the answer.</summary>
    private void DeleteStage(string stageDir)
    {
        try { if (Directory.Exists(stageDir)) Directory.Delete(stageDir, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log($"outlook reply: temp cleanup failed ({e.GetType().Name})");
        }
    }

    /// <summary>STA thread only.</summary>
    private MailOpenResult ShowReply(dynamic app, MailReplyRequest request, CancellationToken cancellationToken, out int attached)
    {
        attached = 0;
        object? ns = null, item = null, latestItem = null, reply = null, attachments = null, inspector = null;
        try
        {
            ns = app.GetNamespace("MAPI");
            try { item = ((dynamic)ns!).GetItemFromID(request.MailEntryId); }
            catch (Exception e) when (Com.IsLookupError(e))
            {
                var result = ForLookupError(e.HResult);
                Log($"outlook reply: lookup failed 0x{e.HResult:X8} -> {result}");
                return result;
            }
            if (item is null) return MailOpenResult.NotFound;

            object target;
            try { target = ResolveLatest(ns!, item, request.MailEntryId, "outlook reply", cancellationToken, out latestItem); }
            catch (Exception e) when (!Com.IsFatal(e) && e is not OperationCanceledException)
            {
                // The task's own mail is the one "Open in Outlook" already shows.
                Log($"outlook reply: resolve latest failed ({e.GetType().Name} 0x{e.HResult:X8}), falling back to task mail");
                target = item;
            }
            cancellationToken.ThrowIfCancellationRequested();

            // Until the draft is shown, any failure discards it: no half-made draft is left behind.
            var step = "reply";
            try
            {
                reply = request.ReplyAll ? ((dynamic)target).ReplyAll() : ((dynamic)target).Reply();
                if (reply is null)
                {
                    Log("outlook reply: reply returned null");
                    return MailOpenResult.Unavailable;
                }
                step = "attachments";
                attachments = ((dynamic)reply).Attachments;
                step = "attach";
                foreach (var path in request.FilePaths)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    object? attachment = null;
                    try
                    {
                        // By value: Outlook copies the bytes into the draft now, so the temp copy can go afterwards.
                        attachment = ((dynamic)attachments!).Add(path, OlByValue);
                        attached++;
                    }
                    finally { Com.Release(attachment); }
                }

                // Timed out or cancelled already: no window afterwards, and no unsent draft left open.
                cancellationToken.ThrowIfCancellationRequested();
                step = "display";
                ((dynamic)reply).Display(false); // modeless; never Send()
            }
            catch (OperationCanceledException)
            {
                if (reply is not null) Discard(reply);
                throw;
            }
            catch (Exception e) when (!Com.IsFatal(e))
            {
                // A file too big or blocked, or a draft Outlook won't show.
                Log($"outlook reply: {step} failed ({e.GetType().Name} 0x{e.HResult:X8})");
                if (reply is not null) Discard(reply);
                return MailOpenResult.Unavailable;
            }
            try
            {
                inspector = ((dynamic)reply).GetInspector;
                ((dynamic)inspector!).Activate();
            }
            catch (Exception e) when (!Com.IsFatal(e)) { } // shown, only not raised
            return MailOpenResult.Opened;
        }
        finally
        {
            Com.Release(inspector);
            Com.Release(attachments);
            Com.Release(reply);
            Com.Release(latestItem);
            Com.Release(item);
            Com.Release(ns);
        }
    }

    private static void Discard(object reply)
    {
        try { ((dynamic)reply).Close(OlDiscard); }
        catch (Exception e) when (!Com.IsFatal(e)) { } // never shown: releasing it is enough
    }
}
