using System.IO;
using Explorer.App.Settings;
using Explorer.Core.Search;

namespace Explorer.App.Search;

/// <summary>
/// The app's own index of every fixed drive: loaded, rebuilt, kept current and saved.
/// </summary>
/// <remarks>
/// <para>
/// <b>When.</b> Nothing happens until search is first opened, so a user who never
/// searches never pays for the index. From then until the app exits it stays in memory.
/// </para>
/// <para>
/// <b>Start.</b> The saved index (<c>index.bin</c> beside <c>settings.json</c>) is
/// loaded first -- 1.7 million rows in 46 ms on the machine this was written on -- and
/// searched straight away. It cannot know what changed while the app was closed, so the
/// drives are then walked again on a below-normal-priority thread into a fresh index,
/// which replaces the loaded one when it is complete and is saved. With no saved index
/// the walk fills the live index directly, so a search during the first build sees
/// everything read so far.
/// </para>
/// <para>
/// <b>Quietly.</b> Those two cases are not the same thing to the user and
/// <see cref="IsPartial"/> tells them apart. A loaded cache is a whole index -- whole as
/// of when it was saved -- so the walk checking it for changes is nobody's business: it
/// is not announced and no search is re-run for it, which is what kept the results
/// flickering for a minute and a half at every start. Only the first build of a machine
/// that has no cache yet is partial, and that one says so and fills in as it reads.
/// </para>
/// <para>
/// <b>Current.</b> One recursive <see cref="FileSystemWatcher"/> per drive
/// (<c>ReadDirectoryChangesW</c>): the kernel wakes us on a change and nothing runs in
/// between. Changes are gathered as the folders they happened in and coalesced on the
/// app's usual terms -- 150 ms quiet, 1 s at most -- then each folder is rescanned once.
/// A watcher whose buffer overflowed has lost events it cannot name, so the drives are
/// walked again.
/// </para>
/// </remarks>
public sealed class FileIndexService : IDisposable
{
    private static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan Cap = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Quiet period after a watcher buffer overflow before starting a full drive rebuild,
    /// so a burst of disk activity settles first.
    /// </summary>
    internal static TimeSpan RebuildQuiet { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Minimum interval between full drive rebuilds triggered by watcher overflows,
    /// preventing repeated back-to-back 8-thread walks during heavy OS/build activity.
    /// </summary>
    internal static TimeSpan RebuildCooldown { get; set; } = TimeSpan.FromMinutes(2);

    private static FileIndexService? _shared;

    /// <summary>The index of the fixed drives, created on first use.</summary>
    public static FileIndexService Shared
    {
        get => _shared ??= new FileIndexService(FixedDriveRoots(), DefaultCacheFile);
        set => _shared = value;
    }

    /// <summary>The shared service if anything has asked for it, for shutting it down.</summary>
    public static FileIndexService? SharedIfCreated => _shared;

    /// <summary>The index belongs to the machine, not to a profile: one copy, in the data root.</summary>
    public static string DefaultCacheFile => Path.Combine(ProfileStore.RootDirectory, "index.bin");

    /// <summary>Fixed, ready drives: no removable media, no network shares, no optical.</summary>
    public static IReadOnlyList<string> FixedDriveRoots()
    {
        var roots = new List<string>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType == DriveType.Fixed && drive.IsReady) roots.Add(drive.RootDirectory.FullName);
            }
            catch (IOException)
            {
                // A drive that went away between listing and asking.
            }
        }

        return roots;
    }

    private readonly string[] _roots;
    private readonly string _cacheFile;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly object _gate = new();
    private readonly HashSet<string> _dirty = new(StringComparer.OrdinalIgnoreCase);
    private readonly Timer _flush;
    private readonly Timer _rebuildTimer;

    private volatile FileIndex _index = new();
    private volatile bool _complete;
    private int _started;
    private volatile bool _building;
    private bool _rebuildRequested;
    private bool _rebuildScheduled;
    private long _lastBuildCompletedTick;
    private long _firstDirtyTick;
    private long _lastProgressTick;

    public FileIndexService(IReadOnlyList<string> roots, string cacheFile)
    {
        _roots = roots.Select(FileIndex.NormalizeRoot).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        _cacheFile = cacheFile;
        _flush = new Timer(_ => Flush(), null, Timeout.Infinite, Timeout.Infinite);
        _rebuildTimer = new Timer(_ => OnRebuildTimer(), null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>
    /// Something searchable changed: a build made progress or finished, or watched
    /// changes were applied. Raised on a background thread, at most about once a second
    /// while building.
    /// </summary>
    public event Action? Changed;

    /// <summary>
    /// A walk of every root finished and its index is now the live one. Raised on a
    /// background thread, once per build -- unlike <see cref="Changed"/>, which also
    /// fires while a build is reading and after watched changes are applied.
    /// </summary>
    public event Action? Rebuilt;

    /// <summary>The index searches run against right now.</summary>
    public FileIndex Index => _index;

    /// <summary>True while the drives are being walked.</summary>
    public bool IsBuilding => _building;

    /// <summary>True once a complete walk has finished in this session.</summary>
    public bool IsFresh { get; private set; }

    /// <summary>
    /// True while the index on offer covers only part of the drives: the first build on a
    /// machine with no saved index. A loaded cache is complete, so a walk checking it is
    /// not worth a word on screen.
    /// </summary>
    public bool IsPartial => _building && !_complete;

    public IReadOnlyList<string> Roots => _roots;

    /// <summary>Starts loading and building, once; later calls do nothing.</summary>
    public void EnsureStarted()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1) return;

        _building = true;
        new Thread(Start) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "ahnDir index" }.Start();
    }

    /// <summary>Completes when the current build has finished (for the self-test).</summary>
    public async Task WaitUntilBuiltAsync(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while ((_building || _started == 0) && DateTime.UtcNow < deadline) await Task.Delay(50);
    }

    private void Start()
    {
        try
        {
            LoadCache();
            StartWatchers();
            Build();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine("# index: start failed: " + ex.Message);
            _building = false;
        }
    }

    /// <summary>
    /// Puts the saved index in place, when there is one for the same drives. A method of
    /// its own so no frame that goes on to build still holds the loaded index once the
    /// build replaces it.
    /// </summary>
    private void LoadCache()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        if (FileIndex.Load(_cacheFile) is not { } saved || !SameRoots(saved.Roots)) return;

        _index = saved;
        _complete = true;
        LogLine($"loaded {saved.Count:N0} items from the cache in {clock.ElapsedMilliseconds} ms");
        Raise();
    }

    private bool SameRoots(IReadOnlyList<string> roots) =>
        roots.Count == _roots.Length && roots.All(r => _roots.Contains(r, StringComparer.OrdinalIgnoreCase));

    /// <summary>Walks every root into a fresh index (or the empty live one) and swaps it in.</summary>
    private void Build()
    {
        _building = true;
        Raise();

        var buildClock = System.Diagnostics.Stopwatch.StartNew();
        FileIndex? live = _index;
        bool replaced = live.Count > 0;
        var target = replaced ? new FileIndex(live.Count + live.Count / 8) : live;

        // Dropped now: a local holding the replaced index would keep it alive through the
        // collection below (a Debug build keeps locals live until the method returns).
        live = null;

        foreach (string root in _roots)
        {
            if (_shutdown.IsCancellationRequested) return;
            target.AddRoot(root, _shutdown.Token, Progress);
        }

        if (_shutdown.IsCancellationRequested) return;

        target.TrimExcess();
        _index = target;
        IsFresh = true;
        _complete = true;

        lock (_gate) _building = false;

        // What changed while walking was held back; the new index takes it now.
        Flush();
        Raise();

        try { Rebuilt?.Invoke(); }
        catch (Exception ex) { System.Diagnostics.Trace.WriteLine("# index: listener failed: " + ex.Message); }

        try
        {
            target.Save(_cacheFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.WriteLine("# index: save failed: " + ex.Message);
        }

        // Request a non-blocking background Gen2 collection when an older index was replaced.
        // A blocking, compacting LOH collection previously suspended every thread (including
        // the WPF UI thread) for up to several seconds whenever a background rebuild finished.
        if (replaced)
            GC.Collect(2, GCCollectionMode.Optimized, blocking: false);

        Volatile.Write(ref _lastBuildCompletedTick, Environment.TickCount64);

        var memory = GC.GetGCMemoryInfo();
        LogLine($"built {target.Count:N0} items in {buildClock.Elapsed.TotalSeconds:F1} s, " +
                $"heap {memory.HeapSizeBytes / 1048576} MB, committed {memory.TotalCommittedBytes / 1048576} MB, " +
                $"cache {(File.Exists(_cacheFile) ? new FileInfo(_cacheFile).Length / 1048576 : 0)} MB");

        lock (_gate)
        {
            if (_rebuildRequested && !_shutdown.IsCancellationRequested)
            {
                _rebuildRequested = false;
                ScheduleRebuildLocked();
            }
        }
    }

    /// <summary>
    /// One line to the file named by <c>EXPLORER_INDEX_LOG</c>, when it is set: how long
    /// a build took and what it costs, measured rather than estimated.
    /// </summary>
    private static readonly string? LogFile =
        Environment.GetEnvironmentVariable("EXPLORER_INDEX_LOG") is { Length: > 0 } log ? Path.GetFullPath(log) : null;

    private static void LogLine(string message)
    {
        System.Diagnostics.Trace.WriteLine("# index: " + message);

        if (LogFile is not { } file) return;

        try { File.AppendAllText(file, DateTime.Now.ToString("HH:mm:ss ") + message + Environment.NewLine); }
        catch (IOException) { }
    }

    private void Progress()
    {
        long now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastProgressTick) < 1000) return;
        Interlocked.Exchange(ref _lastProgressTick, now);
        Raise();
    }

    private void Raise()
    {
        try { Changed?.Invoke(); }
        catch (Exception ex) { System.Diagnostics.Trace.WriteLine("# index: listener failed: " + ex.Message); }
    }

    // ---------------------------------------------------------------- watching

    private void StartWatchers()
    {
        foreach (string root in _roots)
        {
            try
            {
                var watcher = new FileSystemWatcher(root)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName |
                                   NotifyFilters.Size | NotifyFilters.LastWrite,
                };

                // Fixed local drives accept larger buffers than SMB shares; 256 KB cuts down
                // overflow-driven full drive rebuilds during heavy OS/build activity.
                try { watcher.InternalBufferSize = 256 * 1024; }
                catch (Exception) { watcher.InternalBufferSize = 64 * 1024; }

                watcher.Created += (_, e) => MarkParent(e.FullPath);
                watcher.Deleted += (_, e) => MarkParent(e.FullPath);
                watcher.Changed += (_, e) => MarkParent(e.FullPath);
                watcher.Renamed += (_, e) =>
                {
                    MarkParent(e.OldFullPath);
                    MarkParent(e.FullPath);
                };
                watcher.Error += (_, _) => RequestRebuild();
                watcher.EnableRaisingEvents = true;

                lock (_gate) _watchers.Add(watcher);
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
            {
                // A drive that cannot be watched is still searchable; it just ages until restart.
            }
        }
    }

    private void MarkParent(string fullPath)
    {
        // Our own cache and log are written by us; following them would only feed back.
        if (fullPath.StartsWith(_cacheFile, StringComparison.OrdinalIgnoreCase)) return;
        if (LogFile is { } log && fullPath.Equals(log, StringComparison.OrdinalIgnoreCase)) return;

        string? folder = Path.GetDirectoryName(fullPath);
        if (folder is null) return;

        lock (_gate)
        {
            if (_dirty.Count == 0) _firstDirtyTick = Environment.TickCount64;
            _dirty.Add(folder);

            long waited = Environment.TickCount64 - _firstDirtyTick;
            _flush.Change(waited >= Cap.TotalMilliseconds ? TimeSpan.Zero : Quiet, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>The watcher lost events: schedule a drive walk after the quiet/cooldown window.</summary>
    internal void RequestRebuild()
    {
        if (_shutdown.IsCancellationRequested) return;

        LogLine("a watcher overflowed; scheduling a drive walk");
        lock (_gate)
        {
            if (_building)
            {
                _rebuildRequested = true;
                return;
            }

            ScheduleRebuildLocked();
        }
    }

    private void ScheduleRebuildLocked()
    {
        if (_shutdown.IsCancellationRequested) return;

        long quietMs = Math.Max(0, (long)RebuildQuiet.TotalMilliseconds);
        long cooldownMs = Math.Max(0, (long)RebuildCooldown.TotalMilliseconds);
        long lastCompleted = Volatile.Read(ref _lastBuildCompletedTick);
        long remainingCooldown = lastCompleted == 0
            ? 0
            : Math.Max(0, cooldownMs - (Environment.TickCount64 - lastCompleted));

        long due = Math.Max(quietMs, remainingCooldown);
        _rebuildScheduled = true;
        _rebuildTimer.Change(due, Timeout.Infinite);
    }

    private void OnRebuildTimer()
    {
        if (_shutdown.IsCancellationRequested) return;

        lock (_gate)
        {
            if (!_rebuildScheduled) return;
            _rebuildScheduled = false;

            if (_building)
            {
                _rebuildRequested = true;
                return;
            }

            _building = true;
        }

        ThreadPool.QueueUserWorkItem(_ =>
        {
            Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
            try { Build(); }
            finally { Thread.CurrentThread.Priority = ThreadPriority.Normal; }
        });
    }

    /// <summary>Rescans every folder that changed since the last flush.</summary>
    private void Flush()
    {
        string[] folders;
        lock (_gate)
        {
            // Held while a walk runs: the walk may replace the index these would go into.
            if (_building || _dirty.Count == 0) return;

            folders = _dirty.ToArray();
            _dirty.Clear();
        }

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var index = _index;
        foreach (string folder in folders)
        {
            if (_shutdown.IsCancellationRequested) return;

            try { index.Rescan(folder); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Gone again already, or unreadable: the next event will say.
            }
        }

        if (LogFile is not null)
            LogLine($"rescanned {folders.Length} folder(s) in {clock.ElapsedMilliseconds} ms: {string.Join(" | ", folders.Take(4))}");

        Raise();
    }

    public void Dispose()
    {
        _shutdown.Cancel();
        _flush.Dispose();
        _rebuildTimer.Dispose();
        lock (_gate)
        {
            _rebuildScheduled = false;
            foreach (var watcher in _watchers) watcher.Dispose();
            _watchers.Clear();
        }
    }
}
