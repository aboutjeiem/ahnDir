using System.Diagnostics;
using Explorer.Core.Model;
using Explorer.Core.Sorting;

namespace Explorer.Bench;

/// <summary>
/// Times the quick filter against synthetic listings.
/// </summary>
/// <remarks>
/// The panel deliberately runs the filter on every keystroke with no debounce. That is only
/// a reasonable choice if a worst-case listing filters well inside a frame, so the claim
/// gets measured rather than assumed. Synthetic entries are used so the numbers do not
/// depend on having a 50,000-file folder lying around.
/// </remarks>
internal static class FilterProbe
{
    private const int Iterations = 20;

    public static void Run()
    {
        foreach (int count in new[] { 1_000, 10_000, 50_000, 200_000 })
        {
            var entries = Synthesize(count);

            Console.WriteLine($"  {count:N0} entries");
            Measure(entries, "a", "common letter");
            Measure(entries, "report", "word");
            Measure(entries, "zzzznomatch", "no match");
            Console.WriteLine();
        }
    }

    private static void Measure(List<FsEntry> entries, string filter, string label)
    {
        // Warm up so the first run does not report JIT time as filter time.
        var warm = EntryFilter.Apply(entries, filter);

        double best = double.MaxValue;
        double total = 0;

        for (int i = 0; i < Iterations; i++)
        {
            var sw = Stopwatch.StartNew();
            var result = EntryFilter.Apply(entries, filter);
            sw.Stop();

            // Touch the result so nothing can be optimised away.
            if (result.Count < 0) throw new InvalidOperationException();

            double ms = sw.Elapsed.TotalMilliseconds;
            best = Math.Min(best, ms);
            total += ms;
        }

        Console.WriteLine(
            $"     {label,-16} \"{filter,-12}\" matched {warm.Count,7:N0}   " +
            $"best {best,6:F2} ms   avg {total / Iterations,6:F2} ms");
    }

    private static List<FsEntry> Synthesize(int count)
    {
        string[] stems = ["report", "invoice", "photo", "backup", "notes", "archive", "data", "image"];
        string[] extensions = [".txt", ".png", ".pdf", ".zip", ".mp4", ".docx"];

        var entries = new List<FsEntry>(count);
        var now = DateTime.UtcNow;

        for (int i = 0; i < count; i++)
        {
            string name = stems[i % stems.Length] + "_" + i.ToString("D6") + extensions[i % extensions.Length];
            entries.Add(new FsEntry(name, @"C:\synthetic", false, i, now, now, FileAttributes.Normal));
        }

        return entries;
    }
}
