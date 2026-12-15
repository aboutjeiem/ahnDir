using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Explorer.App.Mvvm;
using Explorer.App.Settings;
using Explorer.Core.FileSystem;
using Explorer.Core.Util;
using Explorer.Shell;

namespace Explorer.App.ViewModels;

public sealed record ShortcutItem(string Label, string Glyph, string Path);

public sealed record BookmarkItem(string Label, string Path);

/// <summary>A backup profile: a name, the folder backed up, and the folder its backups go in.</summary>
/// <remarks>
/// The three exclusion fields are the text the user typed, not parsed lists: a record
/// with lists in it compares by reference, and this one is compared to decide whether
/// anything changed. <see cref="Core.Backup.BackupExclusions"/> parses them when a
/// backup runs, and settings.json keeps them as lists.
/// </remarks>
public sealed record BackupProfile(string Name, string Source, string Target,
    string ExcludeExtensions = "", string ExcludeFileNames = "", string ExcludeFolderNames = "");

/// <summary>
/// A saved search: what the user called it, the searches pinned beneath it, and the query
/// typed on top. Pinned searches narrow the results the way the window's pins do.
/// </summary>
public sealed record SearchFavorite(string Name, IReadOnlyList<string> Pinned, string Query)
{
    /// <summary>The whole search as one line: pins first, then the query.</summary>
    public string Description =>
        string.Join("  \u203a  ", Pinned.Append(Query).Where(part => part.Length > 0));

