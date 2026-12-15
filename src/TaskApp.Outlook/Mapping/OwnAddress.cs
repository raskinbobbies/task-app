namespace TaskApp.Outlook.Mapping;

/// <summary>
/// Finds the owner's own SMTP address through guarded reads (the current user's address entry, its Exchange user and
/// the accounts are all on the Object Model Guard's list), so a denial stays final: nothing is read while the
/// <see cref="GuardGate"/> is closed, every read is timed like a mail's first read and recorded, and a refusal or a
/// prompt stops the search. COM-free; <see cref="Com.OutlookAddressFinder"/> supplies the lookups.
/// </summary>
public static class OwnAddress
{
    /// <param name="gate">The connection's guard state, shared with the mail sources.</param>
    /// <param name="unguardedProbe">An unguarded read (a folder's name), timed as Outlook's current speed.</param>
    /// <param name="lookups">Guarded reads tried in order; the first to give an SMTP address wins. Only the first one
    /// that says anything about the guard decides the gate (as a mail's first guarded read does): a refusal closes it
    /// and ends the search, a slow success closes it too. Everything after that is only a lookup: a slow one (a
    /// directory call on a VPN) is no prompt, and a refusal (a shared store without permission) or any other error
    /// skips that lookup, so one slow or locked source can't switch every mail read off.</param>
    public static string? Find(GuardGate gate, Action unguardedProbe, IReadOnlyList<Func<string?>> lookups)
    {
        if (!gate.IsOpen) return null; // denied (or a prompt confirmed) earlier: no second prompt
        var (_, baseline) = gate.Time(() => { unguardedProbe(); return 0; });
        var decided = false;
        foreach (var lookup in lookups)
        {
            if (!gate.IsOpen) return null;
            var generation = gate.Generation;
            var (outcome, _, value, _) = gate.Measure(lookup, baseline);
            if (!decided && outcome is not (GuardOutcome.OtherError or GuardOutcome.Inconclusive))
            {
                decided = true;
                gate.Record(outcome, generation); // any denial is final, as for mail reads
                if (outcome is GuardOutcome.Denied or GuardOutcome.PromptDenied) return null;
            }
            if (SmtpResolver.LooksLikeSmtp(value)) return value!.Trim();
        }
        return null;
    }
}
