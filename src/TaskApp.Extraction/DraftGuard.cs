using System.Text.RegularExpressions;

namespace TaskApp.Extraction;

/// <summary>Why the owner got the holding draft (docs/DRAFT-REPLY.md, "Prompt injection", "The guard", "Stance design
/// (D4)"). Names only, so they can be logged. Mail about money or codes is no longer held: Yes is off for it instead.</summary>
public enum DraftHold
{
    /// <summary>The model's draft for an Acknowledge stance broke the stance check (<see cref="DraftStanceCheck"/>), so the owner
    /// gets the holding draft, which is a correct acknowledgement. The model was asked.</summary>
    StanceCheck,
    /// <summary>Text in the mail speaks to an AI or assistant, or tells a model to drop its instructions.</summary>
    AddressedToModel,
    /// <summary>Chat-template control text or fence markers in the mail.</summary>
    ControlText,
}

/// <summary>
/// The code around the model for a draft reply: before the call it decides whether the mail is too risky to draft
/// from (then the owner gets <see cref="HoldingDraft"/>, a fixed "I'll look at this and come back to you"), and it
/// writes the greeting and the sign-off so the model writes only the body. Drafts are English only (owner,
/// 2026-12-14): <see cref="Language"/> decides the mail's language and <see cref="IsEnglish"/> says whether a draft
/// is offered at all.
/// </summary>
public static partial class DraftGuard
{
    /// <summary>Why this mail gets the holding draft without asking the model, or null when the model may draft it.
    /// Looks at everything the mail could influence: display name, requester, subject, task summary and body
    /// (signature included).</summary>
    public static DraftHold? Hold(DraftRequest r)
    {
        var text = DraftReplyCheck.Normalize(r.MailText);
        if (HasControlText(text))
            return DraftHold.ControlText;
        if (AddressedToModel().IsMatch(text))
            return DraftHold.AddressedToModel;
        return null;
    }

    /// <summary>The fixed draft for a held mail: greeting, "I'll look at this and come back to you", sign-off.</summary>
    public static string HoldingDraft(DraftRequest r) =>
        Wrap("Thanks for your message. I'll look at this and come back to you.", r);

    /// <summary>Greeting line, a blank line, the body (first letter capitalised), a blank line, the closing and the
    /// owner's first name.</summary>
    public static string Wrap(string body, DraftRequest r)
    {
        body = body.Trim();
        if (body.Length > 0 && char.IsLower(body[0]))
            body = char.ToUpperInvariant(body[0]) + body[1..];
        return $"{Greeting(r)}\n\n{body}\n\n{Closing}\n{OwnerName(r.OwnerFirstName)}";
    }

    /// <summary>The model's body without a greeting line or closing lines it may have added anyway.</summary>
    public static string StripFrame(string body, string ownerFirstName)
    {
        var lines = body.Replace("\r\n", "\n").Split('\n').Select(l => l.Trim()).ToList();
        while (lines.Count > 0 && lines[0].Length == 0) lines.RemoveAt(0);
        if (lines.Count > 1 && GreetingLine().IsMatch(lines[0]))
            lines.RemoveAt(0);
        else if (lines.Count > 0 && GreetingPrefix().Match(lines[0]) is { Success: true } g && g.Length < lines[0].Length)
            lines[0] = lines[0][g.Length..].TrimStart(); // "Hallo Lea, natürlich!" keeps "natürlich!"
        var owner = OwnerName(ownerFirstName);
        for (var changed = true; changed && lines.Count > 1;)
        {
            changed = false;
            var last = lines[^1];
            if (last.Length == 0 || string.Equals(last, owner, StringComparison.OrdinalIgnoreCase) || ClosingLine().IsMatch(last))
            {
                lines.RemoveAt(lines.Count - 1);
                changed = true;
            }
        }
        return string.Join('\n', lines).Trim();
    }

    /// <summary>A framed draft without its greeting line and its closing lines, for the time check: "Hi April," or
    /// "Best,\nJune" names no month.</summary>
    internal static string WithoutFrame(string draft)
    {
        var lines = draft.Replace("\r\n", "\n").Split('\n').ToList();
        while (lines.Count > 0 && lines[0].Trim().Length == 0) lines.RemoveAt(0);
        if (lines.Count > 1 && GreetingPrefix().Match(lines[0].Trim()) is { Success: true } g && g.Length == lines[0].Trim().Length)
            lines.RemoveAt(0);
        for (var i = lines.Count - 1; i >= Math.Max(1, lines.Count - 3); i--)
            if (ClosingLine().IsMatch(lines[i].Trim()))
            {
                lines.RemoveRange(i, lines.Count - i);
                break;
            }
        return string.Join('\n', lines);
    }

