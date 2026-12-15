using System.Globalization;
using System.Text.RegularExpressions;

namespace Explorer.Core.Rename;

/// <summary>What to find, what to put instead, and how.</summary>
/// <param name="Find">Text (or a regular expression) to look for. Empty replaces the whole name part.</param>
/// <param name="Replace">The replacement; <c>{n}</c> or <c>{n:000}</c> is the row's number, and with
/// <paramref name="UseRegex"/> <c>$1</c> and <c>${name}</c> are the groups.</param>
/// <param name="UseRegex">Treat <paramref name="Find"/> as a .NET regular expression.</param>
/// <param name="MatchCase">Case-sensitive matching.</param>
/// <param name="IncludeExtension">Work on the whole file name; otherwise on the part before the extension.</param>
/// <param name="StartNumber">The number <c>{n}</c> starts at.</param>
public sealed record RenameOptions(
    string Find, string Replace, bool UseRegex = false, bool MatchCase = false,
    bool IncludeExtension = false, int StartNumber = 1);

public enum RenameStatus
{
    /// <summary>The new name is the old one.</summary>
    Unchanged,

    /// <summary>Will be renamed.</summary>
    Ready,

    /// <summary>Empty, or a character or name Windows does not allow.</summary>
    Invalid,

    /// <summary>Two rows would get the same name in the same folder.</summary>
    Duplicate,

    /// <summary>Something not being renamed already has that name.</summary>
    Exists,
}

/// <summary>One item to rename: where it is and whether it is a folder.</summary>
public sealed record RenameItem(string FullPath, bool IsDirectory);

/// <summary>One row of the preview.</summary>
public sealed record RenamePreview(RenameItem Item, string OldName, string NewName, RenameStatus Status)
{
    public string Folder => Path.GetDirectoryName(Item.FullPath) ?? string.Empty;
}

/// <summary>One rename the shell is asked to do.</summary>
public sealed record RenameStep(string FullPath, string NewName);

