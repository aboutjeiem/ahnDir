using System.Threading;
using System.Diagnostics;
using Explorer.Core.FileSystem;
using Explorer.Core.Model;
using Explorer.Shell.Interop;

namespace Explorer.Bench;

/// <summary>
/// Exercises the shell icon and thumbnail interop against a real folder and reports what
/// actually came back.
/// </summary>
/// <remarks>
/// COM interop declarations either work or fail silently returning a null handle, and a
/// silent failure in the UI just looks like a missing icon. This probe makes the failure
/// loud and gives the per-call cost, which is the number that decides how many worker
/// threads the image service needs.
/// </remarks>
internal static class IconProbe
{
    public static void Run(string path)
    {
        if (!Directory.Exists(path))
        {
            Console.WriteLine($"  not a folder: {path}");
            return;
        }

        var listing = DirectoryScanner.Scan(path, ScanOptions.Default);
        Console.WriteLine(path);
        Console.WriteLine($"  entries {listing.Count:N0}");
        Console.WriteLine();

        ProbeGenericIcons(listing);
        ProbeTypeNames(listing);
        ProbeThumbnails(listing);
    }

    private static void ProbeGenericIcons(DirectoryListing listing)
    {
        var extensions = listing.Entries
            .Where(e => !e.IsDirectory)
            .Select(e => e.Extension)
            .Distinct()
            .Take(12)
            .ToList();

        Console.WriteLine("  -- generic icons (SHGetFileInfo, no disk I/O) --");

        var sw = Stopwatch.StartNew();
        bool folderOk = ShellImageInterop.TryGetGenericIcon(string.Empty, true, 32, out IntPtr folderIcon);
        sw.Stop();

        Console.WriteLine($"     {"<folder>",-10} {(folderOk ? "ok" : "FAILED"),-7} {sw.Elapsed.TotalMilliseconds,6:F2} ms  {Describe(folderIcon, isIcon: true)}");
        if (folderOk) ShellImageInterop.DestroyIcon(folderIcon);

        foreach (string ext in extensions)
        {
            sw.Restart();
            bool ok = ShellImageInterop.TryGetGenericIcon(ext, false, 32, out IntPtr hIcon);
            sw.Stop();

            string label = ext.Length == 0 ? "<none>" : ext;
            Console.WriteLine($"     {label,-10} {(ok ? "ok" : "FAILED"),-7} {sw.Elapsed.TotalMilliseconds,6:F2} ms  {Describe(hIcon, isIcon: true)}");
            if (ok) ShellImageInterop.DestroyIcon(hIcon);
        }

        Console.WriteLine();
    }

    private static void ProbeTypeNames(DirectoryListing listing)
    {
        Console.WriteLine("  -- shell type names (SHGetFileInfo, no disk I/O) --");

        var extensions = listing.Entries
            .Where(e => !e.IsDirectory)
            .Select(e => e.Extension)
            .Distinct()
            .Take(8)
            .ToList();

        foreach (string ext in extensions)
        {
            bool ok = ShellImageInterop.TryGetTypeName(ext, false, out string typeName);
            string label = ext.Length == 0 ? "<none>" : ext;
            Console.WriteLine($"     {label,-10} {(ok ? "ok" : "FAILED"),-7} \"{typeName}\"");
        }

        Console.WriteLine();
    }

