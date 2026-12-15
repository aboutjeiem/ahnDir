using System.Diagnostics;
using System.IO.Enumeration;
using Explorer.Core.Model;

namespace Explorer.Core.FileSystem;

/// <summary>
/// Fast, allocation-conscious single-level directory enumeration.
/// </summary>
/// <remarks>
/// <para>
/// We go through <see cref="FileSystemEnumerable{TResult}"/> rather than
/// <c>Directory.GetFiles</c> or <c>DirectoryInfo.EnumerateFileSystemInfos</c> on purpose.
/// Under the hood this is exactly the <c>FindFirstFileEx</c> loop we want -- the BCL passes
/// <c>FIND_FIRST_EX_LARGE_FETCH</c> and reads the directory in large batches -- and the
/// transform callback hands us the raw <c>WIN32_FIND_DATA</c> fields directly. Name, size,
/// attributes and the timestamps all arrive in the same syscall batch.
/// </para>
/// <para>
/// The convenience APIs look equivalent but materialize a <c>FileInfo</c> per row, and a
/// property read on a stale <c>FileInfo</c> can trigger another stat call. On a network
/// share or a cloud-synced folder that turns one round trip into thousands. This is the
/// single biggest reason file managers feel sluggish, so this class stays boring,
/// dependency-free and free of surprises.
/// </para>
/// </remarks>
public static class DirectoryScanner
{
    /// <summary>
    /// Enumerates <paramref name="path"/> one level deep. Blocking by design -- callers use
    /// <see cref="ScanAsync"/> so this never runs on the UI thread.
    /// </summary>
    public static DirectoryListing Scan(string path, ScanOptions options, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();

        if (string.IsNullOrWhiteSpace(path))
            return new DirectoryListing(path ?? string.Empty, Array.Empty<FsEntry>(), 0, 0, 0, sw.Elapsed, "No path.");

        // \\server is not a folder to the file system ("the specified path is invalid"),
        // but it is one to the user: its shares are the rows.
        if (NetworkPaths.IsServerRoot(path))
            return NetworkPaths.ListShares(path, options.ShowHidden);

        // Attributes we refuse to even materialize. Filtering at the enumerator level is
        // far cheaper than building the row and discarding it afterwards.
        var skip = FileAttributes.None;
        if (!options.ShowHidden) skip |= FileAttributes.Hidden;
        if (!options.ShowSystem) skip |= FileAttributes.System;

        var enumerationOptions = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = true,
            AttributesToSkip = skip,
            MatchType = MatchType.Win32,
            // 0 lets the runtime use its default large-fetch buffer. Raising it helps on
            // very large directories but costs memory per open enumeration.
            BufferSize = 0,
        };

        // One shared directory string referenced by every entry in this listing.
        string parent = path;

        var entries = new List<FsEntry>(options.ExpectedCapacity);
        int folders = 0, files = 0;
        long totalSize = 0;
        string? error = null;
        int errorCode = 0;

        try
        {
            var enumerable = new FileSystemEnumerable<FsEntry>(
                path,
                (ref FileSystemEntry e) =>
                {
                    bool isDir = e.IsDirectory;
                    return new FsEntry(
                        e.FileName.ToString(),
                        parent,
                        isDir,
                        isDir ? 0L : e.Length,
                        e.LastWriteTimeUtc.UtcDateTime,
                        e.CreationTimeUtc.UtcDateTime,
                        e.Attributes);
                },
                enumerationOptions);

            foreach (var entry in enumerable)
            {
                // Cancelling mid-scan matters when the user holds a navigation key down
                // or clicks quickly through a deep tree.
                ct.ThrowIfCancellationRequested();

                if (entry.IsDirectory)
                {
                    folders++;
                }
                else
                {
                    files++;
                    totalSize += entry.Size;
                }

                entries.Add(entry);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            error = Describe(ex);
            errorCode = Win32Code(ex);
        }

        sw.Stop();
        return new DirectoryListing(path, entries, folders, files, totalSize, sw.Elapsed, error, errorCode);
    }

    /// <summary>The Win32 error inside an exception from the enumerator, or 0.</summary>
    private static int Win32Code(Exception ex)
    {
        if (ex is UnauthorizedAccessException) return 5;

        // FACILITY_WIN32 HRESULTs carry the Win32 code in the low word.
        uint hr = unchecked((uint)ex.HResult);
        return (hr & 0xFFFF0000u) == 0x80070000u ? (int)(hr & 0xFFFF) : 0;
    }

    /// <summary>Runs <see cref="Scan"/> on the thread pool.</summary>
    public static Task<DirectoryListing> ScanAsync(string path, ScanOptions options, CancellationToken ct = default)
        => Task.Run(() => Scan(path, options, ct), ct);

    private static string Describe(Exception ex) => ex switch
    {
        UnauthorizedAccessException => "Access denied.",
        DirectoryNotFoundException => "Folder not found.",
        IOException io => io.Message,
        _ => ex.Message,
    };
}

/// <summary>Per-panel scan settings.</summary>
public sealed record ScanOptions
{
    public static readonly ScanOptions Default = new();

    public bool ShowHidden { get; init; }
    public bool ShowSystem { get; init; }

    /// <summary>
    /// Pre-sizes the result list. Panels feed back the previous listing size, so a repeat
    /// visit to a large folder skips the List growth and copy chain.
    /// </summary>
    public int ExpectedCapacity { get; init; } = 256;
}
