using TaskApp.Core;

namespace TaskApp.Core.Tests;

public sealed class CheckedEmailTests : IDisposable
{
    private readonly TaskStore _store = TaskStore.InMemory();
    private readonly TaskService _tasks;
    private static readonly DateTimeOffset Now = Fx.Wed10am;

    public CheckedEmailTests() => _tasks = new(_store, new CoreOptions(), new FakeClock(Now));
    public void Dispose() => _store.Dispose();

    private void Record(string id, int hours = 0, bool first = false) =>
        _tasks.RecordCheckedEmail(id, " Sam\r\n Rivers ", "sam@example.test", "Quarterly\t deck",
            Now.AddHours(-hours), CheckedEmailKind.NoTask, first);

    [Fact]
    public void Migration_v24_leaves_existing_checked_mail_unopened()
    {
        using var file = new TaskStoreTests.TempDb();
        file.Run(string.Join('\n', TaskStoreTests.MigrationSteps().Take(23)) + """
            INSERT INTO checked_emails (mail_id, sender_name, subject, received_at, checked_at, kind)
            VALUES ('mail', '', '', '2025-12-10T10:00:00.0000000Z', '2025-12-10T10:00:00.0000000Z', 'NoTask');
            PRAGMA user_version = 23;
            """);
        using var store = TaskStore.Open(file.Path);
        Assert.Equal("TEXT", file.Scalar("SELECT type FROM pragma_table_info('checked_emails') WHERE name = 'opened_at';"));
        Assert.Null(Assert.IsType<CheckedEmail>(store.FindCheckedEmail("mail")).OpenedAt);
    }

    [Fact]
    public void First_open_survives_reopening_upsert_and_read_undo()
    {
        Record("mail");
        _tasks.MarkCheckedEmailOpened("mail");
        Assert.Equal(Now, Assert.Single(_tasks.ListCheckedEmails()).OpenedAt);
        _store.MarkCheckedEmailOpened("mail", Now.AddMinutes(5));
        _tasks.MarkCheckedEmailsRead(["mail"]);
        Record("mail");
        Assert.Empty(_tasks.ListCheckedEmails());
        _tasks.RestoreCheckedEmailsUnread(["mail"]);
        Assert.Equal(Now, Assert.Single(_tasks.ListCheckedEmails()).OpenedAt);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  \t ")]
    public void Presence_includes_read_rows_and_missing_address_does_not_erase_a_known_one(string? address)
    {
        Assert.False(_tasks.HasAnyCheckedEmails());
        Record("mail");
        Assert.True(_store.HasAnyCheckedEmails());
        _tasks.MarkCheckedEmailsRead(["mail"]);
        _tasks.RecordCheckedEmail("mail", "Sam", address, "Update", Now, CheckedEmailKind.Filtered, true);
        Assert.Empty(_tasks.ListCheckedEmails());
        Assert.True(_tasks.HasAnyCheckedEmails());
        _tasks.RestoreCheckedEmailsUnread(["mail"]);
        Assert.Equal("sam@example.test", Assert.Single(_tasks.ListCheckedEmails()).SenderAddress);
    }

    [Fact]
    public void Retention_uses_received_time_and_preserves_initial_scan_and_read_across_upserts()
    {
        Record("week", 168, true);
        Record("recent", 48);
        Record("hidden", 49);
        Record("old", 169, true);
        Record(" ");
        Assert.Null(_store.FindCheckedEmail("old"));
        Assert.NotNull(_store.FindCheckedEmail("hidden"));
        Assert.Equal(["recent", "week"], _tasks.ListCheckedEmails().Select(e => e.MailId));
        _tasks.MarkCheckedEmailsRead(["week", "recent"]);
        Record("week", 168);
        Assert.Empty(_tasks.ListCheckedEmails());
        _tasks.RestoreCheckedEmailsUnread(["week"]);
        var row = Assert.Single(_tasks.ListCheckedEmails());
        Assert.True(row.IsFirstRun);
        Assert.Equal("Sam Rivers", row.SenderName);
        Assert.Equal("Quarterly deck", row.Subject);
        Assert.Empty(_store.ListCheckedEmails(Now.AddTicks(1)));
        Assert.Null(_store.FindCheckedEmail("week"));
    }

    [Fact]
    public void Caps_headers_and_prunes_oldest_then_lowest_id()
    {
        Record("older", 1);
        for (var i = 0; i <= 500; i++) Record($"id{i:D3}");
        var rows = _tasks.ListCheckedEmails();
        Assert.Equal(500, rows.Count);
        Assert.Equal("id001", rows[0].MailId);
        Assert.Null(_store.FindCheckedEmail("older"));
        Assert.Null(_store.FindCheckedEmail("id000"));
        _tasks.RecordCheckedEmail("id001", new('a', 180), new('b', 220), new('c', 350), Now, CheckedEmailKind.Filtered, false);
        var row = _tasks.ListCheckedEmails()[0];
        Assert.Equal((160, 200, 300), (row.SenderName.Length, row.SenderAddress!.Length, row.Subject.Length));
        Assert.Equal(CheckedEmailKind.Filtered, row.Kind);
    }

    [Fact]
    public void Promotion_preserves_metadata_and_reuses_exact_or_split_tasks()
    {
        Assert.Null(_tasks.PromoteCheckedEmailToTask("missing"));
        Record("mail", 3);
        Record("split");
        var existing = _tasks.CreateFromFocus("Specific ask", "split#2").Task;
        _tasks.Done(existing.Id);
        Assert.Equal("mail", Assert.Single(_tasks.ListCheckedEmails()).MailId);
        var task = _tasks.PromoteCheckedEmailToTask("mail")!;
        Assert.Equal(TaskState.Active, task.State);
        Assert.Equal("mail", Assert.Single(task.SourceIds));
        Assert.Equal("Quarterly deck", task.Summary);
        Assert.Equal("Sam Rivers", task.Requester);
        Assert.Equal("sam@example.test", task.RequesterAddress);
        Assert.Equal(Now.AddHours(-3), task.AskedAt);
        Assert.Equal(task.Id, _tasks.PromoteCheckedEmailToTask("mail")!.Id);
        var reopened = _tasks.PromoteCheckedEmailToTask("split")!;
        Assert.Equal(existing.Id, reopened.Id);
        Assert.Equal(TaskState.Active, reopened.State);
        Assert.Equal(2L, _store.Atomic(() =>
        {
            using var cmd = _store.Command("SELECT COUNT(*) FROM checked_emails WHERE marked_read_at IS NOT NULL;");
            return cmd.ExecuteScalar();
        }));
        _tasks.RestoreCheckedEmailsUnread(["mail", "split"]);
        Assert.Empty(_tasks.ListCheckedEmails());
    }
}
