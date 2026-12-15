using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using Explorer.Core.Model;
using Explorer.Core.Sorting;

namespace Explorer.App.Views;

/// <summary>
/// Tells a collection view which group header each row belongs under.
/// </summary>
/// <remarks>
/// <para>
/// A custom description rather than a <see cref="PropertyGroupDescription"/>, because the
/// group of a row is not a property of it: it is a bucket derived from the row plus the key
/// the panel is grouped by, and for the date keys plus the instant the listing was grouped.
/// </para>
/// <para>
/// That instant is captured once here, not read per row. Bucketing 100,000 rows against a
/// moving "now" would put two files written in the same second into "Today" and
/// "Yesterday" if the clock passed midnight halfway through, and the groups would then
/// disagree with each other for as long as the listing stayed on screen.
/// </para>
/// <para>
/// A new description is built whenever the key or the sort changes, so nothing here is
/// mutable and the view never has to be asked to re-group in place.
/// </para>
/// </remarks>
internal sealed class EntryGroupDescription : GroupDescription
{
    private readonly GroupKey _key;
    private readonly DateTime _now;

    public EntryGroupDescription(GroupKey key, SortSpec sort)
    {
        _key = key;
        _now = DateTime.Now;

        // Where the headers sit is decided by the row order -- a collection view appends a
        // header the first time it meets that group -- which is why the group key is part
        // of SortSpec. This says the same thing again for the one path that does not go
        // through a sort: a row inserted into a live view afterwards.
        bool descending = sort.Direction == SortDirection.Descending
                          && EntryGrouping.Matches(sort.Key, key);

        CustomSort = new GroupOrder(EntryGrouping.GetComparer(descending));
    }

    public override object GroupNameFromItem(object item, int level, CultureInfo culture) =>
        item is FsEntry entry ? EntryGrouping.GetGroup(entry, _key, _now) : EntryGrouping.Unknown;

    /// <summary>
    /// Orders the headers. The view hands this the group names, which are the
    /// <see cref="EntryGroup"/> values returned above.
    /// </summary>
    private sealed class GroupOrder(IComparer<EntryGroup> inner) : IComparer
    {
        public int Compare(object? a, object? b) =>
            a is EntryGroup first && b is EntryGroup second ? inner.Compare(first, second) : 0;
    }
}