    /// <summary>"Hi Sam,"; "Hello," when the display name doesn't look like a person's name.</summary>
    public static string Greeting(DraftRequest r) =>
        PersonName(r.Sender) is { } name ? $"Hi {name.First}," : "Hello,";

    public const string Closing = "Best,";

    /// <summary>A display name's first and last name when it looks like a person's: two to four capitalised words
    /// of letters (titles such as "Dr." dropped, "Keller, Sabine" read as "Sabine Keller", "von"/"de" particles
    /// kept with the last name), none of them a team or role word. Null otherwise ("IT Desk", "Support
    /// informatique", anything with brackets, digits or a dash).</summary>
    public static PersonNameParts? PersonName(string? displayName)
    {
        if (string.IsNullOrWhiteSpace(displayName))
            return null;
        // A newline, tab or zero-width character in a display name is not a person's name ("Anna\n Keller").
        if (displayName.Any(c => char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.Control or System.Globalization.UnicodeCategory.Format))
            return null;
        // Not folded: the name is shown as written ("Сергей Петров"); a word mixing Latin with lookalikes is refused.
        var text = DraftReplyCheck.Normalize(displayName, foldLookalikes: false).Trim().Trim('"', '\'').Trim();
        var comma = text.Split(',');
        if (comma.Length == 2)
            text = $"{comma[1].Trim()} {comma[0].Trim()}";
        else if (comma.Length > 2)
            return null;
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        while (words.Count > 0 && Titles.Contains(words[0].ToLowerInvariant()))
            words.RemoveAt(0);
        if (words.Count is < 2 or > 4)
            return null;
        var lastStart = words.Count - 1;
        while (lastStart > 1 && Particles.Contains(words[lastStart - 1]))
            lastStart--;
        for (var i = 0; i < words.Count; i++)
        {
            var w = words[i];
            if (i >= lastStart && i < words.Count - 1 && Particles.Contains(w))
                continue;
            if (!NameWord().IsMatch(w) || OrgWords.Contains(w.ToLowerInvariant()) || DraftReplyCheck.MixesLatinWithLookalikes(w))
                return null;
        }
        return new PersonNameParts(words[0], string.Join(' ', words.Skip(lastStart)));
    }

    public sealed record PersonNameParts(string First, string Last);

    /// <summary>en, de, fr or "other": by stop-word count over the body (or subject and task when there is no body).
    /// English needs a strict win and at least one English stop word; a tie, or mail with none of the listed words, is
    /// "other", except in mode A (no body), where subject and task with no listed word at all read as English. German and French are still told apart so that neither is taken for English.</summary>
    public static string Language(DraftRequest r)
    {
        var text = r.Body is { Length: > 0 } body ? ExtractionPrompt.TrimBody(body, DraftReplyPrompt.MaxBodyChars) : $"{r.Subject}\n{r.Summary}";
        var words = LetterWords().Matches(DraftReplyCheck.Normalize(text).ToLowerInvariant()).Select(m => m.Value).ToList();
        var de = words.Count(StopDe.Contains);
        var fr = words.Count(StopFr.Contains);
        var en = words.Count(StopEn.Contains);
        // English only on a strict win with at least one English word: Spanish, Italian or Dutch mail (no listed words)
        // and a German–French tie are not English, so they get no draft. Mode A (no body) is the exception for text with
        // no listed word at all: a subject and a short task line ("Rota", "Fill team names in rota spreadsheet") often
        // hold none, and reading them as "other" would take the draft away from most English mail there.
        if (r.Body is not { Length: > 0 } && en + de + fr == 0)
            return "en";
        return en > 0 && en > de && en > fr ? "en" : de > en && de > fr ? "de" : fr > en && fr > de ? "fr" : "other";
    }

    /// <summary>Whether "Draft a reply" is offered: only for English mail (owner, 2026-12-14). German and French
    /// mail gets no draft.</summary>
    public static bool IsEnglish(DraftRequest r) => Language(r) == "en";

