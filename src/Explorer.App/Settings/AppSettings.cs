using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Explorer.Core.Sorting;

namespace Explorer.App.Settings;

/// <summary>How the panels are arranged.</summary>
public enum PanelLayout
{
    Single,
    Columns2,
    Rows2,
    Columns3,
    Grid4,

    /// <summary>Three panels: a full-height panel on the left, two stacked on the right.</summary>
    MainLeft3,

    /// <summary>Three panels: two stacked on the left, a full-height panel on the right.</summary>
    MainRight3,
}

/// <summary>Which function-key convention the panels follow.</summary>
public enum KeyScheme
{
    /// <summary>File Explorer: F5 refresh, F6 switch panel.</summary>
    Windows,

    /// <summary>Total Commander: F5 copy, F6 move, F7 new folder, F8 delete, Tab switches panel.</summary>
    Commander,
}

/// <summary>A backup profile: a name, the folder backed up, and where its backups go.</summary>
public sealed class BackupProfileData
{
    public string Name { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    public string Target { get; set; } = string.Empty;

    /// <summary>What this profile leaves out. Absent in a file written before them.</summary>
    public List<string> ExcludeExtensions { get; set; } = [];
    public List<string> ExcludeFileNames { get; set; } = [];
    public List<string> ExcludeFolderNames { get; set; } = [];
}

/// <summary>A saved search: its name, the searches pinned under it, and the query.</summary>
public sealed class SearchFavoriteData
{
    public string Name { get; set; } = string.Empty;
    public string Query { get; set; } = string.Empty;
    public List<string> Pinned { get; set; } = [];
}

public sealed class BookmarkData
{
    public string Label { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
}

/// <summary>The tabs one panel slot had open when the window closed.</summary>
public sealed class SlotState
{
    public List<string> Tabs { get; set; } = [];
    public int Selected { get; set; }

    /// <summary>
    /// Pin and colour for each tab, matched to <see cref="Tabs"/> by position.
    /// </summary>
    /// <remarks>
    /// A second list rather than a richer element type for Tabs, so that a settings file
    /// written before this existed still loads: the paths keep their old shape and this
    /// simply comes back empty. Entries beyond the end are treated as unpinned and
    /// uncoloured.
    /// </remarks>
    public List<TabState> TabStates { get; set; } = [];

    /// <summary>
    /// How large this panel drew itself, in percent. 100 unless the user zoomed it, and
    /// never read as less: an older settings file has no value here at all, which must
    /// not come back as a panel scaled to nothing.
    /// </summary>
    public int Zoom { get; set; } = 100;
}

/// <summary>Per-tab marks that survive a restart.</summary>
public sealed class TabState
{
    public bool Pinned { get; set; }
    public string? Color { get; set; }

    /// <summary>
    /// How this tab was sorted. The defaults are the app's own, so a settings file
    /// written before this existed comes back sorted by name as it always was.
    /// </summary>
    /// <remarks>
    /// The grouping is deliberately not here. That is remembered per folder, in
    /// <see cref="AppSettings.FolderViews"/>, and the folder has the last word on it:
    /// storing it twice would let a restored tab and the folder it opens disagree.
    /// </remarks>
    public SortKey Sort { get; set; } = SortKey.Name;

    public bool SortDescending { get; set; }

    /// <summary>
    /// Which view this tab was drawing: the Details grid, or one of the icon views. Unlike
    /// the grouping, this is per tab rather than per folder -- it says how the user wants
    /// to read, not what this particular folder holds -- and <see cref="PanelViewMode.Details"/>
    /// is the enum's own default, so a settings file written before the views existed comes
    /// back as the grid it was.
    /// </summary>
    public PanelViewMode View { get; set; } = PanelViewMode.Details;
}

/// <summary>Everything that survives a restart.</summary>
public sealed class AppSettings
{
    public PanelLayout Layout { get; set; } = PanelLayout.Columns2;
    public KeyScheme KeyScheme { get; set; } = KeyScheme.Windows;

