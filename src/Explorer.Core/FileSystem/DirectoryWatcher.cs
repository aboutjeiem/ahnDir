namespace Explorer.Core.FileSystem;

/// <summary>Why a <see cref="DirectoryWatcher"/> fired.</summary>
public enum DirectoryChangeKind
{
    /// <summary>Something in the folder changed; rescan it.</summary>
    Changed,

    /// <summary>
    /// The watch is gone: the folder was deleted or renamed, the volume went away, or the
    /// share dropped. The watcher has stopped itself.
    /// </summary>
    Lost,
}

/// <summary>
/// Watches one folder (not its subtree) and reports changes, coalesced.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="FileSystemWatcher"/> is <c>ReadDirectoryChangesW</c> with an overlapped read
/// completed on the I/O thread pool: the kernel wakes us when something changes, and
/// nothing runs in between. No timer, no polling -- idle CPU stays at zero.
/// </para>
/// <para>
/// Events are not forwarded one by one. Unzipping 5,000 files or a download writing its
/// file every few milliseconds would otherwise turn into thousands of rescans. Instead the
/// first event opens a window: the watcher fires <see cref="QuietPeriod"/> after the last
/// event, but never later than <see cref="MaxDelay"/> after the first, so a long-running
/// copy still shows progress about once a second. The consumer rescans the whole folder,
/// which costs a few milliseconds and is always correct -- so the per-event detail
/// (names, rename pairs) is deliberately ignored, and a buffer overflow, which loses
/// that detail, is just another "changed".
/// </para>
/// </remarks>
public sealed class DirectoryWatcher : IDisposable
{
    public static readonly TimeSpan QuietPeriod = TimeSpan.FromMilliseconds(150);
    public static readonly TimeSpan MaxDelay = TimeSpan.FromMilliseconds(1000);

    private readonly object _gate = new();
    private readonly Timer _timer;

    private FileSystemWatcher? _watcher;
    private int _generation;
    private bool _pending;
    private long _firstEventTick;

    public DirectoryWatcher()
    {
        _timer = new Timer(OnTimer, null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>
    /// Raised on a thread-pool thread. The consumer marshals to its own thread.
    /// </summary>
    public event Action<DirectoryChangeKind>? Changed;

    /// <summary>The folder being watched, or null.</summary>
    public string? Path { get; private set; }

    /// <summary>
    /// Starts watching <paramref name="path"/>, replacing any previous watch. Returns false
    /// when the folder cannot be watched (some network file systems, a vanished drive);
    /// the panel then simply falls back to manual refresh.
    /// </summary>
    public bool Watch(string path)
    {
        lock (_gate)
        {
            StopLocked();

            try
            {
                var watcher = new FileSystemWatcher(path)
                {
                    IncludeSubdirectories = false,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName |
                                   NotifyFilters.Size | NotifyFilters.LastWrite |
                                   NotifyFilters.Attributes,

                    // 64 KB is the ceiling for network shares and holds roughly a thousand
                    // events between reads. Overflow is harmless here (see remarks).
                    InternalBufferSize = 64 * 1024,
                };

                int generation = _generation;
                FileSystemEventHandler onChange = (_, _) => OnEvent(generation);
                watcher.Created += onChange;
                watcher.Deleted += onChange;
                watcher.Changed += onChange;
                watcher.Renamed += (_, _) => OnEvent(generation);
                watcher.Error += (_, e) => OnError(generation, e.GetException());

                watcher.EnableRaisingEvents = true;

                _watcher = watcher;
                Path = path;
                return true;
            }
            catch (Exception)
            {
                StopLocked();
                return false;
            }
        }
    }

    public void Stop()
    {
        lock (_gate) StopLocked();
    }

    /// <summary>
    /// Drops any coalesced change currently waiting on the debounce timer, without
    /// stopping the watch. Called right before an explicit scan so events already
    /// queued by our own file operation do not trigger a redundant second refresh.
    /// </summary>
    public void DiscardPending()
    {
        lock (_gate)
        {
            if (!_pending) return;
            _pending = false;
            _timer.Change(Timeout.Infinite, Timeout.Infinite);
        }
    }

    public void Dispose()
    {
        Stop();
        _timer.Dispose();
    }

    private void StopLocked()
    {
        // Bumping the generation turns callbacks already queued for the old watch into
        // no-ops, so a late event from the previous folder cannot refresh the new one.
        _generation++;
        _pending = false;
        _timer.Change(Timeout.Infinite, Timeout.Infinite);

        if (_watcher is not null)
        {
            try
            {
                _watcher.EnableRaisingEvents = false;
                _watcher.Dispose();
            }
            catch (Exception)
            {
                // Disposing a watch on a vanished volume can throw; it is gone either way.
            }

            _watcher = null;
        }

        Path = null;
    }

    private void OnEvent(int generation)
    {
        lock (_gate)
        {
            if (generation != _generation) return;

            long now = Environment.TickCount64;
            if (!_pending)
            {
                _pending = true;
                _firstEventTick = now;
            }

            // Fire after a quiet period, but cap the total wait from the first event.
            long remaining = (long)MaxDelay.TotalMilliseconds - (now - _firstEventTick);
            long due = Math.Max(0, Math.Min((long)QuietPeriod.TotalMilliseconds, remaining));
            _timer.Change(due, Timeout.Infinite);
        }
    }

    private void OnTimer(object? state)
    {
        lock (_gate)
        {
            if (!_pending) return;
            _pending = false;
        }

        Changed?.Invoke(DirectoryChangeKind.Changed);
    }

    private void OnError(int generation, Exception error)
    {
        if (error is InternalBufferOverflowException)
        {
            // Events were dropped, but a full rescan does not need them.
            OnEvent(generation);
            return;
        }

        lock (_gate)
        {
            if (generation != _generation) return;
            StopLocked();
        }

        Changed?.Invoke(DirectoryChangeKind.Lost);
    }
}
