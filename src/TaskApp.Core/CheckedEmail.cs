namespace TaskApp.Core;

public enum CheckedEmailKind { NoTask, Filtered }

public sealed record CheckedEmail(string MailId, string SenderName, string? SenderAddress, string Subject,
    DateTimeOffset ReceivedAt, DateTimeOffset CheckedAt, CheckedEmailKind Kind, bool IsFirstRun, DateTimeOffset? OpenedAt = null);

public sealed partial class TaskStore
{
    public const int MaxCheckedEmails = 500;

    public bool HasAnyCheckedEmails() => Atomic(() => Scalar("SELECT 1 FROM checked_emails LIMIT 1;") is not null);

    internal bool CheckedBackfillComplete => Atomic(() =>
        Scalar("SELECT 1 FROM meta WHERE key = 'checked_backfill_v1';") is not null);

    internal bool BackfillCheckedEmails(IEnumerable<CheckedEmail> emails, DateTimeOffset now) => Atomic(() =>
    {
        if (CheckedBackfillComplete) return false;
        var inserted = 0;
        foreach (var email in emails)
        {
            inserted += WriteCheckedEmail(email, insertOnly: true);
            if (inserted >= MaxCheckedEmails) break;
        }
        TrimCheckedEmails(now);
        Exec("INSERT INTO meta (key, value) VALUES ('checked_backfill_v1', '1');");
        return inserted > 0;
    });

    public bool UpsertCheckedEmail(CheckedEmail email, DateTimeOffset now) => Atomic(() =>
    {
        if (WriteCheckedEmail(email, insertOnly: false) == 0) return false;
        TrimCheckedEmails(now);
        return true;
    });

    private int WriteCheckedEmail(CheckedEmail email, bool insertOnly)
    {
        if (string.IsNullOrWhiteSpace(email.MailId)) return 0;
        static string Header(string text, int limit)
        {
            var clean = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (clean.Length <= limit) return clean;
            return clean[..(char.IsHighSurrogate(clean[limit - 1]) ? limit - 1 : limit)];
        }

        return Exec("""
            INSERT INTO checked_emails (mail_id, sender_name, sender_address, subject, received_at, checked_at, kind, is_first_run, opened_at)
            VALUES ($id, $name, $address, $subject, $received, $checked, $kind, $first, $opened)
            ON CONFLICT(mail_id)
            """ + (insertOnly ? " DO NOTHING;" : """
             DO UPDATE SET sender_name = excluded.sender_name,
                sender_address = COALESCE(excluded.sender_address, checked_emails.sender_address),
                subject = excluded.subject, received_at = excluded.received_at, checked_at = excluded.checked_at,
                kind = excluded.kind, is_first_run = MAX(checked_emails.is_first_run, excluded.is_first_run);
            """), ("$id", email.MailId), ("$name", Header(email.SenderName, 160)),
            ("$address", string.IsNullOrWhiteSpace(email.SenderAddress) ? DBNull.Value : Header(email.SenderAddress, 200)),
            ("$subject", Header(email.Subject, 300)), ("$received", Write(email.ReceivedAt)),
            ("$checked", Write(email.CheckedAt)), ("$kind", email.Kind.ToString()), ("$first", email.IsFirstRun),
            ("$opened", Write(email.OpenedAt)));
    }

    private void TrimCheckedEmails(DateTimeOffset now)
    {
        Exec("DELETE FROM checked_emails WHERE received_at < $cutoff;", ("$cutoff", Write(now.AddDays(-7))));
        Exec("""
            DELETE FROM checked_emails WHERE mail_id IN (
                SELECT mail_id FROM checked_emails ORDER BY received_at DESC, mail_id DESC LIMIT -1 OFFSET $cap);
            """, ("$cap", MaxCheckedEmails));
    }

