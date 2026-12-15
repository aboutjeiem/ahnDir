using System.Diagnostics;
using System.Globalization;
using System.IO.Enumeration;
using System.Text;
using System.Text.RegularExpressions;
using Explorer.Core.Util;

namespace Explorer.Core.Backup;

public enum BackupChangeKind { Added, Deleted, Changed }

public enum BackupStatus { Completed, CompletedWithErrors, Cancelled }

/// <summary>One file or folder of a tree, by its path relative to the tree's root.</summary>
public sealed record BackupItem(string RelativePath, bool IsDirectory, long Size, DateTime ModifiedUtc);

/// <summary>A difference between the source now and the previous backup.</summary>
public sealed record BackupChange(BackupChangeKind Kind, string RelativePath, bool IsDirectory, BackupItem? Before, BackupItem? After);

/// <summary>
/// What a backup will do, worked out before anything is copied: the folder it will make,
/// the backup it is compared with, and what changed since.
/// </summary>
public sealed record BackupPlan(
    string Source,
    string TargetRoot,
    string Destination,
    string? Previous,
    IReadOnlyList<BackupItem> Items,
    IReadOnlyList<BackupChange> Changes,
    IReadOnlyList<string> Skipped,
    long TotalBytes,

    /// <summary>What the source scan left out, so the log can say so.</summary>
    BackupExclusions? Exclude = null)
{
    public int FileCount => Items.Count(i => !i.IsDirectory);
    public int FolderCount => Items.Count(i => i.IsDirectory);
    public int Count(BackupChangeKind kind) => Changes.Count(c => c.Kind == kind);
}

public sealed record BackupProgress(int FilesDone, int FilesTotal, long BytesDone, long BytesTotal, string? Current);

public sealed record BackupError(string RelativePath, string Message);

public sealed record BackupResult(
    BackupPlan Plan,
    BackupStatus Status,
    string Comment,
    DateTime StartedLocal,
    DateTime FinishedLocal,
    int FilesCopied,
    long BytesCopied,
    IReadOnlyList<BackupError> Errors)
{
    public string LogFile => Path.Combine(Plan.Destination, BackupEngine.LogFileName);
}

/// <summary>A backup as its log describes it, for the history list and for picking the previous one.</summary>
public sealed record BackupRecord(
    string Folder, BackupStatus Status, DateTime StartedLocal, string Comment,
    int Added, int Deleted, int Changed, int Errors);

/// <summary>
/// Backs a folder up into a dated folder beside the earlier backups, and says what changed.
/// </summary>
/// <remarks>
/// <para>
/// <b>Layout.</b> Every backup is a full copy in a folder of its own under the target,
/// named after the day: <c>2026-11-21</c>, then <c>2026-11-21_2</c> for a second one that
/// day. Each holds a <c>backup.log</c>, which starts with a few <c># key: value</c> lines
/// for the app to read back (status, start, comment, counts) and goes on in the user's
/// language for people.
/// </para>
/// <para>
/// <b>Comparing.</b> The source is compared with the most recent <em>completed</em>
/// backup in the target, by relative path, size and modified time (2 s apart counts as
/// the same, for FAT and exFAT targets, which keep time to 2 s). A cancelled backup is
/// incomplete, so it is never the baseline. The comparison is with what is actually in
/// that folder, not with what a log says was copied, so a file that failed to copy last
/// time shows as added now.
/// </para>
/// <para>
/// <b>Copying.</b> <see cref="File.Copy(string, string)"/> per file, into a folder that did
/// not exist a moment ago, so there is never a conflict to resolve and the shell's
/// copy engine (and its dialogs) would add nothing but the loss of a per-file result for
/// the log. <c>CopyFile</c> keeps the modified time and attributes, which the next
/// comparison relies on. Junctions and other reparse points are not followed; they are
/// listed as skipped.
/// </para>
/// </remarks>
public static class BackupEngine
{
    public const string LogFileName = "backup.log";

