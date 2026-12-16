using System.Globalization;
using TaskApp.Core;

namespace TaskApp.Ui.Now;

/// <summary>
/// The offer to close a task the owner has replied on (docs/SENT-ITEMS.md, "Where the offer lives"): the Caption line
/// that stands where the nudge line would, and the id of the sent mail "Show my reply" opens.
/// </summary>
/// <param name="Line">"You replied to Sam today · 10:42", or "You replied on this thread today · 10:42" when the recipients weren't read.</param>
/// <param name="ReplyId">The sent mail's Outlook entry id.</param>
public sealed record ReplyOffer(string Line, string? ReplyId)
{
    /// <summary>The offer for <paramref name="task"/>, or null when none shows (switch off, not open, already acted on).
    /// Call it on Core's thread: it reads the stored reply for its recipients.</summary>
    public static ReplyOffer? For(TaskService service, TaskItem task, TimeProvider clock) =>
        service.ReplyOffered(task) && task.RepliedAt is { } at
            ? new ReplyOffer(Text(at, service.ReplyRecipients(task), clock), task.ReplyId)
            : Answered(service, task, clock);

    /// <summary>
    /// The person asked wrote back on a waiting task (<see cref="Ranker.Answered"/>, while it is news): "New reply on this
    /// thread today · Done waiting?". Always the thread form: <c>AnsweredAt</c> can't tell the person's own reply from any
    /// mail on a thread whose sender wasn't read, so naming them could be wrong. Carries <see cref="TaskItem.AnsweredId"/>
    /// so "Open reply" opens that incoming reply in Outlook; "Not yet" is the same owner action as for the owner's reply,
    /// and the chase returns after it.
    /// </summary>
    private static ReplyOffer? Answered(TaskService service, TaskItem task, TimeProvider clock) =>
        service.Options.TrackWaiting && task is { Direction: TaskDirection.Waiting, IsOpen: true } && Ranker.Answered(task)
            ? new ReplyOffer($"New reply on this thread {TaskText.Since(task.AnsweredAt!.Value, clock)} · Done waiting?", task.AnsweredId)
            : null;

    /// <summary>The ranking explanation without its "you replied today" part: where the reply line shows on the same card
    /// the part would say it twice.</summary>
    public static string WithoutExplanation(string explanation) =>
        string.Join(" · ", explanation.Split(" · ").Where(p => !p.StartsWith("you replied ", StringComparison.Ordinal)));

    /// <summary>The line for a reply sent at <paramref name="at"/>. <paramref name="to"/> is the recipients' names as
    /// Core keeps them ("A; B"): one name is used, none or several fall back to the thread form.</summary>
    public static string Text(DateTimeOffset at, string? to, TimeProvider clock)
    {
        var names = (to ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var who = names.Length == 1 ? $"to {names[0]}" : "on this thread";
        var time = TimeZoneInfo.ConvertTime(at, clock.LocalTimeZone).ToString("HH:mm", CultureInfo.InvariantCulture);
        return $"You replied {who} {TaskText.Since(at, clock)} · {time}";
    }
}
