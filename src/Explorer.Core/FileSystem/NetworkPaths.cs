using System.ComponentModel;
using System.Runtime.InteropServices;
using Explorer.Core.Model;

namespace Explorer.Core.FileSystem;

/// <summary>What a path turned out to be when it was looked at.</summary>
public enum PathKind
{
    Missing,
    Directory,
    File,

    /// <summary>A network path that did not answer in time. It may well exist.</summary>
    Unreachable,
}

/// <summary>
/// UNC paths, mapped drives and the shares of a server.
/// </summary>
/// <remarks>
/// <para>
/// The one thing that makes a network path different from a local one is how long a
/// question about it can take. <c>Directory.Exists</c> on a server that is switched off
/// waits for the SMB connect to time out: 21 s, measured, for an address nobody answers
/// and 1.25 s for a host name that does not resolve. Asked on the UI thread -- a restored
/// tab, a typed address -- that is a frozen window. So everything here that touches a
/// network path does it on a worker, under a timeout, and says "unreachable" rather than
/// "missing" when the time runs out: a NAS that is asleep has not lost its folders.
/// </para>
/// <para>
/// Telling the two kinds of path apart costs nothing: a UNC path says so in its first
/// two characters, and a mapped drive is <c>GetDriveType</c>, which reads the local
/// drive table and never goes to the server.
/// </para>
/// </remarks>
public static class NetworkPaths
{
    /// <summary>How long a probe of a network path waits before calling it unreachable.</summary>
    public static TimeSpan ProbeTimeout { get; set; } = TimeSpan.FromSeconds(4);

    /// <summary>True for <c>\\server\share\...</c> and <c>\\server</c>; false for <c>\\?\</c> and <c>\\.\</c>.</summary>
    public static bool IsUnc(string? path)
    {
        if (path is null || path.Length < 3) return false;
        if (!IsSeparator(path[0]) || !IsSeparator(path[1])) return false;
        if (path[2] is '?' or '.' && (path.Length == 3 || IsSeparator(path[3]))) return false;
        return !IsSeparator(path[2]);
    }

    /// <summary>
    /// A bare server, <c>\\server</c>: not a folder to Windows, but a list of shares to us.
    /// </summary>
    public static bool IsServerRoot(string? path)
    {
        if (!IsUnc(path)) return false;
        string trimmed = path!.TrimEnd('\\', '/');
        return trimmed.IndexOfAny(['\\', '/'], 2) < 0;
    }

    /// <summary><c>\\server</c> for any UNC path, or null.</summary>
    public static string? ServerOf(string? path)
    {
        if (!IsUnc(path)) return null;
        int end = path!.IndexOfAny(['\\', '/'], 2);
        return end < 0 ? path.TrimEnd('\\', '/') : path[..end];
    }

    /// <summary><c>\\server\share</c> for a UNC path below a share, or null.</summary>
    public static string? ShareOf(string? path)
    {
        if (!IsUnc(path) || IsServerRoot(path)) return null;
        string root = Path.GetPathRoot(path!) ?? string.Empty;
        return root.TrimEnd('\\', '/');
    }

    /// <summary>
    /// True when <paramref name="path"/> lives on another machine: a UNC path, or a drive
    /// letter mapped to one. Never touches the network.
    /// </summary>
    public static bool IsNetwork(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        if (IsUnc(path)) return true;

        if (path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':')
            return GetDriveTypeW(path[0] + @":\") == DriveRemote;

        return false;
    }

    /// <summary>
    /// What <paramref name="path"/> is. Always runs off the calling thread so neither a
    /// sleeping local/USB disk, a cloud mount, nor a down network share can block the UI;
    /// network paths additionally give up after <see cref="ProbeTimeout"/>.
    /// </summary>
    public static Task<PathKind> ProbeAsync(string path, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(path)) return Task.FromResult(PathKind.Missing);

        // A server has no attributes of its own to read. Whether it answers is the
        // listing's business, which runs on a worker and reports its own error.
        if (IsServerRoot(path)) return Task.FromResult(PathKind.Directory);

        if (!IsNetwork(path)) return Task.Run(() => Probe(path), ct);

        return ProbeNetworkAsync(path, ct);
    }

