using System.Security.Cryptography;
using System.Text;

namespace TaskApp.Core.Copilot;

public enum CopilotProposalStatus { Pending, Kept, Merged, Dismissed, Unreadable, Ignored }

/// <summary>
/// An item pasted from Copilot, waiting for the owner or decided (<c>docs/COPILOT.md</c>, "The proposals table").
/// <see cref="Item"/> is null only for a line Task couldn't read, whose text is <see cref="Raw"/>. A pending proposal
/// with <see cref="MatchTaskId"/> offers <b>Same as</b> that task; one with <see cref="LikeSummary"/> looks like an item
/// the owner dismissed on <see cref="LikeDismissedAt"/> (Keep or Dismiss, no Same as).
/// </summary>
public sealed record CopilotProposal(
    string Key, CopilotProposalStatus Status, CopilotItem? Item, DateTimeOffset CreatedAt, DateTimeOffset? DecidedAt = null,
    Guid? MatchTaskId = null, string? LikeSummary = null, DateTimeOffset? LikeDismissedAt = null, string? Raw = null)
{
    /// <summary>Keys of later lines that read as this same item (Copilot reworded or split it): they become sources of
    /// the task on Keep or Same as, so a repeat of one of them is already in Task.</summary>
    public IReadOnlyList<string> Absorbed { get; init; } = [];

    /// <summary>What the lines that joined this card said, in order, each different from the card's own text: the
    /// card shows them ("Copilot also said: …"), and Keep or Same as writes them into the task's comment, so a line
    /// that joined is never lost unseen.</summary>
    public IReadOnlyList<string> AlsoSaid { get; init; } = [];

    /// <summary>The key of the dismissed proposal this card looks like; null unless <see cref="LikeSummary"/> is set.</summary>
    public string? LikeKey { get; init; }

    /// <summary>Copilot said it found this in mail, which the import no longer asks for: the card says so.</summary>
    public bool InMail => Item?.Source == CopilotSource.Email;
}

/// <summary>What one paste did, for the page's summary line. <see cref="Waiting"/> items were already on a card waiting
/// here (same key: its fields refreshed); <see cref="Joined"/> read as the same item as a waiting card (reworded, or one
/// ask Copilot split) and joined it without changing its text; <see cref="LikeClosed"/> matched a recently closed task;
/// <see cref="Dismissed"/> were dismissed before.</summary>
public sealed record CopilotImportSummary(
    CopilotAnswer Answer, int New, int LikeTasks, int AlreadyInTask, int LikeDismissed, int Waiting, int Dismissed,
    int Unreadable, int Joined = 0, int LikeClosed = 0)
{
    public int Found => Answer.Items.Count;

    /// <summary>"Copilot found 10: 5 new, 2 look like tasks you have, 2 already in Task, 1 like one you dismissed".</summary>
    public string Line()
    {
        var parts = new List<string>();
        void Part(int n, string text) { if (n > 0) parts.Add($"{n} {text}"); }
        Part(New, "new");
        Part(LikeTasks, LikeTasks == 1 ? "looks like a task you have" : "look like tasks you have");
        Part(LikeClosed, LikeClosed == 1 ? "looks like a closed task" : "look like closed tasks");
        Part(AlreadyInTask, "already in Task");
        Part(LikeDismissed, "like one you dismissed");
        Part(Waiting, "already waiting here");
        Part(Joined, Joined == 1 ? "joins a card waiting here" : "join cards waiting here");
        Part(Dismissed, "dismissed before");
        return parts.Count == 0 ? $"Copilot found {Found}." : $"Copilot found {Found}: {string.Join(", ", parts)}";
    }
}

/// <summary>The stored source ids of Copilot items (<c>docs/COPILOT.md</c>, "Item key").</summary>
public static class CopilotKeys
{
    public const string Prefix = "copilot:";
    public const string RawPrefix = "copilot-raw:";

    /// <summary>
    /// <c>copilot:</c> + a hash of folded from and what, and the asked date when Copilot gave one (never the paste time,
    /// which would make every paste a new key). With a link: <see cref="Link"/> + <see cref="TextMark"/> + a hash of from
    /// and what, because the actions of one meeting share its link. A promise hashes as "me" whichever of the owner's names
    /// Copilot used.
    /// </summary>
    public static string Item(CopilotItem item)
    {
        var from = item.FromOwner ? "me" : string.Join(' ', TaskSearch.Fold(item.From).Split(' ', StringSplitOptions.RemoveEmptyEntries));
        var said = from + "|" + TaskSearch.Fold(item.What.Trim());
        if (Link(item) is { } link) return link + TextMark + Hash(said);
        return Prefix + Hash(said + (item.Asked is { } a ? "|" + a.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) : ""));
    }

    /// <summary>Between the link and the text's hash in a key. A normalised link holds no <c>#</c>.</summary>
    public const string TextMark = "#what-";

    /// <summary><c>copilot:</c> + the normalised link, or null without one. Until 2026-12-15 this was the whole key of an item
    /// with a link, so stored items can still hold it.</summary>
    public static string? Link(CopilotItem item) => LinkCheck.Normalise(item.Link) is { } link ? Prefix + link : null;

    /// <summary>The key of a line Task couldn't read: <c>copilot-raw:</c> + a hash of the line as shown.</summary>
    public static string Raw(string line) => RawPrefix + Hash(line.Trim());

    private static string Hash(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];
}
