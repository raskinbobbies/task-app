using System.Globalization;
using System.Text;

namespace TaskApp.Core;

/// <summary>How the search box's text is read: folded to lower case without accents, split into words that must all match.</summary>
public static class TaskSearch
{
    /// <summary>Words past the eighth are ignored (the query stays a fixed size): a ninth word narrows nothing.</summary>
    public const int MaxWords = 8;

    private const int MaxWordLength = 100;

    /// <summary>"Zoë" and "ZOE" both give "zoe". Also the SQL function <c>task_fold</c> in <see cref="TaskStore"/>.</summary>
    public static string Fold(string text)
    {
        if (text.All(char.IsAscii)) return text.ToLowerInvariant();
        string decomposed;
        try
        {
            decomposed = text.Normalize(NormalizationForm.FormKD); // splits "é" into "e" and an accent; full-width letters to plain
        }
        catch (ArgumentException)
        {
            decomposed = text; // broken Unicode in a mail header must not break search
        }
        var kept = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed)
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) kept.Append(c);
        return kept.ToString().ToLowerInvariant();
    }

    /// <summary>The distinct folded words of <paramref name="text"/>, at most <see cref="MaxWords"/>. Empty for blank text.</summary>
    public static IReadOnlyList<string> Words(string? text) =>
        string.IsNullOrWhiteSpace(text)
            ? []
            : Fold(text).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                .Select(w => w.Length > MaxWordLength ? w[..MaxWordLength] : w)
                .Distinct().Take(MaxWords).ToList();

    /// <summary>A LIKE pattern matching <paramref name="word"/> anywhere, with <c>%</c>, <c>_</c> and <c>\</c> taken literally
    /// (the query says <c>ESCAPE '\'</c>).</summary>
    internal static string LikePattern(string word) =>
        "%" + word.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal) + "%";
}
