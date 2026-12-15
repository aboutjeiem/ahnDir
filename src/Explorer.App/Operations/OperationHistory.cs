using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Explorer.App.Settings;
using Explorer.Shell.Interop;

namespace Explorer.App.Operations;

public enum OperationOutcome
{
    Succeeded,
    Aborted,
    Failed,
}

/// <summary>One recorded file operation (copy, move, delete, rename or new folder).</summary>
public sealed class OperationHistoryEntry
{
    public DateTime TimestampUtc { get; init; }
    public FileOperationKind Kind { get; init; }
    public List<string> Sources { get; init; } = [];
    public string? DestinationFolder { get; init; }
    public string? NewName { get; init; }

    /// <summary>A batch rename's new names, one per source.</summary>
    public List<string>? NewNames { get; init; }

    public bool PermanentDelete { get; init; }
    public OperationOutcome Outcome { get; init; }
    public string? Error { get; init; }

    [JsonIgnore]
    public string TimeDisplay => TimestampUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");

    [JsonIgnore]
    public string ActionDisplay
    {
        get
        {
            string baseAction = Kind switch
            {
                FileOperationKind.Copy => Loc.Text("S_History_Kind_Copy"),
                FileOperationKind.Move => Loc.Text("S_History_Kind_Move"),
                FileOperationKind.Delete => Loc.Text(PermanentDelete ? "S_History_Kind_DeletePerm" : "S_History_Kind_Delete"),
                FileOperationKind.Rename => Loc.Text("S_History_Kind_Rename"),
                FileOperationKind.NewFolder => Loc.Text("S_History_Kind_NewFolder"),
                _ => Kind.ToString(),
            };

            return Outcome switch
            {
                OperationOutcome.Aborted => $"{baseAction} ({Loc.Text("S_History_Status_Aborted")})",
                OperationOutcome.Failed => $"{baseAction} ({Loc.Text("S_History_Status_Failed")})",
                _ => baseAction,
            };
        }
    }

    [JsonIgnore]
    public string ItemDisplay
    {
        get
        {
            if (Kind == FileOperationKind.NewFolder)
                return NewName ?? string.Empty;

            if (Sources.Count == 0)
                return string.Empty;

            string first = LeafName(Sources[0]);
            return Sources.Count == 1
                ? first
                : Loc.Format("S_History_MoreItems", first, Sources.Count - 1);
        }
    }

    [JsonIgnore]
    public string PathSummary
    {
        get
        {
            string? sourceFolder = Sources.Count > 0 ? ParentFolder(Sources[0]) : null;

            return Kind switch
            {
                FileOperationKind.Copy when Sources.Count == 1 && !string.IsNullOrEmpty(NewName) =>
                    $"{Sources[0]}  →  {CombineSafe(DestinationFolder, NewName)}",

                FileOperationKind.Copy or FileOperationKind.Move =>
                    $"{sourceFolder ?? string.Empty}  →  {DestinationFolder ?? string.Empty}",

                FileOperationKind.Rename when Sources.Count > 0 =>
                    $"{LeafName(Sources[0])}  →  {NewName ?? string.Empty}  ({sourceFolder ?? string.Empty})",

                FileOperationKind.Delete =>
                    Sources.Count == 1 ? Sources[0] : (sourceFolder ?? string.Empty),

                FileOperationKind.NewFolder =>
                    CombineSafe(DestinationFolder, NewName),

                _ => DestinationFolder ?? sourceFolder ?? string.Empty,
            };
        }
    }

    /// <summary>The most relevant folder to navigate to when the user opens this entry.</summary>
    [JsonIgnore]
    public string? TargetFolder => Kind switch
    {
        FileOperationKind.Copy or FileOperationKind.Move or FileOperationKind.NewFolder => DestinationFolder,
        FileOperationKind.Rename or FileOperationKind.Delete when Sources.Count > 0 => ParentFolder(Sources[0]),
        _ => null,
    };

    /// <summary>Multi-line full detail for the selection pane and clipboard copy.</summary>
    [JsonIgnore]
    public string DetailText
    {
        get
        {
            var sb = new StringBuilder();
            sb.Append(TimeDisplay).Append("  |  ").AppendLine(ActionDisplay);

            if (Sources.Count > 0)
            {
                sb.Append(Loc.Text("S_History_Detail_From")).AppendLine(":");
                foreach (string src in Sources)
                    sb.Append("  ").AppendLine(src);
            }

            if (Kind == FileOperationKind.Rename && NewNames is { } names && names.Count == Sources.Count)
            {
                sb.Append(Loc.Text("S_History_Detail_To")).AppendLine(":");
                for (int i = 0; i < names.Count; i++)
                    sb.Append("  ").Append(LeafName(Sources[i])).Append("  \u2192  ").AppendLine(names[i]);
            }
            else if (Kind == FileOperationKind.Rename && Sources.Count > 0 && !string.IsNullOrEmpty(NewName))
            {
                sb.Append(Loc.Text("S_History_Detail_To")).AppendLine(":");
                sb.Append("  ").AppendLine(CombineSafe(ParentFolder(Sources[0]), NewName));
            }
            else if (!string.IsNullOrEmpty(DestinationFolder))
            {
                sb.Append(Loc.Text("S_History_Detail_To")).AppendLine(":");
                string target = !string.IsNullOrEmpty(NewName)
                    ? CombineSafe(DestinationFolder, NewName)
                    : DestinationFolder;
                sb.Append("  ").AppendLine(target);
            }

            if (!string.IsNullOrWhiteSpace(Error))
            {
                sb.Append(Loc.Text("S_History_Detail_Error")).Append(": ").AppendLine(Error);
            }

            return sb.ToString().TrimEnd();
        }
    }