    /// <summary>Whether this is the same search, compared trimmed and ignoring case.</summary>
    public bool Is(IReadOnlyList<string> pinned, string query) =>
        string.Equals(Query, query.Trim(), StringComparison.OrdinalIgnoreCase)
        && Pinned.Count == pinned.Count
        && Pinned.Zip(pinned).All(p => string.Equals(p.First, p.Second.Trim(), StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Window-level state: the panel slots and their layout, the sidebar, bookmarks, the key
/// scheme and the theme.
/// </summary>
public sealed class MainViewModel : ObservableObject
{
    private readonly AppSettings _settings;

    /// <summary>How each folder was last grouped; see <see cref="FolderViewStore"/>.</summary>
    private readonly FolderViewStore _folderViews;

    /// <summary>The folder memory, so the self-test can see that it stays bounded.</summary>
    internal FolderViewStore FolderViews => _folderViews;

    /// <summary>
    /// Slots in the order they were last active, most recent first. "The other panel" for
    /// copy-to, move-to and Ctrl+Right is the most recently used slot that is not the
    /// active one -- with two panels that is simply the other one, with four it is the one
    /// you were just working in, which is what a transfer almost always wants.
    /// </summary>
    private readonly List<PanelSlotViewModel> _recency = new();

    private PanelSlotViewModel _activeSlot;
    private bool _isDarkMode;
    private bool _isSidebarVisible = true;
    private bool _isSyncBrowsing;
    private bool _syncInProgress;

    public MainViewModel(bool isDarkMode, AppSettings? settings = null)
    {
        _isDarkMode = isDarkMode;
        _settings = settings ?? new AppSettings();

        foreach (var bookmark in _settings.Bookmarks)
        {
            if (!string.IsNullOrWhiteSpace(bookmark.Path))
                Bookmarks.Add(new BookmarkItem(bookmark.Label, bookmark.Path));
        }

        foreach (var data in _settings.SearchFavorites)
        {
            var pinned = data.Pinned.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()).ToList();
            string query = data.Query?.Trim() ?? string.Empty;
            if (pinned.Count == 0 && query.Length == 0) continue;

            string name = string.IsNullOrWhiteSpace(data.Name) ? query : data.Name.Trim();
            SearchFavorites.Add(new SearchFavorite(name, pinned, query));
        }

        foreach (var data in _settings.BackupProfiles)
            BackupProfiles.Add(new BackupProfile(
                data.Name ?? string.Empty, data.Source ?? string.Empty, data.Target ?? string.Empty,
                Core.Backup.BackupExclusions.Join(data.ExcludeExtensions),
                Core.Backup.BackupExclusions.Join(data.ExcludeFileNames),
                Core.Backup.BackupExclusions.Join(data.ExcludeFolderNames)));

        // Saved searches from before they had names: each becomes one named after itself.
        if (_settings.SavedSearches is { } legacy)
        {
            foreach (string query in legacy)
            {
                if (!string.IsNullOrWhiteSpace(query) && FindFavorite([], query) is null)
                    SearchFavorites.Add(new SearchFavorite(query.Trim(), [], query.Trim()));
            }

            _settings.SavedSearches = null;
            CopyFavoritesToSettings();
        }

        _isSidebarVisible = _settings.SidebarVisible;
        _folderViews = new FolderViewStore(_settings.FolderViews);

        Layout = _settings.Layout;
        for (int i = 0; i < SlotCount(Layout); i++) Slots.Add(CreateSlot(i));

        _activeSlot = Slots[0];
        _activeSlot.IsActive = true;
        _recency.AddRange(Slots);
        UpdateTransferTarget();

        ToggleThemeCommand = new RelayCommand(() => IsDarkMode = !IsDarkMode);
        ToggleSidebarCommand = new RelayCommand(() => IsSidebarVisible = !IsSidebarVisible);
        FocusOtherPanelCommand = new RelayCommand(FocusNextSlot);
        OpenInOtherPanelCommand = new RelayCommand(() => _ = OpenInOtherPanelAsync());
        NavigateActiveCommand = new RelayCommand(p =>
        {
            if (p is string path) _ = ActivePanel.NavigateAsync(path);
        });
        SetLayoutCommand = new RelayCommand(p =>
        {
            if (p is PanelLayout layout) SetLayout(layout);
            else if (p is string name && Enum.TryParse(name, out PanelLayout parsed)) SetLayout(parsed);
        });
        ToggleSyncBrowsingCommand = new RelayCommand(() => IsSyncBrowsing = !IsSyncBrowsing);
        ToggleBookmarkCommand = new RelayCommand(ToggleBookmarkForActive);
        RemoveBookmarkCommand = new RelayCommand(p =>
        {
            if (p is BookmarkItem item) RemoveBookmark(item.Path);
        });
        ToggleKeySchemeCommand = new RelayCommand(() =>
            KeyScheme = KeyScheme == KeyScheme.Windows ? KeyScheme.Commander : KeyScheme.Windows);
        NewTabCommand = new RelayCommand(() => ActiveSlot.AddTab(ActivePanel.CurrentPath, activate: true));
        CloseTabCommand = new RelayCommand(() => ActiveSlot.CloseTab(ActivePanel));

        Shortcuts = BuildShortcuts();
        Loc.Changed += OnLanguageChanged;
    }

    // ---------------------------------------------------------------- state

    public ObservableCollection<PanelSlotViewModel> Slots { get; } = new();

    /// <summary>The visible tab of every slot, in layout order.</summary>
    public IReadOnlyList<FilePanelViewModel> Panels
    {
        get
        {
            var panels = new List<FilePanelViewModel>(Slots.Count);
            foreach (var slot in Slots) panels.Add(slot.SelectedTab);
            return panels;
        }
    }

    public ObservableCollection<DriveEntry> Drives { get; } = new();

    public ObservableCollection<BookmarkItem> Bookmarks { get; } = new();

    /// <summary>Backup profiles, listed in the backup window's sidebar.</summary>
    public ObservableCollection<BackupProfile> BackupProfiles { get; } = new();

    /// <summary>Saved searches, listed in the search window's sidebar.</summary>
    public ObservableCollection<SearchFavorite> SearchFavorites { get; } = new();

    public IReadOnlyList<ShortcutItem> Shortcuts
    {
        get => _shortcuts;
        private set => SetProperty(ref _shortcuts, value);
    }

    private IReadOnlyList<ShortcutItem> _shortcuts = [];

    public RelayCommand ToggleThemeCommand { get; }
    public RelayCommand ToggleSidebarCommand { get; }
    public RelayCommand FocusOtherPanelCommand { get; }
    public RelayCommand OpenInOtherPanelCommand { get; }
    public RelayCommand NavigateActiveCommand { get; }
    public RelayCommand SetLayoutCommand { get; }
    public RelayCommand ToggleSyncBrowsingCommand { get; }
    public RelayCommand ToggleBookmarkCommand { get; }
    public RelayCommand RemoveBookmarkCommand { get; }
    public RelayCommand ToggleKeySchemeCommand { get; }
    public RelayCommand NewTabCommand { get; }
    public RelayCommand CloseTabCommand { get; }

    public PanelLayout Layout { get; private set; }

    /// <summary>The slot that window-level shortcuts act on.</summary>
    public PanelSlotViewModel ActiveSlot
    {
        get => _activeSlot;
        private set
        {
            if (ReferenceEquals(_activeSlot, value)) return;

            _activeSlot.IsActive = false;
            _activeSlot = value;
            value.IsActive = true;

            _recency.Remove(value);
            _recency.Insert(0, value);

            UpdateTransferTarget();

            OnPropertyChanged();
            OnPropertyChanged(nameof(ActivePanel));
            OnPropertyChanged(nameof(IsActiveBookmarked));
        }
    }

    /// <summary>
    /// Marks the slot that copy-to, move-to and Ctrl+Right would use.
    /// </summary>
    /// <remarks>
    /// "The other panel" is the most recently used one that is not the active one, which
    /// with two panels is simply the other side and needs no saying. With three or four
    /// it is genuinely not obvious, and the alternative -- finding out by moving a file
    /// to the wrong place -- is expensive. Marked only in that case, and quietly: the
    /// panel is already told apart by its accent border, and a second loud mark would
    /// just compete with it.
    /// </remarks>
    private void UpdateTransferTarget()
    {
        var target = Slots.Count >= 3 ? OtherSlot(ActiveSlot) : null;

        foreach (var slot in Slots) slot.IsTransferTarget = ReferenceEquals(slot, target);
    }

    /// <summary>The visible tab of the active slot. Toolbar buttons bind to this.</summary>
    public FilePanelViewModel ActivePanel => _activeSlot.SelectedTab;

    public bool IsDarkMode
    {
        get => _isDarkMode;
        set => SetProperty(ref _isDarkMode, value);
    }

    public bool IsSidebarVisible
    {
        get => _isSidebarVisible;
        set
        {
            if (!SetProperty(ref _isSidebarVisible, value)) return;

            _settings.SidebarVisible = value;
            SettingsStore.Save(_settings);
        }
    }

    /// <summary>
    /// The app-wide default for row thumbnails, off unless the user turns it on.
    /// </summary>
    /// <remarks>
    /// Setting it here pushes it to every tab that is already open, including the
    /// background ones, so the settings window does not leave half the window on the old
    /// answer. Each panel keeps its own toolbar toggle on top of this for a one-off look
    /// at previews; that override is deliberately not written back here.
    /// </remarks>
    /// <summary>Whether Quick Look plays a video or song as soon as it shows it.</summary>
    public bool QuickLookAutoplay
    {
        get => _settings.QuickLookAutoplay;
        set
        {
            if (_settings.QuickLookAutoplay == value) return;
            _settings.QuickLookAutoplay = value;
            SettingsStore.Save(_settings);
            OnPropertyChanged();
        }
    }

    /// <summary>Whether Quick Look asks Excel for a spreadsheet preview rather than reading it here.</summary>
    public bool QuickLookExcelPreview
    {
        get => _settings.QuickLookExcelPreview;
        set
        {
            if (_settings.QuickLookExcelPreview == value) return;
            _settings.QuickLookExcelPreview = value;
            SettingsStore.Save(_settings);
            OnPropertyChanged();
        }
    }

    public bool ContextMenuView
    {
        get => _settings.ContextMenuView;
        set
        {
            if (_settings.ContextMenuView == value) return;
            _settings.ContextMenuView = value;
            SettingsStore.Save(_settings);
            OnPropertyChanged();
        }
    }

    public bool ContextMenuSort
    {
        get => _settings.ContextMenuSort;
        set
        {
            if (_settings.ContextMenuSort == value) return;
            _settings.ContextMenuSort = value;
            SettingsStore.Save(_settings);
            OnPropertyChanged();
        }
    }

    public bool ContextMenuGroup
    {
        get => _settings.ContextMenuGroup;
        set
        {
            if (_settings.ContextMenuGroup == value) return;
            _settings.ContextMenuGroup = value;
            SettingsStore.Save(_settings);
            OnPropertyChanged();
        }
    }

    public bool ShowThumbnails
    {
        get => _settings.ShowThumbnails;
        set
        {
            if (_settings.ShowThumbnails == value) return;

            _settings.ShowThumbnails = value;
            SettingsStore.Save(_settings);
            foreach (var tab in AllTabs()) tab.ShowThumbnails = value;
            OnPropertyChanged();
        }
    }

    /// <summary>
    /// The app-wide default for listing hidden and system files.
    /// </summary>
    /// <remarks>
    /// Pushed to the open tabs the same way, which reloads each of their folders -- a
    /// listing is scanned with this in its <c>ScanOptions</c>, so it cannot be applied by
    /// filtering what is already in memory.
    /// </remarks>
    public bool ShowHiddenItems
    {
        get => _settings.ShowHiddenItems;
        set
        {
            if (_settings.ShowHiddenItems == value) return;

            _settings.ShowHiddenItems = value;
            SettingsStore.Save(_settings);
            foreach (var tab in AllTabs()) tab.ShowHidden = value;
            OnPropertyChanged();
        }
    }

    /// <summary>Every tab of every slot, background tabs included.</summary>
    private IEnumerable<FilePanelViewModel> AllTabs()
    {
        foreach (var slot in Slots)
        {
            foreach (var tab in slot.Tabs) yield return tab;
        }
    }

    /// <summary>
    /// Synchronised browsing: entering a subfolder or going up in the active panel does the
    /// same in every other visible panel where that is possible. Off by default and not
    /// persisted -- a panel that silently follows another is a surprise after a restart.
    /// </summary>
    public bool IsSyncBrowsing
    {
        get => _isSyncBrowsing;
        set => SetProperty(ref _isSyncBrowsing, value);
    }

    /// <summary>
    /// The language the app's own words are in.
    /// </summary>
    /// <remarks>
    /// Applied immediately: the dictionary swap re-renders every string bound with
    /// DynamicResource, and <see cref="Loc.Changed"/> rebuilds the text this view model and
    /// the panels compose themselves. Nothing reopens and nothing is lost.
    /// </remarks>
    public AppLanguage Language
    {
        get => _settings.Language;
        set
        {
            if (_settings.Language == value) return;

            _settings.Language = value;
            SettingsStore.Save(_settings);
            Loc.Apply(value);
            OnPropertyChanged();
        }
    }

    /// <summary>
    /// Re-derives the text this view model builds in code, after a language change.
    /// </summary>
    /// <remarks>
    /// The quick-access labels are the app's own words, not the shell's, so they are
    /// rebuilt rather than re-read; a new list is published because the old items are
    /// records with no notification of their own.
    /// </remarks>
    private void OnLanguageChanged()
    {
        Shortcuts = BuildShortcuts();
        OnPropertyChanged(nameof(RecycleBinSummary));
        foreach (var tab in AllTabs()) tab.RefreshText();
    }

    public KeyScheme KeyScheme
    {
        get => _settings.KeyScheme;
        set
        {
            if (_settings.KeyScheme == value) return;
            _settings.KeyScheme = value;
            SettingsStore.Save(_settings);
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsCommanderKeys));
        }
    }

