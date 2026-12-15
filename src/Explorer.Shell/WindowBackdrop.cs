using System.Runtime.InteropServices;

namespace Explorer.Shell;

public enum BackdropKind
{
    None = 1,
    Mica = 2,
    Acrylic = 3,
    MicaAlt = 4,
}

/// <summary>
/// Applies the Windows 11 system backdrop (Mica) and the immersive dark title bar to a
/// window handle.
/// </summary>
/// <remarks>
/// <para>
/// This is the whole trick behind the Windows 11 look that OneCommander and the Settings
/// app have. It is three <c>DwmSetWindowAttribute</c> calls -- no third-party theming
/// library needed and no rendering cost, because the compositor does the work.
/// </para>
/// <para>
/// Every call is version-gated and failure-tolerant. On Windows 10 the attributes simply
/// do not exist, the calls return a failure HRESULT, and the window falls back to the
/// solid theme background. That is the intended behaviour, not an error path.
/// </para>
/// </remarks>
public static partial class WindowBackdrop
{
    private const int DwmwaUseImmersiveDarkMode = 20;     // Win10 1809+
    private const int DwmwaBorderColor = 34;              // Win11 22000+
    private const int DwmwaSystemBackdropType = 38;       // Win11 22621+
    private const uint DwmwaColorDefault = 0xFFFFFFFF;

    // uxtheme.dll SetPreferredAppMode values (Win10 1903 build 18362+ and Win11).
    // Earlier 1809 builds exported AllowDarkModeForApp(bool) at the same ordinal, so
    // every uxtheme dark-menu call is gated on build >= 18362.
    private const int PreferredAppModeForceDark = 2;
    private const int PreferredAppModeForceLight = 3;

    private static bool? _menuDark;

    /// <summary>Mica needs Windows 11 22H2 (build 22621) or newer.</summary>
    public static bool SupportsBackdrop =>
        Environment.OSVersion.Version.Build >= 22621;

    /// <summary>Rounded corners and the dark title bar arrived with Windows 11 21H2.</summary>
    public static bool IsWindows11 =>
        Environment.OSVersion.Version.Build >= 22000;

    /// <summary>Win32 dark popup menus via uxtheme arrived in Windows 10 1903 (build 18362).</summary>
    public static bool SupportsDarkMenus =>
        Environment.OSVersion.Version.Build >= 18362;

    /// <summary>
    /// Switches Win32 popup and native shell context menus between dark and light mode,
    /// matching the app's own palette even when it differs from the Windows system theme.
    /// </summary>
    /// <remarks>
    /// Must be called once before the first window is created (at startup) and again
    /// whenever the user toggles themes, followed by <c>FlushMenuThemes</c> so the very
    /// next <c>TrackPopupMenuEx</c> picks up the new brushes.
    /// </remarks>
    public static bool TrySetMenuDarkMode(bool dark)
    {
        _menuDark = dark;
        if (!SupportsDarkMenus) return false;

        try
        {
            SetPreferredAppMode(dark ? PreferredAppModeForceDark : PreferredAppModeForceLight);
            FlushMenuThemes();
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Synchronizes an owner window's uxtheme dark-mode flag with the current app menu
    /// theme before showing a native popup menu.
    /// </summary>
    public static void TrySyncWindowDarkMode(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !SupportsDarkMenus || _menuDark is not { } dark) return;

        try
        {
            AllowDarkModeForWindow(hwnd, dark);
        }
        catch (Exception)
        {
            // Older or customized shell builds fall back to default menu colours.
        }
    }

    /// <summary>
    /// Sets the backdrop. Returns false when the OS does not support it, so the caller
    /// can paint a solid fallback background instead.
    /// </summary>
    public static bool TryApply(IntPtr hwnd, BackdropKind kind)
    {
        if (hwnd == IntPtr.Zero || !SupportsBackdrop) return false;

        int value = (int)kind;
        return TrySet(hwnd, DwmwaSystemBackdropType, ref value);
    }

    /// <summary>Switches the title bar (and window dark-menu flag) between light and dark.</summary>
    public static bool TrySetDarkTitleBar(IntPtr hwnd, bool dark)
    {
        if (hwnd == IntPtr.Zero) return false;

        if (SupportsDarkMenus)
        {
            try { AllowDarkModeForWindow(hwnd, dark); }
            catch (Exception) { }
        }

        int value = dark ? 1 : 0;
        return TrySet(hwnd, DwmwaUseImmersiveDarkMode, ref value);
    }

    /// <summary>
    /// Reads back the backdrop type DWM currently has for the window.
    /// </summary>
    /// <remarks>
    /// Setting the attribute returns S_OK whether or not anything ends up on screen, and
    /// another component in the process can set it again afterwards. Reading it back is
    /// the only way to tell "we asked for Mica" from "Mica is what DWM is holding".
    /// </remarks>
    public static int ReadBackdropType(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return -1;

        try
        {
            int value = -1;
            return DwmGetWindowAttribute(hwnd, DwmwaSystemBackdropType, ref value, sizeof(int)) == 0 ? value : -1;
        }
        catch (Exception)
        {
            return -1;
        }
    }

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmGetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    /// <summary>
    /// Extends the DWM frame across the whole client area, so the system backdrop is
    /// composited behind our content rather than only behind the title bar.
    /// </summary>
    /// <remarks>
    /// <c>DWMWA_SYSTEMBACKDROP_TYPE</c> on its own succeeds and still shows nothing: it
    /// tells DWM what to draw, not where. Without this call the backdrop stops at the
    /// non-client frame and the client area keeps whatever the app paints there. A margin
    /// of -1 on every side is the documented "sheet of glass" form.
    /// </remarks>
    public static bool TryExtendFrameIntoClientArea(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;

        try
        {
            var margins = new Margins { Left = -1, Right = -1, Top = -1, Bottom = -1 };
            return DwmExtendFrameIntoClientArea(hwnd, ref margins) == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>MARGINS, in the order DWM expects: left, right, top, bottom.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Margins
    {
        public int Left;
        public int Right;
        public int Top;
        public int Bottom;
    }

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref Margins margins);

    /// <summary>Lets the system draw the window border in the accent-aware default color.</summary>
    public static bool TryResetBorderColor(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !IsWindows11) return false;

        uint value = DwmwaColorDefault;
        return TrySetUInt(hwnd, DwmwaBorderColor, ref value);
    }

    private static bool TrySet(IntPtr hwnd, int attribute, ref int value)
    {
        try
        {
            return DwmSetWindowAttribute(hwnd, attribute, ref value, sizeof(int)) == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool TrySetUInt(IntPtr hwnd, int attribute, ref uint value)
    {
        try
        {
            return DwmSetWindowAttributeUInt(hwnd, attribute, ref value, sizeof(uint)) == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    [LibraryImport("dwmapi.dll", EntryPoint = "DwmSetWindowAttribute")]
    private static partial int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [LibraryImport("dwmapi.dll", EntryPoint = "DwmSetWindowAttribute")]
    private static partial int DwmSetWindowAttributeUInt(IntPtr hwnd, int attribute, ref uint value, int size);

    [LibraryImport("uxtheme.dll", EntryPoint = "#133")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AllowDarkModeForWindow(IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] bool allow);

    [LibraryImport("uxtheme.dll", EntryPoint = "#135")]
    private static partial int SetPreferredAppMode(int appMode);

    [LibraryImport("uxtheme.dll", EntryPoint = "#136")]
    private static partial void FlushMenuThemes();
}
