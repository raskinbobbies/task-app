namespace TaskApp.Outlook.Mapping;

/// <summary>
/// Picks an SMTP address for a sender or recipient. Exchange ("EX") entries carry an X.500 legacy DN
/// ("/O=EXCHANGELABS/OU=...") instead of an email address, so the COM layer passes lazy lookups that are only
/// called when needed: first the cached PR_SMTP_ADDRESS property, then <c>GetExchangeUser().PrimarySmtpAddress</c>
/// (a directory lookup, so last).
/// </summary>
public static class SmtpResolver
{
    public static string? Resolve(string? address, params Func<string?>[] lookups)
    {
        if (LooksLikeSmtp(address)) return address!.Trim();
        foreach (var lookup in lookups)
        {
            var value = lookup();
            if (LooksLikeSmtp(value)) return value!.Trim();
        }
        return null;
    }

    public static bool LooksLikeSmtp(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        var v = value.Trim();
        var at = v.IndexOf('@');
        return at > 0 && at < v.Length - 1 && !v.StartsWith('/') && !v.Contains(' ');
    }
}
