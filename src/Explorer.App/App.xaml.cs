using System;
using System.Windows;
using Explorer.Shell;

namespace Explorer.App;

public partial class App : Application
{
    /// <summary>Held for the life of the process: this profile is open here.</summary>
    private System.Threading.Mutex? _profileClaim;

    protected override void OnExit(ExitEventArgs e)
    {
        _profileClaim?.Dispose();
        base.OnExit(e);
    }

    /// <summary>Whether the app is currently rendering the dark palette.</summary>
    public static bool IsDark { get; private set; }

    /// <summary>
    /// Picks the startup palette: <c>--theme light|dark</c> overrides the system setting.
    /// </summary>
    /// <remarks>
    /// An override is useful in its own right, and it is the only way to compare the two
    /// palettes on one machine without changing the user's Windows setting. It also makes
    /// the Mica backdrop testable: in dark mode the Mica base and the solid fallback are
    /// both near #202020 by design, so only the light palette shows the difference.
    /// </remarks>
    private static bool ResolveStartupTheme(string[] args)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (!string.Equals(args[i], "--theme", StringComparison.OrdinalIgnoreCase)) continue;

            string value = args[i + 1];
            if (string.Equals(value, "light", StringComparison.OrdinalIgnoreCase)) return false;
            if (string.Equals(value, "dark", StringComparison.OrdinalIgnoreCase)) return true;
            break;
        }

        return SystemTheme.IsDarkMode();
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Before anything else can fail. Without this an unhandled exception ends the
        // process leaving nothing to read and takes the open tabs with it.
        Diagnostics.CrashLog.Install();

#if DEBUG
        EnableBindingDiagnostics();
#endif

        ApplyPalette(ResolveStartupTheme(e.Args));

        // The profile this window runs, then a claim on it: two windows saving one profile
        // would overwrite each other's tabs. A second launch brings the first one forward.
        Settings.ProfileStore.Use(Settings.ProfileStore.ParseArgument(e.Args));
        bool selfTest = false;
#if DEBUG
        selfTest = Diagnostics.SelfTest.ShouldRun(e.Args, out _);
#endif
        if (!selfTest)
        {
            _profileClaim = Settings.ProfileStore.Claim(Settings.ProfileStore.Current);
            if (_profileClaim is null)
            {
                ProfileWindows.ActivateRunning(Settings.ProfileStore.Current);
                Shutdown();
                return;
            }
        }

        // Explorer.exe [leftPath] [rightPath] -- opens the panels somewhere specific,
        // the same way a shell "open in" verb or a shortcut would want to.
        var window = new MainWindow(e.Args);
        window.Show();
    }

    /// <summary>
    /// Swaps the palette dictionary in place.
    /// </summary>
    /// <remarks>
    /// Replacing one merged dictionary is far cheaper than clearing and rebuilding the
    /// whole resource tree, and because every colour is consumed via DynamicResource the
    /// live visual tree just repaints. Both palette files must define exactly the same
    /// keys or this leaves holes.
    /// </remarks>
    public static void ApplyPalette(bool dark)
    {
        IsDark = dark;

        // Keep native Win32/shell popup menus (TrackPopupMenuEx) in sync with the active
        // app theme, both at startup before the main window exists and on live toggles.
        WindowBackdrop.TrySetMenuDarkMode(dark);

        var merged = Current.Resources.MergedDictionaries;

        // Drop every palette already merged, wherever it sits. The previous version
        // assigned to a fixed index, which silently degraded into an Insert when the
        // collection was still empty at startup: the app then ran with BOTH palettes
        // merged ([Dark | Light | Controls]) and the later one won, so a dark system
        // theme rendered a light window under a dark title bar.
        for (int i = merged.Count - 1; i >= 0; i--)
        {
            string? source = merged[i].Source?.OriginalString;
            if (source is not null &&
                source.Contains("Themes/Palette.", StringComparison.OrdinalIgnoreCase))
            {
                merged.RemoveAt(i);
            }
        }

        // Appended last on purpose: for duplicate keys the last dictionary wins, so this
        // also beats anything the Fluent ThemeMode machinery merges on our behalf.
        merged.Add(new ResourceDictionary
        {
            Source = new Uri(dark ? "Themes/Palette.Dark.xaml" : "Themes/Palette.Light.xaml", UriKind.Relative),
        });
    }