    /// <summary>
    /// Shortcut that opens a terminal in the active panel's folder (e.g. "Ctrl+Shift+T").
    /// Empty disables the shortcut.
    /// </summary>
    public string TerminalShortcut { get; set; } = "Ctrl+Shift+T";

    /// <summary>Shortcut that copies the selection to the other panel. Empty disables it.</summary>
    public string CopyToOtherShortcut { get; set; } = "Alt+C";

    /// <summary>Shortcut that moves the selection to the other panel. Empty disables it.</summary>
    public string MoveToOtherShortcut { get; set; } = "Alt+M";

    /// <summary>Shortcut that opens the search window. Empty disables it.</summary>
    public string SearchShortcut { get; set; } = "Ctrl+E";

    /// <summary>Shortcut that opens the backup window. Empty disables it.</summary>
    public string BackupShortcut { get; set; } = "Ctrl+Shift+B";

    /// <summary>
    /// Whether rows may render a content preview instead of their type icon.
    /// </summary>
    /// <remarks>
    /// Off by default, and the one setting here that is about cost rather than taste: a
    /// thumbnail is a shell call per file, where an icon is one call per extension for the
    /// whole folder. The app therefore starts in the cheap mode and the user opts in.
    /// </remarks>
    public bool ShowThumbnails { get; set; }

    /// <summary>
    /// Whether a video or song starts playing as soon as Quick Look shows it. On by default:
    /// a preview that waits for a click felt slow. Off suits paging through a folder of songs
    /// with the arrow keys, where each one would otherwise start in turn.
    /// </summary>
    public bool QuickLookAutoplay { get; set; } = true;

    /// <summary>
    /// Whether Quick Look hands a spreadsheet to the Office preview handler instead of
    /// reading it itself. Off by default: the app's own reader opens in milliseconds,
    /// starts no Excel, and scrolls at once -- the Office preview answers the wheel only
    /// after a click inside it has taken the keyboard focus, which Quick Look does not
    /// hand over of its own accord.
    /// On, the preview is the richer one, with the formatting, merged cells and charts.
    /// An .xls, which the app cannot read, goes to the handler either way.
    /// </summary>
    public bool QuickLookExcelPreview { get; set; }

    /// <summary>Whether hidden and system files are listed. Off, as in File Explorer.</summary>
    public bool ShowHiddenItems { get; set; }

    /// <summary>Whether the folder background right-click menu includes the View submenu.</summary>
    public bool ContextMenuView { get; set; } = true;

    /// <summary>Whether the folder background right-click menu includes the Sort by submenu.</summary>
    public bool ContextMenuSort { get; set; } = true;

    /// <summary>Whether the folder background right-click menu includes the Group by submenu.</summary>
    public bool ContextMenuGroup { get; set; } = true;

    public bool SidebarVisible { get; set; } = true;

    /// <summary>
    /// Whether quick access ends with the Recycle Bin: how much is in it, opening it in File
    /// Explorer and emptying it. On by default; while off, the bin is neither read nor
    /// watched.
    /// </summary>
    public bool ShowRecycleBin { get; set; } = true;

    /// <summary>
    /// Which language the app's own words are in. Windows' own words -- type names, the
    /// native context menu, Properties -- follow Windows whatever this says.
    /// </summary>
    public AppLanguage Language { get; set; } = AppLanguage.System;

    public List<BookmarkData> Bookmarks { get; set; } = [];

    /// <summary>Backup profiles (a source and a target folder each), in the user's order.</summary>
    public List<BackupProfileData> BackupProfiles { get; set; } = [];

    /// <summary>Searches the user saved, with the names they gave them, in their order.</summary>
    public List<SearchFavoriteData> SearchFavorites { get; set; } = [];