    public bool IsCommanderKeys => KeyScheme == KeyScheme.Commander;

    /// <summary>
    /// The keyboard shortcut that opens a terminal in the active panel's folder
    /// (e.g. "Ctrl+Shift+T"). Empty means disabled.
    /// </summary>
    public string TerminalShortcut
    {
        get => GetShortcut(ChosenShortcut.OpenTerminal);
        set => SetShortcut(ChosenShortcut.OpenTerminal, value);
    }

    /// <summary>Copies the selection to the other panel ("Alt+C" unless changed).</summary>
    public string CopyToOtherShortcut
    {
        get => GetShortcut(ChosenShortcut.CopyToOtherPanel);
        set => SetShortcut(ChosenShortcut.CopyToOtherPanel, value);
    }

    /// <summary>Moves the selection to the other panel ("Alt+M" unless changed).</summary>
    public string MoveToOtherShortcut
    {
        get => GetShortcut(ChosenShortcut.MoveToOtherPanel);
        set => SetShortcut(ChosenShortcut.MoveToOtherPanel, value);
    }

    /// <summary>Opens the backup window ("Ctrl+Shift+B" unless changed).</summary>
    public string BackupShortcut
    {
        get => GetShortcut(ChosenShortcut.Backup);
        set => SetShortcut(ChosenShortcut.Backup, value);
    }

    /// <summary>Opens the search window ("Ctrl+E" unless changed).</summary>
    public string SearchShortcut
    {
        get => GetShortcut(ChosenShortcut.Search);
        set => SetShortcut(ChosenShortcut.Search, value);
    }

    /// <summary>Every shortcut the user chooses, in the order the window tests them.</summary>
    public IReadOnlyDictionary<ChosenShortcut, string> ChosenShortcuts => new Dictionary<ChosenShortcut, string>
    {
        [ChosenShortcut.OpenTerminal] = _settings.TerminalShortcut,
        [ChosenShortcut.CopyToOtherPanel] = _settings.CopyToOtherShortcut,
        [ChosenShortcut.MoveToOtherPanel] = _settings.MoveToOtherShortcut,
        [ChosenShortcut.Search] = _settings.SearchShortcut,
        [ChosenShortcut.Backup] = _settings.BackupShortcut,
    };

    public string GetShortcut(ChosenShortcut action) => action switch
    {
        ChosenShortcut.CopyToOtherPanel => _settings.CopyToOtherShortcut,
        ChosenShortcut.MoveToOtherPanel => _settings.MoveToOtherShortcut,
        ChosenShortcut.Search => _settings.SearchShortcut,
        ChosenShortcut.Backup => _settings.BackupShortcut,
        _ => _settings.TerminalShortcut,
    };

    public void SetShortcut(ChosenShortcut action, string? gesture)
    {
        gesture ??= string.Empty;
        if (GetShortcut(action) == gesture) return;

        switch (action)
        {
            case ChosenShortcut.CopyToOtherPanel: _settings.CopyToOtherShortcut = gesture; break;
            case ChosenShortcut.MoveToOtherPanel: _settings.MoveToOtherShortcut = gesture; break;
            case ChosenShortcut.Search: _settings.SearchShortcut = gesture; break;
            case ChosenShortcut.Backup: _settings.BackupShortcut = gesture; break;
            default: _settings.TerminalShortcut = gesture; break;
        }

        SettingsStore.Save(_settings);
        OnPropertyChanged(action switch
        {
            ChosenShortcut.CopyToOtherPanel => nameof(CopyToOtherShortcut),
            ChosenShortcut.MoveToOtherPanel => nameof(MoveToOtherShortcut),
            ChosenShortcut.Search => nameof(SearchShortcut),
            ChosenShortcut.Backup => nameof(BackupShortcut),
            _ => nameof(TerminalShortcut),
        });
    }

    /// <summary>Whether the active folder is bookmarked; drives the star button.</summary>
    public bool IsActiveBookmarked => FindBookmark(ActivePanel.CurrentPath) is not null;

    /// <summary>
    /// Window handle the shell parents its dialogs to. Set once the window is sourced;
    /// zero until then, which the shell treats as "no owner".
    /// </summary>
    public IntPtr OwnerWindow { get; set; }

    // ---------------------------------------------------------------- slots and tabs

    private PanelSlotViewModel CreateSlot(int index)
    {
        var slot = new PanelSlotViewModel(index, CreateTab);
        slot.SelectedTabChanged += OnSelectedTabChanged;
        return slot;
    }

