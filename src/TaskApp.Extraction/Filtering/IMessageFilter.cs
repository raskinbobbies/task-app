using TaskApp.Core;

namespace TaskApp.Extraction.Filtering;

/// <summary>Cheap rule check that runs before the model. Drops obvious noise and says why.</summary>
public interface IMessageFilter
{
    FilterDecision Evaluate(SourceMessage message);
}

/// <summary>Whether to send a message on to the extractor, and a one-line reason a person can read.</summary>
public sealed record FilterDecision(bool Keep, string Reason)
{
    public static FilterDecision Pass { get; } = new(true, "passed rules");

    public static FilterDecision Drop(string reason) => new(false, reason);
}

public sealed class FilterOptions
{
    /// <summary>The owner's own addresses (primary and aliases). Used for the "only CC'd" rule; empty disables it.</summary>
    public IReadOnlyCollection<string> OwnerAddresses { get; init; } = [];

    /// <summary>
    /// Names and aliases the owner is addressed by ("Alex", "Alex Rivera", "AR"). A CC'd mail whose top part
    /// addresses the owner ("Hi Alex", "@Alex", "Alex, can you…") is kept. Empty: every CC-only mail is dropped.
    /// </summary>
    public IReadOnlyCollection<string> OwnerNames { get; init; } = [];

    /// <summary>Drop mail where the owner is on CC but not on To, unless the body addresses the owner by name.</summary>
    public bool DropCcOnly { get; init; } = true;
}
