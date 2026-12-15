namespace TaskApp.Ui.Settings;

/// <summary>
/// Moves a skipped folder whose entry went dead (deleted and made again, or a rebuilt profile) to the listed folder that
/// has its path, so the skip keeps working. Used where the folder walk runs (each listing) and when Settings opens.
/// </summary>
public static class SkipRepoint
{
    /// <summary>
    /// The skip list with each live entry's path refreshed from the listing (a moved or renamed folder keeps its id, and a
    /// stale path must never match some other folder later) and each dead entry re-pointed; null when nothing changes.
    /// Dead entries are re-pointed only from a complete listing, in which the lister has resolved every skipped id by id
    /// (a skipped folder moved under another skipped one is listed too), so an entry the listing lacks is gone. A folder is
    /// taken once, by one entry, and never one the skip list already has.
    /// </summary>
    public static IReadOnlyList<SkippedFolder>? Apply(IReadOnlyList<SkippedFolder> saved, IReadOnlyList<SkippedFolder> listed, bool complete)
    {
        if (saved.Count == 0) return null;
        var pathOf = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var f in listed) pathOf[f.Id] = f.Path;
        var listedIds = pathOf.Keys.ToHashSet(StringComparer.Ordinal);
        var savedIds = saved.Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
        var byPath = listed.Where(f => !savedIds.Contains(f.Id)).GroupBy(f => f.Path, StringComparer.Ordinal)
            .Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single().Id, StringComparer.Ordinal);
        var taken = new HashSet<string>(StringComparer.Ordinal);
        var moved = saved.Select(f =>
            pathOf.TryGetValue(f.Id, out var path) ? (path.Length > 0 ? f with { Path = path } : f)
            : complete && byPath.TryGetValue(f.Path, out var id) && taken.Add(id) ? f with { Id = id, Path = pathOf[id] } : f).ToList();
        return moved.SequenceEqual(saved) ? null : moved;
    }
}
