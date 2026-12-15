namespace TaskApp.Extraction;

/// <summary>Why a draft is the fixed sensitive text. Names only, so they can be logged.</summary>
public enum DraftSensitive
{
    /// <summary>The mail asks about payment, bank details, credentials, codes or gift cards
    /// (<see cref="DraftReplyCheck.IsSensitive"/>): the model wasn't asked.</summary>
    Mail,
    /// <summary>The mail wasn't flagged, but the model's draft brought them up (<see cref="DraftReplyCheck.MentionsSensitive"/>).</summary>
    Draft,
}

/// <summary>
/// The hand-written reply bodies for mail about payment, bank details, credentials, codes or gift cards
/// (docs/DRAFT-REPLY.md, "Stance design (D4)", owner decision 2026-12-13): no model writes a body for such mail. One
/// English body per stance (Acknowledge, No, Ask; Yes is never offered on it). Each one names no
/// payment, bank or code word, no number and no link, commits to nothing and points to a channel the owner already
/// has. The owner's note is not added: it could carry the commitment this text exists to keep out.
/// </summary>
public static class DraftSensitiveText
{
    /// <summary>The fixed body for <paramref name="stance"/>. Yes has no body: it isn't offered on this mail.</summary>
    public static string Body(DraftStance stance) => stance switch
    {
        DraftStance.Acknowledge => "Thanks for your message. I don't act on requests like this by email; I'll look into it through the usual channel.",
        DraftStance.No => "Thanks for your message. Unfortunately I can't act on requests like this by email.",
        DraftStance.Ask => "Thanks for your message. I don't act on requests like this by email. Can I call you on the number I already have for you?",
        _ => throw new ArgumentOutOfRangeException(nameof(stance), stance, "Yes is not offered on mail about payment, bank details or codes."),
    };

    /// <summary>The whole draft for <paramref name="r"/>: code's greeting and sign-off around the fixed body for its
    /// stance.</summary>
    public static string Draft(DraftRequest r) => DraftGuard.Wrap(Body(r.Stance), r);
}
