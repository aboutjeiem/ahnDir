using System.Globalization;
using Explorer.Core.Model;

namespace Explorer.Core.Sorting;

/// <summary>What a listing is divided into: File Explorer's "Group by".</summary>
public enum GroupKey
{
    None,
    Name,
    Size,
    Type,
    DateModified,
    DateCreated,
}

/// <summary>
/// One group header: where it sits among the others, and what it is called.
/// </summary>
/// <remarks>
/// A value type with value equality, which is what lets a collection view put two rows in
/// the same group: the view compares the keys it got from each row, so "Today" computed for
/// one file and "Today" computed for another have to be equal, not merely equal-looking.
/// <para>
/// <see cref="Order"/> is the position in the key's own natural direction -- names A to Z,
/// sizes small to large, dates newest first -- so the groups can be ordered without
/// re-deriving what each label means.
/// </para>
/// </remarks>
public readonly record struct EntryGroup(int Order, string Label);

/// <summary>
/// A run of rows that share a group: where it starts, how many, and the header's words.
/// </summary>
/// <param name="Start">Index of the first row of the run in the listing.</param>
/// <param name="Count">How many rows the run holds.</param>
/// <param name="Label">What the header says.</param>
public sealed record EntrySection(int Start, int Count, string Label);

/// <summary>
/// Buckets a row into the group header it belongs under.
/// </summary>
/// <remarks>
/// <para>
/// Grouping is deliberately a *view* concern and never touches the sorted list: the
/// collection view collects rows into groups in list order, so rows inside a group stay in
/// whatever order <see cref="EntrySort"/> produced, folders still lead, and a listing that
/// is not grouped pays nothing at all. That is why there is no "group" pass over the
/// entries anywhere.
/// </para>
/// <para>
/// Every bucket here is derived from values already on <see cref="FsEntry"/>, so grouping a
/// 100k-row folder costs one switch per row and no I/O.
/// </para>
/// </remarks>
public static class EntryGrouping
{
    /// <summary>
    /// How the headers are worded, when the app has a language of its own.
    /// </summary>
    /// <remarks>
    /// Core has no resource dictionary and no business having one, so the app hands it a
    /// lookup and the English wording stays here as the fallback. A missing key therefore
    /// degrades to English rather than to a blank header.
    /// <para>
    /// The label is also what makes two rows the same group, so switching language
    /// re-groups a panel; the panels re-sort themselves when the language changes.
    /// </para>
    /// </remarks>
    public static Func<string, string?>? Localizer { get; set; }

    private static string L(string key, string english) => Localizer?.Invoke(key) ?? english;

    /// <summary>Where anything unbucketable lands.</summary>
    public static EntryGroup Unknown => new(int.MaxValue, L("S_Group_Other", "Other"));

    private const long Kb = 1024;
    private const long Mb = 1024 * Kb;

    public static EntryGroup GetGroup(FsEntry entry, GroupKey key, DateTime nowLocal) => key switch
    {
        GroupKey.Name => ByInitial(entry.Name),
        GroupKey.Size => BySize(entry),
        GroupKey.Type => ByType(entry),
        GroupKey.DateModified => ByDate(entry.LastWriteLocal, nowLocal),
        GroupKey.DateCreated => ByDate(entry.CreationLocal, nowLocal),
        _ => Unknown,
    };

    /// <summary>
    /// Where each run of rows with the same group starts, for a view that draws its own
    /// headers.
    /// </summary>
    /// <remarks>
    /// The rows arrive from <see cref="EntrySort"/> already gathered into their groups, so
    /// this is one pass that notes where the label changes -- not a second grouping. It
    /// exists because WPF's own grouping cannot be virtualized by a wrapped layout: the
    /// icon views lay their headers out themselves, from this, and keep realizing only the
    /// lines on screen.
    /// </remarks>
    public static IReadOnlyList<EntrySection> BuildSections(
        IReadOnlyList<FsEntry> entries, GroupKey key, DateTime nowLocal)
    {
        if (key == GroupKey.None || entries.Count == 0) return [];

        var sections = new List<EntrySection>();
        string current = GetGroup(entries[0], key, nowLocal).Label;
        int start = 0;

        for (int i = 1; i < entries.Count; i++)
        {
            string label = GetGroup(entries[i], key, nowLocal).Label;
            if (label == current) continue;

            sections.Add(new EntrySection(start, i - start, current));
            current = label;
            start = i;
        }

        sections.Add(new EntrySection(start, entries.Count - start, current));
        return sections;
    }

