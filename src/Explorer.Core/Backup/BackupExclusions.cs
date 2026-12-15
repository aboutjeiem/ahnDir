using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Explorer.Core.Backup;

/// <summary>
/// What a backup leaves out: extensions, file names and folder names, per profile.
/// </summary>
/// <remarks>
/// <para>
/// Three lists rather than one, because that is how the question is actually asked --
/// "not the .tmp files, not Thumbs.db, not node_modules" -- and because a folder is not
/// skipped the way a file is: an excluded folder is pruned, so nothing underneath it is
/// even read. A rule is matched against the name alone, never the whole path, so one
/// profile's rules mean the same thing wherever the source folder is moved to.
/// </para>
/// <para>
/// File and folder names take <c>*</c> and <c>?</c>; extensions are plain words, with or
/// without the dot, since <c>*.tmp</c>, <c>.tmp</c> and <c>tmp</c> are all the same wish.
/// Everything is compared case-insensitively: this is Windows.
/// </para>
/// </remarks>
public sealed class BackupExclusions
{
    /// <summary>Nothing is excluded. The default for a profile that was never told any.</summary>
    public static readonly BackupExclusions None = new(null, null, null);

    public BackupExclusions(
        IEnumerable<string>? extensions,
        IEnumerable<string>? fileNames,
        IEnumerable<string>? folderNames)
    {
        Extensions = Clean(extensions, NormalizeExtension);
        FileNames = Clean(fileNames, p => p);
        FolderNames = Clean(folderNames, p => p);
        IsEmpty = Extensions.Count == 0 && FileNames.Count == 0 && FolderNames.Count == 0;
    }

    /// <summary>Without the leading dot, as <see cref="Path.GetExtension"/> is compared.</summary>
    public IReadOnlyList<string> Extensions { get; }

    public IReadOnlyList<string> FileNames { get; }

    public IReadOnlyList<string> FolderNames { get; }

    public bool IsEmpty { get; }

    /// <summary>Whether a file of this name is left out.</summary>
    public bool ExcludesFile(string name)
    {
        if (IsEmpty) return false;

        string extension = Path.GetExtension(name);
        if (extension.Length > 1)
        {
            foreach (string candidate in Extensions)
            {
                if (string.Equals(extension[1..], candidate, StringComparison.OrdinalIgnoreCase)) return true;
            }
        }

        foreach (string pattern in FileNames)
        {
            if (Matches(name, pattern)) return true;
        }

        return false;
    }

    /// <summary>Whether a folder of this name, and everything under it, is left out.</summary>
    public bool ExcludesFolder(string name)
    {
        foreach (string pattern in FolderNames)
        {
            if (Matches(name, pattern)) return true;
        }

        return false;
    }

    /// <summary>
    /// Reads one line as the user typed it. Commas, semicolons, spaces and newlines all
    /// separate, because all four are what people reach for and none of them can appear
    /// in a Windows file name anyway -- except the space, which is the one real cost:
    /// a rule cannot contain one. "Program Files" as a folder rule is "Program*".
    /// </summary>
    public static List<string> Parse(string? text) =>
        string.IsNullOrWhiteSpace(text)
            ? []
            : text.Split([',', ';', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries
                                                            | StringSplitOptions.TrimEntries)
                  .ToList();

    /// <summary>The same list back in a text box, as one line.</summary>
    public static string Join(IEnumerable<string>? values) =>
        values is null ? string.Empty : string.Join(", ", values);

    /// <summary>A Windows-style wildcard match: <c>*</c> any run, <c>?</c> one character.</summary>
    /// <remarks>
    /// Written out rather than handed to a regular expression: this runs once per entry
    /// of a scan that can walk hundreds of thousands of them, and the two-pointer form
    /// allocates nothing. The remembered star is what makes backtracking linear.
    /// </remarks>
    public static bool Matches(string name, string pattern)
    {
        int n = 0, p = 0, star = -1, mark = 0;

        while (n < name.Length)
        {
            if (p < pattern.Length && (pattern[p] == '?' || Same(name[n], pattern[p])))
            {
                n++;
                p++;
            }
            else if (p < pattern.Length && pattern[p] == '*')
            {
                star = p++;
                mark = n;
            }
            else if (star >= 0)
            {
                p = star + 1;
                n = ++mark;
            }
            else
            {
                return false;
            }
        }

        while (p < pattern.Length && pattern[p] == '*') p++;
        return p == pattern.Length;
    }

    private static bool Same(char a, char b) =>
        a == b || char.ToUpperInvariant(a) == char.ToUpperInvariant(b);

    private static string NormalizeExtension(string value) =>
        value.TrimStart('*').TrimStart('.');

    private static IReadOnlyList<string> Clean(IEnumerable<string>? values, Func<string, string> normalize)
    {
        if (values is null) return [];

        var cleaned = new List<string>();
        foreach (string value in values)
        {
            string one = normalize(value.Trim());
            if (one.Length > 0) cleaned.Add(one);
        }

        return cleaned;
    }
}
