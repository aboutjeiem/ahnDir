using System.IO;
using System.Runtime.InteropServices;

namespace Explorer.App.Diagnostics;

/// <summary>
/// <c>EXPLORER_DEVICE_LOG=&lt;file&gt;</c>: every WM_DEVICECHANGE the window receives and
/// every drive list it loads, with times, for finding a drive the sidebar did not notice.
/// </summary>
internal static class DeviceLog
{
    private static readonly string? File =
        Environment.GetEnvironmentVariable("EXPLORER_DEVICE_LOG") is { Length: > 0 } path ? path : null;

    public static void Line(string text)
    {
        if (File is null) return;
        try { System.IO.File.AppendAllText(File, DateTime.Now.ToString("HH:mm:ss.fff ") + text + Environment.NewLine); }
        catch (IOException) { }
    }

    public static void Message(int code, IntPtr lParam)
    {
        if (File is null) return;

        string detail = string.Empty;
        if (lParam != IntPtr.Zero && code is 0x8000 or 0x8004)
        {
            // DEV_BROADCAST_HDR: size, device type, reserved; a volume adds its unit mask and flags.
            int type = Marshal.ReadInt32(lParam, 4);
            detail = $" type={type}";
            if (type == 2)
            {
                uint mask = (uint)Marshal.ReadInt32(lParam, 12);
                short flags = Marshal.ReadInt16(lParam, 16);
                var letters = Enumerable.Range(0, 26).Where(i => (mask & (1u << i)) != 0).Select(i => (char)('A' + i));
                detail += $" volume={string.Concat(letters)} flags={flags}";
            }
        }

        Line($"WM_DEVICECHANGE 0x{code:X4}{detail}");
    }
}