    /// <summary>Menu label for a key.</summary>
    public static string GetLabel(GroupKey key) => key switch
    {
        GroupKey.None => L("S_Group_None", "None"),
        GroupKey.Name => L("S_Group_Name", "Name"),
        GroupKey.Size => L("S_Group_Size", "Size"),
        GroupKey.Type => L("S_Group_Type", "Type"),
        GroupKey.DateModified => L("S_Group_DateModified", "Date modified"),
        GroupKey.DateCreated => L("S_Group_DateCreated", "Date created"),
        _ => key.ToString(),
    };

    /// <summary>
    /// Whether a sort key orders rows along the same axis a group key groups them.
    /// </summary>
    /// <remarks>
    /// Used to decide which way round the group headers go: grouping by size while sorting
    /// by size descending has to put the biggest group first, or the headers would run one
    /// way and the rows under them the other.
    /// </remarks>
    public static bool Matches(SortKey sort, GroupKey group) => group switch
    {
        GroupKey.Name => sort == SortKey.Name,
        GroupKey.Size => sort == SortKey.Size,
        GroupKey.Type => sort == SortKey.Type,
        GroupKey.DateModified => sort == SortKey.DateModified,
        GroupKey.DateCreated => sort == SortKey.DateCreated,
        _ => false,
    };

    /// <summary>
    /// The order the group headers appear in. Ascending is the key's own natural
    /// direction; descending reverses it.
    /// </summary>
    public static IComparer<EntryGroup> GetComparer(bool descending) =>
        descending ? DescendingOrder : AscendingOrder;

    private static readonly IComparer<EntryGroup> AscendingOrder = new OrderComparer(false);
    private static readonly IComparer<EntryGroup> DescendingOrder = new OrderComparer(true);

    private sealed class OrderComparer(bool descending) : IComparer<EntryGroup>
    {
        public int Compare(EntryGroup a, EntryGroup b)
        {
            int result = a.Order.CompareTo(b.Order);

            // Type puts every file in one band and tells its groups apart by label alone,
            // so the label is the real comparison there and the tiebreaker everywhere else.
            if (result == 0)
                result = string.Compare(a.Label, b.Label, StringComparison.CurrentCultureIgnoreCase);

            return descending ? -result : result;
        }
    }

    // ---------------------------------------------------------------- buckets

    /// <summary>
    /// First letter, as File Explorer does it: one group per letter, digits together, and
    /// Hangul by its leading consonant.
    /// </summary>
    /// <remarks>
    /// The tense consonants fold into their plain form, which is how a Korean index is
    /// normally written and how Explorer groups them.
    /// </remarks>
    private static EntryGroup ByInitial(string name)
    {
        if (name.Length == 0) return Unknown;

        char first = name[0];

        if (first is >= '0' and <= '9') return new EntryGroup(0, L("S_Group_Digits", "0 - 9"));

        if (first is >= 'a' and <= 'z') first = (char)(first - 32);
        if (first is >= 'A' and <= 'Z') return new EntryGroup(1 + (first - 'A'), first.ToString());

        if (TryGetHangulLead(first, out int lead))
            return new EntryGroup(40 + lead, HangulLeadLabels[lead]);

        return Unknown;
    }

    /// <summary>The fourteen plain leading consonants, in dictionary order.</summary>
    private static readonly string[] HangulLeadLabels =
        ["ㄱ", "ㄴ", "ㄷ", "ㄹ", "ㅁ", "ㅂ", "ㅅ",
         "ㅇ", "ㅈ", "ㅊ", "ㅋ", "ㅌ", "ㅍ", "ㅎ"];

    /// <summary>
    /// Each of the nineteen leads a composed syllable can have, folded onto the plain
    /// fourteen above.
    /// </summary>
    private static readonly int[] LeadToPlain =
        [0, 0, 1, 2, 2, 3, 4, 5, 5, 6, 6, 7, 8, 8, 9, 10, 11, 12, 13];