    public bool Matches(string? query, FileOperationKind? kindFilter)
    {
        if (kindFilter is { } kind && Kind != kind) return false;
        if (string.IsNullOrWhiteSpace(query)) return true;

        string q = query.Trim();
        if (ActionDisplay.Contains(q, StringComparison.OrdinalIgnoreCase)) return true;
        if (DestinationFolder?.Contains(q, StringComparison.OrdinalIgnoreCase) == true) return true;
        if (NewName?.Contains(q, StringComparison.OrdinalIgnoreCase) == true) return true;
        if (Error?.Contains(q, StringComparison.OrdinalIgnoreCase) == true) return true;

        foreach (string src in Sources)
        {
            if (src.Contains(q, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    private static string LeafName(string path)
    {
        string trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string name = Path.GetFileName(trimmed);
        return string.IsNullOrEmpty(name) ? path : name;
    }

    private static string? ParentFolder(string path)
    {
        string trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return Path.GetDirectoryName(trimmed);
    }

    private static string CombineSafe(string? folder, string? name)
    {
        if (string.IsNullOrEmpty(folder)) return name ?? string.Empty;
        if (string.IsNullOrEmpty(name)) return folder;
        return Path.Combine(folder, name);
    }
}

/// <summary>
/// Records every shell file operation executed by ahnDir and persists it as JSON Lines
/// in <c>history.jsonl</c> beside <c>settings.json</c>.
/// </summary>
public sealed class OperationHistory
{
    public const int MaxEntries = 500;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private static readonly Lazy<OperationHistory> Singleton = new(() =>
    {
        var history = new OperationHistory();
        history.Load();
        return history;
    });

    public static OperationHistory Instance => Singleton.Value;

    public static string FilePath => Path.Combine(SettingsStore.DataDirectory, "history.jsonl");

    /// <summary>Newest-first log entries, observable for live UI updates.</summary>
    public ObservableCollection<OperationHistoryEntry> Entries { get; } = [];

    /// <summary>Appends one executed operation to memory and disk.</summary>
    public OperationHistoryEntry Record(FileOperationRequest request, FileOperationResult result)
    {
        var outcome = !result.Succeeded
            ? OperationOutcome.Failed
            : result.Aborted
                ? OperationOutcome.Aborted
                : OperationOutcome.Succeeded;

        var entry = new OperationHistoryEntry
        {
            TimestampUtc = DateTime.UtcNow,
            Kind = request.Kind,
            Sources = [.. request.Sources],
            DestinationFolder = request.DestinationFolder,
            NewName = request.NewName,
            NewNames = request.NewNames is { } names ? [.. names] : null,
            PermanentDelete = request.PermanentDelete,
            Outcome = outcome,
            Error = result.Error,
        };

        Entries.Insert(0, entry);

        bool trimmed = false;
        while (Entries.Count > MaxEntries)
        {
            Entries.RemoveAt(Entries.Count - 1);
            trimmed = true;
        }

        if (!SettingsStore.ReadOnly)
        {
            if (trimmed) RewriteFile();
            else AppendLine(entry);
        }

        return entry;
    }

    /// <summary>Removes all recorded history from memory and disk.</summary>
    public void Clear()
    {
        Entries.Clear();
        if (SettingsStore.ReadOnly) return;

        try
        {
            if (File.Exists(FilePath)) File.Delete(FilePath);
        }
        catch (Exception)
        {
            // Best effort.
        }
    }

    /// <summary>Reloads history from disk (newest first).</summary>
    public void Load()
    {
        Entries.Clear();

        try
        {
            if (!File.Exists(FilePath)) return;

            var loaded = new List<OperationHistoryEntry>();
            foreach (string line in File.ReadLines(FilePath))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    var entry = JsonSerializer.Deserialize<OperationHistoryEntry>(line, JsonOptions);
                    if (entry is not null) loaded.Add(entry);
                }
                catch (Exception)
                {
                    // Skip corrupt lines without losing the rest of the log.
                }
            }

            // Keep the newest MaxEntries, displayed newest first.
            int start = Math.Max(0, loaded.Count - MaxEntries);
            for (int i = loaded.Count - 1; i >= start; i--)
                Entries.Add(loaded[i]);
        }
        catch (Exception)
        {
            // A missing or unreadable log must never stop the app from starting.
        }
    }

    private static void AppendLine(OperationHistoryEntry entry)
    {
        try
        {
            Directory.CreateDirectory(SettingsStore.DataDirectory);
            string json = JsonSerializer.Serialize(entry, JsonOptions);
            File.AppendAllText(FilePath, json + Environment.NewLine, Encoding.UTF8);
        }
        catch (Exception)
        {
            // Never interrupt a file operation over a history write failure.
        }
    }

    private void RewriteFile()
    {
        try
        {
            Directory.CreateDirectory(SettingsStore.DataDirectory);
            string temp = FilePath + ".tmp";
            using (var writer = new StreamWriter(temp, append: false, Encoding.UTF8))
            {
                // Persist oldest-to-newest so subsequent appends stay in chronological order.
                for (int i = Entries.Count - 1; i >= 0; i--)
                    writer.WriteLine(JsonSerializer.Serialize(Entries[i], JsonOptions));
            }

            File.Move(temp, FilePath, overwrite: true);
        }
        catch (Exception)
        {
            // Best effort.
        }
    }
}