    /// <summary>
    /// Saved searches as they were before they had names: bare queries. Read once and
    /// folded into <see cref="SearchFavorites"/>, never written back.
    /// </summary>
    /// <remarks>
    /// A new key rather than a new shape under the old one: a file holding the old string
    /// list would fail to read as objects, and a settings file that fails to read is set
    /// aside wholesale, tabs and bookmarks with it.
    /// </remarks>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? SavedSearches { get; set; }
    public List<SlotState> Session { get; set; } = [];

    /// <summary>
    /// Folders the user chose a grouping for, least recently chosen first.
    /// </summary>
    /// <remarks>
    /// Only folders with an actual choice on them are here, and at most
    /// <see cref="FolderViewStore.MaxFolders"/> of them; see that class for why.
    /// </remarks>
    public List<FolderView> FolderViews { get; set; } = [];

    /// <summary>Where the window was last time, or null on a first run.</summary>
    public WindowPlacement? Window { get; set; }
}

/// <summary>
/// The window's position and size, in device-independent units.
/// </summary>
/// <remarks>
/// DIPs rather than pixels, because that is what WPF's Left, Top, Width and Height use;
/// storing physical pixels would move the window when the display scaling changes.
/// <para>
/// When the window is maximized these hold the bounds it would restore to, not the
/// maximized frame, so un-maximizing after a restart gives back the size the user had
/// actually chosen. Minimized is never recorded: a window that was minimized on exit
/// comes back normal rather than hidden on the taskbar with no way to tell why.
/// </para>
/// </remarks>
public sealed class WindowPlacement
{
    public double Left { get; set; }
    public double Top { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public bool Maximized { get; set; }
}

/// <summary>
/// Loads and saves <see cref="AppSettings"/> as JSON.
/// </summary>
/// <remarks>
/// <para>
/// Written only when something the user chose changes (a bookmark, the layout, the key
/// scheme) and once on close for the open tabs and the window placement. Never on a timer.
/// </para>
/// <para>
/// Location: <c>%LOCALAPPDATA%\ahnDir\settings.json</c>, or the folder in the
/// <c>EXPLORER_DATA_DIR</c> environment variable, which the self-test and screenshot runs
/// use so they never touch the user's real settings. The portable layout (settings
/// beside the exe) is phase 7. Saving goes through a temporary file and a replace, so a
/// crash mid-write cannot leave half a file behind.
/// </para>
/// </remarks>
public static class SettingsStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>When set, nothing is written. Used by the self-test.</summary>
    public static bool ReadOnly { get; set; }

    /// <summary>Why the last <see cref="Load"/> fell back to defaults, or null.</summary>
    public static string? LastLoadError { get; private set; }

    /// <summary>
    /// The running profile's folder: the app's data folder for the default profile, a
    /// folder under it for any other (see <see cref="ProfileStore"/>).
    /// </summary>
    public static string DataDirectory => ProfileStore.DirectoryOf(ProfileStore.Current);

    public static string FilePath => Path.Combine(DataDirectory, "settings.json");

    public static AppSettings Load()
    {
        LastLoadError = null;
        try
        {
            if (!File.Exists(FilePath)) return new AppSettings();

            var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Options);
            return settings ?? new AppSettings();
        }
        catch (Exception ex)
        {
            // A corrupt or hand-edited file must not stop the app from starting -- and must
            // not be silently overwritten by defaults on the next save either. Set it aside
            // so the user's bookmarks can still be recovered by hand.
            LastLoadError = ex.GetType().Name + ": " + ex.Message;
            try
            {
                if (!ReadOnly) File.Copy(FilePath, Path.Combine(DataDirectory, "settings.bad.json"), overwrite: true);
            }
            catch (Exception)
            {
                // Best effort.
            }

            return new AppSettings();
        }
    }

    public static void Save(AppSettings settings)
    {
        if (ReadOnly) return;

        try
        {
            Directory.CreateDirectory(DataDirectory);

            string temp = FilePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(settings, Options));
            File.Move(temp, FilePath, overwrite: true);
        }
        catch (Exception)
        {
            // Losing a settings write is not worth interrupting the user over.
        }
    }
}