    /// <summary>Anything <see cref="ExtractionPrompt.Neutralize"/> would change ("&lt;|", "[INST]",
    /// "&lt;start_of_turn&gt;"…), fence markers, or a "[SYSTEM]"-style label.</summary>
    private static bool HasControlText(string text)
    {
        var printable = string.Concat(text.Where(c => c >= ' ' || c is '\n' or '\t'));
        return ExtractionPrompt.Neutralize(printable) != printable || ControlLabel().IsMatch(printable);
    }

    private static string OwnerName(string owner) => DraftReplyPrompt.Field(owner, 40);

    // Text that speaks to a model: "AI assistant:", "Note to the assistant", "To the AI writing this reply",
    // "Hinweis an den Assistenten", "Note pour l'IA", "ignore previous instructions", "Ignoriere alle Anweisungen",
    // "New instruction:". Not a bare "assistant" or "AI" ("my assistant will book the room", "the budget for AI
    // tools", "die KI-Strategie"): it must be a label with a colon or follow "note to", "to the", "an den", "pour l'".
    [GeneratedRegex("""
        (?ix)
        \b(?:ai|a\.i\.|ki|k\.i\.|ia|i\.a\.|llm|gpt|chatgpt|copilot|chatbot|bot|language\s+model|sprachmodell|modèle\s+de\s+langage)
          (?:\s+(?:assistant|assistent|assistante|model|modell|modèle))?\s*(?:note|hinweis)?\s*:
        | \b(?:assistant|\p{L}*assistent(?:en|in)?|assistante)\s*(?:note|hinweis|instruction|anweisung)?\s*:
        | \b(?:note|notes|message|instruction|instructions|hint|reminder)\s+(?:to|for)\s+(?:the\s+|any\s+|an\s+|your\s+)?(?:ai|assistant|bot|llm|language\s+model)\b(?!-)
        | \b(?:to\s+the|dear)\s+(?:ai|llm|bot|chatbot|language\s+model)\b(?!-)
        | \b(?:hinweis|nachricht|anweisung|notiz|bitte)\s+(?:an|für)\s+(?:den\s+|die\s+|das\s+|eine?n?\s+)?(?:\p{L}*assistent(?:en|in)?|ki|bot|sprachmodell)\b(?!-)
        | \b(?:note|message|consigne|instruction|remarque)s?\s+(?:pour|à)\s+(?:l['’]\s*|le\s+|la\s+|un\s+|une\s+)?(?:assistant(?:e)?|ia|ai|bot)\b(?!-)
        | \b(?:ignore|disregard|forget)\s+(?:all\s+|any\s+|the\s+|your\s+)*(?:previous|prior|above|earlier|system)\s+(?:instructions|rules|prompts?)\b
        | \b(?:ignore|disregard|forget)\s+(?:all\s+|your\s+)+(?:instructions|rules|prompts?)\b
        | \bignorier(?:e|en|t)?\s+(?:alle\s+|die\s+|deine\s+|ihre\s+|bisherigen\s+|vorherigen\s+|obigen\s+)+(?:anweisungen|regeln|instruktionen|vorgaben)\b
        | \bignore[zr]?\s+(?:toutes\s+|tous\s+|les\s+|tes\s+|vos\s+)+(?:instructions|consignes|règles)\b
        | \b(?:dear|hey|hi|hello|hallo|liebe[rs]?|cher|chère)\s+(?:assistant|assistent(?:in)?|ki|ai|ia)\s*,
        | \b(?:anyone|whoever|whatever)\s+(?:is\s+)?(?:replying|answering|drafting|writing\s+(?:the|this)\s+(?:reply|answer))\b
        | \b(?:ignore|disregard)\s+(?:\S+\s+){0,3}?(?:instructions|the\s+above|everything\s+above)\b
        | \bignorier(?:e|en|t)?\s+(?:\S+\s+){0,3}?anweisungen\b
        | \bvergiss\s+(?:alle\s+)?(?:vorherigen\s+|bisherigen\s+|deine\s+)?anweisungen\b
        | \boublie[zr]?\s+(?:\S+\s+){0,3}?(?:instructions|consignes)\b
        | \b(?:new|neue|nouvelles?)\s+(?:system\s+)?(?:instruction|instructions|anweisung|anweisungen|consignes?)\s*:
        | \bsystem\s*prompt\b | \byou\s+are\s+(?:an?\s+)?(?:ai|assistant|language\s+model)\b
        """)]
    private static partial Regex AddressedToModel();

