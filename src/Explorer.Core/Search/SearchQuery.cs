using System.Globalization;
using System.IO.Enumeration;

namespace Explorer.Core.Search;

/// <summary>
/// Supplies the folder paths a query needs, only when it needs them: most queries look
/// at names alone, and building a path per row would cost far more than the match.
/// </summary>
public interface IPathSource
{
    /// <summary>The full path of a folder node (a drive root ends in a separator).</summary>
    string DirectoryOf(int node);
}

/// <summary>
/// A search in the app's own index, written in the subset of Everything's syntax that the
/// index can answer -- so the same query works whether Everything is running or not.
/// </summary>
/// <remarks>
/// <para>Understood (all case-insensitive):</para>
/// <list type="bullet">
/// <item>Words separated by spaces must all match (AND); <c>a|b</c> or <c>a | b</c> matches
/// either (OR, which binds tighter than the space, as in Everything); <c>!word</c> excludes;
/// <c>"two words"</c> is one term with its space.</item>
/// <item>A plain word matches anywhere in the name. With <c>*</c> or <c>?</c> it is a
/// wildcard over the whole name. A word containing <c>\</c> is matched against the full
/// path instead, which is how Everything narrows a search to a folder:
/// <c>D:\Projects\ .dwg</c>.</item>
/// <item><c>path:word</c> matches the full path. <c>parent:C:\dir</c> (or
/// <c>infolder:</c>) matches what is directly in that folder.</item>
/// <item><c>folder:</c> and <c>file:</c> keep only folders or only files, alone or with a
/// word: <c>folder:2026</c>.</item>
/// <item><c>ext:pdf;docx</c> matches by extension.</item>
/// <item><c>size:</c> takes <c>&gt; &gt;= &lt; &lt;= =</c>, a range <c>1mb..10mb</c>, units b, kb,
/// mb, gb, tb (powers of 1024), or Everything's words: empty, tiny, small, medium, large,
/// huge, gigantic.</item>
/// <item><c>dm:</c> (or <c>datemodified:</c>) takes today, yesterday, thisweek, lastweek,
/// thismonth, lastmonth, thisyear, lastyear, a date (<c>2026</c>, <c>2026-11</c>,
/// <c>2026-11-20</c>), the same operators, or a range.</item>
/// </list>
/// <para>
/// Anything else with a colon (<c>regex:</c>, <c>content:</c> ...) is matched as plain
/// text, so it finds nothing rather than something unexpected. Those need Everything.
/// </para>
/// </remarks>
public sealed class SearchQuery
{
    private enum Kind { Name, Path, Parent, Files, Folders, Ext, Size, Modified, Nothing }

    private sealed class Atom
    {
        public Kind Kind;
        public bool Negate;
        public string? Text;
        public bool Wildcard;
        public bool TextIsPath;
        public string[]? Extensions;
        public long Min = long.MinValue;
        public long Max = long.MaxValue;
    }

    /// <summary>Clauses ANDed together; each is a list of atoms ORed together.</summary>
    private readonly List<Atom[]> _clauses;

    private SearchQuery(List<Atom[]> clauses)
    {
        _clauses = clauses;
        NeedsPath = clauses.Any(c => c.Any(a => a.Kind is Kind.Path or Kind.Parent || a.TextIsPath));
    }

    /// <summary>True when there is nothing to search for.</summary>
    public bool IsEmpty => _clauses.Count == 0;

    /// <summary>True when matching needs a row's folder path, not just its name.</summary>
    public bool NeedsPath { get; }

    // ---------------------------------------------------------------- parsing

    /// <summary>
    /// Several queries that must all hold: a pinned search and the query typed within it.
    /// Each is parsed on its own and their clauses ANDed, so an <c>|</c> at the edge of one
    /// can never reach into the next, as it could if the texts were simply joined.
    /// </summary>
    public static SearchQuery All(IEnumerable<string> parts, DateTime? now = null)
    {
        var clauses = new List<Atom[]>();
        foreach (string part in parts) clauses.AddRange(Parse(part, now)._clauses);
        return new SearchQuery(clauses);
    }

