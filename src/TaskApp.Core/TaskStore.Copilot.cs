using System.Globalization;
using Microsoft.Data.Sqlite;
using TaskApp.Core.Copilot;

namespace TaskApp.Core;

/// <summary>The <c>copilot_proposals</c> table (v12; <c>docs/COPILOT.md</c>, "The proposals table").</summary>
public sealed partial class TaskStore
{
    private const string ProposalColumns =
        "key, status, summary, requester, from_owner, from_address, source, asked_on, due_on, due_text, link, " +
        "match_task_id, like_summary, like_at, created_at, decided_at, raw, absorbed, also_said, like_key";

    internal CopilotProposal? Proposal(string key) =>
        Proposals("WHERE key = $key", ("$key", key)).SingleOrDefault();

    /// <summary>The proposal whose own key, or one of whose absorbed keys, is <paramref name="key"/>.</summary>
    internal CopilotProposal? ProposalHolding(string key) =>
        Proposals("WHERE key = $key OR instr(absorbed, char(10) || $key || char(10)) > 0 ORDER BY key = $key DESC LIMIT 1",
            ("$key", key)).SingleOrDefault();

    /// <summary>The proposals with an item whose own or absorbed key is this link's (<see cref="CopilotKeys.Link"/>), with or
    /// without a text hash.</summary>
    internal IReadOnlyList<CopilotProposal> ProposalsWithLink(string link) =>
        Proposals("WHERE summary IS NOT NULL AND (key = $k OR substr(key, 1, length($p)) = $p " +
                  "OR instr(absorbed, char(10) || $k || char(10)) > 0 OR instr(absorbed, char(10) || $p) > 0) ORDER BY created_at, key",
            ("$k", link), ("$p", link + CopilotKeys.TextMark));

    /// <summary>The tasks holding a source key of this link, with or without a text hash.</summary>
    internal IReadOnlyList<TaskItem> TasksWithLink(string link) =>
        Query("WHERE id IN (SELECT task_id FROM task_sources WHERE source_id = $k OR (source_id >= $p AND source_id < $hi))",
            ("$k", link), ("$p", link + CopilotKeys.TextMark), ("$hi", link + CopilotKeys.TextMark[..^1] + (char)(CopilotKeys.TextMark[^1] + 1)));

    /// <summary>Proposals of one status, oldest first.</summary>
    internal IReadOnlyList<CopilotProposal> Proposals(CopilotProposalStatus status) =>
        Proposals("WHERE status = $s ORDER BY created_at, key", ("$s", Name(status)));

    internal int CountProposals(CopilotProposalStatus status)
    {
        lock (_gate)
        {
            using var cmd = Command("SELECT COUNT(*) FROM copilot_proposals WHERE status = $s;", ("$s", Name(status)));
            return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
    }

    /// <summary>Inserts or replaces the row with this key.</summary>
    internal void PutProposal(CopilotProposal p) => Atomic(() =>
    {
        var i = p.Item;
        object Text(string? s) => (object?)s ?? DBNull.Value;
        object Day(DateOnly? d) => d is { } v ? v.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : DBNull.Value;
        return Exec($"""
            INSERT OR REPLACE INTO copilot_proposals ({ProposalColumns}) VALUES ($key, $status, $summary, $requester,
                $owner, $address, $source, $asked, $due, $dueText, $link, $match, $like, $likeAt, $created, $decided, $raw, $absorbed, $alsoSaid, $likeKey);
            """,
            ("$key", p.Key), ("$status", Name(p.Status)), ("$summary", Text(i?.What)), ("$requester", Text(i?.From)),
            ("$owner", i?.FromOwner == true ? 1 : 0), ("$address", Text(i?.FromAddress)),
            ("$source", Text(i?.Source.ToString().ToLowerInvariant())), ("$asked", Day(i?.Asked)), ("$due", Day(i?.Due)),
            ("$dueText", Text(i?.DueText)), ("$link", Text(i?.Link)), ("$match", Text(p.MatchTaskId?.ToString())),
            ("$like", Text(p.LikeSummary)), ("$likeAt", Write(p.LikeDismissedAt)), ("$created", Write(p.CreatedAt)),
            ("$decided", Write(p.DecidedAt)), ("$raw", Text(p.Raw)),
            ("$absorbed", p.Absorbed.Count == 0 ? DBNull.Value : "\n" + string.Join("\n", p.Absorbed) + "\n"),
            ("$alsoSaid", p.AlsoSaid.Count == 0 ? DBNull.Value : string.Join("\n", p.AlsoSaid)),
            ("$likeKey", Text(p.LikeKey)));
    });

    /// <summary>Deletes decided rows (not pending or unreadable) decided before <paramref name="before"/>.</summary>
    internal int PurgeProposals(DateTimeOffset before) => Atomic(() =>
        Exec("DELETE FROM copilot_proposals WHERE status NOT IN ('pending', 'unreadable') AND decided_at < $t;",
            ("$t", Write(before))));

    private List<CopilotProposal> Proposals(string where, params (string Name, object Value)[] args)
    {
        lock (_gate)
        {
            using var cmd = Command($"SELECT {ProposalColumns} FROM copilot_proposals {where};", args);
            using var r = cmd.ExecuteReader();
            var rows = new List<CopilotProposal>();
            while (r.Read())
            {
                string? S(int c) => r.IsDBNull(c) ? null : r.GetString(c);
                DateOnly? D(int c) => S(c) is { } s ? DateOnly.ParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture) : null;
                var status = Enum.Parse<CopilotProposalStatus>(r.GetString(1), ignoreCase: true);
                var item = S(2) is { } what
                    ? new CopilotItem(D(8), S(9), S(3) ?? "", S(5), r.GetInt32(4) != 0,
                        Enum.TryParse<CopilotSource>(S(6), ignoreCase: true, out var src) ? src : CopilotSource.Other,
                        D(7), what, S(10))
                    : null;
                rows.Add(new CopilotProposal(r.GetString(0), status, item, ReadTime(r, 14)!.Value, ReadTime(r, 15),
                    S(11) is { } m ? Guid.Parse(m) : null, S(12), ReadTime(r, 13), S(16))
                {
                    Absorbed = S(17)?.Split('\n', StringSplitOptions.RemoveEmptyEntries) ?? [],
                    AlsoSaid = S(18)?.Split('\n', StringSplitOptions.RemoveEmptyEntries) ?? [],
                    LikeKey = S(19),
                });
            }
            return rows;
        }
    }

    private static string Name(CopilotProposalStatus status) => status.ToString().ToLowerInvariant();
}
