using System.Text.RegularExpressions;

namespace TaskApp.Core;

/// <summary>
/// Whether a sender address belongs to a system (no-reply, notifications, newsletters). Shared by the mail rule filter
/// and the Outlook mapping, which must not swap an automated sender for the person it writes on behalf of.
/// </summary>
public static partial class AutomatedSender
{
    /// <summary>Accepts "Name &lt;a@b&gt;" as well as a bare address.</summary>
    public static bool IsAutomated(string address) => AutomatedLocalPart().IsMatch(LocalPart(address));

    private static string LocalPart(string address)
    {
        var lt = address.LastIndexOf('<');
        var bare = (lt >= 0 ? address[(lt + 1)..].TrimEnd('>', ' ') : address).Trim().ToLowerInvariant();
        var at = bare.IndexOf('@');
        return at >= 0 ? bare[..at] : bare;
    }

    [GeneratedRegex(@"^(no[-_.]?reply|do[-_.]?not[-_.]?reply|mailer[-_.]daemon|postmaster|bounces?|notifications?|notify|alerts?|newsletters?|news|marketing|digest)([-_.+].*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex AutomatedLocalPart();
}
