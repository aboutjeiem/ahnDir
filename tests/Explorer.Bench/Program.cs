using System.Diagnostics;
using Explorer.Core.FileSystem;
using Explorer.Core.Model;
using Explorer.Core.Sorting;

namespace Explorer.Bench;

/// <summary>
/// Measures the scan + sort path against real directories.
/// </summary>
/// <remarks>
/// Deliberately a plain console app rather than a BenchmarkDotNet harness: the number we
/// care about is wall-clock time on a real, cold-ish directory, which is exactly what
/// BenchmarkDotNet tries to average away. Phase 1 performance budget:
/// 10,000 entries scanned and sorted in under 80 ms warm.
/// <para>
/// Usage: <c>Explorer.Bench [path ...]</c>
/// </para>
/// </remarks>
internal static class Program
{
    private const int Iterations = 5;

    private static int Main(string[] args)
    {
        // Console Main is MTA by default, which is what the shell image COM calls want.
        if (args.Length > 0 && args[0] == "--icons")
        {
            string target = args.Length > 1
                ? args[1]
                : Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);

            Console.WriteLine("Explorer.Bench -- shell image interop probe");
            Console.WriteLine();
            IconProbe.Run(target);
            return 0;
        }

        if (args.Length > 0 && args[0] == "--fileops")
        {
            string sandbox = args.Length > 1 ? args[1] : Path.GetTempPath();
            Console.WriteLine("Explorer.Bench -- shell file operations");
            Console.WriteLine();
            return FileOpProbe.Run(sandbox);
        }

        if (args.Length > 0 && args[0] == "--sensors")
        {
            Console.WriteLine("Explorer.Bench -- what Windows tells an unelevated program about the hardware");
            Console.WriteLine();
            SensorProbe.Run();
            return 0;
        }

        if (args.Length > 0 && args[0] == "--filter")
        {
            Console.WriteLine("Explorer.Bench -- quick filter");
            Console.WriteLine();
            FilterProbe.Run();
            return 0;
        }

        if (args.Length > 0 && args[0] == "--icons-mt")
        {
            Console.WriteLine("Explorer.Bench -- concurrent icon extraction");
            Console.WriteLine();
            IconProbe.RunConcurrency(threads: 3, iterations: 12);
            return 0;
        }

        string[] targets = args.Length > 0
            ? args
            : [
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                Environment.GetFolderPath(Environment.SpecialFolder.Windows) + @"\System32",
              ];

        Console.WriteLine($"Explorer.Bench -- {Iterations} iterations per target");
        Console.WriteLine($"Runtime: {Environment.Version}  OS build: {Environment.OSVersion.Version.Build}");
        Console.WriteLine();

        foreach (string target in targets)
        {
            if (!Directory.Exists(target))
            {
                Console.WriteLine($"  skipped (not found): {target}");
                continue;
            }

            Measure(target);
        }

        return 0;
    }

    private static void Measure(string path)
    {
        var options = ScanOptions.Default;

        // Warm up: first touch pays for the directory metadata cache, and reporting that
        // as the steady-state number would be misleading.
        var warm = DirectoryScanner.Scan(path, options);

        double scanBest = double.MaxValue, scanTotal = 0;
        double sortBest = double.MaxValue, sortTotal = 0;

        for (int i = 0; i < Iterations; i++)
        {
            var sw = Stopwatch.StartNew();
            var listing = DirectoryScanner.Scan(path, options);
            sw.Stop();

            double scanMs = sw.Elapsed.TotalMilliseconds;
            scanBest = Math.Min(scanBest, scanMs);
            scanTotal += scanMs;

            var list = (List<FsEntry>)listing.Entries;
            sw.Restart();
            EntrySort.Sort(list, SortSpec.Default);
            sw.Stop();

            double sortMs = sw.Elapsed.TotalMilliseconds;
            sortBest = Math.Min(sortBest, sortMs);
            sortTotal += sortMs;
        }

        Console.WriteLine(path);
        Console.WriteLine($"  entries      {warm.Count:N0}  ({warm.FolderCount:N0} folders, {warm.FileCount:N0} files)");
        Console.WriteLine($"  scan         best {scanBest,7:F2} ms   avg {scanTotal / Iterations,7:F2} ms");
        Console.WriteLine($"  sort         best {sortBest,7:F2} ms   avg {sortTotal / Iterations,7:F2} ms");
        Console.WriteLine($"  scan+sort    best {scanBest + sortBest,7:F2} ms");
        if (warm.HasError) Console.WriteLine($"  error        {warm.Error}");
        Console.WriteLine();
    }
}
