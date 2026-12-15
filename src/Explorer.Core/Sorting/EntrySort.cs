using Explorer.Core.Model;
using Explorer.Core.Util;

namespace Explorer.Core.Sorting;

public enum SortKey
{
    Name,
    Size,
    Type,
    DateModified,
    DateCreated,
}

public enum SortDirection
{
    Ascending,
    Descending,
}

/// <summary>
/// Immutable description of how a panel is ordered.
/// </summary>
/// <remarks>
/// <see cref="Group"/> belongs here rather than beside it, because grouping is part of the
/// order: a collection view puts its headers in the order it first meets each group as it
/// walks the list, so the rows have to come out of the sort already gathered into their
/// groups. Sorting and grouping cannot be decided separately and still agree.
/// </remarks>
public readonly record struct SortSpec(
    SortKey Key,
    SortDirection Direction,
    bool FoldersFirst = true,
    GroupKey Group = GroupKey.None)
{
    public static readonly SortSpec Default = new(SortKey.Name, SortDirection.Ascending);

    /// <summary>
    /// What clicking a column header does: same column toggles direction, a different
    /// column starts ascending (descending for the two date columns, which users almost
    /// always want newest-first).
    /// </summary>
    public SortSpec Toggled(SortKey key)
    {
        if (key == Key)
        {
            var flipped = Direction == SortDirection.Ascending
                ? SortDirection.Descending
                : SortDirection.Ascending;
            return this with { Direction = flipped };
        }

        var initial = key is SortKey.DateModified or SortKey.DateCreated or SortKey.Size
            ? SortDirection.Descending
            : SortDirection.Ascending;

        return this with { Key = key, Direction = initial };
    }
}

/// <summary>
/// Sorts a listing in place.
/// </summary>
/// <remarks>
/// Runs on the scan worker thread, never on the UI thread. For very large folders the
/// dominant cost is the per-comparison call into <see cref="NaturalComparer"/>; if a
/// 100k-entry folder ever becomes the common case, the next step is to precompute a sort
/// key per row once instead of comparing strings O(n log n) times.
/// </remarks>
public static class EntrySort
{
    public static void Sort(List<FsEntry> entries, SortSpec spec)
    {
        if (spec.Group == GroupKey.None)
        {
            entries.Sort(GetComparer(spec));
            return;
        }

        SortGrouped(entries, spec);
    }

    /// <summary>Orders rows within one group; grouping is applied around it by <see cref="Sort"/>.</summary>
    public static IComparer<FsEntry> GetComparer(SortSpec spec) => new Comparer(spec);

    /// <summary>
    /// Gathers the rows into their groups first, then orders each group's rows.
    /// </summary>
    /// <remarks>
    /// The group of each row is worked out once, into a scratch array, rather than inside
    /// the comparison. Deriving it per comparison would run the bucket logic O(n log n)
    /// times instead of n, and for the Type key each of those calls builds a string.
    /// <para>
    /// One instant is used for the whole sort, so a run that crosses midnight cannot put
    /// two files written in the same second into "Today" and "Yesterday" -- and cannot
    /// produce a comparison that contradicts itself, which would corrupt the sort.
    /// </para>
    /// </remarks>
    private static void SortGrouped(List<FsEntry> entries, SortSpec spec)
    {
        var now = DateTime.Now;
        var rows = new (EntryGroup Group, FsEntry Entry)[entries.Count];
        for (int i = 0; i < entries.Count; i++)
            rows[i] = (EntryGrouping.GetGroup(entries[i], spec.Group, now), entries[i]);

        // Headers run in the group key's own direction, except when the rows under them
        // are sorted by that same key the other way round.
        var groupOrder = EntryGrouping.GetComparer(
            spec.Direction == SortDirection.Descending && EntryGrouping.Matches(spec.Key, spec.Group));
        var withinGroup = GetComparer(spec);

        Array.Sort(rows, (a, b) =>
        {
            int result = groupOrder.Compare(a.Group, b.Group);
            return result != 0 ? result : withinGroup.Compare(a.Entry, b.Entry);
        });

        for (int i = 0; i < rows.Length; i++) entries[i] = rows[i].Entry;
    }

    private sealed class Comparer(SortSpec spec) : IComparer<FsEntry>
    {
        public int Compare(FsEntry? a, FsEntry? b)
        {
            if (ReferenceEquals(a, b)) return 0;
            if (a is null) return -1;
            if (b is null) return 1;

            // Folder grouping is applied before the sort key and is never inverted by
            // the direction toggle -- that is what Explorer does, and flipping it feels
            // broken to anyone used to it.
            if (spec.FoldersFirst && a.IsDirectory != b.IsDirectory)
                return a.IsDirectory ? -1 : 1;

            int result = spec.Key switch
            {
                SortKey.Name => NaturalComparer.Instance.Compare(a.Name, b.Name),
                SortKey.Size => a.Size.CompareTo(b.Size),
                SortKey.Type => CompareType(a, b),
                SortKey.DateModified => a.LastWriteUtc.CompareTo(b.LastWriteUtc),
                SortKey.DateCreated => a.CreationUtc.CompareTo(b.CreationUtc),
                _ => 0,
            };

            // Name is the tiebreaker for every other key, so equal sizes or identical
            // timestamps still produce a stable, predictable order.
            if (result == 0 && spec.Key != SortKey.Name)
                result = NaturalComparer.Instance.Compare(a.Name, b.Name);

            return spec.Direction == SortDirection.Descending ? -result : result;
        }

        private static int CompareType(FsEntry a, FsEntry b)
        {
            int byExt = string.CompareOrdinal(a.Extension, b.Extension);
            return byExt;
        }
    }
}