    public IReadOnlyList<CheckedEmail> ListCheckedEmails(DateTimeOffset now) => Atomic(() =>
    {
        Exec("DELETE FROM checked_emails WHERE received_at < $cutoff;", ("$cutoff", Write(now.AddDays(-7))));
        return QueryChecked("""
            WHERE marked_read_at IS NULL AND received_at >= CASE is_first_run WHEN 1 THEN $week ELSE $recent END
              AND NOT EXISTS (SELECT 1 FROM task_sources WHERE source_id = mail_id
                  OR (source_id >= mail_id || '#' AND source_id < mail_id || '$'))
            ORDER BY received_at DESC, mail_id ASC LIMIT $cap
            """, ("$week", Write(now.AddDays(-7))), ("$recent", Write(now.AddHours(-48))), ("$cap", MaxCheckedEmails));
    });

    internal CheckedEmail? FindCheckedEmail(string mailId) => Atomic(() =>
        QueryChecked("WHERE mail_id = $id", ("$id", mailId)).SingleOrDefault());

    private List<CheckedEmail> QueryChecked(string where, params (string, object)[] args)
    {
        using var cmd = Command("""
            SELECT mail_id, sender_name, sender_address, subject, received_at, checked_at, kind, is_first_run, opened_at
            FROM checked_emails
            """ + " " + where, args);
        using var r = cmd.ExecuteReader();
        var rows = new List<CheckedEmail>();
        while (r.Read())
            rows.Add(new(r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetString(3),
                ReadTime(r, 4)!.Value, ReadTime(r, 5)!.Value, Enum.Parse<CheckedEmailKind>(r.GetString(6)), r.GetBoolean(7), ReadTime(r, 8)));
        return rows;
    }

    public void MarkCheckedEmailOpened(string mailId, DateTimeOffset at) => Atomic(() =>
        Exec("UPDATE checked_emails SET opened_at = COALESCE(opened_at, $at) WHERE mail_id = $id;",
            ("$at", Write(at)), ("$id", mailId)));

    public void MarkCheckedEmailsRead(IReadOnlyList<string> mailIds, DateTimeOffset at) => SetCheckedRead(mailIds, at);
    public void RestoreCheckedEmailsUnread(IReadOnlyList<string> mailIds) => SetCheckedRead(mailIds, null);

    private void SetCheckedRead(IReadOnlyList<string> mailIds, DateTimeOffset? at) => Atomic(() =>
        Exec("UPDATE checked_emails SET marked_read_at = $at WHERE mail_id IN (SELECT value FROM json_each($ids));",
            ("$at", Write(at)), ("$ids", System.Text.Json.JsonSerializer.Serialize(mailIds))));
}

public sealed partial class TaskService
{
    public bool HasAnyCheckedEmails() => store.HasAnyCheckedEmails();

    public bool CheckedBackfillComplete => store.CheckedBackfillComplete;

    public bool BackfillCheckedEmails(IEnumerable<CheckedEmail> emails) => store.BackfillCheckedEmails(emails, UtcNow);

    public bool RecordCheckedEmail(string mailId, string senderName, string? senderAddress, string subject,
        DateTimeOffset receivedAt, CheckedEmailKind kind, bool isFirstRun)
    {
        var now = UtcNow;
        return store.UpsertCheckedEmail(new(mailId, senderName, senderAddress, subject, receivedAt, now, kind, isFirstRun), now);
    }

    public IReadOnlyList<CheckedEmail> ListCheckedEmails() => store.ListCheckedEmails(UtcNow);
    public void MarkCheckedEmailOpened(string mailId) => store.MarkCheckedEmailOpened(mailId, UtcNow);
    public void MarkCheckedEmailsRead(IReadOnlyList<string> mailIds) => store.MarkCheckedEmailsRead(mailIds, UtcNow);
    public void RestoreCheckedEmailsUnread(IReadOnlyList<string> mailIds) => store.RestoreCheckedEmailsUnread(mailIds);

    public TaskItem? PromoteCheckedEmailToTask(string mailId) => store.Atomic(() =>
    {
        if (store.FindCheckedEmail(mailId) is not { } email) return null;
        var title = email.Subject.Length == 0 ? "(No subject)" : email.Subject;
        var task = CreateFromFocusCore(title, mailId, email).Task;
        store.MarkCheckedEmailsRead([mailId], UtcNow);
        return task;
    });
}