    private static async Task<PathKind> ProbeNetworkAsync(string path, CancellationToken ct)
    {
        // The probe itself cannot be cancelled -- the wait is inside the SMB client -- so a
        // timed-out one is left to finish on its own and its answer is dropped.
        var probe = Task.Run(() => Probe(path), CancellationToken.None);
        try
        {
            return await probe.WaitAsync(ProbeTimeout, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return PathKind.Unreachable;
        }
    }

    private static PathKind Probe(string path)
    {
        try
        {
            if (Directory.Exists(path)) return PathKind.Directory;
            if (File.Exists(path)) return PathKind.File;
        }
        catch (Exception)
        {
            // Treated as missing, the same as Directory.Exists would.
        }

        return PathKind.Missing;
    }

    // ---------------------------------------------------------------- shares

    /// <summary>
    /// Lists the disk shares of <paramref name="server"/> (<c>\\server</c>) as folder rows,
    /// the way File Explorer shows a server. Blocking: called from the scanner's worker.
    /// </summary>
    /// <remarks>
    /// <c>NetShareEnum</c> at level 1 needs no rights beyond reaching the server, which is
    /// why it is level 1: level 2 and up would ask for administrator. Printers, IPC$ and
    /// the like are left out; the administrative shares (C$, ADMIN$) are hidden shares and
    /// follow the panel's hidden-files setting, as File Explorer's address bar does.
    /// </remarks>
    public static DirectoryListing ListShares(string server, bool includeHidden)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        string root = server.TrimEnd('\\', '/');
        var entries = new List<FsEntry>();

        int status = NetShareEnum(root, 1, out IntPtr buffer, MaxPreferredLength,
            out int read, out _, IntPtr.Zero);

        try
        {
            if (status is not (0 or ErrorMoreData))
            {
                sw.Stop();
                return new DirectoryListing(root, entries, 0, 0, 0, sw.Elapsed,
                    new Win32Exception(status).Message, status);
            }

            int size = Marshal.SizeOf<ShareInfo1>();
            for (int i = 0; i < read; i++)
            {
                var info = Marshal.PtrToStructure<ShareInfo1>(buffer + i * size);
                if (info.NetName is null) continue;

                uint kind = info.Type & ShareTypeMask;
                bool special = (info.Type & ShareSpecial) != 0;
                if (kind != ShareDisk) continue;

                var attributes = FileAttributes.Directory;
                if (special || info.NetName.EndsWith('$'))
                {
                    if (!includeHidden) continue;
                    attributes |= FileAttributes.Hidden;
                }

                entries.Add(new FsEntry(info.NetName, root, true, 0, default, default, attributes));
            }
        }
        finally
        {
            if (buffer != IntPtr.Zero) NetApiBufferFree(buffer);
        }

        sw.Stop();
        return new DirectoryListing(root, entries, entries.Count, 0, 0, sw.Elapsed, null);
    }

    /// <summary>
    /// The <c>\\server\share</c> a mapped drive letter points at, from the local
    /// connection table (no network), or null.
    /// </summary>
    public static string? RemoteNameOf(string drive)
    {
        if (drive.Length < 2 || drive[1] != ':') return null;

        var buffer = new char[512];
        int length = buffer.Length;
        int status = WNetGetConnectionW(drive[..2], buffer, ref length);

        // ERROR_CONNECTION_UNAVAIL (1201): a remembered drive that is not connected right
        // now. The name is still returned, and it is exactly what the sidebar wants.
        if (status is not (0 or ErrorConnectionUnavail)) return null;

        int end = Array.IndexOf(buffer, '\0');
        return new string(buffer, 0, end < 0 ? buffer.Length : end);
    }

    /// <summary>
    /// True for the Win32 errors that mean "these credentials will not do", which a
    /// connect with the user's own name and password can fix.
    /// </summary>
    public static bool IsCredentialError(int win32Error) => win32Error is
        ErrorAccessDenied or ErrorInvalidPassword or ErrorLogonFailure or
        ErrorAccountRestriction or ErrorPasswordExpired or ErrorAccountDisabled or
        ErrorNoSuchLogonSession or ErrorNotAuthenticated;

    private static bool IsSeparator(char c) => c is '\\' or '/';

    // ---------------------------------------------------------------- interop

    private const uint DriveRemote = 4;
    private const int MaxPreferredLength = -1;
    private const int ErrorMoreData = 234;
    private const int ErrorConnectionUnavail = 1201;

    private const int ErrorAccessDenied = 5;
    private const int ErrorInvalidPassword = 86;
    private const int ErrorLogonFailure = 1326;
    private const int ErrorAccountRestriction = 1327;
    private const int ErrorPasswordExpired = 1330;
    private const int ErrorAccountDisabled = 1331;
    private const int ErrorNoSuchLogonSession = 1312;
    private const int ErrorNotAuthenticated = 1244;

    private const uint ShareTypeMask = 0xFF;
    private const uint ShareDisk = 0;
    private const uint ShareSpecial = 0x80000000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShareInfo1
    {
        public string? NetName;
        public uint Type;
        public string? Remark;
    }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetShareEnum(
        string serverName, int level, out IntPtr buffer, int preferredMaxLength,
        out int entriesRead, out int totalEntries, IntPtr resumeHandle);

    [DllImport("netapi32.dll")]
    private static extern int NetApiBufferFree(IntPtr buffer);

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetGetConnectionW(string localName, [Out] char[] remoteName, ref int length);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetDriveTypeW(string rootPathName);
}