    /// <summary>Parses a query. <paramref name="now"/> anchors today, thisweek ... (tests pin it).</summary>
    public static SearchQuery Parse(string? text, DateTime? now = null)
    {
        var clauses = new List<Atom[]>();
        if (string.IsNullOrWhiteSpace(text)) return new SearchQuery(clauses);

        var local = now ?? DateTime.Now;
        var current = new List<Atom>();
        bool joinNext = false;

        foreach (string token in Tokenize(text))
        {
            if (token == "|")
            {
                joinNext = current.Count > 0;
                continue;
            }

            var atom = ParseAtom(token, local);
            if (atom is null) continue;

            if (!joinNext && current.Count > 0)
            {
                clauses.Add(current.ToArray());
                current.Clear();
            }

            current.Add(atom);
            joinNext = false;
        }

        if (current.Count > 0) clauses.Add(current.ToArray());
        return new SearchQuery(clauses);
    }

    /// <summary>
    /// Splits on spaces outside quotes, and turns every unquoted <c>|</c> into a token of
    /// its own. Quotes are dropped; they only stop a space or a bar from splitting.
    /// </summary>
    private static IEnumerable<string> Tokenize(string text)
    {
        var token = new System.Text.StringBuilder();
        bool quoted = false;

        foreach (char c in text)
        {
            if (c == '"')
            {
                quoted = !quoted;
                continue;
            }

            if (!quoted && (char.IsWhiteSpace(c) || c == '|'))
            {
                if (token.Length > 0) yield return token.ToString();
                token.Clear();
                if (c == '|') yield return "|";
                continue;
            }

            token.Append(c);
        }

        if (token.Length > 0) yield return token.ToString();
    }

    private static Atom? ParseAtom(string token, DateTime now)
    {
        bool negate = false;
        while (token.StartsWith('!'))
        {
            negate = !negate;
            token = token[1..];
        }

        if (token.Length == 0) return null;

        int colon = token.IndexOf(':');
        string function = colon > 0 ? token[..colon].ToLowerInvariant() : string.Empty;
        string value = colon > 0 ? token[(colon + 1)..] : token;

        Atom atom = function switch
        {
            "path" => Text(value, Kind.Path),
            "file" or "files" => WithOptionalText(Kind.Files, value),
            "folder" or "folders" => WithOptionalText(Kind.Folders, value),
            "ext" => new Atom
            {
                Kind = Kind.Ext,
                Extensions = value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(e => e.TrimStart('.').ToLowerInvariant()).ToArray(),
            },
            "parent" or "infolder" => new Atom { Kind = Kind.Parent, Text = NormalizeFolder(value) },
            "size" => ParseSize(value),
            "dm" or "datemodified" => ParseDate(value, now),

            // Not a function we know (or "C:\..." where the colon belongs to a drive):
            // the whole token is a term.
            _ => Text(token, Kind.Name),
        };

        atom.Negate = negate;
        return atom;
    }

    private static Atom Text(string value, Kind kind) => new()
    {
        Kind = kind,
        Text = value,
        Wildcard = value.AsSpan().IndexOfAny('*', '?') >= 0,
        TextIsPath = kind == Kind.Name && value.Contains('\\'),
    };

    private static Atom WithOptionalText(Kind kind, string value)
    {
        var atom = new Atom { Kind = kind };
        if (value.Length == 0) return atom;

        var text = Text(value, Kind.Name);
        atom.Text = text.Text;
        atom.Wildcard = text.Wildcard;
        atom.TextIsPath = text.TextIsPath;
        return atom;
    }

    private static string NormalizeFolder(string value)
    {
        string trimmed = value.Trim();
        if (trimmed.Length == 2 && trimmed[1] == ':') return trimmed + "\\";
        if (trimmed.Length == 3 && trimmed[1] == ':') return trimmed;
        return trimmed.TrimEnd('\\', '/');
    }

    // ---------------------------------------------------------------- size

    private static Atom ParseSize(string value)
    {
        var atom = new Atom { Kind = Kind.Size };
        const long Kb = 1024, Mb = Kb * 1024;

        switch (value.ToLowerInvariant())
        {
            case "empty": atom.Min = 0; atom.Max = 0; return atom;
            case "tiny": atom.Min = 0; atom.Max = 10 * Kb; return atom;
            case "small": atom.Min = 10 * Kb + 1; atom.Max = 100 * Kb; return atom;
            case "medium": atom.Min = 100 * Kb + 1; atom.Max = Mb; return atom;
            case "large": atom.Min = Mb + 1; atom.Max = 16 * Mb; return atom;
            case "huge": atom.Min = 16 * Mb + 1; atom.Max = 128 * Mb; return atom;
            case "gigantic": atom.Min = 128 * Mb + 1; return atom;
        }

        if (!ApplyComparison<long>(atom, value, TryParseSize, (v, _) => (v, v))) atom.Kind = Kind.Nothing;
        return atom;
    }

