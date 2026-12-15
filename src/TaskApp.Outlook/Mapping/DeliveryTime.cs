namespace TaskApp.Outlook.Mapping;

/// <summary>The two delivery times one Outlook item offers.</summary>
public interface IItemTime
{
    /// <summary>ReceivedTime: local wall-clock time. Unguarded.</summary>
    DateTime ReceivedLocal { get; }
    /// <summary>PR_MESSAGE_DELIVERY_TIME through PropertyAccessor: a UTC DateTime. Guarded; may throw.</summary>
    object? DeliveryTimeProperty { get; }
}

/// <summary>
/// When an item was delivered, as an instant. PR_MESSAGE_DELIVERY_TIME is stored in UTC, so it stays right through DST
/// changes and time-zone changes; it is read only for mail the guard has just let through (see Guard.cs). Otherwise, or
/// when that read fails, ReceivedTime is converted from <c>zone</c>, which is ambiguous in the DST fall-back hour.
/// </summary>
public static class DeliveryTime
{
    /// <summary>
    /// The time a mail is stamped with when the property isn't used. A fall-back-hour time takes the later instant: the
    /// earlier one would stamp second-pass mail an hour early, below the poll's watermark.
    /// </summary>
    public static DateTimeOffset FromLocal(DateTime local, TimeZoneInfo zone) => MailMapper.ToOffset(local, zone).ToUniversalTime();

    /// <summary>
    /// How far a folder read got, for an item that gave no mail (meeting request, report, unreadable). ReceivedTime
    /// only: no guarded read of such an item has been timed, so PropertyAccessor could prompt unnoticed. A
    /// fall-back-hour time takes the earlier instant. Items without a ReceivedTime (some reports) throw.
    /// </summary>
    public static DateTimeOffset WithoutMail(IItemTime item, TimeZoneInfo zone) => MailMapper.EarliestUtc(item.ReceivedLocal, zone);

    /// <summary>
    /// The UTC property in whole seconds, like ReceivedTime, so a watermark from one never hides mail stamped from the
    /// other within the same second. Null while the guard isn't known to be open, or when there is no usable value.
    /// </summary>
    public static DateTimeOffset? FromProperty(IItemTime item, GuardGate gate, Func<Exception, bool> isFatal)
    {
        if (!gate.AllowedSeen) return null;
        try
        {
            // 4501-01-01 is Outlook's "no date"; anything up to 1601 is an empty FILETIME or OLE date.
            return item.DeliveryTimeProperty is DateTime { Year: > 1601 and < 4501 } t
                ? new DateTimeOffset(t.Ticks - t.Ticks % TimeSpan.TicksPerSecond, TimeSpan.Zero)
                : null;
        }
        catch (Exception e) when (!isFatal(e)) { return null; } // this item only; never closes the gate
    }
}