    private FilePanelViewModel CreateTab(PanelSlotViewModel slot)
    {
        // Each tab gets delegates rather than a back-reference to this view model.
        var tab = new FilePanelViewModel("Panel", new PanelContext
        {
            Activated = panel => ActivateSlot(slot),
            OwnerWindow = () => OwnerWindow,
            OtherPanel = () => OtherSlot(slot)?.SelectedTab,
            RefreshAll = RefreshAllPanelsAsync,
            RefreshFolders = RefreshPanelsForAsync,
            SuspendWatchersFor = SuspendWatchersFor,
            OpenInNewTab = (path, activate) => slot.AddTab(path, activate),
            KeyScheme = () => KeyScheme,
            ToggleQuickLook = panel => QuickLookToggled?.Invoke(panel),
            BatchRename = (panel, items) => BatchRenameRequested?.Invoke(panel, items),
            AdjustZoom = slot.AdjustZoom,
            GroupForFolder = _folderViews.GroupFor,
            RememberGroupForFolder = RememberGroupForFolder,
            ContextMenuOptions = () => (ContextMenuView, ContextMenuSort, ContextMenuGroup),
        });

        // The app-wide view defaults, applied while the tab still has no folder so neither
        // of them triggers a load.
        tab.ShowThumbnails = ShowThumbnails;
        tab.ShowHidden = ShowHiddenItems;

        tab.Navigated += OnPanelNavigated;
        tab.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(FilePanelViewModel.CurrentPath) && ReferenceEquals(tab, ActivePanel))
                OnPropertyChanged(nameof(IsActiveBookmarked));
        };
        return tab;
    }

    /// <summary>
    /// Writes a folder's grouping to the settings file, when it is new.
    /// </summary>
    /// <remarks>
    /// Saved here and not by the panel, because the file belongs to the window: a panel
    /// that knew how to write settings.json would write it four times for one change in a
    /// four-panel layout. The store answers whether anything actually changed, so choosing
    /// the same grouping twice costs nothing.
    /// </remarks>
    private void RememberGroupForFolder(string path, Core.Sorting.GroupKey group)
    {
        if (_folderViews.Remember(path, group)) SettingsStore.Save(_settings);
    }

    private void ActivateSlot(PanelSlotViewModel slot) => ActiveSlot = slot;

    private void OnSelectedTabChanged(PanelSlotViewModel slot)
    {
        // A tab brought to the front while the global filter is on joins it.
        if (HasGlobalFilter) ApplyGlobalFilter(slot.SelectedTab);

        if (!ReferenceEquals(slot, _activeSlot)) return;

        OnPropertyChanged(nameof(ActivePanel));
        OnPropertyChanged(nameof(IsActiveBookmarked));
    }

    // ---------------------------------------------------------------- global filter

    private string _globalFilterText = string.Empty;

    /// <summary>Tabs whose quick filter was set by the global filter, not typed by hand.</summary>
    private readonly HashSet<FilePanelViewModel> _globalFiltered = [];

    /// <summary>
    /// The toolbar search box (Ctrl+Shift+F): one filter typed once and applied to the
    /// visible tab of every panel at the same time.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It drives each tab's own <see cref="FilePanelViewModel.FilterText"/>, so the panel
    /// filter boxes show the same text and every existing filter behaviour (substring
    /// match, status line, Esc in the list) carries over unchanged. Like the panel filter,
    /// it matches names in the current folders only; it is not a recursive search.
    /// </para>
    /// <para>
    /// A tab that comes to the front while the filter is on (a tab switch, a new tab, a new
    /// panel from a layout change) is filtered too. Clearing it clears only the tabs it
    /// filtered and whose text still matches, so a filter typed by hand into one panel
    /// afterwards is left alone.
    /// </para>
    /// </remarks>
    public string GlobalFilterText
    {
        get => _globalFilterText;
        set
        {
            value ??= string.Empty;
            string previous = _globalFilterText;
            if (!SetProperty(ref _globalFilterText, value)) return;
            OnPropertyChanged(nameof(HasGlobalFilter));

            // Background tabs filtered earlier follow along while they still show the
            // previous global text, so they are consistent when brought back.
            foreach (var tab in new List<FilePanelViewModel>(_globalFiltered))
            {
                if (!IsOpen(tab)) _globalFiltered.Remove(tab);   // closed since
                else if (tab.FilterText == previous) tab.FilterText = value;
            }

            if (value.Length == 0)
            {
                _globalFiltered.Clear();
                return;
            }

            foreach (var panel in Panels) ApplyGlobalFilter(panel);
        }
    }

    public bool HasGlobalFilter => _globalFilterText.Length > 0;

    private bool IsOpen(FilePanelViewModel tab)
    {
        foreach (var slot in Slots)
        {
            if (slot.Tabs.Contains(tab)) return true;
        }

        return false;
    }

    private void ApplyGlobalFilter(FilePanelViewModel tab)
    {
        tab.FilterText = _globalFilterText;
        _globalFiltered.Add(tab);
    }

    /// <summary>The most recently active slot other than <paramref name="slot"/>.</summary>
    public PanelSlotViewModel? OtherSlot(PanelSlotViewModel slot)
    {
        foreach (var candidate in _recency)
        {
            if (!ReferenceEquals(candidate, slot) && Slots.Contains(candidate)) return candidate;
        }

        return null;
    }

    /// <summary>Makes the slot after the active one active, wrapping round.</summary>
    public void FocusNextSlot()
    {
        int index = Slots.IndexOf(ActiveSlot);
        if (index < 0 || Slots.Count < 2) return;

        ActiveSlot = Slots[(index + 1) % Slots.Count];
    }

    public static int SlotCount(PanelLayout layout) => layout switch
    {
        PanelLayout.Single => 1,
        PanelLayout.Columns3 or PanelLayout.MainLeft3 or PanelLayout.MainRight3 => 3,
        PanelLayout.Grid4 => 4,
        _ => 2,
    };

    /// <summary>
    /// The arrangements offered, with the wording the user sees.
    /// </summary>
    /// <remarks>
    /// One list, used by both the toolbar menu and the settings window, so the two can
    /// never drift into offering different layouts or calling them different things. The
    /// wording is looked up when the menu is built, not stored here, so it follows the
    /// language.
    /// </remarks>
    public static readonly (PanelLayout Layout, string Key)[] LayoutChoices =
    [
        (PanelLayout.Single, "S_Layout_Single"),
        (PanelLayout.Columns2, "S_Layout_Columns2"),
        (PanelLayout.Rows2, "S_Layout_Rows2"),
        (PanelLayout.Columns3, "S_Layout_Columns3"),
        (PanelLayout.MainLeft3, "S_Layout_MainLeft3"),
        (PanelLayout.MainRight3, "S_Layout_MainRight3"),
        (PanelLayout.Grid4, "S_Layout_Grid4"),
    ];

    /// <summary>Space in a panel: the window opens or closes its Quick Look preview.</summary>
    public event Action<FilePanelViewModel>? QuickLookToggled;

    /// <summary>A panel asked for the batch rename window, for these items.</summary>
    public event Action<FilePanelViewModel, IReadOnlyList<Core.Model.FsEntry>>? BatchRenameRequested;

    /// <summary>Raised after the slot list changed shape, so the window can rebuild its grid.</summary>
    public event Action? LayoutChanged;

    /// <summary>
    /// Switches the arrangement. Growing adds slots that open the active folder; shrinking
    /// closes the trailing slots and their tabs.
    /// </summary>
    public void SetLayout(PanelLayout layout)
    {
        if (layout == Layout && Slots.Count == SlotCount(layout)) return;

        int target = SlotCount(layout);

        while (Slots.Count > target)
        {
            var removed = Slots[^1];
            if (ReferenceEquals(removed, _activeSlot)) ActiveSlot = Slots[0];

            Slots.RemoveAt(Slots.Count - 1);
            _recency.Remove(removed);
            foreach (var tab in removed.Tabs) _globalFiltered.Remove(tab);
            removed.DisposeTabs();
        }

        while (Slots.Count < target)
        {
            var slot = CreateSlot(Slots.Count);
            Slots.Add(slot);
            _recency.Add(slot);
            if (HasGlobalFilter) ApplyGlobalFilter(slot.SelectedTab);
            _ = slot.SelectedTab.NavigateAsync(ActivePanel.CurrentPath, recordHistory: false);
        }

        Layout = layout;
        _settings.Layout = layout;
        SettingsStore.Save(_settings);

        // The mark depends on how many panels there are, so it is re-decided here as
        // well as when the active one changes.
        UpdateTransferTarget();

        OnPropertyChanged(nameof(Layout));
        OnPropertyChanged(nameof(Panels));
        LayoutChanged?.Invoke();
    }

    // ---------------------------------------------------------------- startup and session

    /// <summary>
    /// Loads every slot and the drive list. Awaited once from the window Loaded handler.
    /// </summary>
    /// <param name="startupPaths">
    /// Optional paths from the command line, one per slot in order. When given they win
    /// over the saved session; otherwise the saved tabs come back, and failing that the
    /// panels start at Home and Documents.
    /// </param>
    public async Task InitializeAsync(IReadOnlyList<string>? startupPaths = null)
    {
        // The bin's count is not waited for: a large bin on a slow disk must not hold up
        // the first folder.
        _ = LoadRecycleBinAsync();

        var loads = new List<Task> { LoadDrivesAsync() };
        var fallbacks = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        };

        bool fromCommandLine = startupPaths is { Count: > 0 };

        for (int i = 0; i < Slots.Count; i++)
        {
            var slot = Slots[i];
            string fallback = fallbacks[Math.Min(i, fallbacks.Length - 1)];

            if (fromCommandLine)
            {
                loads.Add(slot.SelectedTab.NavigateAsync(PickPath(startupPaths, i, fallback), recordHistory: false));
                continue;
            }

            var saved = i < _settings.Session.Count ? _settings.Session[i] : null;

            // Before the tabs load, so the first listing is laid out at the size it will
            // be read at rather than at 100% for a frame.
            if (saved is not null) slot.Zoom = saved.Zoom;

            // Path and marks are carried together, because folders that have since been
            // deleted are dropped here and a parallel index would drift by one from the
            // first missing one onwards.
            var tabs = new List<(string Path, TabState State)>();
            if (saved is not null)
            {
                for (int t = 0; t < saved.Tabs.Count; t++)
                {
                    string path = saved.Tabs[t];

                    // A share is kept without asking: the question would hold the window
                    // for 21 s per tab while a NAS sleeps, and a server that is down has
                    // not lost the folder. The tab says why it cannot list it, and a
                    // refresh once the server is back brings it straight up.
                    if (!NetworkPaths.IsNetwork(path) && !PathUtil.IsDirectory(path)) continue;

                    var state = t < saved.TabStates.Count ? saved.TabStates[t] : new TabState();
                    tabs.Add((path, state));
                }
            }

            if (tabs.Count == 0) tabs.Add((fallback, new TabState()));

            // Every tab navigates, so each has its folder ready, but only the visible one
            // is watched (AddTab creates the rest hidden).
            // The sort goes on before the navigation, so the folder is scanned and sorted
            // once, on the worker, rather than listed by name and re-sorted on arrival.
            slot.SelectedTab.IsPinned = tabs[0].State.Pinned;
            slot.SelectedTab.TabColor = tabs[0].State.Color;
            slot.SelectedTab.RestoreSort(tabs[0].State.Sort, tabs[0].State.SortDescending);
        slot.SelectedTab.ViewMode = tabs[0].State.View;
            loads.Add(slot.SelectedTab.NavigateAsync(tabs[0].Path, recordHistory: false));

            for (int t = 1; t < tabs.Count; t++)
            {
                var tab = slot.AddTab(string.Empty, activate: false);

                // AddTab inserts after the selected tab (the first one, here), which
                // would restore tabs 2..n in reverse and flip their order on every start.
                slot.MoveTab(tab, t);

                tab.IsPinned = tabs[t].State.Pinned;
                tab.TabColor = tabs[t].State.Color;
                tab.RestoreSort(tabs[t].State.Sort, tabs[t].State.SortDescending);
                tab.ViewMode = tabs[t].State.View;
                loads.Add(tab.NavigateAsync(tabs[t].Path, recordHistory: false));
            }

            if (saved is not null) slot.SelectTabAt(Math.Clamp(saved.Selected, 0, slot.Tabs.Count - 1));
        }

        await Task.WhenAll(loads);
        OnPropertyChanged(nameof(IsActiveBookmarked));
    }

    private static string PickPath(IReadOnlyList<string>? paths, int index, string fallback)
    {
        if (paths is null || index >= paths.Count) return fallback;

        string candidate = PathUtil.Normalize(paths[index]);

        // A share named on the command line is taken as asked, for the reason restored
        // tabs are (above): the listing reports a server that is down, without a freeze.
        if (NetworkPaths.IsNetwork(candidate)) return candidate;
        return PathUtil.IsDirectory(candidate) ? candidate : fallback;
    }

    /// <summary>Records the open tabs so the next start reopens them. Called on close.</summary>
    /// <summary>
    /// The stored window placement. Assigning it does not write anything; the value goes
    /// to disk with the next <see cref="SaveSession"/>, which the window calls on close.
    /// </summary>
    public WindowPlacement? WindowPlacement
    {
        get => _settings.Window;
        set => _settings.Window = value;
    }

    public void SaveSession()
    {
        _settings.Session.Clear();
        foreach (var slot in Slots)
        {
            var state = new SlotState
            {
                Selected = slot.Tabs.IndexOf(slot.SelectedTab),
                Zoom = slot.Zoom,
            };
            foreach (var tab in slot.Tabs)
            {
                if (string.IsNullOrEmpty(tab.CurrentPath)) continue;

                state.Tabs.Add(tab.CurrentPath);
                state.TabStates.Add(new TabState
                {
                    Pinned = tab.IsPinned,
                    Color = tab.TabColor,
                    Sort = tab.Sort.Key,
                    SortDescending = !tab.SortAscending,
                    View = tab.ViewMode,
                });
            }

            _settings.Session.Add(state);
        }

        SettingsStore.Save(_settings);
    }

    // ---------------------------------------------------------------- refresh and drives

    /// <summary>
    /// Reloads every visible panel after a file operation. A move touches two folders, and
    /// both may be on screen; the watchers would catch it too, but this makes the result
    /// appear before the operation call returns, which selection-after-create relies on.
    /// </summary>
    public async Task RefreshAllPanelsAsync()
    {
        var refreshes = new List<Task>(Slots.Count);
        foreach (var slot in Slots) refreshes.Add(slot.SelectedTab.RefreshAsync());

        await Task.WhenAll(refreshes);
    }

    /// <summary>
    /// Reloads only visible panels showing one of <paramref name="folders"/>, leaving
    /// panels on unrelated folders untouched so they neither flicker nor lose state.
    /// </summary>
    public async Task RefreshPanelsForAsync(IReadOnlyCollection<string> folders)
    {
        if (folders.Count == 0)
        {
            await RefreshAllPanelsAsync();
            return;
        }

        var targets = PanelsViewing(folders);
        if (targets.Count == 0) return;

        var refreshes = new List<Task>(targets.Count);
        foreach (var tab in targets) refreshes.Add(tab.RefreshAsync());
        await Task.WhenAll(refreshes);
    }

    /// <summary>
    /// Defers live-watcher refreshes on every visible panel currently viewing one of
    /// <paramref name="folders"/> until the returned handle is disposed.
    /// </summary>
    public IDisposable SuspendWatchersFor(IReadOnlyCollection<string> folders)
    {
        var targets = PanelsViewing(folders);
        foreach (var tab in targets) tab.BeginExternalOperation();
        return new WatcherSuspension(targets);
    }

    private List<FilePanelViewModel> PanelsViewing(IReadOnlyCollection<string> folders)
    {
        var result = new List<FilePanelViewModel>(Slots.Count);
        if (folders.Count == 0) return result;

        var affected = new HashSet<string>(folders.Count, StringComparer.OrdinalIgnoreCase);
        foreach (string folder in folders)
        {
            if (!string.IsNullOrEmpty(folder))
                affected.Add(Path.TrimEndingDirectorySeparator(folder));
        }

        foreach (var slot in Slots)
        {
            var tab = slot.SelectedTab;
            if (!string.IsNullOrEmpty(tab.CurrentPath) &&
                affected.Contains(Path.TrimEndingDirectorySeparator(tab.CurrentPath)))
            {
                result.Add(tab);
            }
        }

        return result;
    }

    private sealed class WatcherSuspension(List<FilePanelViewModel> panels) : IDisposable
    {
        private List<FilePanelViewModel>? _panels = panels;

        public void Dispose()
        {
            var list = Interlocked.Exchange(ref _panels, null);
            if (list is null) return;
            foreach (var panel in list) panel.EndExternalOperation();
        }
    }

    private CancellationTokenSource? _drivesCts;

    /// <summary>How many times a drive refresh was asked for, by either source (for the self-test).</summary>
    public int DriveRefreshRequests { get; private set; }

    private int _driveRefreshGeneration;
    private bool _driveRefreshPending;
    private long _firstDeviceChangeTick;

    /// <summary>
    /// A device arrived or left, or the device tree changed: reload the drive list soon.
    /// </summary>
    /// <remarks>
    /// Coalesced exactly the way folder events are, and for the same reason: one USB hub,
    /// one mounted image or one docking station produces a burst of WM_DEVICECHANGE, and
    /// each drive probe reads every drive on the machine. The first message opens a
    /// window that closes once they stop arriving, but never later than the cap, so a long
    /// enumeration still shows the first new drive about a second in.
    /// <para>
    /// Called on the UI thread from the window procedure, so the continuation lands there
    /// too and none of this needs a lock. Nothing is armed while no device is changing:
    /// idle costs nothing, which is the rule this app lives by.
    /// </para>
    /// </remarks>
    public void RequestDriveRefresh()
    {
        DriveRefreshRequests++;
        long now = Environment.TickCount64;
        if (!_driveRefreshPending)
        {
            _driveRefreshPending = true;
            _firstDeviceChangeTick = now;
        }

        int generation = ++_driveRefreshGeneration;
        _ = RefreshDrivesAfterQuietPeriodAsync(generation, now);
    }

    private async Task RefreshDrivesAfterQuietPeriodAsync(int generation, long now)
    {
        long capped = (long)DirectoryWatcher.MaxDelay.TotalMilliseconds - (now - _firstDeviceChangeTick);
        int due = (int)Math.Max(0, Math.Min((long)DirectoryWatcher.QuietPeriod.TotalMilliseconds, capped));

        if (due > 0) await Task.Delay(due);

        // A later message re-opened the window; it owns the refresh now. Its own wait is
        // measured from the same first message, so the cap still holds.
        if (generation != _driveRefreshGeneration) return;

        _driveRefreshPending = false;
        await LoadDrivesAsync();
    }

    public async Task LoadDrivesAsync()
    {
        _drivesCts?.Cancel();
        _drivesCts?.Dispose();
        var cts = new CancellationTokenSource();
        _drivesCts = cts;

        List<DriveEntry> drives;
        try
        {
            drives = await DriveService.GetDrivesAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (!ReferenceEquals(_drivesCts, cts)) return;

        Diagnostics.DeviceLog.Line("drives: " + string.Join(", ", drives.Select(d => d.Path.TrimEnd('\\') + (d.IsReady ? "" : "?"))));
        Drives.Clear();
        foreach (var drive in drives)
            Drives.Add(drive);
    }

    private enum DriveMenuCommand
    {
        OpenInNewTab,
        OpenInOtherPanel,
    }

    /// <summary>
    /// Shows the native shell context menu for a sidebar drive (including "Eject" for
    /// VHD / ISO / removable drives, "Format", "Properties", etc.).
    /// </summary>
    public bool ShowDriveMenu(string drivePath, int screenX, int screenY, bool extended)
    {
        if (string.IsNullOrEmpty(drivePath)) return false;

        var other = OtherSlot(ActiveSlot)?.SelectedTab;
        bool hasOther = other is not null;

        var commands = new List<ShellMenuCommand>
        {
            new((int)DriveMenuCommand.OpenInNewTab, Loc.Text("S_Shell_OpenInNewTab")),
            new((int)DriveMenuCommand.OpenInOtherPanel, Loc.Text("S_Shell_OpenInOtherPanel"), hasOther),
        };

        var result = ShellContextMenu.Show(new ShellMenuRequest
        {
            OwnerWindow = OwnerWindow,
            Folder = drivePath,
            Items = [drivePath],
            ScreenX = screenX,
            ScreenY = screenY,
            Extended = extended,
            Commands = commands,
            InterceptVerb = verb =>
            {
                if (verb is "open" or "explore")
                {
                    _ = ActivePanel.NavigateAsync(drivePath);
                    return true;
                }

                return false;
            },
        });

        switch (result.Outcome)
        {
            case ShellMenuOutcome.Unavailable:
                return false;

            case ShellMenuOutcome.Command:
                switch ((DriveMenuCommand)result.CommandId)
                {
                    case DriveMenuCommand.OpenInNewTab:
                        ActiveSlot.AddTab(drivePath, activate: true);
                        break;
                    case DriveMenuCommand.OpenInOtherPanel when other is not null:
                        _ = other.NavigateAsync(drivePath);
                        break;
                }
                break;

            case ShellMenuOutcome.Invoked:
                // An eject or dismount changes the drive list. The same request the device
                // message makes, so the two merge into one reload rather than racing.
                RequestDriveRefresh();
                break;
        }

        return true;
    }

    /// <summary>
    /// Opens the active panel folder (or selected folder) in the other panel -- the move
    /// that makes a multi-panel manager worth using.
    /// </summary>
    private async Task OpenInOtherPanelAsync()
    {
        var other = OtherSlot(ActiveSlot)?.SelectedTab;
        if (other is null) return;

        var selected = ActivePanel.SelectedEntry;
        string target = selected is { IsDirectory: true } ? selected.FullPath : ActivePanel.CurrentPath;
        if (!string.IsNullOrEmpty(target))
            await other.NavigateAsync(target);
    }

    // ---------------------------------------------------------------- synchronised browsing

    /// <summary>
    /// Mirrors a one-level move of the active panel in the other visible panels.
    /// </summary>
    /// <remarks>
    /// Only "into a child" and "up to the parent" are mirrored, and only where the
    /// matching folder exists. A jump to an unrelated folder (a bookmark, a typed path)
    /// is left alone: there is no sensible equivalent for the other panels, and guessing
    /// would be worse than doing nothing. This is the Total Commander behaviour for
    /// comparing two similar trees, such as a project and its backup.
    /// </remarks>
    private void OnPanelNavigated(FilePanelViewModel source, string from, string to)
    {
        if (!_isSyncBrowsing || _syncInProgress) return;
        if (!ReferenceEquals(source, ActivePanel) || string.IsNullOrEmpty(from)) return;

        bool down = string.Equals(PathUtil.GetParent(to), from, StringComparison.OrdinalIgnoreCase);
        bool up = string.Equals(PathUtil.GetParent(from), to, StringComparison.OrdinalIgnoreCase);
        if (!down && !up) return;

        string childName = Path.GetFileName(to.TrimEnd(Path.DirectorySeparatorChar));

        _syncInProgress = true;
        try
        {
            foreach (var slot in Slots)
            {
                var panel = slot.SelectedTab;
                if (ReferenceEquals(panel, source) || string.IsNullOrEmpty(panel.CurrentPath)) continue;

                string? target = down
                    ? Path.Combine(panel.CurrentPath, childName)
                    : PathUtil.GetParent(panel.CurrentPath);

                if (target is not null) _ = FollowIfThereAsync(panel, target);
            }
        }
        finally
        {
            _syncInProgress = false;
        }
    }

    /// <summary>
    /// Moves <paramref name="panel"/> to <paramref name="target"/> if that folder exists.
    /// A local folder is checked at once, so the move happens inside the sync guard as it
    /// always has; one on a share is checked on a worker, and dropped if the panel has
    /// gone somewhere else in the meantime.
    /// </summary>
    private static async Task FollowIfThereAsync(FilePanelViewModel panel, string target)
    {
        string from = panel.CurrentPath;
        if (await NetworkPaths.ProbeAsync(target) != PathKind.Directory) return;
        if (!string.Equals(from, panel.CurrentPath, StringComparison.OrdinalIgnoreCase)) return;

        await panel.NavigateAsync(target);
    }

    // ---------------------------------------------------------------- map network drive

    /// <summary>
    /// Windows' own "Map Network Drive" dialog, then the drive list again. The dialog
    /// takes the folder, the letter and the credentials; nothing of it passes through us.
    /// </summary>
    public void MapNetworkDrive()
    {
        if (NetworkConnections.ShowMapDriveDialog(OwnerWindow)) RequestDriveRefresh();
    }

    /// <summary>
    /// Disconnects a mapped drive the shell could not bind -- the case where its own menu,
    /// which carries "Disconnect", is not there to offer it. Returns the error, or null.
    /// </summary>
    public string? DisconnectNetworkDrive(string drivePath)
    {
        var result = NetworkConnections.Disconnect(drivePath);
        RequestDriveRefresh();
        return result.Outcome == ConnectOutcome.Connected ? null : result.Error;
    }

    // ---------------------------------------------------------------- recycle bin

    private RecycleBinState? _recycleBin;
    private bool _recycleBinDisabled;
    private int _recycleBinGeneration;
    private bool _recycleBinPending;
    private long _firstRecycleBinChangeTick;
    private int _recycleBinReads;

    /// <summary>
    /// Whether quick access shows the Recycle Bin. Turning it on reads the bin; the window
    /// registers for the bin's changes only while it is on (see <c>MainWindow</c>).
    /// </summary>
    public bool ShowRecycleBin
    {
        get => _settings.ShowRecycleBin;
        set
        {
            if (_settings.ShowRecycleBin == value) return;

            _settings.ShowRecycleBin = value;
            SettingsStore.Save(_settings);
            OnPropertyChanged();
            if (value) _ = LoadRecycleBinAsync();
        }
    }

    /// <summary>What the bin holds, or null before the first read or when the shell would not say.</summary>
    public RecycleBinState? RecycleBinContents => _recycleBin;

    /// <summary>Whether there is anything to empty. Unknown counts as something, so the entry is not dead.</summary>
    public bool CanEmptyRecycleBin => !_recycleBinDisabled && _recycleBin is not { IsEmpty: true };

    /// <summary>
    /// The quiet line beside the entry: "12 items, 340 MB", "Empty", or "Off" when policy
    /// has turned the bin off.
    /// </summary>
    public string RecycleBinSummary
    {
        get
        {
            if (_recycleBinDisabled) return Loc.Text("S_RecycleBin_Off");
            if (_recycleBin is not { } state) return string.Empty;
            if (state.IsEmpty) return Loc.Text("S_RecycleBin_Empty");

            return string.Format(Loc.Text("S_RecycleBin_Summary"),
                state.Items.ToString("N0"), Core.Util.SizeFormatter.Format(state.Bytes));
        }
    }

    /// <summary>How many times the bin was read (for the self-test).</summary>
    internal int RecycleBinReads => _recycleBinReads;

    /// <summary>
    /// Something in the bin changed: read it again soon. Coalesced like the drive events --
    /// emptying a bin of 5,000 items announces each of them -- and nothing is armed while
    /// the bin is quiet.
    /// </summary>
    public void RequestRecycleBinRefresh()
    {
        if (!ShowRecycleBin) return;

        long now = Environment.TickCount64;
        if (!_recycleBinPending)
        {
            _recycleBinPending = true;
            _firstRecycleBinChangeTick = now;
        }

        int generation = ++_recycleBinGeneration;
        _ = RefreshRecycleBinAfterQuietPeriodAsync(generation, now);
    }

    private async Task RefreshRecycleBinAfterQuietPeriodAsync(int generation, long now)
    {
        long capped = (long)DirectoryWatcher.MaxDelay.TotalMilliseconds - (now - _firstRecycleBinChangeTick);
        int due = (int)Math.Max(0, Math.Min((long)DirectoryWatcher.QuietPeriod.TotalMilliseconds, capped));

        if (due > 0) await Task.Delay(due);
        if (generation != _recycleBinGeneration) return;

        _recycleBinPending = false;
        await LoadRecycleBinAsync();
    }

    /// <summary>Reads the bin on a worker and publishes the result, unless a later read has started.</summary>
    public async Task LoadRecycleBinAsync()
    {
        if (!ShowRecycleBin) return;

        int generation = ++_recycleBinGeneration;
        var (state, disabled) = await Task.Run(() => (Shell.RecycleBin.Query(), Shell.RecycleBin.IsDisabledByPolicy()));
        if (generation != _recycleBinGeneration) return;

        _recycleBinReads++;
        _recycleBin = state;
        _recycleBinDisabled = disabled;
        OnPropertyChanged(nameof(RecycleBinContents));
        OnPropertyChanged(nameof(RecycleBinSummary));
        OnPropertyChanged(nameof(CanEmptyRecycleBin));
    }

    /// <summary>Opens the bin in File Explorer, where its items are restored.</summary>
    public void OpenRecycleBin() => Shell.RecycleBin.Open();

    /// <summary>
    /// Empties the bin through the shell, which asks first. The bin's own change events
    /// will update the count; the read here covers a shell that announces nothing.
    /// </summary>
    public void EmptyRecycleBin()
    {
        if (!CanEmptyRecycleBin) return;
        Shell.RecycleBin.Empty(OwnerWindow);
        RequestRecycleBinRefresh();
    }

    // ---------------------------------------------------------------- bookmarks

    private BookmarkItem? FindBookmark(string path)
    {
        if (string.IsNullOrEmpty(path)) return null;

        foreach (var item in Bookmarks)
        {
            if (string.Equals(item.Path, path, StringComparison.OrdinalIgnoreCase)) return item;
        }

        return null;
    }

    /// <summary>Ctrl+B and the star button: bookmark the active folder, or un-bookmark it.</summary>
    public void ToggleBookmarkForActive()
    {
        string path = ActivePanel.CurrentPath;
        if (string.IsNullOrEmpty(path)) return;

        if (FindBookmark(path) is not null)
        {
            RemoveBookmark(path);
            return;
        }

        Bookmarks.Add(new BookmarkItem(PathUtil.DisplayName(path), path));
        PersistBookmarks();
    }

    public void RemoveBookmark(string path)
    {
        var item = FindBookmark(path);
        if (item is null) return;

        Bookmarks.Remove(item);
        PersistBookmarks();
    }

    // ---------------------------------------------------------------- saved searches

    // ---------------------------------------------------------------- backup profiles

    /// <summary>Adds a profile at the end and returns it.</summary>
    public BackupProfile AddBackupProfile(string name, string source, string target)
    {
        var profile = new BackupProfile(name.Trim(), source.Trim(), target.Trim());
        BackupProfiles.Add(profile);
        PersistBackupProfiles();
        return profile;
    }

    /// <summary>Replaces a profile in place (a rename, or new folders) and returns the new one.</summary>
    public BackupProfile? UpdateBackupProfile(BackupProfile profile, BackupProfile edited)
    {
        int at = BackupProfiles.IndexOf(profile);
        if (at < 0) return null;

        var updated = edited with
        {
            Name = string.IsNullOrWhiteSpace(edited.Name) ? profile.Name : edited.Name.Trim(),
            Source = edited.Source.Trim(),
            Target = edited.Target.Trim(),
            ExcludeExtensions = edited.ExcludeExtensions.Trim(),
            ExcludeFileNames = edited.ExcludeFileNames.Trim(),
            ExcludeFolderNames = edited.ExcludeFolderNames.Trim(),
        };
        if (updated == profile) return profile;

        BackupProfiles[at] = updated;
        PersistBackupProfiles();
        return updated;
    }

    public void RemoveBackupProfile(BackupProfile profile)
    {
        if (!BackupProfiles.Remove(profile)) return;
        PersistBackupProfiles();
    }

    private void PersistBackupProfiles()
    {
        _settings.BackupProfiles.Clear();
        foreach (var profile in BackupProfiles)
        {
            _settings.BackupProfiles.Add(new BackupProfileData
            {
                Name = profile.Name,
                Source = profile.Source,
                Target = profile.Target,
                ExcludeExtensions = Core.Backup.BackupExclusions.Parse(profile.ExcludeExtensions),
                ExcludeFileNames = Core.Backup.BackupExclusions.Parse(profile.ExcludeFileNames),
                ExcludeFolderNames = Core.Backup.BackupExclusions.Parse(profile.ExcludeFolderNames),
            });
        }

        SettingsStore.Save(_settings);
    }

    /// <summary>The saved search that is this search, if there is one.</summary>
    public SearchFavorite? FindFavorite(IReadOnlyList<string> pinned, string query)
    {
        foreach (var favorite in SearchFavorites)
        {
            if (favorite.Is(pinned, query)) return favorite;
        }

        return null;
    }

    /// <summary>
    /// Saves a search under a name. Saving one that is already saved renames it rather than
    /// listing it twice. Blank searches are ignored; a blank name falls back to the search.
    /// </summary>
    public SearchFavorite? SaveFavorite(string name, IReadOnlyList<string> pinned, string query)
    {
        var parts = pinned.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()).ToList();
        string text = query.Trim();
        if (parts.Count == 0 && text.Length == 0) return null;

        var favorite = new SearchFavorite(string.Empty, parts, text);
        favorite = favorite with { Name = string.IsNullOrWhiteSpace(name) ? favorite.Description : name.Trim() };

        if (FindFavorite(parts, text) is { } existing) SearchFavorites[SearchFavorites.IndexOf(existing)] = favorite;
        else SearchFavorites.Add(favorite);

        PersistFavorites();
        return favorite;
    }

    public void RenameFavorite(SearchFavorite favorite, string name)
    {
        int at = SearchFavorites.IndexOf(favorite);
        if (at < 0 || string.IsNullOrWhiteSpace(name)) return;

        SearchFavorites[at] = favorite with { Name = name.Trim() };
        PersistFavorites();
    }

    public void RemoveFavorite(SearchFavorite favorite)
    {
        if (!SearchFavorites.Remove(favorite)) return;
        PersistFavorites();
    }

    private void CopyFavoritesToSettings()
    {
        _settings.SearchFavorites.Clear();
        foreach (var favorite in SearchFavorites)
        {
            _settings.SearchFavorites.Add(new SearchFavoriteData
            {
                Name = favorite.Name,
                Query = favorite.Query,
                Pinned = favorite.Pinned.ToList(),
            });
        }
    }

    private void PersistFavorites()
    {
        CopyFavoritesToSettings();
        SettingsStore.Save(_settings);
    }

    private void PersistBookmarks()
    {
        _settings.Bookmarks.Clear();
        foreach (var item in Bookmarks)
            _settings.Bookmarks.Add(new BookmarkData { Label = item.Label, Path = item.Path });

        SettingsStore.Save(_settings);
        OnPropertyChanged(nameof(IsActiveBookmarked));
    }

    private static List<ShortcutItem> BuildShortcuts()
    {
        var items = new List<ShortcutItem>();

        void Add(string key, string glyph, Environment.SpecialFolder folder)
        {
            string path = Environment.GetFolderPath(folder);
            if (!string.IsNullOrEmpty(path)) items.Add(new ShortcutItem(Loc.Text(key), glyph, path));
        }

        Add("S_Place_Home", "", Environment.SpecialFolder.UserProfile);
        Add("S_Place_Desktop", "", Environment.SpecialFolder.Desktop);
        Add("S_Place_Documents", "", Environment.SpecialFolder.MyDocuments);

        // SpecialFolder has no Downloads member. Ask the shell, which knows where the user
        // actually moved it; the profile-relative guess is only the last resort.
        string downloads = KnownFolders.TryGetDownloads()
            ?? System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        items.Add(new ShortcutItem(Loc.Text("S_Place_Downloads"), "", downloads));

        Add("S_Place_Pictures", "", Environment.SpecialFolder.MyPictures);
        Add("S_Place_Music", "", Environment.SpecialFolder.MyMusic);
        Add("S_Place_Videos", "", Environment.SpecialFolder.MyVideos);

        return items;
    }
}
