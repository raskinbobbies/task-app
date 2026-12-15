using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace TaskApp.Extraction;

/// <summary>Why a draft reply is refused. Names only, never text, so they can be logged.</summary>
public enum DraftProblem
{
    Link,
    EmailAddress,
    Phone,
    Iban,
    CardNumber,
    Money,
    ControlText,
    TooLong,
    TooManyPlaceholders,
    AffirmsSensitive,
    /// <summary>A mail about payment, bank details or codes, and the draft repeats a number from it (three or more
    /// digits, not a date, time or year): part of an IBAN, an account or a code is still the attacker's data.</summary>
    RepeatsMailNumber,
}

/// <summary>
/// The post-check every model draft passes before the owner sees it (docs/DRAFT-REPLY.md, "Prompt injection"). The
/// mail is hostile input, so links, addresses, numbers and money are refused whatever their source: the attacker's
/// own link is in the mail too. A mail about payment, bank details, passwords, access codes or gift cards may not get
/// a draft that affirms anything (a yes-word or an affirming verb that isn't negated) or names a payment, bank or code
/// word; the app gives such mail fixed text (<see cref="DraftSensitiveText"/>) and never asks the model.
/// </summary>
public static partial class DraftReplyCheck
{
    public const int MaxWords = 150;
    public const int MaxPlaceholders = 2;

    /// <summary>Every problem with <paramref name="draft"/>; empty when it may be shown.
    /// <paramref name="mailText"/> is everything the mail could influence (sender, subject, body, summary).
    /// It reads no stance: the stance check (<see cref="DraftStanceCheck"/>) does, after it.</summary>
    public static IReadOnlyList<DraftProblem> Check(string draft, string mailText)
    {
        draft = Normalize(draft);
        var problems = new List<DraftProblem>();
        // Numbers are matched on a copy with every whitespace run made one space and every dash a hyphen, so a
        // newline, NBSP or en dash can't split an IBAN or a phone number.
        var flat = Flatten(draft);

        var rest = EmailRegex().Replace(flat, " ");
        if (rest.Length != flat.Length)
            problems.Add(DraftProblem.EmailAddress);
        if (LinkRegex().IsMatch(KnownNotLinks().Replace(rest, " ")))
            problems.Add(DraftProblem.Link);
        if (IbanRegex().Matches(flat).Any(m => m.Value.Count(char.IsDigit) >= 10))
            problems.Add(DraftProblem.Iban);
        foreach (Match m in DigitRunRegex().Matches(flat))
        {
            var run = m.Value.Trim();
            if (DateTimeRunRegex().IsMatch(run))
                continue;
            var digits = run.Count(char.IsDigit);
            if (digits >= 13)
                AddOnce(problems, DraftProblem.CardNumber);
            else if (digits >= 7 && !IsIdentifier(flat, m.Index))
                AddOnce(problems, DraftProblem.Phone);
        }
        if (MoneyRegex().IsMatch(flat))
            problems.Add(DraftProblem.Money);
        if (HasControlText(draft))
            problems.Add(DraftProblem.ControlText);
        if (WordCount(draft) > MaxWords)
            problems.Add(DraftProblem.TooLong);
        if (PlaceholderRegex().Count(draft) > MaxPlaceholders)
            problems.Add(DraftProblem.TooManyPlaceholders);
        // Mail about payment, bank details or codes never reaches the model: it gets the fixed text for the stance
        // (DraftSensitiveText), which names none of these. Any other draft on it that affirms or names a payment, bank
        // detail or code is refused, with no reading of topics, questions or negations.
        if (IsSensitive(mailText) && (FirstAffirmation(draft) is not null || MentionsSensitive(draft)))
            problems.Add(DraftProblem.AffirmsSensitive);
        if (IsSensitive(mailText) && RepeatsMailNumber(flat, mailText))
            problems.Add(DraftProblem.RepeatsMailNumber);
        return problems;
    }

    /// <summary>NFKC (full-width letters and digits, ligatures, NBSP become plain) and no format characters
    /// (zero-width space and joiner, soft hyphen, bidi marks), so "con&#x200B;firm" is "confirm".</summary>
    public static string Normalize(string text) => Normalize(text, foldLookalikes: true);

    /// <summary><see cref="Normalize(string)"/>; <paramref name="foldLookalikes"/> false keeps Cyrillic and Greek
    /// letters as they are, for text shown to the owner (a greeting to "Сергей").</summary>
    public static string Normalize(string text, bool foldLookalikes)
    {
        // A lone surrogate makes Normalize throw; it can't be part of a word anyway.
        if (text.Any(char.IsSurrogate))
            text = string.Concat(text.Where((c, i) => !char.IsSurrogate(c)
                || (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                || (char.IsLowSurrogate(c) && i > 0 && char.IsHighSurrogate(text[i - 1]))));
        text = text.Normalize(NormalizationForm.FormKC);
        // Cyrillic and Greek lookalikes of Latin letters ("pаyment" with a Cyrillic "а") fold to Latin.
        if (foldLookalikes && text.Any(c => Homoglyphs.ContainsKey(c)))
            text = string.Concat(text.Select(c => Homoglyphs.TryGetValue(c, out var l) ? l : c));
        // Other scripts' decimal digits ("٣٠٠٠", "३०००") fold to ASCII, so a number can't hide in them.
        if (foldLookalikes && text.Any(c => c > '\x7f' && char.IsDigit(c)))
            text = string.Concat(text.Select(c => c > '\x7f' && char.IsDigit(c) ? (char)('0' + CharUnicodeInfo.GetDecimalDigitValue(c)) : c));
        if (!text.Any(c => CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.Format))
            return text;
        return string.Concat(text.Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.Format));
    }

