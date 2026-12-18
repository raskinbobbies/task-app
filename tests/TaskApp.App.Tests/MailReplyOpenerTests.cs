using System.IO;
using System.Runtime.InteropServices;
using TaskApp.Core;
using TaskApp.Outlook.Com;
using TaskApp.Outlook.Mapping;
using static TaskApp.App.Tests.OpenLatestInThreadTests;

namespace TaskApp.App.Tests;

// Windows-only (the opener lives in the net10.0-windows Outlook project); no Outlook or window is needed.

/// <summary>Focus's "reply with attachments" against fake Outlook COM objects: a draft is shown, never sent.</summary>
public sealed class MailReplyOpenerTests : IDisposable
{
    private readonly string _work = Path.Combine(Path.GetTempPath(), "taskapp-reply-src-" + Guid.NewGuid().ToString("N"));

    public MailReplyOpenerTests() => Directory.CreateDirectory(_work);

    public void Dispose()
    {
        try { Directory.Delete(_work, recursive: true); } catch (IOException) { }
    }

    /// <summary>A real file (fictional content): every file is staged to a temp copy before Outlook sees it.</summary>
    private string File(string name, string? folder = null)
    {
        var dir = folder is null ? _work : Path.Combine(_work, folder);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, name);
        System.IO.File.WriteAllText(path, "fictional attachment " + name);
        return path;
    }

    /// <summary>The per-call temp folder an attached path was staged in.</summary>
    private static string StageRootOf(string stagedPath)
    {
        var dir = Path.GetDirectoryName(stagedPath)!;
        return Path.GetFileName(dir).StartsWith("TaskApp-reply-", StringComparison.Ordinal) ? dir : Path.GetDirectoryName(dir)!;
    }

    private const string PrDeliveryTime = "http://schemas.microsoft.com/mapi/proptag/0x0E060040";

    public sealed class FakeAttachments(Func<string, Exception?>? fail = null)
    {
        public List<(string Path, int Type)> Added { get; } = [];
        public object Add(string path, int type)
        {
            if (fail?.Invoke(path) is { } e) throw e;
            Added.Add((path, type));
            return new object();
        }
    }

    public sealed class FakeReply(FakeAttachments attachments, Action? onDisplay = null, Exception? attachmentsFail = null)
    {
        public FakeAttachments Attachments => attachmentsFail is null ? attachments : throw attachmentsFail;
        public FakeAttachments Made => attachments;
        public FakeInspector GetInspector { get; } = new();
        public bool Displayed { get; private set; }
        public bool Sent { get; private set; }
        public int? ClosedWith { get; private set; }
        public void Display(bool modal) { onDisplay?.Invoke(); Displayed = true; }
        public void Send() => Sent = true;
        public void Close(int saveMode) => ClosedWith = saveMode;
    }

    public sealed class FakeMail(string id, FakeReply reply, Func<object?>? getConversation = null, Exception? replyFail = null)
    {
        public string EntryID => id;
        public string? ConversationID => null;
        public object? GetConversation() => getConversation?.Invoke();
        public List<string> Calls { get; } = [];
        public FakeReply Reply() { Calls.Add("Reply"); return replyFail is null ? reply : throw replyFail; }
        public FakeReply ReplyAll() { Calls.Add("ReplyAll"); return replyFail is null ? reply : throw replyFail; }
    }

    public sealed class FakeNs(Dictionary<string, FakeMail> items)
    {
        public object GetItemFromID(string id) => items.TryGetValue(id, out var item)
            ? item
            : throw Marshal.GetExceptionForHR(unchecked((int)0x8004010F), new IntPtr(-1))!;
        public object GetItemFromID(string id, string storeId) => GetItemFromID(id);
        public object GetDefaultFolder(int folderType) => throw new COMException($"No folder {folderType}", unchecked((int)0x8004010F));
    }

    public sealed class FakeOutlook(FakeNs ns) { public FakeNs GetNamespace(string _) => ns; }

    private static OutlookMailOpener OpenerFor(FakeOutlook app) =>
        new((work, ct, _) => Task.FromResult(work(app)), () => { });

    private static MailReplyRequest Request(bool replyAll, params string[] paths) => new("MAIL1", replyAll, paths);

    [Theory]
    [InlineData(true, "ReplyAll")]
    [InlineData(false, "Reply")]
    public async Task Builds_reply_or_reply_all_attaches_by_value_and_shows_it_without_sending(bool replyAll, string call)
    {
        var reply = new FakeReply(new FakeAttachments());
        var mail = new FakeMail("MAIL1", reply);
        var opener = OpenerFor(new FakeOutlook(new FakeNs(new() { ["MAIL1"] = mail })));

        var a = File("a.xlsx");
        var b = File("b.pdf");

        var result = await opener.OpenReplyWithAttachmentsAsync(Request(replyAll, a, b), CancellationToken.None);

        Assert.Equal(new MailReplyResult(MailOpenResult.Opened, 2), result);
        Assert.Equal([call], mail.Calls);
        Assert.Equal([("a.xlsx", 1), ("b.pdf", 1)], reply.Made.Added.Select(x => (Path.GetFileName(x.Path), x.Type)));
        Assert.DoesNotContain(reply.Made.Added, x => x.Path == a || x.Path == b); // the staged copies, never the originals
        Assert.False(Directory.Exists(StageRootOf(reply.Made.Added[0].Path)));
        Assert.True(reply.Displayed);
        Assert.True(reply.GetInspector.Activated);
        Assert.False(reply.Sent);
        Assert.Null(reply.ClosedWith);
    }

    [Fact]
    public async Task Replies_to_the_newest_mail_of_the_thread()
    {
        var table = new FakeTable([
            new FakeRow(new() { ["EntryID"] = "MAIL1", [PrDeliveryTime] = new DateTime(2026, 12, 10, 9, 0, 0, DateTimeKind.Utc), ["MessageClass"] = "IPM.Note" }),
            new FakeRow(new() { ["EntryID"] = "NEWEST", [PrDeliveryTime] = new DateTime(2026, 12, 12, 9, 0, 0, DateTimeKind.Utc), ["MessageClass"] = "IPM.Note" }),
        ]);
        var oldReply = new FakeReply(new FakeAttachments());
        var newReply = new FakeReply(new FakeAttachments());
        var old = new FakeMail("MAIL1", oldReply, () => new FakeConversation(table));
        var newest = new FakeMail("NEWEST", newReply);
        var opener = OpenerFor(new FakeOutlook(new FakeNs(new() { ["MAIL1"] = old, ["NEWEST"] = newest })));

        var result = await opener.OpenReplyWithAttachmentsAsync(Request(true, File("a.xlsx")), CancellationToken.None);

        Assert.Equal(MailOpenResult.Opened, result.Status);
        Assert.Empty(old.Calls);
        Assert.Equal(["ReplyAll"], newest.Calls);
        Assert.True(newReply.Displayed);
        Assert.False(oldReply.Displayed);
    }

    [Theory]
    [InlineData(true, "ReplyAll")]
    [InlineData(false, "Reply")]
    public async Task A_failed_latest_search_is_logged_and_replies_to_the_tasks_own_mail(bool replyAll, string call)
    {
        var reply = new FakeReply(new FakeAttachments());
        var mail = new FakeMail("MAIL1", reply, () => throw new InvalidOperationException("search"));
        var log = new List<string>();
        var app = new FakeOutlook(new FakeNs(new() { ["MAIL1"] = mail }));
        var opener = new OutlookMailOpener((work, ct, _) => Task.FromResult(work(app)), () => { }, log: log.Add);

        var result = await opener.OpenReplyWithAttachmentsAsync(Request(replyAll, File("a.xlsx")), CancellationToken.None);

        Assert.Equal(new MailReplyResult(MailOpenResult.Opened, 1), result);
        Assert.Equal([call], mail.Calls);
        Assert.True(reply.Displayed);
        Assert.Contains("outlook reply: resolve latest failed (InvalidOperationException 0x80131509), falling back to task mail", log);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_failed_reply_call_is_logged_with_its_hresult(bool replyAll)
    {
        var mail = new FakeMail("MAIL1", new FakeReply(new FakeAttachments()), replyFail: new COMException("refused", unchecked((int)0x80004005)));
        var log = new List<string>();
        var app = new FakeOutlook(new FakeNs(new() { ["MAIL1"] = mail }));
        var opener = new OutlookMailOpener((work, ct, _) => Task.FromResult(work(app)), () => { }, log: log.Add);

        var result = await opener.OpenReplyWithAttachmentsAsync(Request(replyAll, File("a.xlsx")), CancellationToken.None);

        Assert.Equal(new MailReplyResult(MailOpenResult.Unavailable, 0), result);
        Assert.Contains("outlook reply: reply failed (COMException 0x80004005)", log);
    }

    [Fact]
    public async Task A_missing_mail_is_not_found_and_nothing_is_built()
    {
        var opener = OpenerFor(new FakeOutlook(new FakeNs([])));

        var result = await opener.OpenReplyWithAttachmentsAsync(Request(true, File("a.xlsx")), CancellationToken.None);

        Assert.Equal(new MailReplyResult(MailOpenResult.NotFound, 0), result);
    }

    [Fact]
    public async Task A_failed_attachment_discards_the_draft_and_is_unavailable()
    {
        var reply = new FakeReply(new FakeAttachments(p => p.EndsWith("b.pdf") ? new COMException("locked", unchecked((int)0x80070020)) : null));
        var opener = OpenerFor(new FakeOutlook(new FakeNs(new() { ["MAIL1"] = new FakeMail("MAIL1", reply) })));

        var result = await opener.OpenReplyWithAttachmentsAsync(Request(true, File("a.xlsx"), File("b.pdf")), CancellationToken.None);

        Assert.Equal(new MailReplyResult(MailOpenResult.Unavailable, 0), result);
        Assert.False(reply.Displayed);
        Assert.False(reply.Sent);
        Assert.Equal(1, reply.ClosedWith); // olDiscard
    }

    [Fact]
    public async Task A_cancel_before_display_shows_nothing_and_discards_the_draft()
    {
        using var cts = new CancellationTokenSource();
        var reply = new FakeReply(new FakeAttachments(_ => { cts.Cancel(); return null; }));
        var app = new FakeOutlook(new FakeNs(new() { ["MAIL1"] = new FakeMail("MAIL1", reply) }));
        var opener = OpenerFor(app); // the work gets the caller's token, cancelled here while attaching

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => opener.OpenReplyWithAttachmentsAsync(Request(true, File("a.xlsx")), cts.Token));

        Assert.False(reply.Displayed);
        Assert.False(reply.Sent);
        Assert.Equal(1, reply.ClosedWith);
    }

    [Fact]
    public async Task Outlook_not_running_is_told_apart()
    {
        var opener = new OutlookMailOpener((_, _, _) => throw new OutlookUnavailableException(OutlookStatus.NotRunning, "closed"), () => { });

        var result = await opener.OpenReplyWithAttachmentsAsync(Request(true, File("a.xlsx")), CancellationToken.None);

        Assert.Equal(new MailReplyResult(MailOpenResult.NotRunning, 0), result);
    }

    [Fact]
    public async Task A_file_an_office_app_holds_open_is_staged_attached_and_the_copy_removed()
    {
        var reply = new FakeReply(new FakeAttachments(p =>
        {
            // Outlook gets the copy: its bytes are there and nobody holds it.
            using var _ = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.None);
            return null;
        }));
        var opener = OpenerFor(new FakeOutlook(new FakeNs(new() { ["MAIL1"] = new FakeMail("MAIL1", reply) })));
        var path = File("Q3 numbers.xlsx");
        using var excel = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite); // as Excel holds it

        var result = await opener.OpenReplyWithAttachmentsAsync(Request(true, path), CancellationToken.None);

        Assert.Equal(new MailReplyResult(MailOpenResult.Opened, 1), result);
        var staged = Assert.Single(reply.Made.Added).Path;
        Assert.Equal("Q3 numbers.xlsx", Path.GetFileName(staged));
        Assert.NotEqual(path, staged);
        Assert.StartsWith(Path.GetTempPath(), staged, StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(StageRootOf(staged)));
        Assert.True(reply.Displayed);
    }

    [Fact]
    public async Task Two_files_of_the_same_name_keep_their_names()
    {
        var reply = new FakeReply(new FakeAttachments());
        var opener = OpenerFor(new FakeOutlook(new FakeNs(new() { ["MAIL1"] = new FakeMail("MAIL1", reply) })));

        var result = await opener.OpenReplyWithAttachmentsAsync(
            Request(true, File("report.docx", "Draft"), File("report.docx", "Final")), CancellationToken.None);

        Assert.Equal(2, result.AttachedCount);
        var paths = reply.Made.Added.Select(x => x.Path).ToList();
        Assert.All(paths, p => Assert.Equal("report.docx", Path.GetFileName(p)));
        Assert.NotEqual(paths[0], paths[1]);
    }

    [Fact]
    public async Task A_file_that_cannot_be_read_is_unavailable_before_outlook_is_asked()
    {
        var asked = false;
        var opener = new OutlookMailOpener((_, _, _) => { asked = true; return Task.FromResult(MailOpenResult.Opened); }, () => { });

        var result = await opener.OpenReplyWithAttachmentsAsync(Request(true, Path.Combine(_work, "gone.xlsx")), CancellationToken.None);

        Assert.Equal(new MailReplyResult(MailOpenResult.Unavailable, 0), result);
        Assert.False(asked);
    }

    [Fact]
    public async Task A_failure_reading_attachments_discards_the_draft()
    {
        var reply = new FakeReply(new FakeAttachments(), attachmentsFail: new COMException("no attachments", unchecked((int)0x80004005)));
        var opener = OpenerFor(new FakeOutlook(new FakeNs(new() { ["MAIL1"] = new FakeMail("MAIL1", reply) })));

        var result = await opener.OpenReplyWithAttachmentsAsync(Request(true, File("a.xlsx")), CancellationToken.None);

        Assert.Equal(new MailReplyResult(MailOpenResult.Unavailable, 0), result);
        Assert.False(reply.Displayed);
        Assert.Equal(1, reply.ClosedWith);
    }

    [Fact]
    public async Task A_failed_display_discards_the_draft()
    {
        var reply = new FakeReply(new FakeAttachments(), onDisplay: () => throw new COMException("inspector", unchecked((int)0x80004005)));
        var opener = OpenerFor(new FakeOutlook(new FakeNs(new() { ["MAIL1"] = new FakeMail("MAIL1", reply) })));

        var result = await opener.OpenReplyWithAttachmentsAsync(Request(true, File("a.xlsx")), CancellationToken.None);

        Assert.Equal(new MailReplyResult(MailOpenResult.Unavailable, 0), result);
        Assert.False(reply.Sent);
        Assert.Equal(1, reply.ClosedWith);
        Assert.False(Directory.Exists(StageRootOf(Assert.Single(reply.Made.Added).Path)));
    }
}
