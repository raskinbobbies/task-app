using System.Globalization;
using System.Text;

namespace TaskApp.Core;

/// <summary>
/// Who a sent mail's ask is for (docs/SENT-ITEMS.md, F7 "Who was asked"): the one rule the extraction parser and sent
/// ingest share, so an <see cref="ExtractedAsk.AskedOf"/> the parser keeps is never dropped by ingest. A name matches a
/// recipient when every word of it is a word of the recipient's display name or address local part ("Shah" and
/// "Priya" name "Priya Shah &lt;priya.shah@…&gt;"; "Jordan Blake" doesn't name "Jordan Lee"). The owner on To or Cc,
/// by address or by a display name that is exactly an owner name, is never a candidate.
/// </summary>
public static class AskedOfMatch
{
    /// <summary>
    /// The one To/Cc entry of <paramref name="recipients"/> (as the header writes it) that <paramref name="askedOf"/>
    /// names, or null: no words, the owner (by address or name), no recipient, or several.
    /// </summary>
    public static string? Recipient(string askedOf, IEnumerable<string> recipients, IEnumerable<string>? ownerNames,
        IEnumerable<string>? ownerAddresses)
    {
        var ownerMail = (ownerAddresses ?? []).Select(Address).Where(a => a.Length > 0).ToHashSet(StringComparer.Ordinal);
        var owner = (ownerNames ?? []).Select(NameTokens).Where(t => t.Count > 0).ToList();
        var asked = NameTokens(askedOf);
        if (asked.Count == 0 || ownerMail.Contains(Address(askedOf)) || owner.Any(o => o.SetEquals(asked))) return null;
        // Otherwise "Rivera" would name the owner's own CC entry as the one recipient it matches.
        var matches = recipients
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Where(r => !ownerMail.Contains(Address(r)) && !owner.Any(o => o.SetEquals(NameTokens(DisplayName(r)))))
            .Where(r => NameTokens(r) is { Count: > 0 } words && asked.All(words.Contains))
            .DistinctBy(RecipientKey, StringComparer.Ordinal)
            .Take(2).ToList();
        return matches.Count == 1 ? matches[0] : null;
    }

    private static string RecipientKey(string r) =>
        Address(r) is { Length: > 0 } addr
            ? "a:" + addr
            : "n:" + string.Join(' ', NameTokens(r).Order(StringComparer.Ordinal));

    /// <summary>The display name of "Name &lt;a@b&gt;"; empty for a bare address.</summary>
    public static string DisplayName(string s)
    {
        var lt = s.IndexOf('<');
        return lt >= 0 ? s[..lt] : s.Contains('@') ? "" : s;
    }

    /// <summary>The lower-case bare address of "Name &lt;a@b&gt;" or "a@b"; empty when there is none.</summary>
    public static string Address(string s)
    {
        var lt = s.LastIndexOf('<');
        var bare = (lt >= 0 ? s[(lt + 1)..].TrimEnd('>', ' ') : s).Trim().ToLowerInvariant();
        return bare.Contains('@') ? bare : "";
    }

    /// <summary>Without accents: "José" gives "Jose" (FormD, then the combining marks go).</summary>
    private static string Fold(string s)
    {
        var d = s.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(d.Length);
        foreach (var c in d)
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) sb.Append(c);
        // Letters FormD doesn't split: "Søren" is "soren", "Łukasz" is "lukasz", "Strauß" is "strauss", "Æsir" is "aesir".
        return sb.Replace("ł", "l").Replace("ø", "o").Replace("đ", "d").Replace("ß", "ss").Replace("æ", "ae").Replace("œ", "oe")
            .ToString().Normalize(NormalizationForm.FormC);
    }

    /// <summary>The lower-case words of a name, or of a recipient's display name and address local part
    /// ("Ops Team &lt;team-ops@x&gt;" gives ops, team). Accents are folded ("José" is "jose", "Søren" "soren"). A leading "@" or "the" is dropped.</summary>
    public static HashSet<string> NameTokens(string s)
    {
        var lt = s.IndexOf('<');
        var display = lt >= 0 ? s[..lt] : s;
        var address = lt >= 0 ? s[(lt + 1)..].TrimEnd('>', ' ') : display.TrimStart().TrimStart('@').Contains('@') ? display : "";
        if (address.Length > 0 && ReferenceEquals(display, s)) display = "";
        var local = address.Split('@')[0];
        var words = Fold((display + " " + local).ToLowerInvariant())
            .Split([' ', '.', ',', '-', '_', '"', '\'', '(', ')', '@', '\t'], StringSplitOptions.RemoveEmptyEntries);
        return words.Where(w => w != "the").ToHashSet(StringComparer.Ordinal);
    }
}
