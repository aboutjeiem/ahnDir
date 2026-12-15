using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Explorer.App.Settings;

namespace Explorer.App;

/// <summary>
/// One window per profile: opening one starts the app again on it, and a profile already
/// open is brought forward instead of opened twice.
/// </summary>
internal static class ProfileWindows
{
    /// <summary>"ahnDir" for the default profile, "ahnDir - name" for any other.</summary>
    public static string TitleFor(string id)
    {
        if (id == ProfileStore.DefaultId) return "ahnDir";
        return "ahnDir - " + (ProfileStore.Find(id)?.Name ?? id);
    }

    /// <summary>
    /// Starts the app on <paramref name="id"/> in a window of its own. The new process
    /// inherits this one's environment, so a scratch data folder carries over. If that
    /// profile is already open, the new process brings that window forward and leaves.
    /// </summary>
    public static bool Open(string id)
    {
        string? exe = Environment.ProcessPath;
        if (exe is null) return false;

        try
        {
            var start = new ProcessStartInfo(exe) { UseShellExecute = false };
            start.ArgumentList.Add("--profile");
            start.ArgumentList.Add(id);
            Process.Start(start);
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException)
        {
            return false;
        }
    }

    /// <summary>Brings forward the window already running <paramref name="id"/>, if there is one.</summary>
    public static void ActivateRunning(string id)
    {
        string title = TitleFor(id);
        string name = Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? "ahnDir");
        int self = Environment.ProcessId;

        foreach (var process in Process.GetProcessesByName(name))
        {
            using (process)
            {
                if (process.Id == self || process.MainWindowHandle == IntPtr.Zero) continue;
                if (!string.Equals(process.MainWindowTitle, title, StringComparison.Ordinal)) continue;

                if (IsIconic(process.MainWindowHandle)) ShowWindow(process.MainWindowHandle, SwRestore);
                SetForegroundWindow(process.MainWindowHandle);
                return;
            }
        }
    }

    /// <summary>Whether some process has this profile open (it holds the profile's claim).</summary>
    public static bool IsOpenElsewhere(string id)
    {
        if (id == ProfileStore.Current) return true;

        using var claim = ProfileStore.Claim(id);
        return claim is null;
    }

    private const int SwRestore = 9;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hwnd, int command);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hwnd);
}
