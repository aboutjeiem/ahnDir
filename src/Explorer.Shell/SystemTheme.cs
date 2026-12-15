using Microsoft.Win32;

namespace Explorer.Shell;

/// <summary>Reads the current Windows light/dark preference.</summary>
/// <remarks>
/// Read once at startup and then on the broadcast theme-change message. Polling the
/// registry on a timer is the kind of background chatter that keeps a process from ever
/// going fully idle, which is exactly what we are trying to avoid.
/// </remarks>
public static class SystemTheme
{
    private const string PersonalizeKey =
        @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    /// <summary>True when apps should use a dark theme. Defaults to light on failure.</summary>
    public static bool IsDarkMode()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PersonalizeKey);
            if (key?.GetValue("AppsUseLightTheme") is int appsUseLightTheme)
                return appsUseLightTheme == 0;
        }
        catch (Exception)
        {
            // Locked-down or missing key: fall through to light.
        }

        return false;
    }
}
