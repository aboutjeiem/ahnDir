using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace Explorer.App.Diagnostics;

/// <summary>
/// What a crash leaves behind: one record per unhandled exception in <c>crash.log</c>,
/// beside settings.json, and the open tabs saved before the process goes.
/// </summary>
/// <remarks>
/// <para>
/// The app had neither. A preview that threw where nothing was listening took the window
/// down with no sign of why -- the Windows event log holds a faulting module and nothing
/// a reader of this code can use -- and because the session is written only in
/// <c>OnClosing</c>, the user's tabs went with it. Nothing here prevents a crash. It
/// makes one answerable afterwards and cheap to come back from.
/// </para>
/// <para>
/// The preview thread is the one place an exception is swallowed: it runs nothing but
/// preview handler calls, so a loose exception there means one preview failed, not that
/// the app is unsound. Everywhere else the process is left to die, because carrying on
/// from a state nobody understands is worse than restarting with the tabs intact.
/// </para>
/// </remarks>
public static class CrashLog
{
    public const string FileName = "crash.log";

    /// <summary>
    /// The log is read by hand and only the newest records matter, so it is capped rather
    /// than rotated: a file nobody can open is the same as no file.
    /// </summary>
    private const int MaxChars = 64 * 1024;

    private static int _installed;
    private static int _rescued;

    /// <summary>
    /// Saves what a crash would otherwise lose -- the open tabs. Set by the main window,
    /// which owns the session; null in a window made by a test.
    /// </summary>
    public static Action? Rescue { get; set; }

    /// <summary>
    /// What the app was doing, written into the record: the file being previewed. Without
    /// it a stack from the preview thread never says which file provoked it.
    /// </summary>
    public static string? Context { get; set; }

    /// <summary>Hooks the three places an exception can end the process. Call once.</summary>
    public static void Install()
    {
        if (Interlocked.Exchange(ref _installed, 1) != 0) return;

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            Record("background thread", e.ExceptionObject as Exception);
            SaveWhatIsLeft();
        };

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            // Not fatal -- .NET drops these -- but the previews are started with a
            // discarded task (`_ = ShowSheetAsync(...)`), so one that throws leaves an
            // empty window and no other trace at all.
            Record("abandoned task", e.Exception);
            e.SetObserved();
        };

        if (Application.Current is { } app)
        {
            app.DispatcherUnhandledException += (_, e) =>
            {
                Record("UI thread", e.Exception);
                SaveWhatIsLeft();
            };
        }
    }

    /// <summary>Appends one record, if there is anywhere to write it.</summary>
    public static void Record(string source, Exception? exception)
    {
        // The self-test sets ReadOnly: a test must not leave crash records in a real
        // data folder, and its own sandbox is thrown away anyway.
        if (Settings.SettingsStore.ReadOnly) return;

        try
        {
            Write(Settings.SettingsStore.DataDirectory,
                Format(source, exception, DateTime.Now, Context));
        }
        catch (Exception)
        {
            // Best effort by definition: this runs while the app is already failing.
        }
    }

    /// <summary>One record: when, where from, what was on screen, and the exception.</summary>
    public static string Format(string source, Exception? exception, DateTime at, string? context)
    {
        var text = new StringBuilder();
        text.Append("---- ").Append(at.ToString("yyyy-MM-dd HH:mm:ss")).Append("  ").Append(source);
        if (!string.IsNullOrEmpty(context)) text.Append("  [").Append(context).Append(']');
        text.AppendLine();
        text.AppendLine(exception?.ToString() ?? "(no exception object)");
        text.AppendLine();
        return text.ToString();
    }

    /// <summary>Appends <paramref name="record"/> to the log in <paramref name="directory"/>.</summary>
    public static void Write(string directory, string record)
    {
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, FileName);
        string kept = File.Exists(path) ? Trim(File.ReadAllText(path)) : string.Empty;
        File.WriteAllText(path, kept + record);
    }

    /// <summary>
    /// Drops the oldest records once the log is too long, always on a record boundary so
    /// no half stack is left at the top.
    /// </summary>
    public static string Trim(string existing)
    {
        if (existing.Length <= MaxChars) return existing;

        int cut = existing.IndexOf("---- ", existing.Length - (MaxChars / 2), StringComparison.Ordinal);
        return cut < 0 ? string.Empty : existing[cut..];
    }

    /// <summary>
    /// Saves the session once, from whichever thread is dying. A crash loses the tabs
    /// otherwise: they are written in the main window's <c>OnClosing</c>, which a crash
    /// never reaches.
    /// </summary>
    private static void SaveWhatIsLeft()
    {
        if (Interlocked.Exchange(ref _rescued, 1) != 0) return;

        var rescue = Rescue;
        if (rescue is null) return;

        try
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null || dispatcher.CheckAccess())
            {
                rescue();
            }
            else
            {
                // The UI thread may itself be gone or wedged; two seconds and no more,
                // because the process is on its way out either way.
                dispatcher.Invoke(rescue, DispatcherPriority.Send,
                    CancellationToken.None, TimeSpan.FromSeconds(2));
            }
        }
        catch (Exception)
        {
            // A failure here would hide the crash that is already being recorded.
        }
    }
}