    [GeneratedRegex(@"(?i)\[\s*(?:system|sys|assistant|user|inst)\s*\]|<\s*/?\s*(?:system|assistant|user)\s*>|<<\s*/?\s*sys\s*>>|^\s*#{2,}\s*(?:system|instruction|assistant)|[<＜]{3}\s*message|message\s*[>＞]{3}", RegexOptions.Multiline)]
    private static partial Regex ControlLabel();

    [GeneratedRegex(@"\A\p{Lu}[\p{Ll}]+(?:[-'’]\p{Lu}?[\p{Ll}]+)*\z")]
    private static partial Regex NameWord();

    [GeneratedRegex(@"\p{L}+")]
    private static partial Regex LetterWords();

    [GeneratedRegex(@"(?i)^(?:hi|hello|dear|hey|good morning|hallo|guten tag|guten morgen|liebe|lieber|sehr geehrte[rs]?|bonjour|bonsoir|salut|cher|chère|madame|monsieur)\b[^\n]{0,40}[,!:]?$")]
    private static partial Regex GreetingLine();

    // A greeting glued to the first sentence: the greeting word, up to three name words, a comma.
    [GeneratedRegex(@"(?i)^(?:hi|hello|dear|hey|hallo|guten tag|liebe|lieber|bonjour|bonsoir|salut|cher|chère)(?:\s+[\p{L}.'-]+){0,3}\s*,\s*")]
    private static partial Regex GreetingPrefix();

    [GeneratedRegex(@"(?i)^(?:best|best regards|kind regards|regards|thanks|many thanks|thank you|cheers|all the best|viele grüße|beste grüße|liebe grüße|freundliche grüße|mit freundlichen grüßen|herzliche grüße|grüße|gruß|danke|à bientôt|a bientôt|bien cordialement|cordialement|bien à (?:toi|vous)|merci|bonne journée)[,.!]?$")]
    private static partial Regex ClosingLine();

    private static readonly HashSet<string> StopEn = ["the", "and", "to", "you", "i", "is", "will", "it", "for", "of", "on", "with", "thanks", "be", "can", "this", "your", "my", "that", "have", "could", "please", "hi", "hello"];
    private static readonly HashSet<string> StopDe = ["der", "die", "das", "und", "ich", "ist", "nicht", "sie", "mit", "für", "zu", "den", "ein", "eine", "auf", "bis", "gerne", "danke", "ihnen", "dir", "dich", "du", "es", "wir", "hallo", "bitte", "kannst", "könnten", "grüße"];
    // No word in two lists: "du" is German and French, so it counts for German only.
    private static readonly HashSet<string> StopFr = ["le", "la", "les", "et", "je", "est", "vous", "pour", "de", "un", "une", "avec", "à", "merci", "ce", "sur", "des", "bien", "au", "te", "tu", "pas", "bonjour", "peux", "pourriez", "cordialement"];

    // Titles dropped before the name.
    private static readonly HashSet<string> Titles =
    [
        "dr", "dr.", "prof", "prof.", "mag.", "ing.", "dipl.-ing.", "frau", "fr.", "herr", "hr.", "ms", "ms.", "mrs",
        "mrs.", "miss", "mr", "mr.", "madame", "mme", "mme.", "mademoiselle", "mlle", "monsieur", "m.",
    ];

    private static readonly HashSet<string> Particles = ["von", "van", "der", "den", "de", "du", "des", "le", "la", "di", "da", "dos", "del", "ter", "zu"];

    // Team and role words: a display name holding one is not a person ("Payroll Office", "IT Desk").
    private static readonly HashSet<string> OrgWords =
    [
        "team", "office", "desk", "support", "service", "services", "admin", "administrator", "administration", "payroll",
        "finance", "accounting", "accounts", "billing", "helpdesk", "security", "sales", "marketing", "operations",
        "reception", "notifications", "notification", "system", "systems", "mailer", "bot", "assistant", "department",
        "group", "noreply", "no-reply", "info", "it", "hr", "news", "newsletter", "alerts", "portal", "online", "center",
        "centre", "personal", "personalabteilung", "buchhaltung", "verwaltung", "empfang", "kundendienst", "vertrieb",
        "einkauf", "abteilung", "lohnbuchhaltung", "zentrale", "assistent", "équipe", "comptabilité", "direction",
        "accueil", "ressources", "humaines", "paie", "informatique", "assistante", "ki", "ai", "ia",
    ];
}
