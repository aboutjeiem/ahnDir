using System.Runtime.InteropServices;
using Explorer.Core.Util;
using Explorer.Shell.Interop;

namespace Explorer.Shell;

/// <summary>One item inside an archive: a file, or a folder with the items under it.</summary>
/// <remarks>
/// Immutable and built once per listing, so it can be bound straight into a tree without
/// change notification. <see cref="ParsingPath"/> -- "C:\pack.zip\docs\readme.txt" -- is
/// the shell's own name for the item and the thing to hand back to the shell to copy it
/// out; it is not a path any file API can open.
/// </remarks>
public sealed class ArchiveEntry
{
    public ArchiveEntry(
        string name, string parsingPath, bool isDirectory, long size, DateTime? modified,
        IReadOnlyList<ArchiveEntry> children)
    {
        Name = name;
        ParsingPath = parsingPath;
        IsDirectory = isDirectory;
        Size = size;
        Modified = modified;
        Children = children;
    }

    public string Name { get; }

    /// <summary>The shell's path for this item, archive included.</summary>
    public string ParsingPath { get; }

    public bool IsDirectory { get; }

    /// <summary>Size unpacked, in bytes. 0 for a folder.</summary>
    public long Size { get; }

    /// <summary>When the item was last written, in local time, or null if the archive says nothing.</summary>
    public DateTime? Modified { get; }

    public IReadOnlyList<ArchiveEntry> Children { get; }
}

/// <summary>What is inside one archive.</summary>
public sealed class ArchiveListing
{
    public ArchiveListing(
        IReadOnlyList<ArchiveEntry> roots, int files, int folders, long totalSize, bool truncated)
    {
        Roots = roots;
        Files = files;
        Folders = folders;
        TotalSize = totalSize;
        Truncated = truncated;
    }

    /// <summary>The items at the top of the archive.</summary>
    public IReadOnlyList<ArchiveEntry> Roots { get; }

    /// <summary>Files found, at every level.</summary>
    public int Files { get; }

    /// <summary>Folders found, at every level.</summary>
    public int Folders { get; }

    /// <summary>What the files add up to unpacked, in bytes.</summary>
    public long TotalSize { get; }

    /// <summary>
    /// True when the walk stopped at its limit, so what is here is the first part of a
    /// larger archive. The counts are of what was read, not of the archive.
    /// </summary>
    public bool Truncated { get; }

    public bool IsEmpty => Roots.Count == 0;
}

/// <summary>
/// Reads what is inside an archive, through the shell.
/// </summary>
/// <remarks>
/// <para>
/// Windows treats an archive as a folder that happens to be a file: zip and cab have
/// worked that way since Windows XP, and 7z, rar, tar and the gz/bz2/xz families since
/// Windows 11 23H2, all through the same shell interfaces as any other folder. Going
/// through those interfaces is what lets this file be short and still cover every format
/// the machine can open, including whatever a third-party extension registers; a
/// hand-rolled reader would be a zip parser and nothing else.
/// </para>
/// <para>
/// Nothing is unpacked to read a listing -- the names, sizes and dates come from the
/// archive's own table of contents. Extraction is a plain shell copy out of the archive
/// (see <see cref="ArchiveEntry.ParsingPath"/>), which is the same code path as any other
/// copy, progress dialog and undo record included.
/// </para>
/// <para>
/// Every call runs on an STA thread: the namespace extensions that implement archives are
/// apartment-threaded, and calling one from a pool thread would marshal every single
/// property read through a host apartment.
/// </para>
/// </remarks>
public static class ArchiveBrowser
{
    /// <summary>
    /// The most items one listing reads. A preview is read at once, before the window can
    /// show anything, so it must be bounded: an archive of a hundred thousand files is a
    /// perfectly ordinary thing to be handed and nobody reads past the first screen of it.
    /// </summary>
    public const int DefaultLimit = 2000;

    /// <summary>How deep the walk goes. Past this a folder is listed but not opened.</summary>
    public const int MaxDepth = 16;

    private const int SOk = 0;

    /// <summary>
    /// Whether the shell can walk into this file, which is what makes it an archive.
    /// </summary>
    /// <remarks>
    /// No list of extensions anywhere: see <see cref="ShellAttributes.Stream"/> for why
    /// the attributes are the better question. A folder and a plain file both answer false.
    /// </remarks>
    public static bool IsArchive(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;

        var item = ShellItemFactory.TryCreate(path);
        if (item is null) return false;

        try
        {
            const uint mask = ShellAttributes.Folder | ShellAttributes.Stream;
            if (item.GetAttributes(mask, out uint attributes) is not (SOk or 1)) return false;
            return (attributes & mask) == mask;
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            ShellItemFactory.Release(item);
        }
    }