    private static void ProbeThumbnails(DirectoryListing listing)
    {
        Console.WriteLine("  -- per-file thumbnails (IShellItemImageFactory, real I/O) --");

        var candidates = listing.Entries
            .Where(e => !e.IsDirectory)
            .Where(e =>
            {
                var category = FileTypeCatalog.GetCategory(e);
                return category is FileCategory.Image or FileCategory.Video
                    or FileCategory.Pdf or FileCategory.Executable;
            })
            .Take(8)
            .ToList();

        if (candidates.Count == 0)
        {
            Console.WriteLine("     no image/video/pdf/exe entries here");
            Console.WriteLine();
            return;
        }

        var sw = new Stopwatch();
        foreach (var entry in candidates)
        {
            var flags = FileTypeCatalog.GetCategory(entry) == FileCategory.Executable
                ? ShellImageInterop.ThumbnailFlags.IconOnly
                : ShellImageInterop.ThumbnailFlags.ThumbnailOnly | ShellImageInterop.ThumbnailFlags.BiggerSizeOk;

            sw.Restart();
            bool ok = ShellImageInterop.TryGetThumbnail(entry.FullPath, 48, flags, out IntPtr hBitmap);
            var pixels = ok ? ShellImageInterop.TryReadBitmap(hBitmap) : null;
            sw.Stop();

            string detail = pixels is null
                ? "no pixels"
                : $"{pixels.Width}x{pixels.Height} alpha={pixels.HasAlpha} nonblank={CountNonBlank(pixels)}";

            string name = entry.Name.Length > 28 ? entry.Name[..27] + "…" : entry.Name;
            Console.WriteLine($"     {name,-28} {(ok ? "ok" : "FAILED"),-7} {sw.Elapsed.TotalMilliseconds,7:F1} ms  {detail}");

            if (ok) ShellImageInterop.DeleteObject(hBitmap);
        }

        Console.WriteLine();
    }

    /// <summary>
    /// Counts pixels that are not fully transparent. A handle that reads back as entirely
    /// blank means the extraction "succeeded" but produced nothing usable, which is the
    /// failure mode worth catching.
    /// </summary>
    private static int CountNonBlank(PixelBuffer buffer)
    {
        int count = 0;
        for (int i = 0; i < buffer.Bgra.Length; i += 4)
        {
            if (buffer.Bgra[i] != 0 || buffer.Bgra[i + 1] != 0 || buffer.Bgra[i + 2] != 0) count++;
        }

        return count;
    }

    /// <summary>
    /// Hammers the icon extraction from several MTA threads at once, with and without an
    /// explicit CoInitializeEx, and reports the failure counts.
    /// </summary>
    /// <remarks>
    /// The app's image workers are fresh threads that call <c>SHGetFileInfo</c> before
    /// touching any COM. If the missing apartment initialization is what makes an
    /// occasional icon come back null, the two columns below will disagree.
    /// </remarks>
    public static void RunConcurrency(int threads, int iterations)
    {
        string[] extensions = [".dll", ".exe", ".png", ".txt", ".zip", ".pdf", ".mp4", ".json"];

        Console.WriteLine($"  threads={threads} iterations={iterations} extensions={extensions.Length}");
        Console.WriteLine();

        foreach (bool explicitInit in new[] { false, true })
        {
            int failures = 0;
            int successes = 0;

            var workers = new Thread[threads];
            for (int t = 0; t < threads; t++)
            {
                workers[t] = new Thread(() =>
                {
                    if (explicitInit) ShellImageInterop.EnsureComInitialized();

                    for (int i = 0; i < iterations; i++)
                    {
                        foreach (string ext in extensions)
                        {
                            bool ok = ShellImageInterop.TryGetGenericIcon(ext, false, 32, out IntPtr hIcon);
                            if (ok)
                            {
                                Interlocked.Increment(ref successes);
                                ShellImageInterop.DestroyIcon(hIcon);
                            }
                            else
                            {
                                Interlocked.Increment(ref failures);
                            }
                        }
                    }
                });

                workers[t].SetApartmentState(ApartmentState.MTA);
            }

            var sw = Stopwatch.StartNew();
            foreach (var worker in workers) worker.Start();
            foreach (var worker in workers) worker.Join();
            sw.Stop();

            string label = explicitInit ? "with CoInitializeEx" : "no CoInitializeEx  ";
            Console.WriteLine($"  {label}  ok={successes,5}  failed={failures,5}  {sw.ElapsedMilliseconds,6} ms");
        }

        Console.WriteLine();
    }

    private static string Describe(IntPtr handle, bool isIcon) =>
        handle == IntPtr.Zero ? "null handle" : (isIcon ? "HICON" : "HBITMAP") + " 0x" + handle.ToString("X");
}
