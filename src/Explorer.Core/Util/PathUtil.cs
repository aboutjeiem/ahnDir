using Explorer.Core.FileSystem;

namespace Explorer.Core.Util;

/// <summary>Path helpers used by navigation and the breadcrumb bar.</summary>
public static class PathUtil
{
    /// <summary>
    /// Normalizes user input into a path we can hand to the scanner: trims quotes and
    /// whitespace, expands environment variables, and makes sure a bare drive letter
    /// becomes a rooted path.
    /// </summary>
    public static string Normalize(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return string.Empty;

        string s = input.Trim().Trim('"');
        if (s.Length == 0) return string.Empty;

        if (s.Contains('%'))
            s = Environment.ExpandEnvironmentVariables(s);

        // "C:" means the drive root here, not the per-drive current directory.
        if (s.Length == 2 && char.IsLetter(s[0]) && s[1] == ':')
            return s + Path.DirectorySeparatorChar;

        try
        {
            // Collapses "." and ".." and normalizes separators.
            string full = Path.GetFullPath(s);

            // "\\server\" and "\\server" are the same server; one spelling, so history
            // and the breadcrumbs compare it equal to itself.
            return NetworkPaths.IsServerRoot(full) ? full.TrimEnd('\\', '/') : full;
        }
        catch (Exception)
        {
            return s;
        }
    }

    /// <summary>
    /// Parent directory, or null when already at a drive root or a server. A UNC share
    /// root's parent is its server, whose listing is the server's shares.
    /// </summary>
    public static string? GetParent(string path)
    {
        if (string.IsNullOrEmpty(path)) return null;

        string trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        // A bare "D:" is not the drive root to Windows but the current directory on D:,
        // so Directory.GetParent("D:") walks up from wherever the process cwd is. On the
        // drive the app was started from that never terminates. Drive roots have no parent.
        if (IsBareDrive(trimmed)) return null;

        // Windows calls \\server\share a root and \\server nothing at all; to the user
        // the share sits inside the server, the way File Explorer's breadcrumbs put it.
        if (NetworkPaths.IsServerRoot(trimmed)) return null;
        if (NetworkPaths.IsUnc(trimmed) &&
            string.Equals(NetworkPaths.ShareOf(trimmed), trimmed, StringComparison.OrdinalIgnoreCase))
            return NetworkPaths.ServerOf(trimmed);

        try
        {
            var parent = Directory.GetParent(trimmed);
            return parent?.FullName;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Display name for a path segment: drive roots keep their colon form.</summary>
    public static string DisplayName(string path)
    {
        if (string.IsNullOrEmpty(path)) return string.Empty;

        string trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (trimmed.Length == 2 && trimmed[1] == ':') return trimmed;

        // A server keeps its slashes, so it reads as a server and not a folder; a share
        // root is its share name, which Path.GetFileName calls empty.
        if (NetworkPaths.IsServerRoot(trimmed)) return trimmed;
        if (NetworkPaths.ShareOf(trimmed) is { } share &&
            string.Equals(share, trimmed, StringComparison.OrdinalIgnoreCase))
            return trimmed[(trimmed.LastIndexOfAny(['\\', '/']) + 1)..];

        string name = Path.GetFileName(trimmed);
        return string.IsNullOrEmpty(name) ? trimmed : name;
    }

    /// <summary>
    /// Splits a path into breadcrumb segments, root first. Each item is the display label
    /// plus the full path to navigate to when it is clicked.
    /// </summary>
    public static List<(string Label, string Path)> Breadcrumbs(string path)
    {
        var result = new List<(string, string)>();
        if (string.IsNullOrWhiteSpace(path)) return result;

        string? current = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        // Walk up to the root, then reverse -- cheaper and simpler than string scanning,
        // and it handles UNC roots correctly.
        while (!string.IsNullOrEmpty(current))
        {
            // The root crumb navigates to "D:\", never to the drive-relative "D:".
            string target = IsBareDrive(current) ? current + Path.DirectorySeparatorChar : current;
            result.Add((DisplayName(current), target));
            string? parent = GetParent(current);
            if (parent is null || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase)) break;
            current = parent.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        result.Reverse();
        return result;
    }

    private static bool IsBareDrive(string path)
        => path.Length == 2 && char.IsLetter(path[0]) && path[1] == ':';

    /// <summary>
    /// True when <paramref name="sourcePath"/>'s immediate parent directory is
    /// <paramref name="destinationFolder"/> (case-insensitive, trailing-separator tolerant).
    /// </summary>
    public static bool IsInDirectory(string sourcePath, string? destinationFolder)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || string.IsNullOrWhiteSpace(destinationFolder))
            return false;

        string? parent = Path.GetDirectoryName(NormalizeDirectoryKey(sourcePath));
        if (string.IsNullOrEmpty(parent)) return false;

        return string.Equals(
            NormalizeDirectoryKey(parent),
            NormalizeDirectoryKey(destinationFolder),
            StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeDirectoryKey(string path)
        => Path.TrimEndingDirectorySeparator(
            path.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar));

    public static bool IsDirectory(string path)
    {
        try
        {
            return Directory.Exists(path);
        }
        catch (Exception)
        {
            return false;
        }
    }
}
