using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Explorer.Shell;

/// <summary>What the Recycle Bin holds, across every drive.</summary>
public readonly record struct RecycleBinState(long Items, long Bytes)
{
    public bool IsEmpty => Items == 0;
}

/// <summary>
/// The Recycle Bin as the sidebar shows it: how much is in it, emptying it, opening it,
/// and being told when it changes. All of it through the shell's own calls.
/// </summary>
/// <remarks>
/// <para>
/// There is no "is the Recycle Bin on" switch to read. Each drive has its own "don't move
/// files to the Recycle Bin" setting (stored in an undocumented registry key), removable
/// drives and network shares have no bin at all, and a policy (<c>NoRecycleFiles</c>,
/// documented) can turn it off everywhere. Only the policy is read here: it is the one
/// that makes the whole entry meaningless. The per-drive answers the shell gives itself,
/// at the moment of a delete, by asking whether to delete permanently.
/// </para>
/// <para>
/// <c>SHQueryRecycleBin</c> with no root sums the bins of every drive. It reads the bin
/// folders to do so, which on a large bin or a slow disk is not instant, so callers ask
/// on a worker.
/// </para>
/// </remarks>
public static class RecycleBin
{
    /// <summary>The Recycle Bin's shell folder, as File Explorer opens it.</summary>
    public const string ShellPath = "shell:RecycleBinFolder";

    private const int CsidlBitBucket = 0x000a;

    private const int ShcnrfInterruptLevel = 0x0001;
    private const int ShcnrfShellLevel = 0x0002;

    /// <summary>
    /// Every event, on the bin and below it. The shell announces an item arriving in or
    /// leaving the bin against the bin's own folder, and only things that happen to the
    /// bin reach this registration -- a file deleted elsewhere is reported to it only as
    /// the item it becomes in the bin.
    /// </summary>
    private const int ShcneAllEvents = 0x7FFFFFFF;

    [StructLayout(LayoutKind.Sequential)]
    private struct ShQueryRbInfo
    {
        public int Size;
        public long Bytes;
        public long Items;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ShChangeNotifyEntry
    {
        public IntPtr Pidl;
        [MarshalAs(UnmanagedType.Bool)] public bool Recursive;
    }

    /// <summary>Items and bytes in every drive's bin, or null when the shell would not say.</summary>
    public static RecycleBinState? Query()
    {
        var info = new ShQueryRbInfo { Size = Marshal.SizeOf<ShQueryRbInfo>() };
        int hr = SHQueryRecycleBinW(null, ref info);
        return hr < 0 ? null : new RecycleBinState(info.Items, info.Bytes);
    }

    /// <summary>Whether policy has turned the Recycle Bin off for this user.</summary>
    public static bool IsDisabledByPolicy()
    {
        const string key = @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer";
        return ReadPolicy(Registry.CurrentUser, key) || ReadPolicy(Registry.LocalMachine, key);

        static bool ReadPolicy(RegistryKey hive, string path)
        {
            try
            {
                using var policies = hive.OpenSubKey(path);
                return policies?.GetValue("NoRecycleFiles") is int value && value != 0;
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Empties every drive's bin. The shell asks first, with its own dialog, shows its
    /// progress and plays its sound, as File Explorer does. Returns false when nothing was
    /// emptied: the user said no, or the bin was already empty.
    /// </summary>
    /// <remarks>
    /// There is deliberately no silent form: nothing in this app, the self-test included,
    /// has any business emptying the user's bin without asking.
    /// </remarks>
    public static bool Empty(IntPtr owner) => SHEmptyRecycleBinW(owner, null, 0) >= 0;

    /// <summary>Opens the Recycle Bin in File Explorer, where items are restored.</summary>
    public static void Open()
    {
        Process.Start(new ProcessStartInfo("explorer.exe", ShellPath) { UseShellExecute = true });
    }

    /// <summary>
    /// Asks the shell to post <paramref name="message"/> to the window whenever anything in
    /// the bin changes. Returns the registration id, or 0 when the shell refused.
    /// </summary>
    public static uint Register(IntPtr hwnd, int message)
    {
        if (hwnd == IntPtr.Zero) return 0;
        if (SHGetSpecialFolderLocation(IntPtr.Zero, CsidlBitBucket, out IntPtr bin) != 0) return 0;

        try
        {
            var entry = new ShChangeNotifyEntry { Pidl = bin, Recursive = true };
            return SHChangeNotifyRegister(hwnd, ShcnrfShellLevel | ShcnrfInterruptLevel, ShcneAllEvents, message, 1, ref entry);
        }
        finally
        {
            Marshal.FreeCoTaskMem(bin);
        }
    }

    public static void Unregister(uint id)
    {
        if (id != 0) SHChangeNotifyDeregister(id);
    }

    /// <summary>
    /// Announces that the bin's contents changed, as the shell would. For the self-test,
    /// which must not put anything into the user's own bin to find out.
    /// </summary>
    public static void AnnounceChanged()
    {
        const int ShcneUpdateDir = 0x00001000;
        const uint ShcnfIdList = 0x0000;
        const uint ShcnfFlush = 0x1000;

        if (SHGetSpecialFolderLocation(IntPtr.Zero, CsidlBitBucket, out IntPtr bin) != 0) return;
        try { SHChangeNotify(ShcneUpdateDir, ShcnfIdList | ShcnfFlush, bin, IntPtr.Zero); }
        finally { Marshal.FreeCoTaskMem(bin); }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBinW(string? rootPath, ref ShQueryRbInfo info);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBinW(IntPtr hwnd, string? rootPath, uint flags);

    [DllImport("shell32.dll")]
    private static extern int SHGetSpecialFolderLocation(IntPtr hwnd, int csidl, out IntPtr pidl);

    [DllImport("shell32.dll")]
    private static extern uint SHChangeNotifyRegister(
        IntPtr hwnd, int sources, int events, int message, int entries, ref ShChangeNotifyEntry entry);

    [DllImport("shell32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SHChangeNotifyDeregister(uint id);

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int eventId, uint flags, IntPtr item1, IntPtr item2);
}
