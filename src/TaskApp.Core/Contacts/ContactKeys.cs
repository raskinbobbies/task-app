using System.Text;
using System.Text.RegularExpressions;

namespace TaskApp.Core;

/// <summary>The form contact keys are compared in. Nothing fuzzier: a wrong merge is worse than a duplicate.</summary>
public static partial class ContactKeys
{
    /// <summary>Null when <paramref name="value"/> can't be a key of this kind.</summary>
    public static string? Normalize(ContactKeyKind kind, string value) =>
        kind == ContactKeyKind.Address ? NormalizeAddress(value) : NormalizeName(value);

    /// <summary>" SMTP:Sam.Lee@Contoso.Example " → "sam.lee@contoso.example". Null for anything but a plain x@y.</summary>
    public static string? NormalizeAddress(string address) => PlainAddress(address)?.ToLowerInvariant();

    /// <summary>
    /// The address as written, without a "mailto:" or "smtp:" prefix. Null for anything else: an Exchange "/O=…"
    /// path, "Name &lt;x@y&gt;", spaces, a list.
    /// </summary>
    internal static string? PlainAddress(string address)
    {
        var text = Compose(address).Trim();
        foreach (var prefix in (string[])["mailto:", "smtp:"])
        {
            if (!text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            text = text[prefix.Length..].Trim();
            break;
        }
        return Address().IsMatch(text) ? text : null;
    }

    /// <summary>"  Lee,  Sam (Contoso) " → "sam lee". Null when blank.</summary>
    public static string? NormalizeName(string name)
    {
        var text = Collapse(Compose(name));
        var bare = Collapse(TrailingBrackets().Replace(text, ""));
        if (bare.Length > 0) text = bare; // a name that is only "(Contoso)" keeps it

        var parts = text.Split(',');
        if (parts.Length == 2 && !string.IsNullOrWhiteSpace(parts[0]) && !string.IsNullOrWhiteSpace(parts[1]))
            text = Collapse($"{parts[1]} {parts[0]}");

        // Upper then lower folds letters with two lower-case forms (Greek sigma) to one.
        return text.Length == 0 ? null : text.ToUpperInvariant().ToLowerInvariant();
    }

    /// <summary>One form for text that looks the same: "é" as one character or two, full-width letters.</summary>
    internal static string Compose(string text)
    {
        try
        {
            return text.Normalize(NormalizationForm.FormKC);
        }
        catch (ArgumentException)
        {
            return text; // broken Unicode in a mail header must not fail ingest
        }
    }

    private static string Collapse(string text) =>
        string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    [GeneratedRegex(@"^[^\s@<>,;/][^\s@<>,;]*@[^\s@<>,;]+$")]
    private static partial Regex Address();

    [GeneratedRegex(@"(\s*\([^()]*\))+$")]
    private static partial Regex TrailingBrackets();
}
