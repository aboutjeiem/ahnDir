using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Explorer.Core.Model;
using Explorer.Core.Util;
using Explorer.Shell.Interop;

namespace Explorer.App.Imaging;

/// <summary>One queued image fetch.</summary>
public sealed class ImageRequest
{
    public required FsEntry Entry { get; init; }
    public required ImageMode Mode { get; init; }
    public required int PixelSize { get; init; }

    /// <summary>Checked twice: before doing the work, and again before the callback.</summary>
    public required Func<bool> IsStillWanted { get; init; }

    /// <summary>Invoked on the UI thread with a frozen image.</summary>
    public required Action<ImageSource> OnReady { get; init; }
}

/// <summary>
/// Shell icons and thumbnails, fetched off the UI thread and cached.
/// </summary>
/// <remarks>
/// <para>
/// Measured on this machine: a single <c>SHGetFileInfo</c> icon lookup costs 1&#8211;37 ms
/// and a thumbnail 1&#8211;50 ms. That rules out doing either synchronously while rendering
/// a row, even for the "cheap" per-extension icon. So every fetch goes through this
/// service and rows render in three tiers: the font glyph immediately (free, phase 1), the
/// real shell icon when it arrives, then the thumbnail if the file earns one.
/// </para>
/// <para>
/// Three properties keep this from becoming the thing that makes the app slow:
/// </para>
/// <list type="number">
/// <item><b>Dedicated MTA threads, not the thread pool.</b> Shell providers are COM and
/// occasionally third-party, so they need a stable apartment, and a provider that blocks
/// for seconds must not eat thread-pool threads the rest of the app needs.</item>
/// <item><b>LIFO queue.</b> While scrolling, the newest request is the one on screen.
/// Draining oldest-first would spend all the work on rows the user has already passed.</item>
/// <item><b>Cancellation at two points.</b> Row containers are recycled, so by the time a
/// worker picks a request up the row may already show a different file. Checking
/// <see cref="ImageRequest.IsStillWanted"/> before the shell call avoids the expensive
/// part entirely.</item>
/// </list>
/// </remarks>
public sealed class ShellImageService
{
    /// <summary>
    /// Three workers. Enough to keep a scrolling viewport filled, few enough that a
    /// handful of wedged providers cannot starve the queue.
    /// </summary>
    private const int WorkerCount = 3;

    /// <summary>
    /// Fast scrolling can enqueue far more requests than will ever be visible. Past this
    /// point the oldest are dropped, since they are the ones furthest off screen.
    /// </summary>
    private const int MaxQueueDepth = 384;

    private const int PerFileCacheCapacity = 1024;

    private static readonly Lazy<ShellImageService> Singleton = new(() => new ShellImageService());

    public static ShellImageService Instance => Singleton.Value;

    /// <summary>Per-extension images. Bounded in practice by the number of extensions seen.</summary>
    private readonly ConcurrentDictionary<string, ImageSource> _genericCache = new();

    /// <summary>
    /// One lock object per generic cache key, so two workers never make the same shell
    /// call at the same time. Read from workers only; the UI thread never takes these.
    /// </summary>
    private readonly ConcurrentDictionary<string, object> _genericGates = new();

    /// <summary>Per-file images, bounded so a long browsing session cannot grow forever.</summary>
    private readonly LruCache<string, ImageSource> _perFileCache = new(PerFileCacheCapacity);

    /// <summary>Shell type descriptions, keyed directly by extension (case-insensitive).</summary>
    private readonly ConcurrentDictionary<string, string> _typeNameCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Cached shell type description for folders.</summary>
    private volatile string? _folderTypeName;

    private readonly LinkedList<ImageRequest> _queue = new();
    private readonly object _queueGate = new();
    private readonly SemaphoreSlim _signal = new(0);

    private ShellImageService()
    {
        for (int i = 0; i < WorkerCount; i++)
        {
            var thread = new Thread(WorkerLoop)
            {
                Name = "ShellImage" + i,
                IsBackground = true,
            };

            // Shell image COM must not run in an STA, or every call would be marshalled
            // back to one apartment and serialised.
            thread.SetApartmentState(ApartmentState.MTA);
            thread.Start();
        }
    }

    private int _resolvedCount;
    private int _failedCount;

    /// <summary>Most recent failures, so a silent null handle can be traced to a file.</summary>
    private readonly ConcurrentQueue<string> _failures = new();