    private static bool TryParseSize(string text, out long bytes)
    {
        bytes = 0;
        string t = text.Trim().ToLowerInvariant();
        long unit = 1;
        foreach (var (suffix, factor) in new (string, long)[]
                 { ("tb", 1L << 40), ("gb", 1L << 30), ("mb", 1L << 20), ("kb", 1L << 10), ("b", 1) })
        {
            if (!t.EndsWith(suffix, StringComparison.Ordinal)) continue;
            unit = factor;
            t = t[..^suffix.Length];
            break;
        }

        if (!double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) || number < 0)
            return false;

        bytes = (long)Math.Round(number * unit);
        return true;
    }

    // ---------------------------------------------------------------- dates

    private static Atom ParseDate(string value, DateTime now)
    {
        var atom = new Atom { Kind = Kind.Modified };
        bool ok = ApplyComparison<(DateTime Start, DateTime End)>(atom, value,
            (string text, out (DateTime Start, DateTime End) period) => TryParsePeriod(text, now, out period),
            (period, _) => (ToUtcTicks(period.Start), ToUtcTicks(period.End) - 1));

        if (!ok) atom.Kind = Kind.Nothing;
        return atom;
    }

    private static long ToUtcTicks(DateTime local) =>
        DateTime.SpecifyKind(local, DateTimeKind.Local).ToUniversalTime().Ticks;

    /// <summary>A named or written period, as [start, end) in local time.</summary>
    private static bool TryParsePeriod(string text, DateTime now, out (DateTime Start, DateTime End) period)
    {
        var today = now.Date;
        var firstDay = CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek;
        var weekStart = today.AddDays(-(((int)today.DayOfWeek - (int)firstDay + 7) % 7));
        var monthStart = new DateTime(today.Year, today.Month, 1);
        var yearStart = new DateTime(today.Year, 1, 1);

        switch (text.Trim().ToLowerInvariant())
        {
            case "today": period = (today, today.AddDays(1)); return true;
            case "yesterday": period = (today.AddDays(-1), today); return true;
            case "thisweek": period = (weekStart, weekStart.AddDays(7)); return true;
            case "lastweek": period = (weekStart.AddDays(-7), weekStart); return true;
            case "thismonth": period = (monthStart, monthStart.AddMonths(1)); return true;
            case "lastmonth": period = (monthStart.AddMonths(-1), monthStart); return true;
            case "thisyear": period = (yearStart, yearStart.AddYears(1)); return true;
            case "lastyear": period = (yearStart.AddYears(-1), yearStart); return true;
        }

        string[] parts = text.Trim().Split('-', '/', '.');
        period = default;
        try
        {
            if (parts.Length == 1 && int.TryParse(parts[0], out int y) && y is > 1600 and < 10000)
            {
                var start = new DateTime(y, 1, 1);
                period = (start, start.AddYears(1));
                return true;
            }

            if (parts.Length == 2 && int.TryParse(parts[0], out y) && int.TryParse(parts[1], out int m))
            {
                var start = new DateTime(y, m, 1);
                period = (start, start.AddMonths(1));
                return true;
            }

            if (parts.Length == 3 && int.TryParse(parts[0], out y) && int.TryParse(parts[1], out m)
                && int.TryParse(parts[2], out int d))
            {
                var start = new DateTime(y, m, d);
                period = (start, start.AddDays(1));
                return true;
            }
        }
        catch (ArgumentOutOfRangeException)
        {
            // 2026-13: not a date.
        }

        return false;
    }

    // ---------------------------------------------------------------- comparisons

    private delegate bool TryParse<T>(string text, out T value);

    /// <summary>
    /// Fills <see cref="Atom.Min"/>/<see cref="Atom.Max"/> (inclusive) from
    /// <c>&gt;x &gt;=x &lt;x &lt;=x =x x a..b</c>. <paramref name="bounds"/> turns one parsed
    /// value into its own inclusive [low, high]: a size is one number, a date a whole period.
    /// </summary>
    private static bool ApplyComparison<T>(
        Atom atom, string value, TryParse<T> parse, Func<T, bool, (long Low, long High)> bounds)
    {
        string v = value.Trim();

        int dots = v.IndexOf("..", StringComparison.Ordinal);
        if (dots >= 0)
        {
            if (!parse(v[..dots], out T from) || !parse(v[(dots + 2)..], out T to)) return false;
            atom.Min = bounds(from, false).Low;
            atom.Max = bounds(to, true).High;
            return true;
        }

        string op = v.StartsWith(">=") || v.StartsWith("<=") ? v[..2]
                  : v.StartsWith('>') || v.StartsWith('<') || v.StartsWith('=') ? v[..1]
                  : string.Empty;

        if (!parse(v[op.Length..], out T parsed)) return false;
        var (low, high) = bounds(parsed, false);

        switch (op)
        {
            case ">": atom.Min = high == long.MaxValue ? high : high + 1; break;
            case ">=": atom.Min = low; break;
            case "<": atom.Max = low == long.MinValue ? low : low - 1; break;
            case "<=": atom.Max = high; break;
            default: atom.Min = low; atom.Max = high; break;
        }

        return true;
    }

    // ---------------------------------------------------------------- matching

    [ThreadStatic] private static char[]? _pathBuffer;

    /// <summary>
    /// Whether a row matches. <paramref name="parent"/> and <paramref name="paths"/> are
    /// only consulted when the query reads paths.
    /// </summary>
    public bool Matches(
        ReadOnlySpan<char> name, bool isDirectory, long size, long modifiedUtcTicks,
        int parent, IPathSource? paths)
    {
        foreach (var clause in _clauses)
        {
            bool any = false;
            foreach (var atom in clause)
            {
                if (MatchesAtom(atom, name, isDirectory, size, modifiedUtcTicks, parent, paths) != atom.Negate)
                {
                    any = true;
                    break;
                }
            }

            if (!any) return false;
        }

        return true;
    }

    private static bool MatchesAtom(
        Atom atom, ReadOnlySpan<char> name, bool isDirectory, long size, long modified,
        int parent, IPathSource? paths)
    {
        switch (atom.Kind)
        {
            case Kind.Name:
                return MatchesText(atom, name, parent, paths);

            case Kind.Path:
                return paths is not null && MatchesSpan(atom, FullPath(name, parent, paths));

            case Kind.Files:
                return !isDirectory && (atom.Text is null || MatchesText(atom, name, parent, paths));

            case Kind.Folders:
                return isDirectory && (atom.Text is null || MatchesText(atom, name, parent, paths));

            case Kind.Ext:
                if (isDirectory || atom.Extensions is not { Length: > 0 } extensions) return false;
                int dot = name.LastIndexOf('.');
                if (dot <= 0) return extensions.Contains(string.Empty);
                var ext = name[(dot + 1)..];
                foreach (string wanted in extensions)
                {
                    if (ext.Equals(wanted, StringComparison.OrdinalIgnoreCase)) return true;
                }

                return false;

            case Kind.Size:
                return !isDirectory && size >= atom.Min && size <= atom.Max;

            case Kind.Modified:
                return modified > 0 && modified >= atom.Min && modified <= atom.Max;

            case Kind.Parent:
                return paths is not null && atom.Text is not null
                       && string.Equals(paths.DirectoryOf(parent), atom.Text, StringComparison.OrdinalIgnoreCase);

            default:
                return false;
        }
    }

    private static bool MatchesText(Atom atom, ReadOnlySpan<char> name, int parent, IPathSource? paths) =>
        atom.TextIsPath
            ? paths is not null && MatchesSpan(atom, FullPath(name, parent, paths))
            : MatchesSpan(atom, name);

    private static bool MatchesSpan(Atom atom, ReadOnlySpan<char> text) =>
        atom.Wildcard
            ? FileSystemName.MatchesSimpleExpression(atom.Text, text, ignoreCase: true)
            : text.Contains(atom.Text, StringComparison.OrdinalIgnoreCase);

    /// <summary>The row's full path, built in a per-thread buffer rather than a new string.</summary>
    private static ReadOnlySpan<char> FullPath(ReadOnlySpan<char> name, int parent, IPathSource paths)
    {
        string folder = paths.DirectoryOf(parent);
        bool separator = folder.Length > 0 && folder[^1] != '\\';
        int length = folder.Length + (separator ? 1 : 0) + name.Length;

        var buffer = _pathBuffer;
        if (buffer is null || buffer.Length < length) _pathBuffer = buffer = new char[Math.Max(length, 512)];

        folder.CopyTo(buffer);
        int at = folder.Length;
        if (separator) buffer[at++] = '\\';
        name.CopyTo(buffer.AsSpan(at));
        return buffer.AsSpan(0, length);
    }
}