    /// <summary>The log's words when the caller supplies none (the app passes its own language).</summary>
    public static readonly IReadOnlyDictionary<string, string> EnglishWords = new Dictionary<string, string>
    {
        ["Started"] = "Started",
        ["Finished"] = "Finished",
        ["Status"] = "Result",
        ["Source"] = "Source",
        ["Destination"] = "Backed up to",
        ["Comment"] = "Comment",
        ["ComparedWith"] = "Compared with",
        ["FirstBackup"] = "(first backup)",
        ["Copied"] = "Copied",
        ["CopiedValue"] = "{0} of {1} files, {2}",
        ["Added"] = "Added",
        ["Deleted"] = "Deleted",
        ["Changed"] = "Changed",
        ["Errors"] = "Errors",
        ["Excluded"] = "Left out",
        ["Skipped"] = "Skipped (links not followed, or unreadable)",
        ["StatusCompleted"] = "Completed",
        ["StatusCompletedWithErrors"] = "Completed with errors",
        ["StatusCancelled"] = "Cancelled (incomplete)",
    };

    private static readonly Regex FolderName = new(@"^\d{4}-\d{2}-\d{2}(_\d+)?$", RegexOptions.CultureInvariant);
    private static readonly TimeSpan SameTime = TimeSpan.FromSeconds(2);

    // ---------------------------------------------------------------- checks

