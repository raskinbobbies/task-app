using System.Globalization;

namespace TaskApp.Core;

/// <summary>Derives a company display name from a non-generic email domain.</summary>
public static class ContactDomainCompany
{
    private static readonly HashSet<string> Consumer = new(StringComparer.OrdinalIgnoreCase)
    {
        "gmail", "googlemail", "outlook", "hotmail", "live", "msn", "yahoo", "ymail", "icloud", "me", "mac", "aol",
        "gmx", "proton", "protonmail", "fastmail", "zoho",
    };

    private static readonly HashSet<string> SecondLevel = new(StringComparer.OrdinalIgnoreCase)
    {
        "co", "com", "org", "net", "ac", "gov", "edu",
    };

    /// <summary>"sam@mail.acme.example" (or a two-part ccTLD like ".co.uk") gives "Acme"; null for a consumer mail provider or no usable domain.</summary>
    public static string? FromAddress(string? email)
    {
        if (string.IsNullOrWhiteSpace(email)) return null;
        var at = email.LastIndexOf('@');
        if (at < 0) return null;
        var labels = email[(at + 1)..].Trim().TrimEnd('.').Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (labels.Length < 2) return null;
        var i = labels.Length >= 3 && labels[^1].Length == 2 && SecondLevel.Contains(labels[^2]) ? labels.Length - 3 : labels.Length - 2;
        var name = labels[i];
        return Consumer.Contains(name) ? null : char.ToUpper(name[0], CultureInfo.InvariantCulture) + name[1..].ToLowerInvariant();
    }

    /// <summary>First non-generic company name across a sequence of email addresses, or null when none applies.</summary>
    public static string? FromAddresses(IEnumerable<string> addresses)
    {
        foreach (var address in addresses)
        {
            if (FromAddress(address) is { } company) return company;
        }
        return null;
    }
}