    private void Note(string message)
    {
        _failures.Enqueue(message);
        while (_failures.Count > 8) _failures.TryDequeue(out _);
    }

    /// <summary>
    /// Counters for the whole pipeline, for diagnostics and the bench harness.
    /// </summary>
    /// <remarks>
    /// A missing icon is invisible as a bug: the placeholder glyph just stays put and the
    /// list still looks plausible. These counters are how we tell "nothing needed
    /// fetching" apart from "every fetch silently failed".
    /// </remarks>
    public string DescribeState() =>
        $"resolved={Volatile.Read(ref _resolvedCount)} failed={Volatile.Read(ref _failedCount)} " +
        $"genericCache={_genericCache.Count} perFileCache={_perFileCache.Count} " +
        $"typeNames={_typeNameCache.Count + (_folderTypeName is null ? 0 : 1)} queued={QueueDepth}" +
        (_failures.IsEmpty ? string.Empty : "  failures=[" + string.Join(", ", _failures) + "]");

    public int QueueDepth
    {
        get { lock (_queueGate) return _queue.Count; }
    }

    // ---------------------------------------------------------------- cache reads

    /// <summary>
    /// Returns an already-cached image. Safe and free to call from the UI thread; never
    /// does I/O and never blocks.
    /// </summary>
    public bool TryGetCached(FsEntry entry, ImageMode mode, int pixelSize, out ImageSource? image)
    {
        string key = ShellImagePolicy.GetCacheKey(entry, mode, pixelSize);

        if (ShellImagePolicy.IsPerFile(mode))
        {
            if (_perFileCache.TryGet(key, out var perFile))
            {
                image = perFile;
                return true;
            }
        }
        else if (_genericCache.TryGetValue(key, out var generic))
        {
            image = generic;
            return true;
        }

        image = null;
        return false;
    }

    /// <summary>
    /// Shell type description if it has been warmed, otherwise null. Callers fall back to
    /// <see cref="FileTypeCatalog.GetTypeName"/>, which needs no shell call at all.
    /// </summary>
    public string? TryGetTypeName(FsEntry entry)
    {
        if (entry.IsDirectory) return _folderTypeName;
        return _typeNameCache.TryGetValue(entry.Extension, out string? name) ? name : null;
    }

    // ---------------------------------------------------------------- queueing

    public void Enqueue(ImageRequest request)
    {
        int dropped = 0;

        lock (_queueGate)
        {
            _queue.AddLast(request);

            // Drop from the front: oldest requests are the rows scrolled furthest away.
            while (_queue.Count > MaxQueueDepth)
            {
                _queue.RemoveFirst();
                dropped++;
            }
        }

        // One permit per item that is actually waiting. Releasing for a request that was
        // dropped in the same call leaves a surplus permit behind, and a worker then wakes,
        // takes the lock, finds nothing and loops again -- wasted CPU for as long as the
        // user keeps scrolling a large folder. Measured in isolation with this 384-deep
        // cap: 4,000 enqueues caused 3,601 empty wakeups without this guard, 0 with it.
        if (dropped == 0) _signal.Release();
    }

    /// <summary>
    /// Resolves shell type names for a set of extensions on a worker thread, then signals
    /// once so the Type column can re-read them.
    /// </summary>
    /// <remarks>
    /// Warming in bulk is what makes the real type names affordable. A listing has a few
    /// dozen distinct extensions, so one background pass costs tens of milliseconds; doing
    /// the same lookup lazily per row from a value converter would put all of it on the UI
    /// thread, one blocking shell call at a time.
    /// </remarks>
    public void WarmTypeNames(IReadOnlyCollection<FsEntry> entries, Action onCompleted)
    {
        if (entries.Count == 0) return;

        // Scan off the UI thread on the thread pool: when every extension in the listing is
        // already cached (the common case on refreshes and navigations), no OS thread is
        // spawned and no UI callback is posted at all.
        System.Threading.Tasks.Task.Run(() =>
        {
            HashSet<string>? wanted = null;
            bool needDirectory = false;

            foreach (var entry in entries)
            {
                if (entry.IsDirectory)
                {
                    if (!needDirectory && _folderTypeName is null)
                        needDirectory = true;
                }
                else if (!_typeNameCache.ContainsKey(entry.Extension))
                {
                    wanted ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    wanted.Add(entry.Extension);
                }
            }

            if (!needDirectory && wanted is null) return;

            ShellImageInterop.EnsureComInitialized();
            bool added = false;

            try
            {
                if (needDirectory && _folderTypeName is null
                    && ShellImageInterop.TryGetTypeName(string.Empty, true, out string folderType))
                {
                    _folderTypeName = folderType;
                    added = true;
                }

                if (wanted is not null)
                {
                    foreach (string extension in wanted)
                    {
                        if (_typeNameCache.ContainsKey(extension)) continue;

                        if (ShellImageInterop.TryGetTypeName(extension, false, out string typeName))
                        {
                            _typeNameCache[extension] = typeName;
                            added = true;
                        }
                    }
                }
            }
            catch (Exception)
            {
                // A missing type name only costs us the derived fallback.
            }

            if (added)
            {
                Application.Current?.Dispatcher.BeginInvoke(
                    System.Windows.Threading.DispatcherPriority.Background,
                    onCompleted);
            }
        });
    }

