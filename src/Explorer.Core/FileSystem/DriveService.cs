namespace Explorer.Core.FileSystem;

public sealed record DriveEntry(
    string Path,
    string Label,
    DriveType Type,
    bool IsReady,
    long TotalBytes,
    long FreeBytes)
{
    public double UsedFraction =>
        TotalBytes > 0 ? Math.Clamp(1d - (double)FreeBytes / TotalBytes, 0d, 1d) : 0d;
}

/// <summary>Enumerates local and mapped drives for the sidebar.</summary>
/// <remarks>
/// Always call <see cref="GetDrivesAsync"/>. Reading <c>DriveInfo.TotalSize</c> on a
/// disconnected network drive or an empty optical drive can block for seconds, and
/// doing that on the UI thread is a classic file-manager hang. Each drive is probed
/// inside its own try/catch so one bad drive cannot take out the whole list.
/// </remarks>
public static class DriveService
{
    public static Task<List<DriveEntry>> GetDrivesAsync(CancellationToken ct = default)
        => Task.Run(() => GetDrives(ct), ct);

    public static List<DriveEntry> GetDrives(CancellationToken ct = default)
    {
        var result = new List<DriveEntry>(8);

        DriveInfo[] drives;
        try
        {
            drives = DriveInfo.GetDrives();
        }
        catch (Exception)
        {
            return result;
        }

        // A network drive is asked about on a worker of its own, all of them at once, and
        // given up on after the probe timeout: one share on a NAS that is switched off
        // would otherwise hold the whole list back for the 21 s an SMB connect takes to
        // fail. The local drives are answered meanwhile, in order.
        var pending = new Dictionary<int, Task<DriveEntry>>();
        var entries = new DriveEntry?[drives.Length];

        for (int i = 0; i < drives.Length; i++)
        {
            ct.ThrowIfCancellationRequested();

            var drive = drives[i];
            var type = DriveType.Unknown;
            try { type = drive.DriveType; } catch (Exception) { }

            if (type == DriveType.Network)
                pending[i] = Task.Run(() => Probe(drive, DriveType.Network), CancellationToken.None);
            else
                entries[i] = Probe(drive, type);
        }

        // One deadline for all of them: they run side by side, so the list waits for the
        // slowest once, not for each in turn.
        long deadline = Environment.TickCount64 + (long)NetworkPaths.ProbeTimeout.TotalMilliseconds;
        foreach (var (index, task) in pending)
        {
            ct.ThrowIfCancellationRequested();

            int left = (int)Math.Max(0, deadline - Environment.TickCount64);
            entries[index] = task.Wait(left)
                ? task.Result
                : Unready(drives[index].Name, DriveType.Network);
        }

        foreach (var entry in entries)
            if (entry is not null) result.Add(entry);

        return result;
    }

    private static DriveEntry Probe(DriveInfo drive, DriveType type)
    {
        string path = drive.Name;
        try
        {
            if (!drive.IsReady) return Unready(path, type);

            long total = drive.TotalSize;
            long free = drive.AvailableFreeSpace;
            return new DriveEntry(path, Label(path, type, drive.VolumeLabel), type, true, total, free);
        }
        catch (Exception)
        {
            // Unreadable drive: still list it so the user can see it exists.
            return Unready(path, type);
        }
    }

    private static DriveEntry Unready(string path, DriveType type) =>
        new(path, Label(path, type, null), type, false, 0, 0);

    /// <summary>
    /// "Data (D:)", or for a network drive the way File Explorer writes it:
    /// "share (\\server) (Z:)", which says where it goes even while it is disconnected.
    /// </summary>
    private static string Label(string path, DriveType type, string? volumeLabel)
    {
        string letter = path.TrimEnd(Path.DirectorySeparatorChar);

        if (type == DriveType.Network && NetworkPaths.RemoteNameOf(letter) is { Length: > 0 } remote)
        {
            int cut = remote.LastIndexOf('\\');
            if (cut > 2)
                return remote[(cut + 1)..] + " (" + remote[..cut] + ") (" + letter + ")";
        }

        return string.IsNullOrWhiteSpace(volumeLabel)
            ? FallbackLabel(type) + " (" + letter + ")"
            : volumeLabel + " (" + letter + ")";
    }

    private static string FallbackLabel(DriveType type) => type switch
    {
        DriveType.Fixed => "Local Disk",
        DriveType.Removable => "Removable Disk",
        DriveType.Network => "Network Drive",
        DriveType.CDRom => "DVD Drive",
        DriveType.Ram => "RAM Disk",
        _ => "Drive",
    };
}
