namespace Explorer.Core.Model;

/// <summary>Result of enumerating one directory, one level deep.</summary>
public sealed class DirectoryListing
{
    public static readonly DirectoryListing Empty =
        new(string.Empty, Array.Empty<FsEntry>(), 0, 0, 0, TimeSpan.Zero, null);

    public DirectoryListing(
        string path,
        IReadOnlyList<FsEntry> entries,
        int folderCount,
        int fileCount,
        long totalSize,
        TimeSpan elapsed,
        string? error,
        int errorCode = 0)
    {
        Path = path;
        Entries = entries;
        FolderCount = folderCount;
        FileCount = fileCount;
        TotalSize = totalSize;
        Elapsed = elapsed;
        Error = error;
        ErrorCode = errorCode;
    }

    public string Path { get; }
    public IReadOnlyList<FsEntry> Entries { get; }
    public int FolderCount { get; }
    public int FileCount { get; }

    /// <summary>Sum of file sizes at this level only -- no recursion into subfolders.</summary>
    public long TotalSize { get; }

    /// <summary>
    /// How long the scan took. Surfaced in the status bar on purpose: a visible number
    /// is the cheapest way to notice a performance regression during development.
    /// </summary>
    public TimeSpan Elapsed { get; }

    /// <summary>Non-null when the directory could not be read (missing, denied, offline).</summary>
    public string? Error { get; }

    /// <summary>
    /// The Win32 error behind <see cref="Error"/>, or 0. What tells "wrong password" from
    /// "no such folder", which the panel needs to offer a connect.
    /// </summary>
    public int ErrorCode { get; }

    public bool HasError => Error is not null;
    public int Count => Entries.Count;
}
