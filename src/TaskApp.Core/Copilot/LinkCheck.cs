namespace TaskApp.Core.Copilot;

public enum LinkVerdict
{
    /// <summary>Show as plain text, never open.</summary>
    Refused,
    /// <summary>May be opened in the owner's browser.</summary>
    Allowed,
    /// <summary>An unknown <c>&lt;tenant&gt;.sharepoint.com</c> host: ask the owner whether it is their company's.</summary>
    AskTenant,
}

/// <summary>Which links from a Copilot answer Task may open (<c>docs/COPILOT.md</c>, "The rule"). Only
/// <see cref="Uri.Host"/> is checked, so a userinfo, port or IDN trick fails.</summary>
public static class LinkCheck
{
    /// <summary>Longer links are refused (and not kept from a paste).</summary>
    public const int MaxLength = 2000;

    public static readonly IReadOnlyList<string> MicrosoftHosts =
    [
        "outlook.office.com", "outlook.office365.com", "outlook.cloud.microsoft", "teams.microsoft.com", "teams.cloud.microsoft",
    ];

    private static readonly HashSet<string> ItemParameters =
        new(["ItemID", "id", "messageId", "threadId", "meetingId"], StringComparer.OrdinalIgnoreCase);

    /// <param name="tenantHosts">The SharePoint hosts the owner said are theirs (<c>AppSettings.CopilotTenantHosts</c>).</param>
    public static LinkVerdict Check(string? link, IEnumerable<string> tenantHosts)
    {
        if (Parse(link) is not { } uri) return LinkVerdict.Refused;
        var host = uri.Host;
        if (MicrosoftHosts.Contains(host)) return LinkVerdict.Allowed;
        if (tenantHosts.Any(t => string.Equals(t, host, StringComparison.OrdinalIgnoreCase))) return LinkVerdict.Allowed;
        var dot = host.IndexOf('.');
        return dot > 0 && host[(dot + 1)..] == "sharepoint.com" ? LinkVerdict.AskTenant : LinkVerdict.Refused;
    }

    /// <summary>The link as an item key: lower-case scheme and host, no fragment, the path kept, and only the query
    /// parameters that name the item, their names lower-cased, sorted. Null when the link fails the shape rules
    /// <see cref="Check"/> starts with (https, no userinfo or port, ASCII host); the host list is not checked, so a
    /// link Task won't open still gets a key.</summary>
    public static string? Normalise(string? link)
    {
        if (Parse(link) is not { } uri) return null;
        var query = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2))
            .Where(p => ItemParameters.Contains(Uri.UnescapeDataString(p[0])))
            .Select(p => Uri.UnescapeDataString(p[0]).ToLowerInvariant() + "=" + (p.Length > 1 ? p[1] : ""))
            .Order(StringComparer.Ordinal).ToList();
        var path = uri.GetComponents(UriComponents.Path | UriComponents.KeepDelimiter, UriFormat.UriEscaped);
        return "https://" + uri.Host + path + (query.Count > 0 ? "?" + string.Join("&", query) : "");
    }

    /// <summary>The link as a <see cref="Uri"/> when it passes the shape rules: https, no userinfo, default port, an ASCII
    /// host without punycode labels, no backslash anywhere (.NET reads <c>https:\host/x</c> as <c>https://host/x</c>, and a
    /// browser may read such a link differently). What is shown and opened is this uri's <see cref="Uri.AbsoluteUri"/>,
    /// never the pasted text. The host list is not checked here: see <see cref="Check"/>.</summary>
    public static Uri? Parse(string? link)
    {
        if (string.IsNullOrWhiteSpace(link) || link.Length >= MaxLength || link.Contains('\\')) return null;
        if (!Uri.TryCreate(link.Trim(), UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length > 0 || !uri.IsDefaultPort) return null;
        var host = uri.Host;
        if (host.Length == 0 || !host.All(char.IsAscii) || uri.HostNameType != UriHostNameType.Dns || host.EndsWith('.')) return null;
        return host.Split('.').Any(l => l.StartsWith("xn--", StringComparison.OrdinalIgnoreCase)) ? null : uri;
    }
}
