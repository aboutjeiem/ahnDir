using System.Runtime.InteropServices;

namespace Explorer.Shell;

/// <summary>
/// The shell's own drive notifications: a drive added or removed, a disc inserted or
/// taken out. What File Explorer redraws "This PC" from.
/// </summary>
/// <remarks>
/// <para>
/// <c>WM_DEVICECHANGE</c> already covers most drives, but not every moment that matters.
/// A mounted ISO is a virtual CD drive: its letter arrives first and its "disc" a moment
/// later, and the second step raises no device message at all -- a drive list read in
/// between keeps showing a drive with no label and no size. The shell does announce that
/// step (<c>SHCNE_MEDIAINSERTED</c>), and the same registration covers drives added and
/// removed through the shell, so the two sources together leave no gap.
/// </para>
/// <para>
/// Registered with <c>SHChangeNotifyRegister</c> on the window: the shell posts a message
/// when a drive event happens, and nothing runs in between. The message only says
/// "something about the drives changed"; the drive list is read again, coalesced with the
/// device messages, so which drive it was does not matter.
/// </para>
/// </remarks>
public static class DriveNotifications
{
    private const int ShcneMediaInserted = 0x00000020;
    private const int ShcneMediaRemoved = 0x00000040;
    private const int ShcneDriveRemoved = 0x00000080;
    private const int ShcneDriveAdd = 0x00000100;
    private const int ShcneDriveAddGui = 0x00010000;

    private const int ShcnrfInterruptLevel = 0x0001;
    private const int ShcnrfShellLevel = 0x0002;

    private const int CsidlDesktop = 0x0000;

    /// <summary>The drive events asked for.</summary>
    public const int Events = ShcneMediaInserted | ShcneMediaRemoved | ShcneDriveRemoved | ShcneDriveAdd | ShcneDriveAddGui;

    [StructLayout(LayoutKind.Sequential)]
    private struct ShChangeNotifyEntry
    {
        public IntPtr Pidl;
        [MarshalAs(UnmanagedType.Bool)] public bool Recursive;
    }

    /// <summary>
    /// Asks the shell to post <paramref name="message"/> to the window on any drive event.
    /// Returns the registration id, or 0 when the shell refused.
    /// </summary>
    public static uint Register(IntPtr hwnd, int message)
    {
        if (hwnd == IntPtr.Zero) return 0;
        if (SHGetSpecialFolderLocation(IntPtr.Zero, CsidlDesktop, out IntPtr desktop) != 0) return 0;

        try
        {
            var entry = new ShChangeNotifyEntry { Pidl = desktop, Recursive = true };
            return SHChangeNotifyRegister(hwnd, ShcnrfShellLevel | ShcnrfInterruptLevel, Events, message, 1, ref entry);
        }
        finally
        {
            // The shell keeps its own copy of the entry.
            Marshal.FreeCoTaskMem(desktop);
        }
    }

    public static void Unregister(uint id)
    {
        if (id != 0) SHChangeNotifyDeregister(id);
    }

    /// <summary>
    /// Announces a disc inserted into a drive, as the shell would. For the self-test: it
    /// goes to every registered window, and Explorer only redraws that drive.
    /// </summary>
    public static void AnnounceMediaInserted(string drive)
    {
        const uint ShcnfPathW = 0x0005;
        const uint ShcnfFlush = 0x1000;
        IntPtr path = Marshal.StringToHGlobalUni(drive);
        try { SHChangeNotify(ShcneMediaInserted, ShcnfPathW | ShcnfFlush, path, IntPtr.Zero); }
        finally { Marshal.FreeHGlobal(path); }
    }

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