    // ---------------------------------------------------------------- workers

    private void WorkerLoop()
    {
        // Must happen before the first shell call on this thread. SHGetFileInfo with
        // SHGFI_ICON is a plain export, so the CLR never initializes the apartment for
        // us. Measured on a 3-thread, 288-call stress: 2 silent null-handle failures
        // without this, 0 with it -- and 130 ms down to 36 ms, because the shell stops
        // re-initializing per call.
        ShellImageInterop.EnsureComInitialized();

        while (true)
        {
            _signal.Wait();

            ImageRequest? request = null;
            lock (_queueGate)
            {
                // LIFO: the most recently requested row is the one on screen now.
                if (_queue.Last is { } node)
                {
                    request = node.Value;
                    _queue.RemoveLast();
                }
            }

            if (request is null) continue;

            try
            {
                Process(request);
            }
            catch (Exception)
            {
                // A broken thumbnail provider must never take the worker down with it.
            }
        }
    }

    private void Process(ImageRequest request)
    {
        // First cancellation check: the row may already have been recycled onto another
        // file, in which case we skip the expensive shell call entirely.
        if (!request.IsStillWanted()) return;

        var image = Resolve(request);
        if (image is null)
        {
            Interlocked.Increment(ref _failedCount);

            Note($"{request.Mode}:{request.Entry.Name}");
            return;
        }

        Interlocked.Increment(ref _resolvedCount);

        if (!request.IsStillWanted()) return;

        // Background priority so arriving icons never compete with scrolling.
        Application.Current?.Dispatcher.BeginInvoke(
            System.Windows.Threading.DispatcherPriority.Background,
            () =>
            {
                if (request.IsStillWanted()) request.OnReady(image);
            });
    }

    private ImageSource? Resolve(ImageRequest request)
    {
        var entry = request.Entry;
        var mode = request.Mode;
        string key = ShellImagePolicy.GetCacheKey(entry, mode, request.PixelSize);

        // Another row may have resolved the same key while this request sat in the queue.
        if (ShellImagePolicy.IsPerFile(mode))
        {
            if (_perFileCache.TryGet(key, out var cachedPerFile)) return cachedPerFile;
        }
        else if (_genericCache.TryGetValue(key, out var cachedGeneric))
        {
            return cachedGeneric;
        }

        ImageSource? image = mode switch
        {
            ImageMode.Thumbnail => LoadShellImage(
                entry.FullPath, request.PixelSize,
                ShellImageInterop.ThumbnailFlags.ThumbnailOnly | ShellImageInterop.ThumbnailFlags.BiggerSizeOk),

            ImageMode.PerFileIcon => LoadShellImage(
                entry.FullPath, request.PixelSize,
                ShellImageInterop.ThumbnailFlags.IconOnly),

            _ => null,
        };

        // A file with no thumbnail provider (or an unreadable one) still deserves the
        // association icon rather than staying on the placeholder glyph forever.
        image ??= LoadGenericIcon(entry, request.PixelSize);
        if (image is null) return null;

        // Note the fallback case: a Thumbnail-mode request whose provider failed gets the
        // generic icon stored under its *per-file* key. That is intentional, so we do not
        // re-attempt a provider that just failed every time the row scrolls back in.
        if (ShellImagePolicy.IsPerFile(mode))
            _perFileCache.Set(key, image);
        else
            _genericCache[key] = image;

        return image;
    }