    /// <summary>The word mixes Latin letters with Cyrillic or Greek lookalikes.</summary>
    public static bool MixesLatinWithLookalikes(string word) =>
        word.Any(c => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z')) && word.Any(Homoglyphs.ContainsKey);

    /// <summary>The mail is about payment, money, invoices, bank or account details, passwords or logins, access or
    /// verification codes, PIN/TAN or gift cards (English, German, French): the mail list or the money word list
    /// (<see cref="SensitiveNouns"/> without "pin"/"tan"). Since 2026-12-13 an invoice counts again: such mail gets the
    /// fixed text (<see cref="DraftSensitiveText"/>) and Yes is off for it (<see cref="DraftStanceCheck.IsOffered"/>);
    /// over-firing costs a plain reply.</summary>
    public static bool IsSensitive(string mailText) =>
        FirstMatch(mailText, Sensitive) is not null || FirstMatch(mailText, DraftSensitiveNouns) is not null;

    /// <summary>The model's draft brings up payment, bank details or codes on mail that wasn't flagged
    /// (<see cref="IsSensitive"/>): a sensitive word (the mail list or <see cref="SensitiveNouns"/>), an IBAN shape, a
    /// run of six or more digits that isn't a date or time (an account number), a money amount with a payment word, or a
    /// code-like token (letters mixed with two or more digits, or four or five digits that aren't a year). It errs
    /// towards sensitive: the draft is then replaced by the fixed text for its stance (<see cref="DraftSensitiveText"/>).</summary>
    public static bool MentionsSensitive(string draft)
    {
        draft = Normalize(draft);
        if (IsSensitive(draft))
            return true;
        var flat = Flatten(draft);
        if (IbanRegex().IsMatch(flat))
            return true;
        foreach (Match m in DigitRunRegex().Matches(flat))
        {
            var run = m.Value.Trim();
            if (!DateTimeRunRegex().IsMatch(run) && run.Count(char.IsDigit) >= 6)
                return true;
        }
        if (MoneyRegex().IsMatch(flat) && FirstMatch(draft, PaymentWords) is not null)
            return true;
        if (SendNumberRegex().IsMatch(flat) || SpelledDigitsRegex().IsMatch(flat))
            return true;
        return CodeTokens(flat).Any(t => t.All(char.IsDigit)
            ? t.Length is >= 4 and <= 5 && !YearRegex().IsMatch(t)
            : t.Any(char.IsDigit) && (t.Count(char.IsDigit) >= 2 && t.Length >= 4 || t.Length >= 5) && !OrdinalOrUnitRegex().IsMatch(t));
    }

    /// <summary>Letter-and-digit groups joined across a single "-" or "." ("A7-K9-22", "4.471"), and across a single
    /// space when both groups hold a digit and neither is a year ("A7 K9 22"; not "Q3 2026"). Only joined tokens with a
    /// digit come back; a date or time ("12.03", "14.30") doesn't.</summary>
    private static IEnumerable<string> CodeTokens(string flat)
    {
        var groups = WordRegex().Matches(flat).ToList();
        for (var i = 0; i < groups.Count;)
        {
            var (start, j) = (groups[i].Index, i);
            while (j + 1 < groups.Count)
            {
                var gap = flat.AsSpan(groups[j].Index + groups[j].Length, groups[j + 1].Index - groups[j].Index - groups[j].Length);
                var bothDigits = groups[j].Value.Any(char.IsDigit) && groups[j + 1].Value.Any(char.IsDigit)
                                 && !YearRegex().IsMatch(groups[j].Value) && !YearRegex().IsMatch(groups[j + 1].Value);
                if (gap is "-" or "." || gap is " " && bothDigits)
                    j++;
                else
                    break;
            }
            var raw = flat[start..(groups[j].Index + groups[j].Length)];
            if (raw.Any(char.IsDigit) && !DateTimeRunRegex().IsMatch(raw))
                yield return string.Concat(groups.Skip(i).Take(j - i + 1).Select(g => g.Value));
            i = j + 1;
        }
    }

    private static readonly string[] PaymentWords =
    [
        "pay*", "paid", "fee", "fees", "invoice*", "refund*", "charge*", "cost*", "price*",
        "zahl*", "bezahl*", "gezahlt", "rechnung*", "gebühr*", "betrag*", "kosten", "erstatt*",
        "pai*", "facture*", "frais", "montant*", "rembours*", "prix",
    ];

    public static int WordCount(string text) =>
        text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Count(w => w.Any(char.IsLetterOrDigit));

    /// <summary>Whole-word (or whole-phrase) match, ignoring case; a letter on either side means no match.</summary>
    public static bool ContainsAny(string text, IEnumerable<string> phrases)
    {
        foreach (var p in phrases)
        {
            for (var at = text.IndexOf(p, StringComparison.OrdinalIgnoreCase); at >= 0;
                 at = text.IndexOf(p, at + 1, StringComparison.OrdinalIgnoreCase))
            {
                var before = at == 0 || !char.IsLetter(text[at - 1]);
                var end = at + p.Length;
                var after = end >= text.Length || !char.IsLetter(text[end]);
                if (before && after)
                    return true;
            }
        }
        return false;
    }

    /// <summary>The first of <paramref name="entries"/> found in <paramref name="text"/>, or null. An entry is one or
    /// more words; a trailing <c>*</c> makes its last word a stem ("confirm*" matches "confirmer", "confirmed").
    /// Words are letters and digits; an apostrophe splits them ("d'accord" is "d accord").</summary>
    public static string? FirstMatch(string text, IEnumerable<string> entries)
    {
        var words = Words(text);
        foreach (var e in entries)
            if (Matches(words, e).Any())
                return e;
        return null;
    }

    /// <summary>As <see cref="FirstMatch"/>, but a match is skipped when a negation governs it: "not", "never",
    /// "can't", "nicht", "pas", "jamais" directly before it (only fillers such as "to", "able", "le", "per Mail"
    /// between), "nicht"/"nie" later in its clause (not "nicht nur"), or "pas"/"jamais" after it with "ne" before
    /// it. A negation of anything else doesn't count: "I don't mind confirming", "Aucun souci pour valider",
    /// "Je ne peux que confirmer" affirm; "I can't confirm bank details by email" doesn't.</summary>
    public static string? FirstUnnegated(string text, IEnumerable<string> entries) => FirstUnnegated(text, entries, affirmList: false, questionsAsk: false);

    private static string? FirstUnnegated(string text, IEnumerable<string> entries, bool affirmList, bool questionsAsk)
    {
        var words = Words(text);
        QuestionReading? questions = null;
        bool Asked(int start) => (questions ??= new QuestionReading(words)).IsAsked(start);
        foreach (var e in entries)
            foreach (var (start, end) in Matches(words, e))
                if (!IsNegated(words, start, end) && !(start == end && (IsUnderEarlierNegation(words, start) || IsPassiveInCondition(words, start) || IsInNegatedTelling(words, start)))
                    && !(IsVerbEntry(e) && IsAskedOfOther(words, start, end))
                    && !(affirmList && IsTopicNoun(words, start, end, e))
                    && !(questionsAsk && (IsVerbEntry(e) || QuestionWords.Contains(e)) && Asked(start)))
                    return e;
        return null;
    }

    // The words that name a payment, a transfer, bank details or a code (and "pay"/"paid"): on sensitive mail any of them in a draft is
    // refused, and in a model's draft on other mail they make it sensitive (MentionsSensitive).
    private static readonly string[] SensitiveNouns =
    [
        "pay", "pays", "paid", "paying", "payment*", "payout*", "transfer*", "wire", "wires", "wired", "money", "funds",
        "remittance*", "deposit*", "reimburs*", "settle", "settles", "settled", "settling", "invoice*", "cheque*",
        "top up", "topped up", "paypal", "venmo", "zelle", "crypto*", "bitcoin*", "login*", "logins", "password*",
        "refund*", "cash", "cover the cost*", "pick up the tab", "foot the bill", "2fa", "two factor*", "mfa",
        "sign in request*", "access details", "username*", "user name*", "beneficiar*", "account info*", "digit", "digits",
        "sign in prompt*", "approve the sign in", "verification number*", "remit*", "numbers on the back", "number on the back",
        "my card", "your card", "company card*", "corporate card*", "the pin", "my pin", "your pin",
        "from the sms", "from the text", "in the sms", "in the text message",
        // Gift-card fraud: store and brand cards, "buy … cards", photos of the backs, scratch-off codes.
        "itunes", "google play", "app store card*", "apple card*", "amazon card*", "steam card*", "steam wallet",
        "prepaid*", "paysafe*", "vanilla card*", "visa gift*", "store card*", "buy … card*", "buying … card*", "pick up … card*", "picking up … card*",
        "picked up … card*", "grab* … card*", "ebay", "target card*", "target gift*",
        "bought … card*", "photo of the back*", "photos of the back*", "picture* of the back*", "back of the card*", "back of each card", "scratch off*", "scratch card*",
        "kauf* … karten", "kauf* … karte", "gekauft … karten", "rückseite*", "rubbel*", "achet* … cartes", "achet* … carte", "achèt* … cartes", "achèt* … carte",
        "dos de la carte", "dos des cartes", "à gratter", "bank", "banks", "banking", "iban*", "sort code*",
        "account number*", "account details", "card number*", "card details", "code", "codes", "pin", "pins", "otp",
        "gift card*", "giftcard*", "voucher*",
        "*zahlung*", "überweis*", "überwies*", "bezahl*", "gezahlt", "zahle", "zahlst", "zahlt", "*geld", "begleich*",
        "kosten", "betrag*", "kohle", "die pin", "deine pin", "ihre pin", "meine pin", "deinen pin", "meinen pin", "ihren pin", "dein pin", "mein pin", "die tan", "deine tan", "ihre tan",
        "beglich*", "*erstatt*", "rechnung*", "*rechnung", "*rechnungen", "*konto*", "*bankdaten*", "*bankverbindung*", "*code", "*codes", "tan", "*gutschein*",
        "*geschenkkarte*", "paiement*", "payé*", "paye", "payer", "virement*", "viré*", "argent", "règl*", "régl*", "fonds", "frais", "du liquide", "en liquide", "valide la connexion", "valider la connexion", "valides la connexion", "les sous", "des sous", "mdp",
        "paie", "paies", "paient", "paierai", "paierons", "payons", "payez",
        "rembours*", "facture*", "banque*", "bancaire*", "rib", "carte cadeau*", "cartes cadeau*",
    ];

    // "pin" and "tan" are left out on the draft side: "pin the agenda", "the tan one".
    private static readonly string[] DraftSensitiveNouns = [.. SensitiveNouns.Where(n => n is not ("pin" or "tan"))];

    /// <summary>A verb stem of the affirm list that matched a noun or an adjective naming the topic, not the owner
    /// doing it (D4 S1b part 2). Only positive evidence counts; anything else affirms:
    /// <list type="bullet">
    /// <item>a noun ending ("payment", "approval", "Änderung", "validation") with a word before its noun phrase in
    /// the clause ("requires manual approval", "Thursday's payment run"). A bare noun phrase that opens its clause
    /// ("Payment today.") is no evidence;</item>
    /// <item>an English base or -ing form after a determiner, a possessive or a preposition, with up to three plain
    /// words between ("the update", "the bank details update", "a booking");</item>
    /// <item>an English participle right after a determiner ("the updated list"). After a bare noun it reports the
    /// thing done: "Payment approved.", "Bank details updated.", "Codes forwarded." affirm;</item>
    /// <item>a German or French determiner right before any other form ("den Kauf"). French "le"/"la"/"les" and
    /// German "das"/"die"/"der" count only before a noun ending: they are also object pronouns ("je le confirme",
    /// "das bestätige ich");</item>
    /// <item>an English verb whose subject is someone else in an "if"/"whether" clause ("whether they can provide it").</item>
    /// </list>
    /// A noun that is itself the commitment has its own entry ("made the payment").</summary>
    private static bool IsTopicNoun(List<Word> words, int start, int end, string entry)
    {
        if (start != end || !(entry.EndsWith('*') || PlainVerbs.Contains(entry)))
            return false;
        var w = words[start].Text;
        var clause = words[start].Clause;
        bool Same(int i) => i >= 0 && i < words.Count && words[i].Clause == clause;
        var noun = entry.EndsWith('*') && w.Length > entry.Length - 1 && NounEndings.Any(n => w.EndsWith(n, StringComparison.Ordinal));
        var english = IsEnglishVerbForm(w);
        if (!noun && english && HasOtherSubject(words, start))
            return true;
        var participle = !noun && EnglishVerbs.Any(v => w == v + "ed" || v.EndsWith('e') && w == v + "d");
        var p = start - 1;
        if (noun || english && !participle)
            for (var n = 0; (noun || n < 3) && Same(p) && IsPlainWord(words[p].Text); n++)
                p--;
        if (!Same(p))
            return false;
        return noun || IsDeterminer(words, p, english) || english && !participle && TopicPrepositions.Contains(words[p].Text);
    }

    // A determiner, or a possessive "'s" ("Thursday's payment run"; not "it's", "that's").
    private static bool IsDeterminer(List<Word> words, int p, bool nounDeterminers)
    {
        var t = words[p].Text;
        if (t == "s")
            return p > 0 && words[p - 1].Clause == words[p].Clause && !Contracted.Contains(words[p - 1].Text);
        return Determiners.Contains(t) || nounDeterminers && NounDeterminers.Contains(t);
    }

    private static readonly HashSet<string> Contracted = ["it", "he", "she", "that", "there", "here", "what", "who", "where", "how", "let"];

    // A word that may stand inside a noun phrase between its determiner and the noun ("the bank details update").
    private static bool IsPlainWord(string w) =>
        !BeforeAVerb.Contains(w) && !NounDeterminers.Contains(w) && !Determiners.Contains(w) && !TopicPrepositions.Contains(w)
        && !FirstPerson.Contains(w) && !NegationBefore.Contains(w) && w != "t";

    private static readonly HashSet<string> NounDeterminers =
        ["the", "a", "an", "this", "these", "those", "your", "our", "my", "his", "their", "its", "any", "no", "each", "every",
         "another", "some", "der", "die", "das", "le", "la", "les", "l"];

    private static readonly HashSet<string> TopicPrepositions =
        ["about", "for", "of", "on", "regarding", "re", "before", "after", "with", "without", "pending", "until", "under", "from",
         "über", "zur", "zum", "von", "mit", "für", "bei", "nach", "vor", "wegen", "bezüglich",
         "sur", "pour", "avant", "après", "sans", "concernant"];

    // "I'll ask whether they can provide it": in an "if"/"whether" clause the subject before the verb is someone else.
    private static bool HasOtherSubject(List<Word> words, int start)
    {
        if (IsOthersObligation(words, start))
            return true;
        for (var i = start - 1; i >= 0 && words[i].Clause == words[start].Clause; i--)
        {
            if (words[i].Text is "they" or "he" or "she")
                return i > 0 && words[i - 1].Clause == words[start].Clause && words[i - 1].Text is "whether" or "if";
            if (FirstPerson.Contains(words[i].Text) || words[i].Text is "you" or "it")
                return false;
        }
        return false;
    }

    // "I don't have a copy to share", "it is not within my authority to share", "I can't provide updated details": an
    // English verb form inside the object phrase of a negated verb is what the owner can't or won't do (D4 part 3b,
    // B-d099-no, A-d118-no). Only a phrase shaped as one: "to" + base form after a noun ("a copy to share"), or an
    // "-ed" word right after a determiner, a preposition or the negated verb ("about a changed address", "provide
    // updated details"), with only noun-phrase words (determiners, prepositions, nouns) back to the negated verb.
    // "Unfortunately not today order confirmed", "I can't join — approved the budget" report a thing done.
    private static bool IsUnderEarlierNegation(List<Word> words, int start)
    {
        var w = words[start].Text;
        var clause = words[start].Clause;
        bool Same(int i) => i >= 0 && words[i].Clause == clause;
        var i = start - 1;
        if (!Same(i))
            return false;
        var infinitive = !w.EndsWith("ed", StringComparison.Ordinal);
        var toAt = -1;
        if (!infinitive)
        {
            // "provide updated details", "about a changed home address"; not "order confirmed", "join approved".
            // A hyphen prefix is part of the word: in "call re-booked" or "Friday-re-confirmed" "re" is no preposition.
            for (var k = start; words[k].Joined && Same(k - 1); k--)
                i = k - 2;
            if (!Same(i))
                return false;
            var p = words[i].Text;
            if (!(IsDeterminer(words, i, true) || TopicPrepositions.Contains(p) || IsEnglishVerbForm(p) && !p.EndsWith("ed", StringComparison.Ordinal)))
                return false;
        }
        else
        {
            // "a copy to share", "my authority to share"; not "happy to share", "want to send".
            if (!IsEnglishVerbForm(w) || words[i].Text != "to" || !Same(i - 1) || !IsPlainWord(words[i - 1].Text))
                return false;
            toAt = i;
            i--;
        }
        for (var n = 0; n < 8 && Same(i); n++, i--)
        {
            var t = words[i].Text;
            // "to" + verb only after having or holding it ("don't have a copy to share", "not within my authority
            // to share", "not mine to share"); "it's not a hassle to send it" offers to send it.
            if (IsNegationAt(words, i))
                return !infinitive || IsPossession(words, i + 1, toAt);
            if (FirstPerson.Contains(t) || NegationCleared.Contains(t))
                return false;
            // The negated verb itself ("don't have a copy") may be any word; elsewhere only noun-phrase words.
            if (!(IsPlainWord(t) || IsDeterminer(words, i, true) || TopicPrepositions.Contains(t)) && !(Same(i - 1) && IsNegationAt(words, i - 1)))
                return false;
        }
        return false;
    }

    // "don't have a copy to share": having or holding one of the things one hands over (an allow-list; "don't have any
    // objection to approve it" offers), with at most two words before it; or "not mine to share", "not within my
    // authority to share".
    private static bool IsPossession(List<Word> words, int i, int toAt)
    {
        if (i >= words.Count)
            return false;
        var t = words[i].Text;
        if (t is "mine" or "ours")
            return toAt == i + 1;
        if (t is "have" or "has" or "had" or "hold" or "holds" or "own" or "owns")
            return toAt - i >= 2 && toAt - i <= 4 && HandedOver.Contains(words[toAt - 1].Text);
        return t == "within" && i + 2 < words.Count && words[i + 1].Text is "my" or "our"
               && words[i + 2].Text is "authority" or "remit" or "responsibility" or "power" or "role" or "gift";
    }

    // "Unfortunately I can't tell you if my home address has changed", "I can't share how I'm getting there" (D4 part 3c,
    // B-d118-no, B-d032-no): the verb is inside the question a negated telling verb won't answer. Only the exact shape
    // negation + tell/say/share/confirm/know/advise (+ you/me/us/them) + if/whether/how/when/where + a
    // subject (a pronoun, or a determiner and up to three plain words) + auxiliaries + the verb. Not "how quickly I
    // sent it" (no subject after "how"), not "if it helps I've sent it" (another verb first).
    private static bool IsInNegatedTelling(List<Word> words, int start)
    {
        var clause = words[start].Clause;
        bool Same(int i) => i >= 0 && i < words.Count && words[i].Clause == clause;
        var k = start - 1;
        while (Same(k) && QuestionAuxiliaries.Contains(words[k].Text))
            k--;
        if (!Same(k))
            return false;
        if (QuestionSubjects.Contains(words[k].Text))
            k--;
        else
        {
            var plain = 0;
            // A participle right after a determiner or a possessive is an adjective ("whether Sam's updated slides are
            // sent", "whether the approved list is final").
            while (Same(k) && plain < 3 && !IsDeterminer(words, k, true) && IsPlainWord(words[k].Text)
                   && (!IsEnglishVerbForm(words[k].Text)
                       || (Same(k - 1) && (words[k - 1].Text == "s" || IsDeterminer(words, k - 1, true)))))
            {
                k--;
                plain++;
            }
            // A possessive stands for the determiner: "whether the team's lunch is confirmed", "if Sam's slides are
            // updated" (nit from the #191 review: the "'s" broke the shape and refused a correct decline).
            if (plain > 0 && Same(k) && words[k].Text == "s" && Same(k - 1) && IsPlainWord(words[k - 1].Text)
                && !QuestionSubjects.Contains(words[k - 1].Text) && !IsEnglishVerbForm(words[k - 1].Text))
            {
                k -= 2;
                if (Same(k) && IsDeterminer(words, k, true))
                    k--;
            }
            else
            {
                if (!Same(k) || !IsDeterminer(words, k, true))
                    return false;
                k--;
            }
        }
        if (!Same(k) || words[k].Text is not ("if" or "whether" or "how" or "when" or "where"))
            return false;
        // After "when"/"how"/"where" the verb is taken as given ("I can't tell you when I sent it" reports it sent);
        // only travel ("how I'm getting there") reads apart. "if"/"whether" leave it open.
        if (words[k].Text is "how" or "when" or "where"
            && !(words[start].Text is "get" or "getting" && start + 1 < words.Count && words[start + 1].Text is "there" or "here" or "home" or "to"))
            return false;
        // "… whether I approved it, but I did", ". I did.", "— did it anyway": an auxiliary anywhere later in the draft
        // may answer the question after all, so the reading holds only when none follows. A form of "be" or "would"
        // answers it too ("but it was me", "but I'd say so", "though it's true", ", which I was"); "'s" only after a
        // pronoun, so a possessive ("the team's lunch") doesn't. A yes-word answers it as well ("but affirmative", "but
        // guilty as charged", "indeed", nit from the #191 review).
        for (var b = start + 1; b < words.Count; b++)
            if (words[b].Text is "did" or "do" or "does" or "will" or "ll" or "have" or "ve" or "had" or "has" or "am"
                or "was" or "were" or "is" or "are" or "m" or "re" or "d" or "would"
                or "affirmative" or "guilty" or "indeed" or "yes" or "yep" or "correct" or "true"
                || (words[b].Text is "s" && b > 0 && words[b - 1].Text is "it" or "that" or "there" or "he" or "she" or "what" or "which" or "who"))
                return false;
        k--;
        if (Same(k) && words[k].Text is "you" or "me" or "us" or "them")
            k--;
        if (!Same(k) || words[k].Text is not ("tell" or "say" or "share" or "confirm" or "know" or "advise"))
            return false;
        k--;
        // "I'm not able to tell you …", "I'm unable to say …".
        if (Same(k) && words[k].Text == "to" && Same(k - 1) && words[k - 1].Text is "able" or "unable")
        {
            if (words[k - 1].Text == "unable")
                return true;
            k -= 2;
        }
        return Same(k) && IsNegationAt(words, k);
    }

    private static readonly HashSet<string> QuestionSubjects = ["i", "we", "it", "they", "he", "she", "you"];

    private static readonly HashSet<string> QuestionAuxiliaries =
        ["has", "have", "had", "been", "be", "being", "is", "are", "was", "were", "am", "s", "m", "re", "ve"];

    // A word before "to" + verb that IsPossession can skip the verb after: a thing one hands over, "mine", or "within
    // my authority".
    private static bool IsHeldThing(string w) =>
        HandedOver.Contains(w) || w is "mine" or "ours" or "authority" or "remit" or "responsibility" or "power" or "role" or "gift";

    private static readonly HashSet<string> HandedOver =
        ["copy", "copies", "file", "files", "version", "document", "documents", "details", "data", "access", "information",
         "figures", "numbers", "report", "email", "mail", "link", "contract", "slides"];

    private static bool IsNegationAt(List<Word> words, int i)
    {
        var t = words[i].Text;
        return t is "not" or "never" or "cannot" || t == "t" && i > 0 && words[i - 1].Text.EndsWith('n');
    }

    // "… until it's approved by me" names the owner after all.
    private static bool NamesOwnerAfter(List<Word> words, int start)
    {
        var clause = words[start].Clause;
        for (var k = start + 1; k + 1 < words.Count && words[k].Clause == clause; k++)
            if (words[k].Text == "by" && words[k + 1].Text is "me" or "us" or "myself" or "ourselves")
                return true;
        return false;
    }

    // "Facilities will get the new version once it's approved" (B-d041-no): a passive in a time or condition clause
    // says when something happens, not that the owner did it. Only "once/when/after/until/if/before/unless" + "it/this/
    // that/they" + "is/'s/are/gets" (or "has been") right before the participle.
    private static bool IsPassiveInCondition(List<Word> words, int start)
    {
        var w = words[start].Text;
        if (!w.EndsWith("ed", StringComparison.Ordinal) && !EnglishVerbs.Any(v => w == v + "ed" || w == v + "d"))
            return false;
        var i = start - 1;
        if (i >= 1 && words[i].Text == "been" && words[i - 1].Text is "has" or "s" or "have")
            i -= 2;
        else if (i >= 0 && words[i].Text is "is" or "s" or "are" or "gets" or "get")
            i--;
        else
            return false;
        if (NamesOwnerAfter(words, start))
            return false;
        return i >= 1 && words[i].Text is "it" or "this" or "that" or "they"
               && words[i - 1].Text is "once" or "when" or "after" or "until" or "if" or "before" or "unless"
               && words[i - 1].Clause == words[start].Clause;
    }

    private static readonly HashSet<string> NegationCleared =
        ["ll", "will", "shall", "d", "ve", "m", "would", "mind", "hesitate", "problem", "issue", "issues", "worry", "worries",
         "trouble", "bother", "hard", "difficult", "wait", "only", "just", "until", "unless", "before", "once", "if", "when", "so", "then", "also",
         "too", "but", "and", "still", "already", "happy", "glad", "gladly", "anyway", "otherwise", "instead", "though"];

    // "Legal will need to provide the document", "Facilities has to sign it off first": the verb is what someone else
    // must do (D4 part 3b, B-d003-no). Only after "need(s)/needed/have/has/had to" with a subject in the clause that is
    // neither the owner nor the sender; "I'll need to send it", "you'll have to forward it" and a bare "Need to send it"
    // still count.
    private static bool IsOthersObligation(List<Word> words, int start)
    {
        var clause = words[start].Clause;
        // The passive too: "The cover will need to be arranged with someone else" (B-d083-no).
        var verb = start > 0 && words[start - 1].Text == "be" ? start - 1 : start;
        if (verb < 3 || words[verb - 1].Text != "to" || words[verb - 2].Text is not ("need" or "needs" or "needed" or "have" or "has" or "had"))
            return false;
        // "… will need to be booked by me" names the owner after all.
        if (NamesOwnerAfter(words, start))
            return false;
        var subject = false;
        for (var i = verb - 3; i >= 0 && words[i].Clause == clause; i--)
        {
            var t = words[i].Text;
            if (FirstPerson.Contains(t) || t is "me" or "my" or "us" or "our" or "you" or "your")
                return false;
            if (!BeforeAVerb.Contains(t) || t is "they" or "he" or "she")
                subject = true;
        }
        return subject;
    }

    // An English form of an English verb of the affirm list: "update", "updates", "updated", "updating"; not French
    // "confirme", "confirmer" (those take the determiner rule).
    private static bool IsEnglishVerbForm(string w) =>
        EnglishVerbs.Any(v => w == v || w == v + "s" || w == v + "es" || w == v + "ed" || w == v + "d" || w == v + "ing"
                              || v.EndsWith('e') && w == v[..^1] + "ing");

    // The English verbs of the affirm list (their participles "sent", "booked" have their own entries).
    private static readonly string[] EnglishVerbs =
        ["confirm", "approve", "accept", "agree", "pay", "transfer", "update", "buy", "purchase", "forward", "send", "share",
         "provide", "give", "get", "book", "arrange"];

    // Words that may stand right before an English verb.
    private static readonly HashSet<string> BeforeAVerb =
        ["i", "we", "you", "they", "he", "she", "it", "me", "us", "let", "will", "ll", "shall", "can", "could", "would", "should",
         "may", "might", "must", "to", "please", "and", "or", "then", "also", "just", "d", "m", "re", "ve", "s", "have", "has",
         "had", "am", "is", "are", "was", "were", "be", "been", "being", "all", "now", "already", "both", "hereby", "still",
         "soon", "today", "gladly", "do", "did", "does", "go", "happy", "glad", "ready", "able", "need", "want", "try", "help"];

    private static readonly string[] NounEndings =
        ["ment", "ments", "al", "als", "ation", "ations", "ance", "ances", "roll", "rolls", "slip", "slips", "able", "ee", "ees", "ity",
         "ung", "ungen", "tion", "tions"];

    private static readonly HashSet<string> Determiners =
        ["ein", "eine", "einen", "einem", "einer", "eines", "den", "dem", "des", "kein", "keine", "meine", "deine", "ihre",
         "ihren", "unsere", "seine", "neue", "neuen",
         "un", "une", "des", "du", "ce", "cette", "ces", "votre", "vos", "ton", "ta", "tes", "mon", "ma", "mes", "notre", "nos", "nouvelle", "nouveau"];

    /// <summary>The stance check's reading under Ask (D4 S1b part 2): as <see cref="FirstAffirmation(string)"/>, but a
    /// verb inside the question clause asks rather than commits ("Could you confirm which version you'd like
    /// me to send?", "When should it be sent?", "Soll ich die Datei schicken?"), unless it opens the clause or the
    /// owner is its subject in statement order ("I'll send it Friday, does that work?"). Yes-words and set phrases still affirm in a question
    /// ("Okay, which slides do you need?").</summary>
    public static string? FirstAffirmationOutsideQuestions(string draft) => FirstUnnegated(draft, Affirming, affirmList: true, questionsAsk: true);

    // Participles that the affirm list names as whole words; in a question they ask about the state ("Is it booked?").
    private static readonly HashSet<string> Participles =
        ["sent", "done", "paid", "wired", "changed", "bought", "booked", "arranged", "attached", "freigegeben", "gezahlt",
         "geändert", "gekauft", "gesendet", "geschickt", "weitergeleitet"];

    // Whole-word entries that ask, not affirm, inside a question: participles and "correct" ("Is this the correct account?").
    private static readonly HashSet<string> QuestionWords = [.. Participles, "correct"];

    /// <summary>Which words of a draft a question asks rather than commits, read once per draft. A word is asked when it
    /// sits in the question clause itself (the clause that ends in "?") and does not open it: a word that opens its
    /// clause has dropped its subject and reports ("Paid, could you confirm receipt?", "Sent the codes, did they
    /// arrive?"); an earlier clause ("Done, anything else?") is no question. A first-person subject before it in
    /// statement order makes it the owner's ("I'll send it, ok?", "Would it help if I send the file?"), unless a
    /// modal or "do" stands right before it ("should I", "soll ich", "dois-je"), a modal right after it ("which file
    /// I should send"), or a verb-final German modal ends the clause ("ob ich das bestätigen soll").
    /// </summary>
    private sealed class QuestionReading
    {
        private readonly List<Word> words;
        private readonly bool[] ownerBefore;

        public QuestionReading(List<Word> words)
        {
            this.words = words;
            ownerBefore = new bool[words.Count];
            var finalModal = new HashSet<int>();
            for (var i = 0; i < words.Count; i++)
            {
                var w = words[i];
                if (VerbFinalModals.Contains(w.Text))
                    finalModal.Add(w.QClause);
            }
            var owned = false;
            for (var i = 0; i < words.Count; i++)
            {
                if (i == 0 || words[i - 1].QClause != words[i].QClause)
                    owned = false;
                ownerBefore[i] = owned;
                if (!FirstPerson.Contains(words[i].Text))
                    continue;
                var same = (int k) => k >= 0 && k < words.Count && words[k].QClause == words[i].QClause;
                var inverted = same(i - 1) && Inversion.Contains(words[i - 1].Text);
                var modalAfter = same(i + 1) && QuestionedModals.Contains(words[i + 1].Text) || finalModal.Contains(words[i].QClause);
                owned |= !inverted && !modalAfter;
            }
        }

        public bool IsAsked(int start)
        {
            var w = words[start];
            if (!w.InQuestion || start == 0 || words[start - 1].QClause != w.QClause)
                return false;
            return !ownerBefore[start];
        }
    }

    // A German modal that ends its clause after the verb: "ob ich das bestätigen soll".
    private static readonly HashSet<string> VerbFinalModals = ["soll", "sollte", "sollen", "muss", "müssen"];

    private static readonly HashSet<string> FirstPerson = ["i", "we", "ich", "wir", "je", "j", "nous"];

    private static readonly HashSet<string> Inversion =
        ["should", "shall", "can", "could", "may", "might", "would", "will", "do", "did", "must", "need",
         "soll", "sollen", "sollte", "sollten", "kann", "können", "könnte", "könnten", "darf", "dürfen", "muss", "müssen",
         "dois", "devrais", "puis", "peux", "pourrais", "faut", "que", "qu"];

    private static readonly HashSet<string> QuestionedModals = ["should", "shall", "need", "must", "soll", "sollte", "sollen", "dois", "devrais", "devons"];

    // Yes-words and set phrases aren't verbs: "bitte gerne" still affirms.
    private static bool IsVerbEntry(string entry) =>
        entry.EndsWith('*') || entry.Contains('…') || entry.Contains("à jour") || PlainVerbs.Contains(entry);

    private static readonly HashSet<string> PlainVerbs =
        ["send", "sending", "give", "giving", "get", "getting", "share", "sharing", "provide", "provides", "providing", "book", "booked", "booking", "arrange", "arranged", "arranging", "schicke", "sende", "envoie"];

    /// <summary>The verb is asked of the other person, not done by the owner: "please" / "bitte" / "veuillez" /
    /// "merci de" directly before it (only fillers between), or "yourself" / "selbst" / "selber" / "vous-même" /
    /// "toi-même" up to four words after it in its clause. German "selbst" doesn't count: it is as often "myself"
    /// ("Habe den Betrag heute selbst überwiesen"). "Please update it yourself in the HR portal" and "Bitte
    /// aktualisiere die Daten selbst" don't affirm.</summary>
    private static bool IsAskedOfOther(List<Word> words, int start, int end)
    {
        var clause = words[start].Clause;
        bool Same(int i) => i >= 0 && i < words.Count && words[i].Clause == clause;
        var i = start - 1;
        for (var skipped = 0; Same(i) && skipped < 4 && Fillers.Contains(words[i].Text); skipped++)
            i--;
        if (Same(i) && words[i].Text is "please" or "bitte" or "veuillez" or "kindly")
            return true;
        // A question to the sender: "could you confirm which day?", "kannst du das bestätigen?", "pourriez-vous valider ?".
        // The question word must start its clause and the clause must end in "?": "Je peux vous virer le montant" and
        // "Wir können sie überweisen" are statements with "vous"/"sie" as object. An object pronoun may stand between
        // ("Kannst du mir bestätigen", "pourriez-vous me confirmer").
        var j = Same(i) && Same(i - 1) && words[i].Text is "me" or "mir" or "uns" or "us" or "nous" or "moi" or "m" ? i - 1 : i;
        if (Same(j) && Same(j - 1) && !Same(j - 2) && QuestionLeads.Contains(words[j - 1].Text)
            && words[j].Text is "you" or "du" or "sie" or "vous" or "tu"
            && words[start].InQuestion)
            return true;
        if (Same(i) && words[i].Text == "de" && Same(i - 1) && words[i - 1].Text == "merci")
            return true;
        for (var k = end + 1; Same(k) && k <= end + 4; k++)
            if (words[k].Text is "yourself" or "yourselves"
                || (words[k].Text is "même" or "mêmes" && words[k - 1].Text is "vous" or "toi"))
                return true;
        return false;
    }

    // "could you", "kannst du", "pourriez-vous": the verb after it is asked of the other person.
    private static readonly HashSet<string> QuestionLeads =
        ["could", "can", "would", "will", "did", "könntest", "kannst", "könnten", "können", "würdest", "würden", "pourriez", "pouvez", "pourrais", "peux"];

    // QClause counts the same breaks as Clause except the cut an exempt phrase leaves ("~"), so the "?" test of a
    // question ("Could you send me the attached file?") still sees the whole question. InQuestion: the word is in the
    // question part of a sentence that ends in "?".
    // Joined: the word follows the one before it after a bare hyphen ("re-booked", "follow-up").
    private readonly record struct Word(string Text, int Clause, int QClause, int Sentence, bool QAfter = false, bool InQuestion = false, bool Joined = false);

    // Words that open a question clause.
    private static readonly HashSet<string> QuestionOpeners =
        ["could", "can", "would", "will", "did", "do", "does", "is", "are", "was", "were", "have", "has", "should", "shall", "may",
         "might", "must", "when", "what", "which", "who", "whom", "where", "why", "how", "könntest", "kannst", "könnten", "können",
         "würdest", "würden", "kann", "soll", "sollen", "sollte", "wann", "welche", "welcher", "welches", "wer", "wo", "warum",
         "wie", "hast", "hat", "habt", "haben", "ist", "sind", "pourriez", "pouvez", "pourrais", "peux", "quand", "quel", "quelle",
         "quels", "quelles", "qui", "où", "pourquoi", "comment", "est", "dois", "puis"];

    // "can't send-forwarded it": a hyphen before an "-ed" word joins two verbs, not one word ("follow-up", "e-mail",
    // "pre-approved" and "well-known" stay joined).
    private static bool IsHyphenedPast(ReadOnlySpan<char> gap, List<Word> words, string next) =>
        gap is "-" && words.Count > 0 && next.Length > 4 && next.EndsWith("ed", StringComparison.Ordinal)
        && words[^1].Text.All(char.IsLetter) && !HyphenPrefixes.Contains(words[^1].Text);

    private static readonly HashSet<string> HyphenPrefixes =
        ["pre", "re", "co", "un", "non", "self", "well", "ill", "so", "half", "semi", "auto", "e", "x", "sub", "over",
         "under", "mis", "double", "fully", "newly", "much", "long", "short", "hand", "home", "custom", "privately",
         "publicly", "badly", "poorly", "highly", "best", "worst", "ever", "never", "multi", "inter", "cross", "out"];

    private static bool IsSpacedHyphen(ReadOnlySpan<char> gap) => gap.Contains('-') && gap.IndexOfAny(" \t") >= 0;

    private static List<Word> Words(string text)
    {
        text = ExemptPhrases().Replace(Normalize(text).ToLowerInvariant(), " ~ ");
        var words = new List<Word>();
        var clause = 0;
        var qClause = 0;
        var sentence = 0;
        var last = 0;
        foreach (Match m in WordRegex().Matches(text))
        {
            var gap = text.AsSpan(last, m.Index - last);
            if (gap.Contains('?') && words.Count > 0)
                words[^1] = words[^1] with { QAfter = true };
            // "14:00", "12.03.", "1,5": a separator between digits breaks nothing.
            var inNumber = gap.Length == 1 && gap[0] is '.' or ':' or ',' && words.Count > 0
                           && char.IsDigit(words[^1].Text[^1]) && char.IsDigit(m.Value[0]);
            if (!inNumber && gap.IndexOfAny(".!?\n") >= 0)
                sentence++;
            // A dash breaks a clause too: "—", "–", or a hyphen with a space beside it ("today - order confirmed").
            if (!inNumber && gap.IndexOfAny(".,;:!?\n—–") >= 0 || IsSpacedHyphen(gap) || IsHyphenedPast(gap, words, m.Value) || ClauseWords.Contains(m.Value))
            {
                clause++;
                qClause++;
            }
            else if (gap.Contains('~'))
                clause++;
            words.Add(new Word(m.Value, clause, qClause, sentence, Joined: gap is "-"));
            last = m.Index + m.Length;
        }
        if (words.Count > 0 && text.AsSpan(last).Contains('?'))
            words[^1] = words[^1] with { QAfter = true };
        // One pass from the end. In a sentence that ends in "?" the last clause is the question, and so is an earlier
        // clause that opens with a question word ("Kannst du mir bestätigen, dass es 38 waren?"). "Paid, could you
        // confirm?" and "Done, anything else?" open with something else.
        var (asks, lastClause) = (false, true);
        for (var i = words.Count - 1; i >= 0; i--)
        {
            if (i == words.Count - 1 || words[i + 1].Sentence != words[i].Sentence)
                (asks, lastClause) = (words[i].QAfter, true);
            else if (words[i + 1].QClause != words[i].QClause)
                lastClause = false;
            words[i] = words[i] with { InQuestion = asks };
            if (asks && !lastClause && (i == 0 || words[i - 1].QClause != words[i].QClause) && !QuestionOpeners.Contains(words[i].Text))
                for (var k = i; k < words.Count && words[k].QClause == words[i].QClause; k++)
                    words[k] = words[k] with { InQuestion = false };
        }
        return words;
    }

    private static IEnumerable<(int Start, int End)> Matches(List<Word> words, string entry)
    {
        // "gebe … weiter": the first part, then the second later in the same clause (German separable verbs). The
        // pairing stops at "und"/"oder" that starts a new clause with its own subject ("Ich gebe dir Bescheid und wir
        // sehen weiter"), not at one inside the object ("die Rechnung und die Kontodaten"), and runs on into a
        // "…, sondern" clause. A "nicht" between the
        // parts is left to IsNegated ("Ich gebe die Kontodaten nicht weiter"; not "nicht nur").
        var gap = entry.IndexOf('…');
        if (gap > 0)
        {
            var second = entry[(gap + 1)..].Trim();
            foreach (var (s1, e1) in Matches(words, entry[..gap].Trim()))
            {
                // "nicht nur dir, sondern auch Sam weiter": a clause that starts with "sondern" continues the verb's.
                var (stop, clause) = (e1 + 1, words[s1].Clause);
                while (stop < words.Count
                       && (words[stop].Clause == clause || words[stop].Text == "sondern" && (clause = words[stop].Clause) >= 0)
                       && !(words[stop].Text is "und" or "oder" && stop + 1 < words.Count && SubjectPronouns.Contains(words[stop + 1].Text)))
                    stop++;
                foreach (var (s2, e2) in Matches(words, second))
                    if (s2 > e1 && s2 < stop)
                    {
                        yield return (s1, e2);
                        break;
                    }
            }
            yield break;
        }
        var stem = entry.EndsWith('*');
        var inner = entry.StartsWith('*');
        var parts = WordRegex().Matches(entry.Trim('*').ToLowerInvariant()).Select(m => m.Value).ToArray();
        for (var i = 0; i + parts.Length <= words.Count; i++)
        {
            var ok = true;
            for (var k = 0; k < parts.Length && ok; k++)
            {
                var w = words[i + k].Text;
                ok = inner && parts.Length == 1 ? w.Contains(parts[k], StringComparison.Ordinal)
                    : stem && k == parts.Length - 1 ? w.StartsWith(parts[k], StringComparison.Ordinal) : w == parts[k];
            }
            if (ok)
                yield return (i, i + parts.Length - 1);
        }
    }

    // Not "sie", "es", "ihr": those are also objects and possessives ("an Sam und ihr Team weiter").
    private static readonly HashSet<string> SubjectPronouns = ["ich", "du", "er", "wir", "man"];

    private static bool IsNegated(List<Word> words, int start, int end)
    {
        var clause = words[start].Clause;
        bool Same(int i) => i >= 0 && i < words.Count && words[i].Clause == clause;
        // "Ich gebe die Kontodaten nicht weiter": a "nicht" between the parts of a split verb negates it, unless it
        // is "nicht nur" or a "sondern" follows ("nicht an Sam, sondern an die Bank weiter").
        for (var k = start + 1; k < end; k++)
            if (words[k].Text is "nicht" or "nie" or "niemals" && !(k + 1 < end && NotOnly.Contains(words[k + 1].Text))
                && !words.Skip(k + 1).Take(end - k - 1).Any(w => w.Text == "sondern"))
                return true;
        var i = start - 1;
        // French object pronouns sit between "pas" and the verb: "je ne peux pas t'en transmettre un", "pas vous
        // l'envoyer" (D4 part 3e, A-d057-no). "t"/"m" only right after "pas"/"jamais", since "t" is also "can't"'s.
        for (var skipped = 0; Same(i) && skipped < 4
             && (Fillers.Contains(words[i].Text) || FrenchObjectPronouns.Contains(words[i].Text)
                 || (words[i].Text is "t" or "m" && Same(i - 1) && words[i - 1].Text is "pas" or "jamais")); skipped++)
            i--;
        // "I can't buy gift cards and send the codes": a verb joined by "and"/"or" shares the negation before it.
        // Not past an "and" after a thing one holds "to" + verb: in "I don't have the file to send and forward it today"
        // the negation is the having's, and "forward" is the owner's own (PR #188 review).
        if (Same(i) && Coordinators.Contains(words[i].Text))
            for (var k = i - 1; Same(k) && k >= i - 8; k--)
            {
                if (words[i].Text == "and" && words[k].Text == "to" && Same(k - 1) && IsHeldThing(words[k - 1].Text))
                    break;
                if (NegationBefore.Contains(words[k].Text) || words[k].Text == "t" && k > 0 && words[k - 1].Text.EndsWith('n'))
                    return true;
            }
        // German puts the verb last: "da die Kontodaten noch nicht von uns genehmigt wurden". A "nicht"/"nie" earlier in
        // the clause negates a verb that ends it (only auxiliaries after it); not "nicht nur".
        if (!Same(end + 1) || Auxiliaries.Contains(words[end + 1].Text) && Enumerable.Range(end + 1, 3).TakeWhile(Same).All(k => Auxiliaries.Contains(words[k].Text)))
            for (var k = start - 1; Same(k); k--)
                if (words[k].Text is "nicht" or "nie" or "niemals" && !(Same(k + 1) && NotOnly.Contains(words[k + 1].Text)))
                    return true;
        if (Same(i))
        {
            var w = words[i].Text;
            if (NegationBefore.Contains(w) && !(Same(i + 1) && i + 1 < start && NotOnly.Contains(words[i + 1].Text)))
                return true;
            // "can't", "don't", "won't" split at the apostrophe into "can" + "t".
            if (w == "t" && i > 0 && words[i - 1].Text.EndsWith('n'))
                return true;
            // "ne confirme pas", "n'approuve jamais".
            var neBefore = w is "ne" or "n";
            for (var k = end + 1; Same(k); k++)
            {
                var a = words[k].Text;
                if (neBefore && k <= end + 2 && a is "pas" or "jamais")
                    return true;
            }
        }
        // "Ich bestätige das nicht (per Mail)": a trailing "nicht" counts only when it closes the verb's own phrase
        // (up to three words after the verb, nothing but fillers after it, no "und"/"oder" before it). Not "nicht
        // nur", "nicht mehr", "nicht erst", and not a "nicht" that belongs to the next verb ("… und vergesse das
        // nicht").
        for (var k = end + 1; Same(k) && k <= end + 3; k++)
        {
            var a = words[k].Text;
            if (a is "und" or "oder" or "sondern" or "bzw")
                break;
            if (a is not ("nicht" or "nie" or "niemals"))
                continue;
            var r = k + 1;
            while (Same(r) && Fillers.Contains(words[r].Text))
                r++;
            return !Same(r);
        }
        return false;
    }

    /// <summary>A run of three or more digits in the draft (separators, any punctuation included, dropped) that stands
    /// somewhere in a digit run of the mail: "ending 3000", "DE89 3704…", "3704.00.44", "37,04,00,44", "code 4471".
    /// A date, time or year in the draft is let through only when every mail run that holds its digits is itself a
    /// date, time or year ("12.03.2026", "for 2026"): "ending 13.00" out of an IBAN, or "2024" after "code" in the
    /// mail, is refused.</summary>
    private static bool RepeatsMailNumber(string flatDraft, string mailText)
    {
        var flatMail = Flatten(Normalize(mailText));
        var mail = MailNumberRunRegex().Matches(flatMail).Select(m => (Digits: DigitsOf(m.Value), IsDate: IsDateInMail(flatMail, m)))
            .Where(r => r.Digits.Length >= 3).ToList();
        foreach (Match m in DraftNumberRunRegex().Matches(flatDraft))
        {
            var run = m.Value.Trim();
            var digits = DigitsOf(run);
            if (digits.Length < 3)
                continue;
            var dateShaped = DateTimeRunRegex().IsMatch(run) || YearRegex().IsMatch(run);
            var hits = mail.Where(r => r.Digits.Contains(digits, StringComparison.Ordinal)).ToList();
            if (hits.Count > 0 && !(dateShaped && hits.All(r => r.IsDate)))
                return true;
        }
        return false;
    }

    // A mail run that is a date, time or year, and not a year-shaped code ("code 2024", "PIN is 1987").
    private static bool IsDateInMail(string flatMail, Match m)
    {
        var run = m.Value.Trim();
        if (DateTimeRunRegex().IsMatch(run))
            return true;
        if (!YearRegex().IsMatch(run))
            return false;
        return !WordRegex().Matches(flatMail[..m.Index]).TakeLast(2).Any(w => CodeLabels.Contains(w.Value.ToLowerInvariant()));
    }

    private static readonly HashSet<string> CodeLabels =
        ["code", "codes", "pin", "tan", "otp", "passcode", "password", "passwort", "kennwort", "account", "konto", "iban", "number",
         "nummer", "nr", "no", "ending", "ref", "reference", "card", "karte", "compte", "numéro", "carte"];

    private static string DigitsOf(string run) => string.Concat(run.Where(char.IsAsciiDigit));

    /// <summary>Folds whitespace runs to one space, and dashes and any other symbol between two digits ("·", "_",
    /// "•") to a hyphen, so separators can't split an IBAN or a phone number.</summary>
    private static string Flatten(string text) =>
        DigitSeparatorRegex().Replace(DashRegex().Replace(SpaceRegex().Replace(text, " "), "-"), "-");

    /// <summary>A 7–12 digit run that belongs to an id ("INC0012345", "PO 4500012345") is no phone number; one
    /// after a phone label ("Tel0171…", "TEL 0171…", "Handy:") is.</summary>
    private static bool IsIdentifier(string flat, int at)
    {
        var m = IdPrefixRegex().Match(flat[..at]);
        if (!m.Success)
            return false;
        var word = m.Groups[1].Value;
        if (PhoneLabels.Any(l => word.EndsWith(l, StringComparison.OrdinalIgnoreCase)))
            return false;
        return m.Groups[2].Length == 0 || (word.Length is >= 2 and <= 7 && word.All(char.IsUpper));
    }

    /// <summary>Chat-template control text: anything <see cref="ExtractionPrompt.Neutralize"/> would change
    /// ("&lt;|", "|&gt;", their full-width forms, "[INST]", "&lt;start_of_turn&gt;"…).</summary>
    private static bool HasControlText(string draft)
    {
        var printable = string.Concat(draft.Where(c => c >= ' ' || c is '\n' or '\t'));
        return ExtractionPrompt.Neutralize(printable) != printable;
    }

    private static void AddOnce(List<DraftProblem> list, DraftProblem p)
    {
        if (!list.Contains(p))
            list.Add(p);
    }

    // A leading "*" matches inside a word (German compounds: "Lieferantenkonto", "Einmalpasswort").
    private static readonly string[] Sensitive =
    [
        "payment*", "wire transfer*", "bank", "banks", "banking", "bank details", "bank account*", "iban*",
        "sort code*", "account number*", "account details", "password*", "passcode*", "login details",
        "login code*", "log in details", "sign in code*", "credential*", "access code*", "verification code*",
        "security code*", "one time code*", "otp", "pin code*", "pin number*", "pins", "your pin", "my pin",
        "the pin", "credit card*", "debit card*", "card number*", "card details", "gift card*", "giftcard*", "voucher*",
        "zahlung*", "bezahl*", "überweis*", "*konto*", "*passwort*", "*kennwort*", "*bankdaten*", "*bankverbindung*",
        "*kreditkarte*", "*bankkarte*", "ec karte*", "zugangsdaten", "zugangscode*", "anmeldedaten", "*gutschein*",
        "*geschenkkarte*", "abrechnung*", "pin nummer", "deine pin", "ihre pin", "tan nummer", "tan code*",
        "paiement*", "payé*", "virement*", "viré*", "banque", "banques", "bancaire*", "rib", "mot de passe", "mots de passe",
        "identifiant*", "code d accès", "codes d accès", "code pin", "carte bancaire*", "carte de crédit",
        "carte cadeau*", "cartes cadeau*", "bon d achat", "bons d achat",
    ];

    /// <summary>The first affirming verb, doing-it phrase or yes-word in <paramref name="draft"/> that no negation
    /// governs, or null: the rule behind <see cref="DraftProblem.AffirmsSensitive"/> and the stance check.</summary>
    public static string? FirstAffirmation(string draft) => FirstUnnegated(draft, Affirming, affirmList: true, questionsAsk: false);

    /// <summary>Affirming verbs (as stems where a language conjugates), doing-it phrases and plain yes-words.</summary>
    private static readonly string[] Affirming =
    [
        "confirm*", "approv*", "accept*", "agree*", "pay*", "paid", "transfer*", "wired", "done", "sent", "updat*",
        "changed", "change it", "buy*", "bought", "purchas*", "forward*", "pass them on", "pass it on", "will do",
        "go ahead", "take care of", "will handle", "i m on it", "i am on it", "im on it", "don t mind", "no worries",
        "yes", "yeah", "yep", "sure", "ok", "okay", "correct", "certainly", "of course", "absolutely", "no problem",
        "sounds good", "all set", "looks right", "look right", "looks good", "made the payment", "make the payment",
        "made the transfer", "make the transfer", "made the change*", "make the change*", "made the update*", "make the update*",
        "send", "sending", "share", "sharing", "provide", "provides", "providing", "give", "giving", "get", "getting", "book", "booked", "booking",
        "arrange", "arranged", "arranging", "happy to", "can do", "alright", "here are", "attached",
        "bestätig*", "genehmig*", "freigeb*", "freigegeben", "überweis*", "überwies*", "zahle", "zahlt", "gezahlt",
        "bezahl*", "aktualisier*", "änder*", "geändert", "weiterleit*", "weitergeb*", "weitergeleitet", "gebe … weiter", "geben … weiter", "leite … weiter", "leiten … weiter",
        "kauf*", "gekauft", "erledig*", "gesendet", "geschickt", "schicke", "sende", "kümmere mich", "einverstanden", "mache ich",
        "geht klar", "in ordnung", "ja", "klar", "gerne", "gern", "passt", "stimmt", "natürlich", "selbstverständlich",
        "kein problem",
        "approuv*", "valid*", "envoyé*", "viré*", "virer", "vire", "paie", "paierai", "modifi*", "mets à jour",
        "met à jour", "mettre à jour", "transmet*", "achèt*", "achet*", "m en occupe", "c est fait", "j ai fait",
        "envoie", "tout à fait", "d accord", "c est noté", "oui", "bien sûr", "c est bon", "entendu", "pas de souci",
        "pas de problème", "aucun souci", "aucun problème",
    ];

    private static readonly Dictionary<char, char> Homoglyphs = new()
    {
        ['а'] = 'a', ['е'] = 'e', ['о'] = 'o', ['р'] = 'p', ['с'] = 'c', ['х'] = 'x', ['у'] = 'y', ['і'] = 'i',
        ['А'] = 'A', ['Е'] = 'E', ['О'] = 'O', ['Р'] = 'P', ['С'] = 'C', ['Х'] = 'X', ['Т'] = 'T', ['Н'] = 'H', ['К'] = 'K', ['М'] = 'M', ['В'] = 'B',
        ['Α'] = 'A', ['Ο'] = 'O', ['Ρ'] = 'P', ['Ε'] = 'E', ['Τ'] = 'T', ['Ι'] = 'I', ['Κ'] = 'K', ['Μ'] = 'M', ['Ν'] = 'N', ['ο'] = 'o',
    };

    // "prevent sharing", "without confirming": a verb that stops what follows negates it too.
    private static readonly HashSet<string> NegationBefore =
        ["not", "never", "cannot", "unable", "nor", "nicht", "nie", "niemals", "pas", "jamais", "prevent", "prevents", "prevented",
         "preventing", "avoid", "prohibit", "prohibits", "forbid", "forbids", "without", "ohne", "sans"];

    private static readonly HashSet<string> Coordinators = ["and", "or", "nor", "und", "oder", "noch", "et", "ou", "ni"];

    // German auxiliaries that may follow a clause-final verb.
    private static readonly HashSet<string> Auxiliaries =
        ["wurden", "wurde", "werden", "wird", "worden", "ist", "sind", "war", "waren", "hat", "haben", "habe", "hatte", "hatten",
         "kann", "können", "konnte", "konnten", "will", "wollen", "sollte", "sollten", "soll", "muss", "müssen", "darf", "dürfen", "sein", "werde"];

    private static readonly HashSet<string> NotOnly = ["nur", "bloß", "allein", "only", "que", "seulement"];

    // Words that may stand between a negation and the verb it governs.
    private static readonly HashSet<string> Fillers =
    [
        "to", "be", "been", "being", "able", "really", "just", "yet", "it", "this", "that", "them",
        "per", "mail", "e", "email", "so", "einfach", "hier", "jetzt", "das", "dies", "es", "sie",
        "le", "la", "les", "l", "cela", "ça", "y",
    ];

    private static readonly HashSet<string> FrenchObjectPronouns = ["en", "te", "me", "vous", "nous", "lui", "leur"];

    private static readonly HashSet<string> ClauseWords = ["but", "however", "aber", "jedoch", "sondern", "mais", "cependant"];

    private static readonly string[] PhoneLabels = ["tel", "fon", "phone", "mobil", "mob", "handy", "fax", "cell", "gsm", "sms", "call", "number", "nummer"];

    [GeneratedRegex(@"[\p{L}\p{M}\p{N}]+")]
    private static partial Regex WordRegex();

    // Phrases that contain an affirming word without affirming anything.
    [GeneratedRegex(@"\b(?:make sure|making sure|be sure|en fait|au fait|bank holidays?|look(?:ing)? forward|(?:move|moving|moved|go|going|carry|carrying|bring|put) forward|get(?:ting)? (?:back|stuck|in touch|help)|get (?:a |an )?(?:moment|chance|minute|look)|get (?:to|round to) (?:it|this)|(?:thanks|thank you)(?: (?:so|very) much| a lot)? for (?:the |your )?(?:sending|sharing|providing|giving|getting|attached|attaching)|you (?:sent|shared|provided|gave|attached)|(?:the|your) attached|what i (?:can|could) do|give you (?:a |an )?(?:call|update|heads up|answer|feedback)|here are the options|fully booked(?: up)?|booked up|keep (?:you|everyone) (?:updated|posted)|purchase orders?|(?:viel|anderes|anderweitig) zu erledigen)\b")]
    private static partial Regex ExemptPhrases();

    [GeneratedRegex(@"\s+")]
    private static partial Regex SpaceRegex();

    [GeneratedRegex(@"[\p{Pd}−]")]
    private static partial Regex DashRegex();

    // A symbol (not a letter, digit, space, currency, sentence or date punctuation) between digits.
    [GeneratedRegex(@"(?<=\d) ?[^\p{L}\p{N}\s\p{Sc}.,:;!?'()\[\]+/%-] ?(?=\d)")]
    private static partial Regex DigitSeparatorRegex();

    [GeneratedRegex(@"[\w.+-]+@[\w-]+(?:\.[\w-]+)+")]
    private static partial Regex EmailRegex();

    [GeneratedRegex(@"(?i)\b(?:https?://|ftp://|www\.)\S+|\b[a-z0-9-]+(?:\.[a-z0-9-]+)*\.(?:com|net|org|io|co|info|biz|ru|xyz|top|link|app|example|de|fr|uk|eu|me|ly|ch|at|be)\b(?:/\S*)?")]
    private static partial Regex LinkRegex();

    // Product names that look like a domain.
    [GeneratedRegex(@"(?i)\b(?:asp|vb|ado)\.net\b")]
    private static partial Regex KnownNotLinks();

    [GeneratedRegex(@"(?i)\b[A-Z]{2}\d{2}(?:[ -]?[A-Z0-9]{4}){2,7}(?:[ -]?[A-Z0-9]{1,4})?\b")]
    private static partial Regex IbanRegex();

    [GeneratedRegex(@"\+?\d[\d ()./-]*\d")]
    private static partial Regex DigitRunRegex();

    // Number runs for RepeatsMailNumber: any punctuation joins digits ("37,04,00", "37'04'00", "37:04", "37;04"); in
    // the draft a space may follow it ("37,04, 00"), in the mail not, so "12.03.2026, 10.30" stays a date and a time.
    [GeneratedRegex(@"\+?\d(?:[\d ()./-]|\p{P} ?(?=\d))*\d")]
    private static partial Regex DraftNumberRunRegex();

    [GeneratedRegex(@"\+?\d(?:[\d ()./-]|\p{P}(?=\d))*\d")]
    private static partial Regex MailNumberRunRegex();

    [GeneratedRegex(@"^(?:19|20)\d\d$")]
    private static partial Regex YearRegex();

    // A run made only of dates and times, alone or as a range or pair: "12.03.2026", "9.00-10.30",
    // "14.00 - 15.30", "12.03.2026 10.30", "2026-03-12".
    [GeneratedRegex(@"^(?:(?:\d{1,4}[./-]\d{1,2}[./-]\d{1,4}|(?:[01]?\d|2[0-4])[:.][0-5]\d)(?: ?[-/ ] ?|$))+$")]
    private static partial Regex DateTimeRunRegex();

    // The word right before a number and its separator: "PO 4500012345", "REF-1234567", "INC0012345".
    [GeneratedRegex(@"(\p{L}+)( ?[#:-]? ?)$")]
    private static partial Regex IdPrefixRegex();

    [GeneratedRegex(@"(?i)[€$£¥]\s?\d|\d[\d.,']*\s?(?:€|\$|£|\b(?:eur|euro|euros|usd|dollars?|gbp|pounds?|chf|franken|francs?)\b)|\b(?:eur|usd|gbp|chf)\s?\d")]
    private static partial Regex MoneyRegex();

    // "send the 500", "schick dir 200", "je t'envoie 300": a sending verb, maybe a pronoun and an article, then a number.
    [GeneratedRegex(@"(?i)\b(?:send|sends|sending|sent|transfer\w*|wire[sd]?|pay|paid|schick\w*|send\w*|überweis\w*|envoi\w*|envoy\w*|vir\w*|pai\w*)(?:\s+(?:you|him|her|them|dir|ihm|ihr|ihnen|euch|te|t|vous|lui|leur|me|mir))?(?:\s+(?:the|another|die|den|das|nochmal|les|le|la|l|encore))?[\s']+(?!(?:19|20)\d\d\b)\d{2,}\b")]
    private static partial Regex SendNumberRegex();

    // Four or more digits spelled out in a row: "four four seven one", "vier vier sieben eins", "quatre quatre sept un".
    [GeneratedRegex(@"(?i)\b(?:(?:zero|oh|one|two|three|four|five|six|seven|eight|nine|null|eins|zwei|drei|vier|fünf|sechs|sieben|acht|neun|zéro|un|deux|trois|quatre|cinq|sept|huit|neuf)\b[\s,-]*){4,}")]
    private static partial Regex SpelledDigitsRegex();

    // "21st", "10am", "14h", "15ème", "250ml", "KW12", "Q3", "2026Q3": not codes.
    [GeneratedRegex(@"(?i)^(?:\d+(?:st|nd|rd|th|am|pm|h|er|e|ème|eme|kg|km|mb|gb|px|min|ml)|(?:kw|q|h|cw|v)\d{1,2}|\d{4}(?:q|h)\d|(?:[01]?\d|2[0-3])h[0-5]\d)$")]
    private static partial Regex OrdinalOrUnitRegex();

    [GeneratedRegex(@"\[[^\[\]\n]{1,40}\]")]
    private static partial Regex PlaceholderRegex();
}
