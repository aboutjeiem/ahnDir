using System.Collections.Concurrent;
using System.IO.Enumeration;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Explorer.Core.Search;

/// <summary>Which column the results are ordered by.</summary>
public enum IndexSortKey { Name, Folder, Size, Modified }

/// <summary>One result row.</summary>
public sealed record IndexHit(
    string Name, string Directory, bool IsDirectory, long Size, DateTime ModifiedUtc, FileAttributes Attributes);

/// <summary>The first rows of a search, and how many matched in all.</summary>
public sealed record IndexSearchResult(int Total, IReadOnlyList<IndexHit> Items);

/// <summary>
/// The names of every file and folder under a set of roots (the fixed drives), held in
/// memory so a search is a scan of RAM rather than of the disk.
/// </summary>
/// <remarks>
/// <para>
/// <b>Layout.</b> A node per file or folder, stored as parallel arrays rather than
/// objects, and every name in one shared character pool. On the machine this was written
/// on that is 1.3 million nodes in about 100 MB: 33 million characters of names plus 34
/// bytes per node. As objects with a string each it would be half as much again, and a
/// scan would chase a pointer per row instead of reading memory in order.
/// </para>
/// <para>
/// <b>Building.</b> Each folder is read once with <c>FindFirstFileEx</c> (through
/// <see cref="FileSystemEnumerable{TResult}"/>) and its rows are added under the write
/// lock, one folder at a time, so a search running during the first build already sees
/// everything read so far. Reparse points are recorded but never followed, which keeps
/// junctions (the AppData ones loop) from being walked twice or forever.
/// </para>
/// <para>
/// <b>Keeping current.</b> <see cref="Rescan"/> re-reads one folder and reconciles its
/// direct children: gone ones are marked deleted, new ones are added (a new folder is
/// walked whole), the rest get their size and date refreshed. A deleted folder's
/// descendants are not visited; a search drops any match with a deleted ancestor, which
/// costs a few hops per <em>match</em> instead of a walk per deletion. The dead rows stay
/// until <see cref="Save"/> compacts them away.
/// </para>
/// <para>
/// Parents always precede their children in the arrays (a folder is added before what it
/// holds, both while building and when a rescan adds a subtree), which is what lets
/// compaction and loading run in one forward pass.
/// </para>
/// </remarks>
public sealed class FileIndex
{
    [Flags]
    private enum NodeFlags : byte
    {
        Directory = 1,
        Hidden = 2,
        System = 4,
        Deleted = 8,
        Root = 16,
        ReparsePoint = 32,
    }

    private const string Magic = "AHNIDX";
    private const int FormatVersion = 1;

    private readonly ReaderWriterLockSlim _lock = new(LockRecursionPolicy.NoRecursion);
    private readonly List<(string Path, int Node)> _roots = [];

    private char[] _chars;
    private int _charCount;

    private int[] _nameStart;
    private byte[] _nameLength;
    private int[] _parent;
    private byte[] _flags;
    private long[] _size;
    private long[] _modified;
    private int[] _firstChild;
    private int[] _nextSibling;

    private int _count;
    private int _deleted;

    public FileIndex(int capacity = 4096)
    {
        capacity = Math.Max(capacity, 16);
        _chars = new char[capacity * 16];
        _nameStart = new int[capacity];
        _nameLength = new byte[capacity];
        _parent = new int[capacity];
        _flags = new byte[capacity];
        _size = new long[capacity];
        _modified = new long[capacity];
        _firstChild = new int[capacity];
        _nextSibling = new int[capacity];
    }

    /// <summary>Rows in the index, the deleted ones not counted.</summary>
    public int Count => Math.Max(0, _count - _deleted);

    /// <summary>The folders this index covers.</summary>
    public IReadOnlyList<string> Roots
    {
        get
        {
            _lock.EnterReadLock();
            try { return _roots.Select(r => r.Path).ToList(); }
            finally { _lock.ExitReadLock(); }
        }
    }

    // ---------------------------------------------------------------- building