    private static ImageSource? LoadShellImage(
        string path, int pixelSize, ShellImageInterop.ThumbnailFlags flags)
    {
        if (!ShellImageInterop.TryGetThumbnail(path, pixelSize, flags, out IntPtr hBitmap))
            return null;

        try
        {
            var pixels = ShellImageInterop.TryReadBitmap(hBitmap);
            if (pixels is null) return null;

            var bitmap = BitmapSource.Create(
                pixels.Width, pixels.Height,
                96, 96,
                PixelFormats.Pbgra32,
                null,
                pixels.Bgra,
                pixels.Stride);

            // Frozen so it can be handed to the UI thread and shared between rows.
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            ShellImageInterop.DeleteObject(hBitmap);
        }
    }

    /// <summary>
    /// Resolves the per-extension icon, serialising workers that want the same key.
    /// </summary>
    /// <remarks>
    /// The gate is not just an optimisation. A folder of 18 visible subdirectories asks
    /// three workers for the <c>dir:</c> icon at the same instant, and concurrent
    /// <c>SHGetFileInfo</c> calls for the same association were observed returning a null
    /// handle for the losers: 2 silent failures on every cold start, which showed up as
    /// two rows stuck on the placeholder glyph. Serialising per key makes the duplicate
    /// calls disappear rather than racing, and the extra shell work disappears with them.
    /// </remarks>
    private ImageSource? LoadGenericIcon(FsEntry entry, int pixelSize)
    {
        string key = ShellImagePolicy.GetCacheKey(entry, ImageMode.GenericIcon, pixelSize);
        if (_genericCache.TryGetValue(key, out var cached)) return cached;

        object gate = _genericGates.GetOrAdd(key, _ => new object());
        lock (gate)
        {
            // Another worker may have finished this key while we waited for the gate.
            if (_genericCache.TryGetValue(key, out cached)) return cached;

            return CreateGenericIcon(entry, key, pixelSize);
        }
    }

    private ImageSource? CreateGenericIcon(FsEntry entry, string key, int pixelSize)
    {
        int size = ShellImagePolicy.Bucket(pixelSize);

        // Above the sizes the association lists really hold, ask the shell to render the
        // icon at the size we want instead of taking what the jumbo list has. The jumbo
        // list stores an icon with no 256 px frame in the corner of a 256 px canvas, which
        // draws as a tiny picture adrift in an empty tile -- a .zip with 7-Zip's icon did
        // exactly that. IShellItemImageFactory scales it the way File Explorer does.
        //
        // It needs a real path, and this is the one per-file call in the generic path: it
        // happens once per extension and size, because the caller gates on that key and
        // every later file of the same kind is served from the cache.
        if (size > 48)
        {
            var rendered = LoadShellImage(
                entry.FullPath, size,
                ShellImageInterop.ThumbnailFlags.IconOnly | ShellImageInterop.ThumbnailFlags.ScaleUp);

            if (rendered is not null)
            {
                _genericCache[key] = rendered;
                return rendered;
            }
        }

        IntPtr hIcon = IntPtr.Zero;

        // One retry: shell icon extraction occasionally fails transiently, and the cost
        // of a second attempt is a millisecond against a row that otherwise never gets
        // its icon for the lifetime of the process.
        for (int attempt = 0; attempt < 2 && hIcon == IntPtr.Zero; attempt++)
        {
            if (!ShellImageInterop.TryGetGenericIcon(
                    entry.Extension, entry.IsDirectory, size, out hIcon))
                hIcon = IntPtr.Zero;
        }

        if (hIcon == IntPtr.Zero)
        {
            Note("SHGetFileInfo returned no handle for " + key);
            return null;
        }

        try
        {
            // CreateBitmapSourceFromHIcon copies the pixels and handles the icon mask
            // correctly, so unlike the HBITMAP path this one needs no manual DIB work.
            // Fully qualified: the bare name "Imaging" would bind to this namespace.
            var bitmap = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(
                hIcon, System.Windows.Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());

            bitmap.Freeze();
            _genericCache[key] = bitmap;
            return bitmap;
        }
        catch (Exception ex)
        {
            Note($"HICON->BitmapSource failed for {key}: {ex.GetType().Name} {ex.Message}");
            return null;
        }
        finally
        {
            ShellImageInterop.DestroyIcon(hIcon);
        }
    }
}
