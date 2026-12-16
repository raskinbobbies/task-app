namespace TaskApp.Core;

/// <summary>A user-defined category for grouping and filtering tasks.</summary>
public sealed record TaskCategory(Guid Id, string Name, DateTimeOffset CreatedAt);

/// <summary>A previously categorized task used as a few-shot example for local category classification.</summary>
public sealed record CategorizedTaskExample(string Summary, string? Requester, string CategoryName);