    /// <summary>
    /// Reads <paramref name="path"/> on an STA thread of its own and returns what is
    /// inside, or null when the shell cannot walk into it.
    /// </summary>
    public static Task<ArchiveListing?> ReadAsync(
        string path, int limit = DefaultLimit, int maxDepth = MaxDepth)
    {
        var completion = new TaskCompletionSource<ArchiveListing?>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var thread = new Thread(() =>
        {
            try
            {
                completion.SetResult(Read(path, limit, maxDepth));
            }
            catch (Exception)
            {
                completion.SetResult(null);
            }
        })
        {
            Name = "ArchiveListing",
            IsBackground = true,
        };

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    /// <summary>
    /// Reads an archive's contents. Must be called on an STA thread; prefer
    /// <see cref="ReadAsync"/>, which arranges that.
    /// </summary>
    public static ArchiveListing? Read(string path, int limit = DefaultLimit, int maxDepth = MaxDepth)
    {
        ShellItemFactory.EnsureComInitializedSta();

        var item = ShellItemFactory.TryCreate(path);
        if (item is null) return null;

        try
        {
            var state = new WalkState
            {
                Remaining = Math.Max(1, limit),
                MaxDepth = Math.Clamp(maxDepth, 0, MaxDepth),
            };

            var roots = ReadChildren(item, 0, state);
            if (roots is null) return null;

            return new ArchiveListing(roots, state.Files, state.Folders, state.TotalSize, state.Truncated);
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            ShellItemFactory.Release(item);
        }
    }

    /// <summary>Running totals and the budget, shared by the whole walk.</summary>
    private sealed class WalkState
    {
        public int Remaining;
        public int MaxDepth;
        public int Files;
        public int Folders;
        public long TotalSize;
        public bool Truncated;
    }

    /// <summary>
    /// The children of one container, sorted folders first then by name, or null when the
    /// shell refuses to enumerate it -- which is the answer for an ordinary file.
    /// </summary>
    private static List<ArchiveEntry>? ReadChildren(IShellItem container, int depth, WalkState state)
    {
        int hr = container.BindToHandler(
            IntPtr.Zero, in ShellAttributes.BhidEnumItems, in ShellAttributes.IidEnumShellItems,
            out IntPtr enumerator);

        if (hr != SOk || enumerator == IntPtr.Zero) return null;

        IEnumShellItems items;
        try
        {
            items = (IEnumShellItems)Marshal.GetObjectForIUnknown(enumerator);
        }
        finally
        {
            // GetObjectForIUnknown took its own reference; this one was ours.
            Marshal.Release(enumerator);
        }

        var children = new List<ArchiveEntry>();
        try
        {
            while (items.Next(1, out IntPtr pointer, out uint fetched) == SOk && fetched == 1 && pointer != IntPtr.Zero)
            {
                if (state.Remaining <= 0)
                {
                    state.Truncated = true;
                    Marshal.Release(pointer);
                    break;
                }

                object child = Marshal.GetObjectForIUnknown(pointer);
                Marshal.Release(pointer);

                try
                {
                    if (child is not IShellItem shellItem) continue;

                    var entry = ReadEntry(shellItem, depth, state);
                    if (entry is not null) children.Add(entry);
                }
                finally
                {
                    ShellItemFactory.Release(child);
                }
            }
        }
        finally
        {
            ShellItemFactory.Release(items);
        }

        children.Sort(CompareEntries);
        return children;
    }

    /// <summary>One item, and everything under it when it is a folder.</summary>
    private static ArchiveEntry? ReadEntry(IShellItem item, int depth, WalkState state)
    {
        string? name = DisplayName(item, Sigdn.ParentRelativeParsing);
        if (string.IsNullOrEmpty(name)) return null;

        string parsing = DisplayName(item, Sigdn.DesktopAbsoluteParsing) ?? string.Empty;

        item.GetAttributes(ShellAttributes.Folder, out uint attributes);
        bool isDirectory = (attributes & ShellAttributes.Folder) != 0;

        long size = 0;
        DateTime? modified = null;
        if (item is IShellItem2 item2)
        {
            if (!isDirectory && item2.GetUInt64(in ShellAttributes.Size, out ulong bytes) == SOk)
                size = (long)Math.Min(bytes, long.MaxValue);

            if (item2.GetFileTime(in ShellAttributes.DateModified, out long fileTime) == SOk && fileTime > 0)
            {
                try { modified = DateTime.FromFileTimeUtc(fileTime).ToLocalTime(); }
                catch (ArgumentOutOfRangeException) { modified = null; }
            }
        }

        state.Remaining--;
        if (isDirectory) state.Folders++;
        else
        {
            state.Files++;
            state.TotalSize += size;
        }

        // A folder below the depth limit is still listed; it is simply not opened, which
        // keeps a maliciously deep archive from recursing until the stack runs out.
        IReadOnlyList<ArchiveEntry> children = isDirectory && depth < state.MaxDepth
            ? ReadChildren(item, depth + 1, state) ?? []
            : [];

        return new ArchiveEntry(name, parsing, isDirectory, size, modified, children);
    }

    private static int CompareEntries(ArchiveEntry left, ArchiveEntry right)
    {
        if (left.IsDirectory != right.IsDirectory) return left.IsDirectory ? -1 : 1;
        return NaturalComparer.Instance.Compare(left.Name, right.Name);
    }

    private static string? DisplayName(IShellItem item, Sigdn kind)
    {
        IntPtr buffer = IntPtr.Zero;
        try
        {
            if (item.GetDisplayName(kind, out buffer) != SOk) return null;
            return buffer == IntPtr.Zero ? null : Marshal.PtrToStringUni(buffer);
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            if (buffer != IntPtr.Zero) Marshal.FreeCoTaskMem(buffer);
        }
    }
}
