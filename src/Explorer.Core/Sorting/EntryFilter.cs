using Explorer.Core.Model;

namespace Explorer.Core.Sorting;

/// <summary>
/// Narrows an in-memory listing by name.
/// </summary>
/// <remarks>
/// Lives in Core rather than in the panel view model so the cost can be measured directly
/// by the bench harness. The panel runs this on every keystroke with no debounce, which is
/// only defensible if it really is fast enough; see <c>Explorer.Bench --filter</c>.
/// <para>
/// Ordinal case-insensitive comparison on purpose: it matches how people expect file name
/// matching to behave, and it avoids the culture-aware collation cost that
/// <c>CurrentCultureIgnoreCase</c> would pay on every entry.
/// </para>
/// </remarks>
public static class EntryFilter
{
    /// <summary>
    /// Returns entries whose name contains <paramref name="filter"/>, or the source list
    /// itself when there is nothing to filter.
    /// </summary>
    public static IReadOnlyList<FsEntry> Apply(IReadOnlyList<FsEntry> entries, string? filter)
    {
        if (string.IsNullOrEmpty(filter)) return entries;

        // Guessing small keeps the common "filter matches a handful" case from allocating
        // a full-size backing array.
        var matched = new List<FsEntry>(Math.Min(entries.Count, 64));

        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (entry.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
                matched.Add(entry);
        }

        return matched;
    }
}
