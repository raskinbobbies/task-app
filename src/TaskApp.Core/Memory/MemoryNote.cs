namespace TaskApp.Core;

public enum MemoryKind
{
    /// <summary>What the owner says their job is. Owner only, free text, no key.</summary>
    Role,
    Work,
    Person,
    NotMine,
    Term,

    /// <summary>Computed by code from the owner's effort corrections.</summary>
    EffortFact,
}

public enum MemoryOrigin
{
    Owner,
    Model,
    Code,
}

/// <summary>What the owner did with a task that backs a note.</summary>
public enum MemoryAction
{
    Done,
    Dropped,
    NotMine,

    /// <summary>The owner changed its effort.</summary>
    Effort,
}

/// <summary>
/// The slots a note's sentence is made from. Which are used depends on the kind: <see cref="Text"/> for a role;
/// <see cref="Name"/> and <see cref="Gloss"/> for a term; <see cref="Topic"/> otherwise, with
/// <see cref="ContactId"/> for a person.
/// </summary>
public sealed record NoteFields(
    MemoryKind Kind, string? Topic = null, Guid? ContactId = null, string? Name = null, string? Gloss = null,
    string? Text = null);

public sealed record MemoryNote
{
    public required Guid Id { get; init; }
    public required NoteFields Fields { get; init; }
    public required MemoryOrigin Origin { get; init; }
    public bool Pinned { get; init; }

    /// <summary>As of <see cref="ConfirmedAt"/>; a learned note's strength halves every 60 days after it.</summary>
    public required double Strength { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }
    public required DateTimeOffset ConfirmedAt { get; init; }
}

public sealed record MemoryEvidence(Guid TaskId, MemoryAction Action, DateTimeOffset At);

/// <summary>A note with the sentence code wrote for it and the tasks behind it.</summary>
public sealed record MemoryEntry(MemoryNote Note, string Sentence, IReadOnlyList<MemoryEvidence> Evidence);

public enum MemoryWrite
{
    Added,

    /// <summary>A note with the same key took it in.</summary>
    Merged,

    /// <summary>Nothing changed: an owner's or pinned note already has the key.</summary>
    Unchanged,

    /// <summary>The owner deleted a note with this key.</summary>
    Deleted,

    /// <summary>No room under the cap.</summary>
    Full,

    /// <summary>Nothing written: the note, its contact or every task behind it is gone.</summary>
    Missing,
}

/// <param name="Id">The note written or already there; null when nothing holds the key.</param>
public sealed record MemoryResult(MemoryWrite Outcome, Guid? Id = null);

/// <param name="Watermark">The latest <see cref="TaskItem.LastTouchedAt"/> learned from.</param>
/// <param name="ResetAt">Effort facts count only tasks touched after it.</param>
public sealed record MemoryState(
    DateTimeOffset? Watermark, bool Paused, DateTimeOffset? LastRunAt, int LastRunTasks, DateTimeOffset? ResetAt);
