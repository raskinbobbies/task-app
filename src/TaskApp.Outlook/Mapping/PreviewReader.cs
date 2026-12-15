using TaskApp.Core;

namespace TaskApp.Outlook.Mapping;

/// <summary>The members of one mail the triage preview reads; the COM layer wraps an Outlook MailItem in this.</summary>
public interface IPreviewItem
{
    /// <summary>ReceivedTime (unguarded): the baseline for timing the guarded read, and the time shown.</summary>
    DateTime ReceivedLocal { get; }

    /// <summary>From Permission and MessageClass (unguarded); see <see cref="GuardRules.IsRestrictedItem"/>.</summary>
    bool IsRestricted { get; }

    /// <summary>MailItem.SenderName. Guarded (Mapping/Guard.cs).</summary>
    string? SenderName { get; }

    /// <summary>MailItem.Body, the plain text. Guarded.</summary>
    string? Body { get; }
}

/// <summary>
/// The triage preview's reads, under the Object Model Guard like every other read of a protected member
/// (<see cref="GuardGate"/>). It reads only while the gate is open and has already seen a normal mail's first guarded read
/// succeed (<see cref="GuardGate.AllowedSeen"/>): on a PC where Outlook prompts or auto-denies, or before mail sync has
/// shown it doesn't, it reads nothing and the card shows its quiet line, so no preview can raise a security prompt or
/// stall the Outlook thread. The sender read goes through <see cref="GuardGate.ReadRestricted{T}"/> (timed, so a prompt
/// it raised closes the gate and shows in <see cref="GuardGate.GuardedReadRunning"/>); the body follows through
/// <see cref="GuardGate.ReadMore{T}"/>. Rights-managed, signed or encrypted mail is never read.
/// </summary>
public static class PreviewReader
{
    /// <summary>The preview, or null when the guard doesn't allow the reads (or one was refused). Non-guard errors propagate.</summary>
    public static MailPreview? Read(IPreviewItem item, GuardGate gate)
    {
        if (!gate.AllowedSeen || item.IsRestricted) return null;
        var (received, baseline) = gate.Time(() => item.ReceivedLocal);
        if (!gate.ReadRestricted(() => item.SenderName, baseline, out var from)) return null;
        if (!gate.ReadMore(() => item.Body, out var body)) return null;
        return new MailPreview(from?.Trim() ?? "", new DateTimeOffset(received), MailPreviewText.Clean(body));
    }
}