/// <summary>
/// Works out new names for many files and folders at once, and the order to apply them in.
/// Nothing here touches the disk except to ask whether a name is taken.
/// </summary>
/// <remarks>
/// <para>
/// <b>Matching.</b> Plain text is replaced everywhere it occurs, ignoring case unless asked;
/// a regular expression is replaced with .NET's own replacement syntax, so <c>$1</c> and
/// <c>${name}</c> are its groups. An empty search replaces the whole name part, which with
/// <c>{n}</c> numbers a set of files outright: <c>photo_{n:000}</c>. By default only the
/// part before the extension is touched, so <c>.jpg</c> survives a careless pattern;
/// folders have no extension and are always taken whole.
/// </para>
/// <para>
/// <b>Checks.</b> Every row is checked before anything runs: an empty or invalid name
/// (<c>\ / : * ? " &lt; &gt; |</c>, a trailing dot or space, a reserved device name such as
/// CON or LPT1), two rows meeting on one name, and a name already taken by something that
/// is not itself being renamed. A rename that only changes case is a change, not a clash.
/// </para>
/// <para>
/// <b>Order.</b> Renames that trade names among themselves -- a to b while b becomes c --
/// would collide if applied one by one, so when any new name is the current name of another
/// row the plan goes through unique temporary names first, in two steps.
/// </para>
/// </remarks>
public static class BatchRename
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

    private static readonly Regex Counter = new(@"\{n(?::(?<pad>0+))?\}", RegexOptions.CultureInvariant);

    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>
    /// The new name of every item, in the order given, with its status. A regular
    /// expression that does not compile comes back in <paramref name="error"/>, with every
    /// row unchanged.
    /// </summary>
    /// <param name="exists">Whether a path is taken; the disk by default (tests pass their own).</param>
    public static IReadOnlyList<RenamePreview> Preview(
        IReadOnlyList<RenameItem> items, RenameOptions options, out string? error, Func<string, bool>? exists = null)
    {
        error = null;
        exists ??= path => File.Exists(path) || Directory.Exists(path);

        Regex? regex = null;
        if (options.UseRegex && options.Find.Length > 0)
        {
            try
            {
                regex = new Regex(options.Find,
                    RegexOptions.CultureInvariant | (options.MatchCase ? RegexOptions.None : RegexOptions.IgnoreCase),
                    RegexTimeout);
            }
            catch (ArgumentException ex)
            {
                error = ex.Message;
                return items.Select(item => Unchanged(item)).ToList();
            }
        }

        // {n} counts the rows the search actually finds something in, so a pattern over a
        // folder that also holds other files numbers its matches 1, 2, 3 rather than by
        // their place in the list.
        int number = options.StartNumber;
        var rows = new List<RenamePreview>(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            string oldName = Path.GetFileName(item.FullPath.TrimEnd('\\'));

            string newName;
            try
            {
                newName = Matches(oldName, item.IsDirectory, options, regex)
                    ? Apply(oldName, item.IsDirectory, options, regex, Number(options.Replace, number++))
                    : oldName;
            }
            catch (RegexMatchTimeoutException)
            {
                error = "The pattern took too long on " + oldName;
                return items.Select(Unchanged).ToList();
            }

            var status = string.Equals(newName, oldName, StringComparison.Ordinal) ? RenameStatus.Unchanged
                : IsValidName(newName) ? RenameStatus.Ready
                : RenameStatus.Invalid;

            rows.Add(new RenamePreview(item, oldName, newName, status));
        }

        MarkClashes(rows, exists);
        return rows;
    }

    private static RenamePreview Unchanged(RenameItem item)
    {
        string name = Path.GetFileName(item.FullPath.TrimEnd('\\'));
        return new RenamePreview(item, name, name, RenameStatus.Unchanged);
    }

    /// <summary>Puts the row's number in place of every <c>{n}</c> or <c>{n:000}</c>.</summary>
    private static string Number(string replacement, int number) =>
        Counter.Replace(replacement, match =>
            number.ToString(new string('0', Math.Max(1, match.Groups["pad"].Length)), CultureInfo.InvariantCulture));

    /// <summary>The part of a name the search works on, and the extension kept aside.</summary>
    private static (string Stem, string Extension) Split(string name, bool isDirectory, RenameOptions options)
    {
        if (isDirectory || options.IncludeExtension) return (name, string.Empty);

        int dot = name.LastIndexOf('.');
        return dot > 0 ? (name[..dot], name[dot..]) : (name, string.Empty);
    }

    /// <summary>Whether the search finds anything in this name; an empty search finds every name.</summary>
    private static bool Matches(string name, bool isDirectory, RenameOptions options, Regex? regex)
    {
        if (options.Find.Length == 0) return options.Replace.Length > 0;

        string stem = Split(name, isDirectory, options).Stem;
        return regex is not null
            ? regex.IsMatch(stem)
            : stem.Contains(options.Find, options.MatchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
    }

    private static string Apply(string name, bool isDirectory, RenameOptions options, Regex? regex, string replacement)
    {
        var (stem, extension) = Split(name, isDirectory, options);

        string changed;
        if (options.Find.Length == 0)
        {
            // Nothing to find: the replacement is the new name part, when there is one.
            changed = replacement.Length == 0 ? stem : replacement;
        }
        else if (regex is not null)
        {
            changed = regex.Replace(stem, replacement);
        }
        else
        {
            changed = stem.Replace(options.Find, replacement,
                options.MatchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
        }

        return changed + extension;
    }

    /// <summary>Whether Windows accepts this as a file or folder name.</summary>
    public static bool IsValidName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 255) return false;
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
        if (name.EndsWith('.') || name.EndsWith(' ')) return false;
        if (name is "." or "..") return false;

        string device = name.Split('.')[0].TrimEnd();
        return !Reserved.Contains(device);
    }

    /// <summary>
    /// Duplicates among the rows, then names taken on disk by something that is not itself
    /// being renamed away.
    /// </summary>
    private static void MarkClashes(List<RenamePreview> rows, Func<string, bool> exists)
    {
        // Every current path in the set: a target that is one of these is freed by the batch.
        var moving = new HashSet<string>(rows.Where(r => r.Status == RenameStatus.Ready).Select(r => r.Item.FullPath),
            StringComparer.OrdinalIgnoreCase);

        // Names the batch ends with, per folder: those that stay put and those renamed to.
        var finalNames = rows
            .GroupBy(r => (Folder: r.Folder.ToUpperInvariant(), Name: (r.Status == RenameStatus.Ready ? r.NewName : r.OldName).ToUpperInvariant()))
            .Where(g => g.Count() > 1)
            .SelectMany(g => g)
            .ToHashSet();

        for (int i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row.Status != RenameStatus.Ready) continue;

            if (finalNames.Contains(row))
            {
                rows[i] = row with { Status = RenameStatus.Duplicate };
                continue;
            }

            string target = Path.Combine(row.Folder, row.NewName);
            bool caseOnly = string.Equals(target, row.Item.FullPath, StringComparison.OrdinalIgnoreCase);
            if (!caseOnly && !moving.Contains(target) && exists(target))
                rows[i] = row with { Status = RenameStatus.Exists };
        }
    }

    /// <summary>True when every row is either unchanged or ready, and at least one is ready.</summary>
    public static bool CanRun(IReadOnlyList<RenamePreview> rows) =>
        rows.Any(r => r.Status == RenameStatus.Ready)
        && rows.All(r => r.Status is RenameStatus.Ready or RenameStatus.Unchanged);

    /// <summary>
    /// The renames to perform, as one or two passes. Two when a new name is the current
    /// name of another row being renamed: everything goes to a temporary name first.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<RenameStep>> Plan(IReadOnlyList<RenamePreview> rows)
    {
        var ready = rows.Where(r => r.Status == RenameStatus.Ready).ToList();
        if (ready.Count == 0) return [];

        var current = new HashSet<string>(ready.Select(r => r.Item.FullPath), StringComparer.OrdinalIgnoreCase);
        bool chained = ready.Any(r =>
        {
            string target = Path.Combine(r.Folder, r.NewName);
            return current.Contains(target) && !string.Equals(target, r.Item.FullPath, StringComparison.OrdinalIgnoreCase);
        });

        if (!chained) return [ready.Select(r => new RenameStep(r.Item.FullPath, r.NewName)).ToList()];

        string tag = Guid.NewGuid().ToString("N")[..8];
        var first = new List<RenameStep>(ready.Count);
        var second = new List<RenameStep>(ready.Count);
        for (int i = 0; i < ready.Count; i++)
        {
            var row = ready[i];
            string temporary = $"~ahnDir-rename-{tag}-{i}";
            first.Add(new RenameStep(row.Item.FullPath, temporary));
            second.Add(new RenameStep(Path.Combine(row.Folder, temporary), row.NewName));
        }

        return [first, second];
    }
}
