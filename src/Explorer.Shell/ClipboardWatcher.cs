using System.Runtime.InteropServices;

namespace Explorer.Shell;

/// <summary>
/// Event-driven clipboard change notification, with no polling.
/// </summary>
/// <remarks>
/// <para>
/// <c>AddClipboardFormatListener</c> makes the system post <c>WM_CLIPBOARDUPDATE</c> to a
/// window whenever any process changes the clipboard. The window's message hook forwards
/// that message to <see cref="WmClipboardUpdate"/> handling, which is the only time the
/// clipboard is looked at -- idle CPU stays at zero.
/// </para>
/// <para>
/// <see cref="ContainsFiles"/> uses <c>IsClipboardFormatAvailable</c> rather than
/// <c>OpenClipboard</c>/<c>Clipboard.GetDataObject</c>. It never takes the clipboard lock,
/// so it cannot fail because another process holds the clipboard open, and it never
/// forces a delay-rendering source to produce its data just so we can enable a button.
/// </para>
/// </remarks>
public static class ClipboardWatcher
{
    public const int WmClipboardUpdate = 0x031D;

    private const uint CfHdrop = 15;

    /// <summary>Registers <paramref name="hwnd"/> for <c>WM_CLIPBOARDUPDATE</c>.</summary>
    public static bool TryAttach(IntPtr hwnd)
    {
        try
        {
            return hwnd != IntPtr.Zero && AddClipboardFormatListener(hwnd);
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static void Detach(IntPtr hwnd)
    {
        try
        {
            if (hwnd != IntPtr.Zero) RemoveClipboardFormatListener(hwnd);
        }
        catch (Exception)
        {
            // The window is going away anyway.
        }
    }

    /// <summary>True when the clipboard offers <c>CF_HDROP</c> -- a file list we could paste.</summary>
    public static bool ContainsFiles()
    {
        try
        {
            return IsClipboardFormatAvailable(CfHdrop);
        }
        catch (Exception)
        {
            return false;
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsClipboardFormatAvailable(uint format);
}