    private static bool TryGetHangulLead(char c, out int lead)
    {
        // A composed syllable encodes its lead in the high part of its offset: each lead
        // spans 21 medials times 28 finals.
        if (c is >= '가' and <= '힣')
        {
            lead = LeadToPlain[(c - '가') / 588];
            return true;
        }

        // A bare compatibility jamo, which is what a file named with a single consonant
        // starts with. Anything between two plain consonants (a tense one, a cluster)
        // folds onto the plain one before it.
        if (c is >= 'ㄱ' and <= 'ㅎ')
        {
            for (int i = HangulLeadLabels.Length - 1; i >= 0; i--)
            {
                if (HangulLeadLabels[i][0] <= c)
                {
                    lead = i;
                    return true;
                }
            }
        }

        lead = -1;
        return false;
    }

    private static EntryGroup BySize(FsEntry entry)
    {
        // Folders have no size of their own here -- totalling one up means walking it --
        // so they get a band of their own, which is where folders-first puts them anyway.
        if (entry.IsDirectory) return new EntryGroup(0, L("S_Group_Folders", "Folders"));

        long size = entry.Size;
        if (size <= 0) return new EntryGroup(1, L("S_Group_Empty", "Empty"));
        if (size <= 10 * Kb) return new EntryGroup(2, L("S_Group_Tiny", "Tiny (up to 10 KB)"));
        if (size <= 100 * Kb) return new EntryGroup(3, L("S_Group_Small", "Small (10 - 100 KB)"));
        if (size <= Mb) return new EntryGroup(4, L("S_Group_Medium", "Medium (100 KB - 1 MB)"));
        if (size <= 16 * Mb) return new EntryGroup(5, L("S_Group_Large", "Large (1 - 16 MB)"));
        if (size <= 128 * Mb) return new EntryGroup(6, L("S_Group_Huge", "Huge (16 - 128 MB)"));
        return new EntryGroup(7, L("S_Group_Gigantic", "Gigantic (over 128 MB)"));
    }

    /// <summary>
    /// Where the Type key gets its words: the shell's own description, or null until it
    /// has been fetched for that extension.
    /// </summary>
    /// <remarks>
    /// A hook the app installs, rather than a reference: Core does not know the shell
    /// exists, and must not start blocking on it from inside a sort. It matters that these
    /// are the very words the Type column shows -- a header reading "LOG text" over rows
    /// whose Type column says something else looks like a bug -- and it is also what makes
    /// two extensions the shell describes the same way share one header, as they do in
    /// File Explorer.
    /// </remarks>
    public static Func<FsEntry, string?>? TypeNameResolver { get; set; }

    /// <summary>
    /// The type description, falling back to the derived name while the shell's own is
    /// still being fetched. The band is 0 for folders and 1 for files, so within each the
    /// labels decide the order.
    /// </summary>
    private static EntryGroup ByType(FsEntry entry) =>
        new(entry.IsDirectory ? 0 : 1,
            TypeNameResolver?.Invoke(entry) ?? FileTypeCatalog.GetTypeName(entry));

    private static EntryGroup ByDate(DateTime value, DateTime nowLocal)
    {
        DateTime today = nowLocal.Date;
        DateTime day = value.Date;

        // Order runs newest to oldest, the direction a date column is almost always read in.
        if (day > today) return new EntryGroup(0, L("S_Group_Later", "Later"));
        if (day == today) return new EntryGroup(1, L("S_Group_Today", "Today"));
        if (day == today.AddDays(-1)) return new EntryGroup(2, L("S_Group_Yesterday", "Yesterday"));

        DateTime weekStart = StartOfWeek(today);
        if (day >= weekStart) return new EntryGroup(3, L("S_Group_ThisWeek", "Earlier this week"));
        if (day >= weekStart.AddDays(-7)) return new EntryGroup(4, L("S_Group_LastWeek", "Last week"));
        if (day.Year == today.Year && day.Month == today.Month)
            return new EntryGroup(5, L("S_Group_ThisMonth", "Earlier this month"));
        if (day.Year == today.Year) return new EntryGroup(6, L("S_Group_ThisYear", "Earlier this year"));
        return new EntryGroup(7, L("S_Group_LongAgo", "A long time ago"));
    }

    /// <summary>The culture's own first day of the week, so "this week" means what the user means.</summary>
    private static DateTime StartOfWeek(DateTime today)
    {
        var first = CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek;
        int back = ((int)today.DayOfWeek - (int)first + 7) % 7;
        return today.AddDays(-back);
    }
}