    /// <summary>
    /// Adds a root and reads everything under it. <paramref name="progress"/> is called
    /// every few thousand folders, on this thread.
    /// </summary>
    public void AddRoot(string path, CancellationToken ct = default, Action? progress = null)
    {
        string root = NormalizeRoot(path);
        int node;

        _lock.EnterWriteLock();
        try
        {
            node = AddNodeLocked(-1, ReadOnlySpan<char>.Empty, NodeFlags.Directory | NodeFlags.Root, 0, 0);
            _roots.Add((root, node));
            _roots.Sort((a, b) => b.Path.Length.CompareTo(a.Path.Length));
        }
        finally
        {
            _lock.ExitWriteLock();
        }

        Walk(node, root, ct, progress, Math.Max(1, Workers));
    }

    /// <summary>How many folders a walk of a whole root reads at once.</summary>
    /// <remarks>
    /// <para>
    /// Reading a folder is almost all waiting. Measured on the machine this was written
    /// on, a cold walk of C: managed 24,000 rows a second on one thread -- about 400 us
    /// per folder, which is the open, read and close of a directory and whatever the virus
    /// scanner adds to it, not work of ours. Threads overlap that waiting, and the write
    /// lock they share is held only for the rows of one folder. Capped at 8 because the
    /// machine has to stay usable while this runs.
    /// </para>
    /// <para>
    /// Settable so the self-test can walk one tree both ways and compare, and so a
    /// measurement can put one thread against eight on the same warm cache.
    /// </para>
    /// </remarks>
    public static int Workers { get; set; } = Math.Clamp(Environment.ProcessorCount, 1, 8);

    /// <summary>
    /// Reads a folder and everything below it into the index, folder by folder, on
    /// <paramref name="workers"/> threads at once (1 for the caller's thread alone).
    /// <paramref name="progress"/> is called from one of them every few thousand folders.
    /// </summary>
    private void Walk(int start, string startPath, CancellationToken ct, Action? progress, int workers)
    {
        var pending = new ConcurrentStack<(int Node, string Path)>();
        pending.Push((start, startPath));

        // Folders taken off the stack but not yet read, plus those still on it. An empty
        // stack means nothing while another thread is reading a folder that may hold more,
        // so this is what says the walk is over: it reaches zero exactly once, on the
        // thread that read the last folder.
        int outstanding = 1;
        int folders = 0;
        bool stop = false;
        Exception? failure = null;

        void Read()
        {
            var spin = new SpinWait();
            while (!Volatile.Read(ref stop))
            {
                if (ct.IsCancellationRequested) { Volatile.Write(ref stop, true); return; }

                if (!pending.TryPop(out var folder))
                {
                    // Nothing to do this instant, but someone else is still reading:
                    // SpinWait yields and then sleeps rather than burning a core.
                    spin.SpinOnce();
                    continue;
                }

                spin = new SpinWait();
                try
                {
                    var subfolders = ReadFolder(folder.Node, folder.Path);

                    // Counted in before this folder is counted out, so the total cannot
                    // reach zero while there is still work.
                    Interlocked.Add(ref outstanding, subfolders.Count);
                    foreach (var sub in subfolders) pending.Push(sub);
                }
                catch (Exception ex)
                {
                    // Nothing here is expected to throw -- a folder that cannot be read is
                    // handled where it is read -- but an unhandled exception on a thread of
                    // our own would take the process with it. The caller gets it instead.
                    Interlocked.CompareExchange(ref failure, ex, null);
                    Volatile.Write(ref stop, true);
                    return;
                }

                if (Interlocked.Increment(ref folders) % 2000 == 0) progress?.Invoke();
                if (Interlocked.Decrement(ref outstanding) == 0) { Volatile.Write(ref stop, true); return; }
            }
        }

        var helpers = new Thread[Math.Max(0, workers - 1)];
        for (int i = 0; i < helpers.Length; i++)
        {
            // The priority of whoever asked for the walk: the app builds below normal so
            // the machine stays responsive, a test or a probe does not.
            helpers[i] = new Thread(Read)
            {
                IsBackground = true,
                Priority = Thread.CurrentThread.Priority,
                Name = "ahnDir index walk",
            };

            helpers[i].Start();
        }

        Read();
        foreach (var helper in helpers) helper.Join();

        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();

        progress?.Invoke();
    }