#if DEBUG
    /// <summary>
    /// Dumps the merged resource dictionaries and the colour a palette key actually
    /// resolves to.
    /// </summary>
    /// <remarks>
    /// <see cref="ApplyPalette"/> swaps the dictionary at a fixed index, which is only
    /// correct while nothing else inserts into the same collection. If the resolved
    /// background disagrees with <see cref="IsDark"/>, two palettes are merged at once and
    /// the later one is winning.
    /// </remarks>
    public static string DescribeResources()
    {
        var sources = new List<string>();
        foreach (var dictionary in Current.Resources.MergedDictionaries)
            sources.Add(dictionary.Source?.OriginalString ?? "(inline)");

        string background = Current.TryFindResource("AppFallbackBackgroundBrush") is System.Windows.Media.SolidColorBrush brush
            ? brush.Color.ToString()
            : "unresolved";

        // The Fluent theme brings its own window-level fill. Listing the candidates is how
        // we find which key has to be neutralised for a backdrop to show through.
        var candidates = new List<string>();
        foreach (var dictionary in Current.Resources.MergedDictionaries)
        {
            if (dictionary.Source?.OriginalString.Contains("Fluent", StringComparison.OrdinalIgnoreCase) != true)
                continue;

            foreach (object key in dictionary.Keys)
            {
                string name = key.ToString() ?? string.Empty;
                if (!name.Contains("Background", StringComparison.OrdinalIgnoreCase)) continue;
                if (!name.Contains("Application", StringComparison.OrdinalIgnoreCase) &&
                    !name.Contains("Window", StringComparison.OrdinalIgnoreCase) &&
                    !name.Contains("Layer", StringComparison.OrdinalIgnoreCase)) continue;

                string value = dictionary[key] is System.Windows.Media.SolidColorBrush b
                    ? b.Color.ToString()
                    : dictionary[key]?.GetType().Name ?? "null";

                candidates.Add($"{name}={value}");
            }
        }

        return $"IsDark={IsDark} resolvedFallbackBg={background} merged=[{string.Join(" | ", sources)}]"
               + $"\n#   fluent window-ish background keys: {string.Join(", ", candidates)}";
    }

    /// <summary>
    /// Mirrors WPF data-binding warnings into a log file next to the temp directory.
    /// </summary>
    /// <remarks>
    /// Binding failures are silent at runtime and never reach stderr, so a typo in a
    /// path just renders an empty cell. Debug builds write them somewhere greppable.
    /// </remarks>
    private static void EnableBindingDiagnostics()
    {
        try
        {
            string logPath = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(), "explorer-binding-errors.log");
            System.IO.File.Delete(logPath);

            var listener = new System.Diagnostics.TextWriterTraceListener(logPath)
            {
                TraceOutputOptions = System.Diagnostics.TraceOptions.None,
            };

            System.Diagnostics.PresentationTraceSources.Refresh();
            System.Diagnostics.PresentationTraceSources.DataBindingSource.Listeners.Add(listener);
            System.Diagnostics.PresentationTraceSources.DataBindingSource.Switch.Level =
                System.Diagnostics.SourceLevels.Warning;

            System.Diagnostics.PresentationTraceSources.ResourceDictionarySource.Listeners.Add(listener);
            System.Diagnostics.PresentationTraceSources.ResourceDictionarySource.Switch.Level =
                System.Diagnostics.SourceLevels.Warning;

            // Also on the plain Trace listeners, so our own Trace.WriteLine diagnostics
            // land in the same file. The PresentationTraceSources registrations above only
            // capture WPF's own warnings.
            System.Diagnostics.Trace.Listeners.Add(listener);
            System.Diagnostics.Trace.AutoFlush = true;

            // Written unconditionally so the file always exists: "no log" would otherwise
            // be indistinguishable from "diagnostics failed to attach".
            listener.WriteLine($"# binding diagnostics attached {DateTime.Now:O}");
            listener.Flush();
        }
        catch (Exception)
        {
            // Diagnostics must never stop the app from starting.
        }
    }
#endif
}