    /// <summary>
    /// Why a backup cannot run, as a string key the app words (S_Backup_Err_*), or null.
    /// </summary>
    public static string? Validate(string? source, string? targetRoot)
    {
        if (string.IsNullOrWhiteSpace(source) || !Directory.Exists(source)) return "S_Backup_Err_NoSource";
        if (string.IsNullOrWhiteSpace(targetRoot)) return "S_Backup_Err_NoTarget";

        string from, to;
        try
        {
            from = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
            to = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetRoot));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return "S_Backup_Err_NoTarget";
        }

        // A target inside the source would copy each backup into the next, forever.
        if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase)) return "S_Backup_Err_TargetInSource";
        if (to.StartsWith(from.EndsWith('\\') ? from : from + "\\", StringComparison.OrdinalIgnoreCase))
            return "S_Backup_Err_TargetInSource";

        return null;
    }

    /// <summary>The folder name for a backup made on <paramref name="today"/>.</summary>
    public static string NextFolderName(string targetRoot, DateTime today)
    {
        string name = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (!Directory.Exists(Path.Combine(targetRoot, name))) return name;

        for (int n = 2; ; n++)
        {
            string next = name + "_" + n.ToString(CultureInfo.InvariantCulture);
            if (!Directory.Exists(Path.Combine(targetRoot, next))) return next;
        }
    }

    // ---------------------------------------------------------------- history

    /// <summary>Every backup this app made under the target, newest first.</summary>
    public static IReadOnlyList<BackupRecord> History(string? targetRoot)
    {
        var records = new List<BackupRecord>();
        if (string.IsNullOrWhiteSpace(targetRoot) || !Directory.Exists(targetRoot)) return records;

        try
        {
            foreach (string folder in Directory.EnumerateDirectories(targetRoot))
            {
                if (!FolderName.IsMatch(Path.GetFileName(folder))) continue;
                if (ReadRecord(folder) is { } record) records.Add(record);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An unreadable target simply has no history to show.
        }

        // Newest first; two started in the same second (the log keeps seconds) by folder
        // name, where 2026-11-21_2 comes after 2026-11-21.
        records.Sort((a, b) =>
        {
            int byTime = b.StartedLocal.CompareTo(a.StartedLocal);
            return byTime != 0 ? byTime
                : NaturalComparer.Instance.Compare(Path.GetFileName(b.Folder), Path.GetFileName(a.Folder));
        });
        return records;
    }

    /// <summary>The most recent completed backup under the target, other than <paramref name="except"/>.</summary>
    public static string? FindPrevious(string targetRoot, string? except = null)
    {
        foreach (var record in History(targetRoot))
        {
            if (record.Status == BackupStatus.Cancelled) continue;
            if (except is not null && string.Equals(record.Folder, except, StringComparison.OrdinalIgnoreCase)) continue;
            return record.Folder;
        }

        return null;
    }

    /// <summary>Reads the <c># key: value</c> lines at the top of a backup's log.</summary>
    public static BackupRecord? ReadRecord(string folder)
    {
        string log = Path.Combine(folder, LogFileName);
        if (!File.Exists(log)) return null;

        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (string line in File.ReadLines(log, Encoding.UTF8))
            {
                if (!line.StartsWith("# ", StringComparison.Ordinal)) break;
                int colon = line.IndexOf(':');
                if (colon > 2) values[line[2..colon].Trim()] = line[(colon + 1)..].Trim();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        if (!values.TryGetValue("status", out string? status) || !Enum.TryParse(status, true, out BackupStatus parsed))
            return null;

        DateTime.TryParse(values.GetValueOrDefault("started"), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeLocal, out DateTime started);

        int Number(string key) => int.TryParse(values.GetValueOrDefault(key), out int n) ? n : 0;
        return new BackupRecord(folder, parsed, started, values.GetValueOrDefault("comment") ?? string.Empty,
            Number("added"), Number("deleted"), Number("changed"), Number("errors"));
    }

    // ---------------------------------------------------------------- planning

    /// <summary>
    /// Reads the source and the previous backup and works out the changes. Nothing is
    /// written. <paramref name="now"/> names the new folder (tests pin it).
    /// </summary>
    public static BackupPlan Plan(string source, string targetRoot, DateTime now,
        CancellationToken ct = default, BackupExclusions? exclude = null)
    {
        string from = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetRoot));
        string destination = Path.Combine(root, NextFolderName(root, now));
        string? previous = Directory.Exists(root) ? FindPrevious(root) : null;

        var skipped = new List<string>();

        // The rules apply to the source only. Reading the previous backup through them
        // too would hide what it still holds, and the first run after a rule is added
        // should say plainly that those files are no longer being kept.
        var items = Scan(from, skipped, ct, exclude: exclude);
        var before = previous is null ? [] : Scan(previous, null, ct, skipLog: true);

        var changes = Compare(before, items);
        long bytes = items.Where(i => !i.IsDirectory).Sum(i => i.Size);
        return new BackupPlan(from, root, destination, previous, items, changes, skipped, bytes, exclude);
    }

    /// <summary>The added, deleted and changed rows between two scans, in path order.</summary>
    public static List<BackupChange> Compare(IReadOnlyList<BackupItem> before, IReadOnlyList<BackupItem> after)
    {
        var old = new Dictionary<string, BackupItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in before) old[item.RelativePath] = item;

        var changes = new List<BackupChange>();
        foreach (var item in after)
        {
            if (!old.Remove(item.RelativePath, out var was))
            {
                changes.Add(new BackupChange(BackupChangeKind.Added, item.RelativePath, item.IsDirectory, null, item));
                continue;
            }

            if (was.IsDirectory != item.IsDirectory)
            {
                changes.Add(new BackupChange(BackupChangeKind.Deleted, was.RelativePath, was.IsDirectory, was, null));
                changes.Add(new BackupChange(BackupChangeKind.Added, item.RelativePath, item.IsDirectory, null, item));
                continue;
            }

            if (!item.IsDirectory &&
                (was.Size != item.Size || (was.ModifiedUtc - item.ModifiedUtc).Duration() > SameTime))
            {
                changes.Add(new BackupChange(BackupChangeKind.Changed, item.RelativePath, false, was, item));
            }
        }

        foreach (var gone in old.Values)
            changes.Add(new BackupChange(BackupChangeKind.Deleted, gone.RelativePath, gone.IsDirectory, gone, null));

        changes.Sort((a, b) => string.Compare(a.RelativePath, b.RelativePath, StringComparison.OrdinalIgnoreCase));
        return changes;
    }

    private static readonly EnumerationOptions FolderOptions = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = true,
        AttributesToSkip = 0,
        ReturnSpecialDirectories = false,
    };

    private readonly record struct Entry(string Name, bool IsDirectory, bool IsReparse, long Size, DateTime ModifiedUtc);

    /// <summary>Every file and folder under a root, parents before children, reparse points not followed.</summary>
    private static List<BackupItem> Scan(string root, List<string>? skipped, CancellationToken ct,
        bool skipLog = false, BackupExclusions? exclude = null)
    {
        var items = new List<BackupItem>();
        var pending = new Stack<(string Path, string Relative)>();
        pending.Push((root, string.Empty));

        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (folder, relative) = pending.Pop();

            List<Entry> entries;
            try
            {
                entries = new FileSystemEnumerable<Entry>(folder, (ref FileSystemEntry e) => new Entry(
                    e.FileName.ToString(), e.IsDirectory, (e.Attributes & FileAttributes.ReparsePoint) != 0,
                    e.IsDirectory ? 0 : e.Length, e.LastWriteTimeUtc.UtcDateTime), FolderOptions).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                skipped?.Add(relative.Length == 0 ? "." : relative);
                continue;
            }

            entries.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
            foreach (var entry in entries)
            {
                // The previous backup's own log is not part of what was backed up.
                if (skipLog && relative.Length == 0 && !entry.IsDirectory
                    && string.Equals(entry.Name, LogFileName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // Excluded before the path is built: an excluded folder is pruned, so
                // nothing under it is read at all, which is the whole point of naming
                // a folder rather than its files.
                if (exclude is not null && !exclude.IsEmpty
                    && (entry.IsDirectory ? exclude.ExcludesFolder(entry.Name) : exclude.ExcludesFile(entry.Name)))
                {
                    continue;
                }

                string path = relative.Length == 0 ? entry.Name : relative + "\\" + entry.Name;
                if (entry.IsDirectory && entry.IsReparse)
                {
                    skipped?.Add(path);
                    continue;
                }

                items.Add(new BackupItem(path, entry.IsDirectory, entry.Size, entry.ModifiedUtc));
                if (entry.IsDirectory) pending.Push((Path.Combine(folder, entry.Name), path));
            }
        }

        // Parents first, for creating folders in order; a stable path order for the log.
        items.Sort((a, b) => string.Compare(a.RelativePath, b.RelativePath, StringComparison.OrdinalIgnoreCase));
        return items;
    }

    // ---------------------------------------------------------------- copying

    /// <summary>
    /// Copies everything in the plan into its new folder and writes the log there. Stops
    /// between files when cancelled, and still writes the log, marked cancelled.
    /// </summary>
    /// <param name="text">Words for the readable part of the log, by key; null for English.</param>
    public static BackupResult Run(
        BackupPlan plan, string? comment, IProgress<BackupProgress>? progress = null,
        CancellationToken ct = default, Func<string, string>? text = null, DateTime? started = null)
    {
        var startedLocal = started ?? DateTime.Now;
        var errors = new List<BackupError>();
        int files = 0, filesTotal = plan.FileCount;
        long bytes = 0;
        var clock = Stopwatch.StartNew();
        bool cancelled = false;

        Directory.CreateDirectory(plan.Destination);

        foreach (var item in plan.Items)
        {
            if (ct.IsCancellationRequested)
            {
                cancelled = true;
                break;
            }

            string from = Path.Combine(plan.Source, item.RelativePath);
            string to = Path.Combine(plan.Destination, item.RelativePath);
            try
            {
                if (item.IsDirectory)
                {
                    Directory.CreateDirectory(to);
                    continue;
                }

                File.Copy(from, to, overwrite: false);
                files++;
                bytes += item.Size;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                errors.Add(new BackupError(item.RelativePath, ex.Message));
            }

            if (clock.ElapsedMilliseconds >= 100)
            {
                clock.Restart();
                progress?.Report(new BackupProgress(files, filesTotal, bytes, plan.TotalBytes, item.RelativePath));
            }
        }

        progress?.Report(new BackupProgress(files, filesTotal, bytes, plan.TotalBytes, null));

        var status = cancelled ? BackupStatus.Cancelled
            : errors.Count > 0 ? BackupStatus.CompletedWithErrors
            : BackupStatus.Completed;

        var result = new BackupResult(plan, status, (comment ?? string.Empty).Trim(), startedLocal, DateTime.Now,
            files, bytes, errors);
        WriteLog(result, text ?? (key => EnglishWords.TryGetValue(key, out string? word) ? word : key));
        return result;
    }

    /// <summary>
    /// The log: machine lines first (<c># key: value</c>, read back by
    /// <see cref="ReadRecord"/>), then the same in words, then every change, skip and error.
    /// UTF-8 with a BOM so Notepad reads Korean comments and paths right.
    /// </summary>
    public static void WriteLog(BackupResult result, Func<string, string> text)
    {
        var plan = result.Plan;
        int added = plan.Count(BackupChangeKind.Added);
        int deleted = plan.Count(BackupChangeKind.Deleted);
        int changed = plan.Count(BackupChangeKind.Changed);
        string oneLineComment = result.Comment.ReplaceLineEndings(" ");

        var log = new StringBuilder();
        log.AppendLine("# ahnDir-backup: 1");
        log.AppendLine("# status: " + result.Status);
        log.AppendLine("# started: " + result.StartedLocal.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
        log.AppendLine("# comment: " + oneLineComment);
        log.AppendLine($"# added: {added}");
        log.AppendLine($"# deleted: {deleted}");
        log.AppendLine($"# changed: {changed}");
        log.AppendLine($"# errors: {result.Errors.Count}");
        log.AppendLine();

        string Line(string key, string value) => (text(key) + ":").PadRight(15) + " " + value;
        string seconds = (result.FinishedLocal - result.StartedLocal).TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture);

        log.AppendLine(Line("Started", result.StartedLocal.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)));
        log.AppendLine(Line("Finished", result.FinishedLocal.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + $"  ({seconds} s)"));
        log.AppendLine(Line("Status", text("Status" + result.Status)));
        log.AppendLine(Line("Source", plan.Source));
        log.AppendLine(Line("Destination", plan.Destination));
        log.AppendLine(Line("Comment", oneLineComment));
        log.AppendLine(Line("ComparedWith", plan.Previous ?? text("FirstBackup")));
        log.AppendLine(Line("Copied", string.Format(CultureInfo.CurrentCulture, text("CopiedValue"),
            result.FilesCopied.ToString("N0", CultureInfo.CurrentCulture), plan.FileCount.ToString("N0", CultureInfo.CurrentCulture),
            SizeFormatter.Format(result.BytesCopied))));
        log.AppendLine(Line("Added", added.ToString(CultureInfo.InvariantCulture)));
        log.AppendLine(Line("Deleted", deleted.ToString(CultureInfo.InvariantCulture)));
        log.AppendLine(Line("Changed", changed.ToString(CultureInfo.InvariantCulture)));
        log.AppendLine(Line("Errors", result.Errors.Count.ToString(CultureInfo.InvariantCulture)));

        // A backup that quietly lacks files is worse than no backup, so the rules that
        // left them out are part of the record.
        if (plan.Exclude is { IsEmpty: false } exclude)
        {
            var parts = new List<string>();
            if (exclude.Extensions.Count > 0) parts.Add("*." + string.Join(", *.", exclude.Extensions));
            if (exclude.FileNames.Count > 0) parts.Add(string.Join(", ", exclude.FileNames));
            if (exclude.FolderNames.Count > 0) parts.Add(string.Join("\\, ", exclude.FolderNames) + "\\");
            log.AppendLine(Line("Excluded", string.Join("   ", parts)));
        }

        void Section(string key, IEnumerable<string> lines)
        {
            var list = lines.ToList();
            if (list.Count == 0) return;
            log.AppendLine();
            log.AppendLine($"[{text(key)}]");
            foreach (string line in list) log.AppendLine(line);
        }

        string Slash(BackupChange c) => c.IsDirectory ? c.RelativePath + "\\" : c.RelativePath;

        Section("Added", plan.Changes.Where(c => c.Kind == BackupChangeKind.Added).Select(c => "+ " + Slash(c)));
        Section("Deleted", plan.Changes.Where(c => c.Kind == BackupChangeKind.Deleted).Select(c => "- " + Slash(c)));
        Section("Changed", plan.Changes.Where(c => c.Kind == BackupChangeKind.Changed).Select(c => "~ " + c.RelativePath
            + $"  ({SizeFormatter.Format(c.Before!.Size)} -> {SizeFormatter.Format(c.After!.Size)}, "
            + $"{c.Before.ModifiedUtc.ToLocalTime():yyyy-MM-dd HH:mm} -> {c.After.ModifiedUtc.ToLocalTime():yyyy-MM-dd HH:mm})"));
        Section("Skipped", plan.Skipped.Select(s => "? " + s));
        Section("Errors", result.Errors.Select(e => "! " + e.RelativePath + ": " + e.Message));

        File.WriteAllText(result.LogFile, log.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
    }
}