    /// <summary>
    /// Adds the direct children of one folder, under the write lock; returns the subfolders
    /// still to be read.
    /// </summary>
    /// <remarks>
    /// The folder is read before the lock is taken. Holding the write lock across the disk
    /// read would have the reading threads take their turns at it one at a time, which is
    /// the whole of what they are for, and would keep a search waiting on a disk rather
    /// than on memory.
    /// </remarks>
    private List<(int Node, string Path)> ReadFolder(int node, string path)
    {
        var children = Enumerate(path);
        var subfolders = new List<(int, string)>();

        _lock.EnterWriteLock();
        try
        {
            foreach (var child in children)
            {
                int added = AddNodeLocked(node, child.Name.AsSpan(), child.Flags, child.Size, child.Modified);
                if ((child.Flags & (NodeFlags.Directory | NodeFlags.ReparsePoint)) == NodeFlags.Directory)
                    subfolders.Add((added, Path.Join(path, child.Name)));
            }
        }
        finally
        {
            _lock.ExitWriteLock();
        }

        return subfolders;
    }

    private readonly record struct Child(string Name, NodeFlags Flags, long Size, long Modified);

    private static readonly EnumerationOptions FolderOptions = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = true,
        AttributesToSkip = 0,
        ReturnSpecialDirectories = false,
    };

    private static List<Child> Enumerate(string path)
    {
        var children = new List<Child>();
        try
        {
            var entries = new FileSystemEnumerable<Child>(path, (ref FileSystemEntry e) =>
            {
                var attributes = e.Attributes;
                var flags = (NodeFlags)0;
                if (e.IsDirectory) flags |= NodeFlags.Directory;
                if ((attributes & FileAttributes.Hidden) != 0) flags |= NodeFlags.Hidden;
                if ((attributes & FileAttributes.System) != 0) flags |= NodeFlags.System;
                if ((attributes & FileAttributes.ReparsePoint) != 0) flags |= NodeFlags.ReparsePoint;

                return new Child(
                    e.FileName.ToString(),
                    flags,
                    e.IsDirectory ? 0 : e.Length,
                    e.LastWriteTimeUtc.UtcTicks);
            }, FolderOptions);

            foreach (var child in entries)
            {
                // A name longer than a byte can count cannot be on NTFS; skip rather than cut.
                if (child.Name.Length is > 0 and <= 255) children.Add(child);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // A folder that cannot be read is left empty; the rest of the walk goes on.
        }

        return children;
    }

    private int AddNodeLocked(int parent, ReadOnlySpan<char> name, NodeFlags flags, long size, long modified)
    {
        if (_count == _parent.Length) Grow(_count * 3 / 2 + 1024);
        if (_charCount + name.Length > _chars.Length)
            Array.Resize(ref _chars, Math.Max(_chars.Length * 3 / 2, _charCount + name.Length + 4096));

        int node = _count++;
        name.CopyTo(_chars.AsSpan(_charCount));
        _nameStart[node] = _charCount;
        _nameLength[node] = (byte)name.Length;
        _charCount += name.Length;

        _parent[node] = parent;
        _flags[node] = (byte)flags;
        _size[node] = size;
        _modified[node] = modified;
        _firstChild[node] = -1;
        _nextSibling[node] = -1;

        if (parent >= 0)
        {
            _nextSibling[node] = _firstChild[parent];
            _firstChild[parent] = node;
        }

        return node;
    }

    /// <summary>
    /// Gives back the room the arrays grew into while building, keeping a little so the
    /// first changes a watcher reports do not copy the whole index to grow it again.
    /// </summary>
    public void TrimExcess()
    {
        _lock.EnterWriteLock();
        try
        {
            int nodes = _count + _count / 64 + 1024;
            if (_parent.Length > nodes) Grow(nodes);

            int chars = _charCount + _charCount / 64 + 16 * 1024;
            if (_chars.Length > chars) Array.Resize(ref _chars, chars);
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    private void Grow(int capacity)
    {
        Array.Resize(ref _nameStart, capacity);
        Array.Resize(ref _nameLength, capacity);
        Array.Resize(ref _parent, capacity);
        Array.Resize(ref _flags, capacity);
        Array.Resize(ref _size, capacity);
        Array.Resize(ref _modified, capacity);
        Array.Resize(ref _firstChild, capacity);
        Array.Resize(ref _nextSibling, capacity);
    }

    // ---------------------------------------------------------------- keeping current

    /// <summary>
    /// Re-reads one folder and reconciles its children with the disk. A folder the index
    /// does not know yet is reached through its nearest known ancestor; a path outside
    /// every root is ignored.
    /// </summary>
    public void Rescan(string directory)
    {
        string path = Path.TrimEndingDirectorySeparator(directory);
        var walk = new List<(int Node, string Path)>();
        string? rescanParent = null;

        // Read the disk BEFORE taking the write lock, so concurrent searches never block on
        // filesystem I/O while a watched folder is reconciled.
        bool exists = Directory.Exists(path);
        List<Child>? diskChildren = exists ? Enumerate(path) : null;

        _lock.EnterWriteLock();
        try
        {
            int node = ResolveLocked(path);
            if (node < 0)
            {
                // Not indexed yet (made since): the parent's rescan finds it as new. The
                // climb ends at a root, which always resolves.
                if (IsUnderRootLocked(path)) rescanParent = Path.GetDirectoryName(path);
            }
            else if ((_flags[node] & (byte)NodeFlags.Directory) != 0)
            {
                ReconcileLocked(node, path, exists, diskChildren, walk);
            }
        }
        finally
        {
            _lock.ExitWriteLock();
        }

        if (rescanParent is not null) Rescan(rescanParent);
        // One thread: a rescan is a folder the user just touched, and the subtrees it
        // finds are small. Eight threads for three folders would cost more to start than
        // the walk itself.
        foreach (var (added, folder) in walk) Walk(added, folder, default, null, 1);
    }

    private void ReconcileLocked(
        int node, string path, bool exists, List<Child>? diskChildren, List<(int Node, string Path)> walk)
    {
        if (!exists || diskChildren is null)
        {
            if ((_flags[node] & (byte)NodeFlags.Root) == 0) MarkDeletedLocked(node);
            return;
        }

        var existing = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int c = _firstChild[node]; c >= 0; c = _nextSibling[c])
        {
            if ((_flags[c] & (byte)NodeFlags.Deleted) == 0) existing[NameOf(c)] = c;
        }

        foreach (var child in diskChildren)
        {
            bool isDir = (child.Flags & NodeFlags.Directory) != 0;
            if (existing.Remove(child.Name, out int known))
            {
                bool sameKind = ((_flags[known] & (byte)NodeFlags.Directory) != 0) == isDir;
                if (sameKind && NameOf(known) == child.Name)
                {
                    _flags[known] = (byte)child.Flags;
                    _size[known] = child.Size;
                    _modified[known] = child.Modified;
                    continue;
                }

                // Renamed only in case, or a file that became a folder: replace the row.
                MarkDeletedLocked(known);
            }

            int added = AddNodeLocked(node, child.Name.AsSpan(), child.Flags, child.Size, child.Modified);
            if ((child.Flags & (NodeFlags.Directory | NodeFlags.ReparsePoint)) == NodeFlags.Directory)
                walk.Add((added, Path.Join(path, child.Name)));
        }

        foreach (int gone in existing.Values) MarkDeletedLocked(gone);
    }

    /// <summary>
    /// Marks a row and everything under it deleted, so <see cref="Count"/> stays true. The
    /// walk is over the child links in memory, never the disk.
    /// </summary>
    private void MarkDeletedLocked(int node)
    {
        if ((_flags[node] & (byte)NodeFlags.Deleted) != 0) return;

        var pending = new Stack<int>();
        pending.Push(node);
        while (pending.Count > 0)
        {
            int n = pending.Pop();
            if ((_flags[n] & (byte)NodeFlags.Deleted) != 0) continue;

            _flags[n] |= (byte)NodeFlags.Deleted;
            _deleted++;
            for (int c = _firstChild[n]; c >= 0; c = _nextSibling[c]) pending.Push(c);
        }
    }

    private bool IsUnderRootLocked(string path)
    {
        foreach (var (root, _) in _roots)
        {
            if (StartsWithFolder(path, root)) return true;
        }

        return false;
    }

    /// <summary>The live node for a full path, or -1.</summary>
    private int ResolveLocked(string path)
    {
        foreach (var (root, rootNode) in _roots)
        {
            if (string.Equals(path, root, StringComparison.OrdinalIgnoreCase)
                || string.Equals(path + "\\", root, StringComparison.OrdinalIgnoreCase))
            {
                return rootNode;
            }

            if (!StartsWithFolder(path, root)) continue;

            int node = rootNode;
            foreach (var part in path.AsSpan(root.Length).Split('\\'))
            {
                var name = path.AsSpan(root.Length)[part];
                if (name.IsEmpty) continue;

                int found = -1;
                for (int c = _firstChild[node]; c >= 0; c = _nextSibling[c])
                {
                    if ((_flags[c] & (byte)NodeFlags.Deleted) != 0) continue;
                    if (NameSpan(c).Equals(name, StringComparison.OrdinalIgnoreCase)) { found = c; break; }
                }

                if (found < 0) return -1;
                node = found;
            }

            return node;
        }

        return -1;
    }

    private static bool StartsWithFolder(string path, string root) =>
        path.StartsWith(root, StringComparison.OrdinalIgnoreCase)
        && (root.EndsWith('\\') || (path.Length > root.Length && path[root.Length] == '\\'));

    // ---------------------------------------------------------------- searching

    /// <summary>
    /// Every row whose name matches <paramref name="query"/>, ordered, the first
    /// <paramref name="maxResults"/> of them materialised.
    /// </summary>
    /// <remarks>
    /// The scan runs in parallel over the arrays under the read lock: a rescan waits for
    /// it, and it never sees a half-added folder. Each thread keeps only the best
    /// <paramref name="maxResults"/> rows it meets, so what the query matched beyond those
    /// costs a comparison each and nothing more.
    /// </remarks>
    public IndexSearchResult Search(
        string query, int maxResults, bool includeHidden, IndexSortKey sortKey, bool descending,
        CancellationToken ct = default) =>
        Search(SearchQuery.Parse(query), maxResults, includeHidden, sortKey, descending, ct);

    /// <summary>The same, for a query already parsed (or combined from several).</summary>
    public IndexSearchResult Search(
        SearchQuery parsed, int maxResults, bool includeHidden, IndexSortKey sortKey, bool descending,
        CancellationToken ct = default)
    {
        if (parsed.IsEmpty) return new IndexSearchResult(0, []);

        _lock.EnterReadLock();
        try
        {
            int count = _count;

            // Nothing read yet (the first search can come before the cache has loaded), and
            // a partitioner refuses an empty range.
            if (count == 0) return new IndexSearchResult(0, []);

            byte skip = (byte)(NodeFlags.Deleted | NodeFlags.Root);
            if (!includeHidden) skip |= (byte)(NodeFlags.Hidden | NodeFlags.System);

            // Paths only where they are needed -- a query that reads them, or the folder
            // column -- each folder's built once per search and shared by the threads.
            var paths = parsed.NeedsPath || sortKey == IndexSortKey.Folder ? new PathCache(this, count) : null;

            var order = Order(sortKey, descending, paths);
            var best = new List<int>();
            object gate = new();
            int total = 0;

            Parallel.ForEach(
                Partitioner.Create(0, count, 32_768),
                new ParallelOptions { CancellationToken = ct },
                () => new Shortlist(maxResults, order),
                (range, _, shortlist) =>
                {
                    for (int i = range.Item1; i < range.Item2; i++)
                    {
                        if ((_flags[i] & skip) != 0) continue;
                        if (parsed.Matches(_chars.AsSpan(_nameStart[i], _nameLength[i]),
                                (_flags[i] & (byte)NodeFlags.Directory) != 0, _size[i], _modified[i], _parent[i], paths)
                            && AncestorsLive(i))
                        {
                            shortlist.Offer(i);
                        }
                    }

                    return shortlist;
                },
                shortlist =>
                {
                    lock (gate)
                    {
                        total += shortlist.Seen;
                        foreach (int node in shortlist.Kept) best.Add(node);
                    }
                });

            ct.ThrowIfCancellationRequested();

            // A few thousand rows at most -- one shortlist per thread -- whatever the query
            // matched, and the order is total, so the first maxResults of these are the
            // same rows a sort of every match would have put first.
            best.Sort(order);

            var directories = new Dictionary<int, string>();
            int shown = Math.Min(maxResults, best.Count);
            var hits = new List<IndexHit>(shown);
            for (int i = 0; i < shown; i++)
            {
                int n = best[i];
                var flags = (NodeFlags)_flags[n];
                var attributes = FileAttributes.Normal;
                if ((flags & NodeFlags.Directory) != 0) attributes = FileAttributes.Directory;
                if ((flags & NodeFlags.Hidden) != 0) attributes |= FileAttributes.Hidden;
                if ((flags & NodeFlags.System) != 0) attributes |= FileAttributes.System;

                hits.Add(new IndexHit(
                    NameOf(n),
                    DirectoryOf(_parent[n], directories),
                    (flags & NodeFlags.Directory) != 0,
                    _size[n],
                    _modified[n] > 0 ? new DateTime(_modified[n], DateTimeKind.Utc) : DateTime.MinValue,
                    attributes));
            }

            return new IndexSearchResult(total, hits);
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    /// <summary>
    /// How the results are ordered. Every key falls back to the name and then to the row
    /// number, so the order is total: which rows come first does not depend on how the
    /// scan divided the index between threads.
    /// </summary>
    private Comparison<int> Order(IndexSortKey sortKey, bool descending, IPathSource? paths)
    {
        Comparison<int> byName = (a, b) =>
        {
            int c = NameSpan(a).CompareTo(NameSpan(b), StringComparison.OrdinalIgnoreCase);
            return c != 0 ? c : a.CompareTo(b);
        };

        Comparison<int> compare = sortKey switch
        {
            IndexSortKey.Folder when paths is not null => (a, b) =>
            {
                int c = string.Compare(paths.DirectoryOf(_parent[a]), paths.DirectoryOf(_parent[b]),
                    StringComparison.OrdinalIgnoreCase);
                return c != 0 ? c : byName(a, b);
            },
            IndexSortKey.Size => (a, b) => { int c = _size[a].CompareTo(_size[b]); return c != 0 ? c : byName(a, b); },
            IndexSortKey.Modified => (a, b) =>
            {
                int c = _modified[a].CompareTo(_modified[b]);
                return c != 0 ? c : byName(a, b);
            },
            _ => byName,
        };

        return descending ? (a, b) => compare(b, a) : compare;
    }

    /// <summary>
    /// The best rows one scanning thread has seen, at most as many as the search will
    /// show, held as a heap whose root is the worst of them.
    /// </summary>
    /// <remarks>
    /// A search shows a couple of thousand rows; ordering a million matches to throw all
    /// but the first of them was the one part of a loose query that was not nearly free.
    /// Measured on this machine, a query of "a" matched 943,000 rows of 1.7 million and
    /// spent about 350 of its 376 ms sorting them. Here every row past the first
    /// <paramref name="capacity"/> costs one comparison against the root and is then
    /// forgotten.
    /// </remarks>
    /// <param name="capacity">How many rows to keep.</param>
    /// <param name="order">The order the search asked for; the root is this order's last.</param>
    private sealed class Shortlist(int capacity, Comparison<int> order)
    {
        private readonly int[] _heap = new int[Math.Max(0, capacity)];
        private int _count;

        /// <summary>How many rows this thread matched, kept or not.</summary>
        public int Seen { get; private set; }

        /// <summary>The kept rows, in no particular order.</summary>
        public ReadOnlySpan<int> Kept => _heap.AsSpan(0, _count);

        public void Offer(int node)
        {
            Seen++;
            if (_heap.Length == 0) return;

            if (_count < _heap.Length)
            {
                int at = _count++;
                _heap[at] = node;
                while (at > 0)
                {
                    int above = (at - 1) / 2;
                    if (order(_heap[above], _heap[at]) >= 0) break;

                    (_heap[above], _heap[at]) = (_heap[at], _heap[above]);
                    at = above;
                }

                return;
            }

            // The common row: no better than the worst already kept, so one comparison.
            if (order(node, _heap[0]) >= 0) return;

            _heap[0] = node;
            int from = 0;
            while (true)
            {
                int left = (from * 2) + 1, right = left + 1, worst = from;
                if (left < _count && order(_heap[left], _heap[worst]) > 0) worst = left;
                if (right < _count && order(_heap[right], _heap[worst]) > 0) worst = right;
                if (worst == from) return;

                (_heap[from], _heap[worst]) = (_heap[worst], _heap[from]);
                from = worst;
            }
        }
    }

    /// <summary>
    /// Folder paths for one search, shared by the scanning threads. Two threads may build
    /// the same entry at once; they build the same string, so the race is harmless.
    /// </summary>
    private sealed class PathCache(FileIndex index, int count) : IPathSource
    {
        private readonly string?[] _paths = new string?[count];

        public string DirectoryOf(int node)
        {
            if (node < 0 || node >= _paths.Length) return string.Empty;
            if (_paths[node] is { } known) return known;

            string path;
            if ((index._flags[node] & (byte)NodeFlags.Root) != 0)
            {
                path = string.Empty;
                foreach (var (root, rootNode) in index._roots)
                {
                    if (rootNode == node) { path = root; break; }
                }
            }
            else
            {
                path = Path.Join(DirectoryOf(index._parent[node]), index.NameSpan(node));
            }

            _paths[node] = path;
            return path;
        }
    }

    private bool AncestorsLive(int node)
    {
        for (int p = _parent[node]; p >= 0; p = _parent[p])
        {
            if ((_flags[p] & (byte)NodeFlags.Deleted) != 0) return false;
        }

        return true;
    }

    private ReadOnlySpan<char> NameSpan(int node) => _chars.AsSpan(_nameStart[node], _nameLength[node]);

    private string NameOf(int node) => new(NameSpan(node));

    /// <summary>The full path of a folder node, cached per search.</summary>
    private string DirectoryOf(int node, Dictionary<int, string> cache)
    {
        if (node < 0) return string.Empty;
        if (cache.TryGetValue(node, out string? known)) return known;

        string path;
        if ((_flags[node] & (byte)NodeFlags.Root) != 0)
        {
            path = string.Empty;
            foreach (var (root, rootNode) in _roots)
            {
                if (rootNode == node) { path = root; break; }
            }
        }
        else
        {
            path = Path.Join(DirectoryOf(_parent[node], cache), NameSpan(node));
        }

        cache[node] = path;
        return path;
    }

    // ---------------------------------------------------------------- persistence

    /// <summary>
    /// Writes the index, compacted: deleted rows, and everything under a deleted folder,
    /// are left out and the rest renumbered.
    /// </summary>
    public void Save(string file)
    {
        _lock.EnterReadLock();
        try
        {
            int count = _count;
            var map = new int[count];
            int live = 0, chars = 0;
            for (int i = 0; i < count; i++)
            {
                int p = _parent[i];
                bool alive = (_flags[i] & (byte)NodeFlags.Deleted) == 0 && (p < 0 || map[p] >= 0);
                map[i] = alive ? live++ : -1;
                if (alive) chars += _nameLength[i];
            }

            var nameLength = new byte[live];
            var parent = new int[live];
            var flags = new byte[live];
            var size = new long[live];
            var modified = new long[live];
            var pool = new char[chars];
            int at = 0;
            for (int i = 0; i < count; i++)
            {
                int j = map[i];
                if (j < 0) continue;

                nameLength[j] = _nameLength[i];
                parent[j] = _parent[i] < 0 ? -1 : map[_parent[i]];
                flags[j] = _flags[i];
                size[j] = _size[i];
                modified[j] = _modified[i];
                NameSpan(i).CopyTo(pool.AsSpan(at));
                at += _nameLength[i];
            }

            string temp = file + ".tmp";
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                writer.Write(Encoding.ASCII.GetBytes(Magic));
                writer.Write(FormatVersion);
                writer.Write(_roots.Count);
                foreach (var (root, node) in _roots)
                {
                    writer.Write(root);
                    writer.Write(map[node]);
                }

                writer.Write(live);
                writer.Write(chars);
                writer.Write(nameLength);
                writer.Write(MemoryMarshal.AsBytes(parent.AsSpan()));
                writer.Write(flags);
                writer.Write(MemoryMarshal.AsBytes(size.AsSpan()));
                writer.Write(MemoryMarshal.AsBytes(modified.AsSpan()));
                writer.Write(MemoryMarshal.AsBytes(pool.AsSpan()));
            }

            File.Move(temp, file, overwrite: true);
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    /// <summary>Reads an index written by <see cref="Save"/>; null when the file is missing or unreadable.</summary>
    public static FileIndex? Load(string file)
    {
        try
        {
            if (!File.Exists(file)) return null;

            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
            using var reader = new BinaryReader(stream, Encoding.UTF8);

            if (Encoding.ASCII.GetString(reader.ReadBytes(Magic.Length)) != Magic) return null;
            if (reader.ReadInt32() != FormatVersion) return null;

            var roots = new List<(string, int)>();
            int rootCount = reader.ReadInt32();
            for (int i = 0; i < rootCount; i++) roots.Add((reader.ReadString(), reader.ReadInt32()));

            int count = reader.ReadInt32();
            int chars = reader.ReadInt32();
            if (count < 0 || chars < 0) return null;

            var index = new FileIndex(count + 1024);
            index._chars = new char[chars + 4096];

            stream.ReadExactly(index._nameLength.AsSpan(0, count));
            stream.ReadExactly(MemoryMarshal.AsBytes(index._parent.AsSpan(0, count)));
            stream.ReadExactly(index._flags.AsSpan(0, count));
            stream.ReadExactly(MemoryMarshal.AsBytes(index._size.AsSpan(0, count)));
            stream.ReadExactly(MemoryMarshal.AsBytes(index._modified.AsSpan(0, count)));
            stream.ReadExactly(MemoryMarshal.AsBytes(index._chars.AsSpan(0, chars)));

            int at = 0;
            for (int i = 0; i < count; i++)
            {
                int p = index._parent[i];
                if (p >= i) return null; // parents precede children; anything else is corrupt

                index._nameStart[i] = at;
                at += index._nameLength[i];
                index._firstChild[i] = -1;
                index._nextSibling[i] = -1;
                if (p >= 0)
                {
                    index._nextSibling[i] = index._firstChild[p];
                    index._firstChild[p] = i;
                }
            }

            if (at != chars) return null;

            index._count = count;
            index._charCount = chars;
            index._roots.AddRange(roots);
            index._roots.Sort((a, b) => b.Item1.Length.CompareTo(a.Item1.Length));
            return index;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or EndOfStreamException
                                       or OutOfMemoryException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>A root as stored: full path, no trailing separator except on a drive root.</summary>
    public static string NormalizeRoot(string path)
    {
        string full = Path.GetFullPath(path);
        return full.Length == 3 && full[1] == ':' ? full : Path.TrimEndingDirectorySeparator(full);
    }
}
