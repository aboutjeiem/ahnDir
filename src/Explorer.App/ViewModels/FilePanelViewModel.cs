using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Explorer.App.Imaging;
using Explorer.App.Mvvm;
using Explorer.App.Operations;
using Explorer.App.Settings;
using Explorer.Core.FileSystem;
using Explorer.Core.Model;
using Explorer.Core.Sorting;
using Explorer.Core.Util;
using Explorer.Shell;
using Explorer.Shell.Interop;

namespace Explorer.App.ViewModels;

/// <summary>
/// One independent panel: current folder, its listing, sort state and navigation history.
/// </summary>
/// <remarks>
/// <para>
/// Each panel owns its own navigation and its own cancellation, which is what makes the
/// split view actually useful -- a slow network folder in the left panel must never block
/// the right one.
/// </para>
/// <para>
/// Two rules keep this responsive and are worth not breaking:
/// </para>
/// <list type="number">
/// <item>Scanning and sorting both happen on a worker thread. The UI thread only ever
/// receives a finished, already-sorted list.</item>
/// <item>The listing is exposed as a plain <see cref="IReadOnlyList{T}"/> that gets
/// replaced wholesale, not as an <c>ObservableCollection</c>. Adding 50k items one at a
/// time raises 50k collection-changed events and relayouts; one property change rebinds
/// the whole list in a single pass.</item>
/// </list>
/// </remarks>
public sealed class FilePanelViewModel : ObservableObject, IDisposable
{
    /// <summary>How long a scan must run before the busy bar appears.</summary>
    private const int BusyDelayMs = 250;

    private readonly Action<FilePanelViewModel> _activated;

    /// <summary>Watches <see cref="CurrentPath"/> for changes made by anyone, including other apps.</summary>
    private readonly DirectoryWatcher _watcher = new();

    /// <summary>The UI thread, where watcher notifications are marshalled to.</summary>
    private readonly SynchronizationContext? _ui;

    /// <summary>
    /// A change arrived while it was unsafe to rescan (an inline rename was open, or an
    /// operation was about to refresh anyway). Applied when that ends.
    /// </summary>
    private bool _changePending;

    /// <summary>
    /// Number of in-flight file operations touching this panel's folder (initiated here
    /// or in another panel). While non-zero, watcher refreshes are deferred until the
    /// operation's single final refresh runs.
    /// </summary>
    private int _externalOperations;

    /// <summary>
    /// Bumped whenever pending watcher events are discarded ahead of an explicit scan so
    /// thread-pool callbacks already posted to the UI queue do not fire a duplicate scan.
    /// </summary>
    private int _watcherToken;

    private readonly EventHandler _clipboardChanged;
    private bool _isTabVisible = true;
    private bool _isPinned;
    private string? _tabColor;
    private bool _disposed;

    private CancellationTokenSource? _scanCts;

    /// <summary>
    /// Guards against out-of-order scan results. Holding down Backspace can start several
    /// scans; only the newest one is allowed to touch the UI.
    /// </summary>
    private int _navigationId;

    private readonly Stack<string> _back = new();
    private readonly Stack<string> _forward = new();

    private string _currentPath = string.Empty;
    private string _addressText = string.Empty;
    private bool _isEditingAddress;

    /// <summary>
    /// The whole sorted listing. <see cref="Entries"/> is this, or a filtered subset of
    /// it; keeping both means typing in the filter box never re-reads the directory.
    /// </summary>
    private List<FsEntry> _allEntries = [];

    private IReadOnlyList<FsEntry> _entries = Array.Empty<FsEntry>();
    private string _filterText = string.Empty;
    private bool _showThumbnails;
    private int _typeNameRevision;
    private FsEntry? _selectedEntry;
    private bool _isLoading;
    private bool _isBusyVisible;
    private int _busyToken;
    private string? _errorText;
    private string _statusText = string.Empty;
    private SortSpec _sort = SortSpec.Default;
    private PanelViewMode _viewMode = PanelViewMode.Details;
    private IReadOnlyList<EntrySection> _sections = [];
    private bool _showHidden;
    private bool _isActive;
    private int _selectionCount;
    private bool _isOperationRunning;
    private FsEntry? _renamingEntry;
    private bool _isDuplicating;
    private string _renameText = string.Empty;

    /// <summary>
    /// Item path to select during the next in-place refresh (e.g. a renamed, duplicated,
    /// or newly created item), so selection is already right before ListingReplaced runs.
    /// </summary>
    private (string Path, bool Force)? _pendingSelect;

    /// <summary>Capacity hint fed back into the next scan of this panel.</summary>
    private int _lastCount = 256;

    /// <summary>
    /// Kept so the status line can be rebuilt when the filter changes, without re-reading
    /// the directory just to recount it.
    /// </summary>
    private DirectoryListing _lastListing = DirectoryListing.Empty;

    public FilePanelViewModel(string title, PanelContext context)
    {
        Title = title;
        Context = context;
        _activated = context.Activated;

        _ui = SynchronizationContext.Current;
        _watcher.Changed += kind =>
        {
            if (_ui is null) return;
            int token = Volatile.Read(ref _watcherToken);
            _ui.Post(_ =>
            {
                if (kind == DirectoryChangeKind.Lost || token == Volatile.Read(ref _watcherToken))
                    OnDirectoryChanged(kind);
            }, null);
        };

        NavigateToCommand = new RelayCommand(p =>
        {
            if (p is string path) _ = NavigateAsync(path);
        });
        GoBackCommand = new RelayCommand(() => _ = GoBackAsync(), () => CanGoBack);
        GoForwardCommand = new RelayCommand(() => _ = GoForwardAsync(), () => CanGoForward);
        GoUpCommand = new RelayCommand(() => _ = GoUpAsync(), () => CanGoUp);
        RefreshCommand = new RelayCommand(() => _ = RefreshAsync());
        SortByCommand = new RelayCommand(p =>
        {
            if (p is SortKey key) ApplySort(_sort.Toggled(key));
        });
        GroupByCommand = new RelayCommand(p =>
        {
            if (p is GroupKey key) Group = key;
            else if (p is string name && Enum.TryParse(name, out GroupKey parsed)) Group = parsed;
        });
        SetViewCommand = new RelayCommand(p =>
        {
            if (p is PanelViewMode mode) ViewMode = mode;
            else if (p is string name && Enum.TryParse(name, out PanelViewMode parsed)) ViewMode = parsed;
        });
        ToggleHiddenCommand = new RelayCommand(() => ShowHidden = !ShowHidden);
        ToggleThumbnailsCommand = new RelayCommand(() => ShowThumbnails = !ShowThumbnails);
        ClearFilterCommand = new RelayCommand(() => FilterText = string.Empty);
        CommitAddressCommand = new RelayCommand(() => _ = CommitAddressAsync());
        ConnectCommand = new RelayCommand(() => _ = ConnectAsync(), () => CanConnect && !_isConnecting);

        CopyCommand = new RelayCommand(() => PutOnClipboard(move: false));
        CopyPathCommand = new RelayCommand(CopyPathsAsText);
        BatchRenameCommand = new RelayCommand(() =>
        {
            var selection = GetSelection();
            if (selection.Count > 0) Context.BatchRename?.Invoke(this, selection);
        });
        CutCommand = new RelayCommand(() => PutOnClipboard(move: true));
        PasteCommand = new RelayCommand(() => _ = PasteAsync(),
            () => ClipboardState.HasFiles && !string.IsNullOrEmpty(CurrentPath));

        // Paste enablement follows WM_CLIPBOARDUPDATE, never a timer. Unsubscribed in
        // Dispose: tabs come and go, and a static event would keep closed ones alive.
        _clipboardChanged = (_, _) => PasteCommand.RaiseCanExecuteChanged();
        ClipboardState.Changed += _clipboardChanged;
        DeleteCommand = new RelayCommand(p => _ = DeleteSelectionAsync(p is true));
        NewFolderCommand = new RelayCommand(() => _ = CreateFolderAsync());
        BeginRenameCommand = new RelayCommand(BeginRename);
        CommitRenameCommand = new RelayCommand(() => _ = CommitRenameAsync());
        CancelRenameCommand = new RelayCommand(CancelRename);
        BeginDuplicateCommand = new RelayCommand(BeginDuplicate);
        CopyToOtherPanelCommand = new RelayCommand(() => _ = TransferToOtherPanelAsync(FileOperationKind.Copy));
        MoveToOtherPanelCommand = new RelayCommand(() => _ = TransferToOtherPanelAsync(FileOperationKind.Move));
        OpenCommand = new RelayCommand(() => _ = OpenAsync(null));
        OpenTerminalCommand = new RelayCommand(() =>
        {
            if (!string.IsNullOrEmpty(CurrentPath)) _ = ShellActions.OpenTerminalAsync(CurrentPath);
        });
        OpenWithCommand = new RelayCommand(() => _ = OpenWithAsync());
        PropertiesCommand = new RelayCommand(ShowProperties);
    }

    public string Title { get; }

    /// <summary>
    /// Raised just before a refresh of the same folder replaces the rows, so the view can
    /// remember scroll position and the full multi-selection.
    /// </summary>
    public event EventHandler? ListingReplacing;

    /// <summary>Raised after that refresh, once the new rows are in place.</summary>
    public event EventHandler? ListingReplaced;

    /// <summary>
    /// The panel moved to a different folder (not a refresh). Arguments are the previous
    /// and the new path; used by synchronised browsing.
    /// </summary>
    public event Action<FilePanelViewModel, string, string>? Navigated;

    /// <summary>
    /// A pinned tab is kept out of the way of closing: no close button, Ctrl+W and
    /// middle-click skip it, and "close others" leaves it alone. Unpin to close it.
    /// </summary>
    /// <remarks>
    /// Pinned tabs deliberately keep their position in the strip. Browsers shuffle them
    /// to the front, which would fight the drag reordering this strip already has and
    /// move a tab the user just placed.
    /// </remarks>
    public bool IsPinned
    {
        get => _isPinned;
        set => SetProperty(ref _isPinned, value);
    }

    /// <summary>
    /// Colour marking for this tab as a hex string, or null for the default look.
    /// </summary>
    /// <remarks>
    /// Stored as text rather than a Brush so it serialises straight into settings.json
    /// and the view model stays free of WPF types.
    /// </remarks>
    public string? TabColor
    {
        get => _tabColor;
        set
        {
            if (SetProperty(ref _tabColor, value)) OnPropertyChanged(nameof(HasTabColor));
        }
    }

    /// <summary>True when the tab has a colour of its own (for the header's triggers).</summary>
    public bool HasTabColor => !string.IsNullOrWhiteSpace(_tabColor);

    /// <summary>
    /// False while this panel is a background tab. A hidden tab stops watching its folder --
    /// rescanning a folder nobody can see is wasted work -- and catches up with one
    /// in-place refresh when it is shown again.
    /// </summary>
    public bool IsTabVisible
    {
        get => _isTabVisible;
        set
        {
            if (!SetProperty(ref _isTabVisible, value)) return;

            if (!value)
            {
                _watcher.Stop();
                _changePending = false;
            }
            else if (!string.IsNullOrEmpty(CurrentPath))
            {
                // Re-arms the watcher as a side effect of the listing.
                _ = RefreshAsync();
            }
        }
    }

    /// <summary>Stops the watcher and any scan. Called when the tab is closed.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        ClipboardState.Changed -= _clipboardChanged;
        _watcher.Dispose();
        _scanCts?.Cancel();
        _scanCts?.Dispose();
        _scanCts = null;
    }

    public PanelContext Context { get; }

    public RelayCommand NavigateToCommand { get; }
    public RelayCommand GoBackCommand { get; }
    public RelayCommand GoForwardCommand { get; }
    public RelayCommand GoUpCommand { get; }
    public RelayCommand RefreshCommand { get; }
    public RelayCommand SortByCommand { get; }
    public RelayCommand GroupByCommand { get; }

    /// <summary>The View menu, or Ctrl+Shift+1..6: which of the six views this tab draws.</summary>
    public RelayCommand SetViewCommand { get; }
    public RelayCommand ToggleHiddenCommand { get; }
    public RelayCommand ToggleThumbnailsCommand { get; }
    public RelayCommand ClearFilterCommand { get; }
    public RelayCommand CommitAddressCommand { get; }

    public RelayCommand CopyCommand { get; }

    /// <summary>Ctrl+Shift+C: the selection's paths as text, as File Explorer copies them.</summary>
    public RelayCommand CopyPathCommand { get; }

    /// <summary>Ctrl+M or the context menu: the batch rename window for the selection.</summary>
    public RelayCommand BatchRenameCommand { get; }

    /// <summary>
    /// Runs a batch rename planned by <see cref="Core.Rename.BatchRename.Plan"/>: one shell
    /// operation per pass (two when names are traded through temporary ones), stopping at
    /// the first that fails or is cancelled. Null when there was nothing to do.
    /// </summary>
    public async Task<FileOperationResult?> RenameManyAsync(IReadOnlyList<IReadOnlyList<Core.Rename.RenameStep>> plan)
    {
        FileOperationResult? last = null;
        foreach (var pass in plan)
        {
            last = await RunOperationAsync(new FileOperationRequest
            {
                Kind = FileOperationKind.Rename,
                Sources = pass.Select(step => step.FullPath).ToList(),
                NewNames = pass.Select(step => step.NewName).ToList(),
                OwnerWindow = Context.OwnerWindow(),
            });

            if (last is null || !last.Succeeded || last.Aborted) return last;
        }

        return last;
    }
    public RelayCommand CutCommand { get; }
    public RelayCommand PasteCommand { get; }

    /// <summary>Parameter true deletes permanently; false or null sends to the Recycle Bin.</summary>
    public RelayCommand DeleteCommand { get; }

    public RelayCommand NewFolderCommand { get; }
    public RelayCommand BeginRenameCommand { get; }
    public RelayCommand CommitRenameCommand { get; }
    public RelayCommand CancelRenameCommand { get; }
    public RelayCommand BeginDuplicateCommand { get; }
    public RelayCommand CopyToOtherPanelCommand { get; }
    public RelayCommand MoveToOtherPanelCommand { get; }
    public RelayCommand OpenCommand { get; }
    public RelayCommand OpenTerminalCommand { get; }
    public RelayCommand OpenWithCommand { get; }

    /// <summary>Alt+Enter: properties of the selection, or of the folder itself.</summary>
    public RelayCommand PropertiesCommand { get; }

    public ObservableCollection<BreadcrumbItem> Breadcrumbs { get; } = new();

    public string CurrentPath
    {
        get => _currentPath;
        private set
        {
            if (SetProperty(ref _currentPath, value))
            {
                AddressText = value;
                OnPropertyChanged(nameof(FolderName));
                PasteCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string FolderName =>
        string.IsNullOrEmpty(CurrentPath) ? Title : PathUtil.DisplayName(CurrentPath);

    /// <summary>Text in the address box while the user is typing a path.</summary>
    public string AddressText
    {
        get => _addressText;
        set => SetProperty(ref _addressText, value);
    }

    /// <summary>Breadcrumb chips vs. editable text box.</summary>
    public bool IsEditingAddress
    {
        get => _isEditingAddress;
        set
        {
            if (SetProperty(ref _isEditingAddress, value) && value)
                AddressText = CurrentPath;
        }
    }

    /// <summary>The rows the list actually shows: the full listing, or the filter result.</summary>
    public IReadOnlyList<FsEntry> Entries
    {
        get => _entries;
        private set => SetProperty(ref _entries, value);
    }

    /// <summary>
    /// Quick filter over the names already in memory.
    /// </summary>
    /// <remarks>
    /// Filtering is a substring scan over the current listing, not a re-scan and not a
    /// recursive search. Even 50,000 entries compare in a couple of milliseconds, so this
    /// runs on every keystroke with no debounce; adding one would only make it feel laggy.
    /// </remarks>
    public string FilterText
    {
        get => _filterText;
        set
        {
            if (!SetProperty(ref _filterText, value)) return;

            ApplyFilter();
            OnPropertyChanged(nameof(HasFilter));
        }
    }

    public bool HasFilter => !string.IsNullOrEmpty(_filterText);

    /// <summary>
    /// Whether rows may spend a per-file shell call on a content preview.
    /// </summary>
    /// <remarks>
    /// Off unless the user turns it on, in the settings window or with the panel's own
    /// toolbar button: thumbnails are the one feature here that genuinely costs I/O per
    /// row, so the app does not start out paying for them. Off, every row falls back to
    /// the per-extension icon that is already cached, which is the fastest the list can
    /// possibly be.
    /// <para>
    /// Still per panel, so one side can show previews while the other stays plain. The
    /// settings window sets the app-wide default and pushes it to the panels that are
    /// already open; the toolbar button overrides it for one panel until the next restart.
    /// </para>
    /// </remarks>
    public bool ShowThumbnails
    {
        get => _showThumbnails;
        set => SetProperty(ref _showThumbnails, value);
    }

    /// <summary>
    /// Bumped once the shell type names for this listing have been warmed, which is what
    /// makes the already-bound Type cells re-read the cache.
    /// </summary>
    public int TypeNameRevision
    {
        get => _typeNameRevision;
        private set => SetProperty(ref _typeNameRevision, value);
    }

    public FsEntry? SelectedEntry
    {
        get => _selectedEntry;
        set
        {
            if (SetProperty(ref _selectedEntry, value))
                OnPropertyChanged(nameof(SelectionStatus));
        }
    }

    public bool IsLoading
    {
        get => _isLoading;
        private set
        {
            if (!SetProperty(ref _isLoading, value)) return;

            int token = ++_busyToken;
            if (value)
                _ = RevealBusyAfterDelayAsync(token);
            else
                IsBusyVisible = false;
        }
    }

    /// <summary>
    /// True only once a scan has been running longer than <see cref="BusyDelayMs"/>.
    /// </summary>
    /// <remarks>
    /// Bound straight to the busy bar visibility. The delay exists because most scans
    /// finish in single-digit milliseconds, and a progress bar that blinks on every
    /// folder change makes a fast app feel busy.
    /// <para>
    /// A one-shot <c>Task.Delay</c> rather than a XAML storyboard with a BeginTime: the
    /// threshold is a behavioural rule, so it belongs where it can be unit-tested and
    /// where a settings screen can later change it, not buried in a template trigger.
    /// (A held storyboard was also suspected of keeping the WPF timing clock ticking at
    /// idle; an isolated A/B measured no difference, so that is not a reason.)
    /// </para>
    /// </remarks>
    public bool IsBusyVisible
    {
        get => _isBusyVisible;
        private set => SetProperty(ref _isBusyVisible, value);
    }

    private async Task RevealBusyAfterDelayAsync(int token)
    {
        await Task.Delay(BusyDelayMs).ConfigureAwait(true);

        // A newer load, or this one finishing, invalidates the token.
        if (token == _busyToken && _isLoading)
            IsBusyVisible = true;
    }

    public string? ErrorText
    {
        get => _errorText;
        private set => SetProperty(ref _errorText, value);
    }

    private bool _canConnect;
    private bool _isConnecting;

    /// <summary>
    /// The folder is on a network share that refused the user's own credentials, so the
    /// error offers Windows' credentials dialog instead of only saying "access denied".
    /// </summary>
    public bool CanConnect
    {
        get => _canConnect;
        private set => SetProperty(ref _canConnect, value);
    }

    public RelayCommand ConnectCommand { get; }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public SortSpec Sort
    {
        get => _sort;
        private set
        {
            if (!SetProperty(ref _sort, value)) return;

            OnPropertyChanged(nameof(SortKeyName));
            OnPropertyChanged(nameof(SortAscending));
            OnPropertyChanged(nameof(SortLabel));
            OnPropertyChanged(nameof(SortToolTip));
            OnPropertyChanged(nameof(IsCustomSort));

            // The group key lives in the spec, so a navigation that restores a folder's
            // remembered grouping changes it from here rather than through Group.
            OnPropertyChanged(nameof(Group));
            OnPropertyChanged(nameof(GroupLabel));
            OnPropertyChanged(nameof(GroupToolTip));
            OnPropertyChanged(nameof(IsGrouped));
        }
    }

    public string SortKeyName => Sort.Key.ToString();
    public bool SortAscending => Sort.Direction == SortDirection.Ascending;

    /// <summary>True when sorted by anything other than the default Name ascending.</summary>
    public bool IsCustomSort => Sort.Key != SortKey.Name || Sort.Direction != SortDirection.Ascending;

    /// <summary>Sort keys offered in the toolbar Sort button and background context menu.</summary>
    public static readonly SortKey[] SortChoices =
    [
        SortKey.Name,
        SortKey.DateModified,
        SortKey.Type,
        SortKey.Size,
        SortKey.DateCreated,
    ];

    /// <summary>Group keys offered in the toolbar Group button and background context menu.</summary>
    public static readonly GroupKey[] GroupChoices =
    [
        GroupKey.None,
        GroupKey.Name,
        GroupKey.Type,
        GroupKey.Size,
        GroupKey.DateModified,
        GroupKey.DateCreated,
    ];

    public static string SortKeyLabel(SortKey key) => key switch
    {
        SortKey.Name => Loc.Text("S_Group_Name"),
        SortKey.Size => Loc.Text("S_Group_Size"),
        SortKey.Type => Loc.Text("S_Group_Type"),
        SortKey.DateModified => Loc.Text("S_Group_DateModified"),
        SortKey.DateCreated => Loc.Text("S_Group_DateCreated"),
        _ => key.ToString(),
    };

    public string SortLabel => SortKeyLabel(_sort.Key);

    public string SortToolTip => Loc.Format(
        "S_Tip_SortBy",
        SortLabel,
        Loc.Text(SortAscending ? "S_Sort_Ascending" : "S_Sort_Descending"));

    /// <summary>Selects <paramref name="key"/> from a menu (keeps direction if already on that key).</summary>
    public void SetSortKey(SortKey key)
    {
        if (_sort.Key == key) return;
        ApplySort(_sort.Toggled(key));
    }

    /// <summary>Sets ascending or descending order without changing the active sort key.</summary>
    public void SetSortDirection(SortDirection direction)
    {
        if (_sort.Direction == direction) return;
        ApplySort(_sort with { Direction = direction });
    }

    /// <summary>
    /// Puts the panel back on the sort it was left with, before it navigates anywhere.
    /// </summary>
    /// <remarks>
    /// Only the key and the direction: the grouping in the spec is left alone, because
    /// that belongs to the folder about to be opened and is restored from there.
    /// </remarks>
    public void RestoreSort(SortKey key, bool descending)
    {
        ApplySort(_sort with
        {
            Key = key,
            Direction = descending ? SortDirection.Descending : SortDirection.Ascending,
        });
    }

    /// <summary>
    /// What the rows are divided into: File Explorer's "Group by", or
    /// <see cref="GroupKey.None"/> for one flat list.
    /// </summary>
    /// <remarks>
    /// Part of the sort, not a flag beside it: the rows have to come out of the sort
    /// already gathered into their groups, or the headers end up in the order the groups
    /// happen to be met in rather than the order they belong in. So this re-sorts the
    /// listing already in memory -- no re-scan and no I/O -- and the view then draws a
    /// header wherever the group changes.
    /// <para>
    /// Per panel and not persisted, like the filter and the hidden-items toggle: a window
    /// that came back grouped by size would be a surprise.
    /// </para>
    /// </remarks>
    public GroupKey Group
    {
        get => _sort.Group;
        set
        {
            if (_sort.Group == value) return;

            ApplySort(_sort with { Group = value });

            // Only a choice is remembered. Navigation reads the memory but never writes
            // to it, which is what keeps browsing free of settings writes.
            Context.RememberGroupForFolder?.Invoke(CurrentPath, value);

            OnPropertyChanged();
            OnPropertyChanged(nameof(GroupLabel));
            OnPropertyChanged(nameof(GroupToolTip));
            OnPropertyChanged(nameof(IsGrouped));
        }
    }

    public string GroupLabel => EntryGrouping.GetLabel(_sort.Group);

    /// <summary>The Group by button's tooltip, which names what is grouped right now.</summary>
    public string GroupToolTip => Loc.Format("S_Tip_GroupBy", GroupLabel);

    public bool IsGrouped => _sort.Group != GroupKey.None;

    /// <summary>
    /// Which of File Explorer's views this tab draws: the Details grid, or one of the icon
    /// views.
    /// </summary>
    /// <remarks>
    /// Per tab, and remembered across a restart, which is the difference between this and
    /// the grouping beside it. A view is a decision about how you want to read a folder --
    /// pictures as pictures, a deep source tree as a dense list -- and having to make it
    /// again on every start would be worse than not having the views at all. The panel
    /// view is what reads it: it swaps the list's item template, its container style and
    /// its items panel, and nothing in the listing itself changes, so switching view costs
    /// one layout pass and no I/O.
    /// </remarks>
    public PanelViewMode ViewMode
    {
        get => _viewMode;
        set
        {
            if (!SetProperty(ref _viewMode, value)) return;

            OnPropertyChanged(nameof(ViewMetrics));
            OnPropertyChanged(nameof(ViewLabel));
            OnPropertyChanged(nameof(ViewToolTip));
            OnPropertyChanged(nameof(IsDetailsView));

            // The headers are the grid's own in Details and the tile panel's everywhere
            // else, so the sections exist only while an icon view is grouped.
            RebuildSections();
        }
    }

    /// <summary>The sizes the current view draws with. Bound by the tile templates.</summary>
    public PanelViewMetrics ViewMetrics => PanelViews.Of(_viewMode);

    public string ViewLabel => PanelViews.Label(_viewMode);

    /// <summary>The View button's tooltip, which names the view that is on.</summary>
    public string ViewToolTip => Loc.Format("S_Tip_View", ViewLabel);

    /// <summary>True for the grid. The column headers and the stock grouping live there.</summary>
    public bool IsDetailsView => _viewMode == PanelViewMode.Details;

    /// <summary>
    /// Where each group of the current listing starts, for the icon views, which draw
    /// their own headers.
    /// </summary>
    /// <remarks>
    /// Empty unless this tab is grouped and drawing tiles. The grid has WPF's own
    /// grouping, which virtualizes a stack of rows perfectly well; a wrapped layout it
    /// cannot virtualize at all, so the tile panel lays the headers out itself and this is
    /// what it lays them out from. One pass over the listing, which is already gathered
    /// into its groups by the sort.
    /// </remarks>
    public IReadOnlyList<EntrySection> Sections
    {
        get => _sections;
        private set => SetProperty(ref _sections, value);
    }

    private void RebuildSections()
    {
        Sections = _sort.Group == GroupKey.None || IsDetailsView
            ? []
            : EntryGrouping.BuildSections(_entries, _sort.Group, DateTime.Now);
    }

    /// <summary>
    /// Re-derives the text this panel composes itself, after a language change.
    /// </summary>
    /// <remarks>
    /// The status line is a built string rather than a binding, so it would otherwise keep
    /// the old language until the next navigation. A grouped panel is re-sorted outright:
    /// the header labels are what gather the rows, so they change with the language.
    /// </remarks>
    public void RefreshText()
    {
        StatusText = BuildStatus(_lastListing, Entries.Count, HasFilter);
        OnPropertyChanged(nameof(SelectionStatus));
        OnPropertyChanged(nameof(SortLabel));
        OnPropertyChanged(nameof(SortToolTip));
        OnPropertyChanged(nameof(GroupLabel));
        OnPropertyChanged(nameof(GroupToolTip));
        OnPropertyChanged(nameof(ViewLabel));
        OnPropertyChanged(nameof(ViewToolTip));

        if (_sort.Group != GroupKey.None) ApplySort(_sort);
    }

    public bool ShowHidden
    {
        get => _showHidden;
        set
        {
            // Nothing to reload before the panel has a folder: a new tab is given the
            // app-wide default while its path is still empty.
            if (SetProperty(ref _showHidden, value) && !string.IsNullOrEmpty(CurrentPath))
                _ = RefreshAsync();
        }
    }

    /// <summary>Which panel the window-level shortcuts act on.</summary>
    public bool IsActive
    {
        get => _isActive;
        set => SetProperty(ref _isActive, value);
    }

    public bool CanGoBack => _back.Count > 0;
    public bool CanGoForward => _forward.Count > 0;
    public bool CanGoUp => PathUtil.GetParent(CurrentPath) is not null;

    /// <summary>Marks this panel as the one keyboard shortcuts target.</summary>
    public void Activate() => _activated(this);

    // ---------------------------------------------------------------- navigation

    public async Task NavigateAsync(string path, bool recordHistory = true)
    {
        string target = PathUtil.Normalize(path);
        if (string.IsNullOrEmpty(target)) return;

        if (recordHistory && !string.IsNullOrEmpty(CurrentPath) &&
            !string.Equals(CurrentPath, target, StringComparison.OrdinalIgnoreCase))
        {
            _back.Push(CurrentPath);
            _forward.Clear();
        }

        await LoadAsync(target);
    }

    public async Task GoBackAsync()
    {
        if (_back.Count == 0) return;

        string target = _back.Pop();
        if (!string.IsNullOrEmpty(CurrentPath)) _forward.Push(CurrentPath);
        await LoadAsync(target);
    }

    public async Task GoForwardAsync()
    {
        if (_forward.Count == 0) return;

        string target = _forward.Pop();
        if (!string.IsNullOrEmpty(CurrentPath)) _back.Push(CurrentPath);
        await LoadAsync(target);
    }

    public async Task GoUpAsync()
    {
        string? parent = PathUtil.GetParent(CurrentPath);
        if (parent is null) return;

        // Remember where we came from so the child folder stays selected after going up.
        string from = CurrentPath;
        await NavigateAsync(parent);
        SelectByPath(from);
    }

    /// <summary>
    /// Opens the folder that holds <paramref name="fullPath"/> and selects it there. A
    /// drive root has no parent, so the panel simply opens it.
    /// </summary>
    public async Task RevealAsync(string fullPath)
    {
        string? parent = PathUtil.GetParent(fullPath);
        if (parent is null)
        {
            await NavigateAsync(fullPath);
            return;
        }

        await NavigateAsync(parent);
        SelectByPath(fullPath);
    }

    public Task RefreshAsync() =>
        string.IsNullOrEmpty(CurrentPath) ? Task.CompletedTask : LoadAsync(CurrentPath, keepSelection: true);

    private async Task CommitAddressAsync()
    {
        string target = PathUtil.Normalize(AddressText);
        IsEditingAddress = false;

        if (string.IsNullOrEmpty(target)) return;

        // A typed \\server\share is asked about on a worker, under a timeout: on the UI
        // thread a server that is switched off would freeze the window for 21 s.
        switch (await NetworkPaths.ProbeAsync(target))
        {
            case PathKind.Directory:
                await NavigateAsync(target);
                break;

            case PathKind.File:
                // Typing a file path opens it and moves the panel to its folder.
                await ShellActions.OpenAsync(target);
                string? dir = Path.GetDirectoryName(target);
                if (dir is not null) await NavigateAsync(dir);
                break;

            case PathKind.Unreachable:
                // Navigate anyway: the listing runs on a worker, says why it failed in the
                // panel, and leaves the path in place for a refresh once the server is up.
                await NavigateAsync(target);
                break;

            default:
                ErrorText = Loc.Text("S_Error_PathNotFound") + " " + target;
                break;
        }
    }

    /// <summary>
    /// Asks Windows for credentials for this folder's share, then lists it again.
    /// </summary>
    private async Task ConnectAsync()
    {
        if (!CanConnect || _isConnecting || string.IsNullOrEmpty(CurrentPath)) return;

        _isConnecting = true;
        ConnectCommand.RaiseCanExecuteChanged();
        try
        {
            var result = await NetworkConnections.ConnectAsync(Context.OwnerWindow(), CurrentPath);
            switch (result.Outcome)
            {
                case ConnectOutcome.Connected:
                    await RefreshAsync();
                    break;
                case ConnectOutcome.Failed:
                    ErrorText = result.Error ?? ErrorText;
                    break;
            }
        }
        finally
        {
            _isConnecting = false;
            ConnectCommand.RaiseCanExecuteChanged();
        }
    }

    /// <summary>Enter / double-click on a row.</summary>
    public async Task OpenAsync(FsEntry? entry)
    {
        entry ??= SelectedEntry;
        if (entry is null) return;

        if (entry.IsDirectory)
            await NavigateAsync(entry.FullPath);
        else
            await ShellActions.OpenAsync(entry.FullPath);
    }

    // ---------------------------------------------------------------- loading

    private async Task LoadAsync(string path, bool keepSelection = false)
    {
        int id = ++_navigationId;

        // Cancel whatever the previous navigation is still doing. Without this, clicking
        // quickly through folders leaves scans racing each other on the thread pool.
        _scanCts?.Cancel();
        _scanCts?.Dispose();
        var cts = new CancellationTokenSource();
        _scanCts = cts;

        string? previousSelection = keepSelection ? SelectedEntry?.FullPath : null;
        bool inPlace = keepSelection && string.Equals(path, CurrentPath, StringComparison.OrdinalIgnoreCase);
        IReadOnlyList<FsEntry> oldEntries = inPlace ? _entries : Array.Empty<FsEntry>();
        int previousIndex = inPlace && previousSelection is not null ? IndexOfPath(oldEntries, previousSelection) : -1;
        var pendingSelect = inPlace ? _pendingSelect : null;
        var sortBefore = _sort;
        if (inPlace)
        {
            _pendingSelect = null;

            // This scan will observe every change up to now, so drop any coalesced
            // watcher timer or already-queued UI callback from earlier events.
            // Genuine external changes arriving after this point remain live.
            _changePending = false;
            DiscardWatcherPending();
        }

        IsLoading = true;
        ErrorText = null;
        CanConnect = false;

        // How this folder was last grouped, before the scan rather than after it: the
        // sort that gathers the rows into their groups then runs on the worker thread with
        // everything else, and the first listing the panel shows is already right.
        if (Context.GroupForFolder is { } remembered)
        {
            var group = remembered(path);
            if (group != _sort.Group) Sort = _sort with { Group = group };
        }

        var options = new ScanOptions
        {
            ShowHidden = _showHidden,
            ShowSystem = _showHidden,
            ExpectedCapacity = _lastCount,
        };

        DirectoryListing listing;
        try
        {
            var spec = _sort;

            // Scan *and* sort off the UI thread. Sorting 50k rows takes long enough to
            // drop frames if it runs on the dispatcher.
            listing = await Task.Run(() =>
            {
                var scanned = DirectoryScanner.Scan(path, options, cts.Token);
                if (scanned.Entries is List<FsEntry> list)
                    EntrySort.Sort(list, spec);
                return scanned;
            }, cts.Token);
        }
        catch (OperationCanceledException)
        {
            // A newer navigation superseded this one; it owns the UI state now.
            return;
        }
        catch (Exception ex)
        {
            if (id == _navigationId)
            {
                IsLoading = false;
                ErrorText = ex.Message;
            }
            return;
        }

        // A newer navigation finished first -- discard this stale result.
        if (id != _navigationId) return;

        // If an in-place refresh (for example a trailing FileSystemWatcher notification
        // after our own post-operation scan) produced the exact same sorted snapshot,
        // leave the UI untouched so the list never re-renders or shifts scroll for nothing.
        if (inPlace
            && pendingSelect is null
            && sortBefore == _sort
            && _lastListing.HasError == listing.HasError
            && _lastListing.ErrorCode == listing.ErrorCode
            && ListingsEqual(_allEntries, listing.Entries))
        {
            IsLoading = false;
            UpdateWatch(listing);
            return;
        }

        if (inPlace) ListingReplacing?.Invoke(this, EventArgs.Empty);

        string previousPath = CurrentPath;
        CurrentPath = listing.Path;
        _allEntries = listing.Entries as List<FsEntry> ?? [.. listing.Entries];
        _lastCount = Math.Max(256, listing.Count);
        _lastListing = listing;

        ErrorText = listing.Error;
        CanConnect = listing.HasError && NetworkPaths.IsNetwork(listing.Path) &&
                     NetworkPaths.IsCredentialError(listing.ErrorCode);
        ConnectCommand.RaiseCanExecuteChanged();
        RebuildBreadcrumbs(listing.Path);
        ApplyFilter();
        IsLoading = false;

        // Resolve the real shell type descriptions for the extensions in this folder on a
        // worker, then bump the revision so the bound Type cells pick them up. Doing this
        // per row from the converter would mean a blocking shell call on the UI thread.
        if (_allEntries.Count > 0)
        {
            int warmFor = id;
            ShellImageService.Instance.WarmTypeNames(_allEntries, () =>
            {
                if (warmFor != _navigationId) return;

                TypeNameRevision++;

                // A panel grouped by type is ordered by those same descriptions, which
                // have only just arrived. Re-order so the headers read the way the Type
                // column now does, and so two extensions the shell calls the same thing
                // end up under one header.
                if (_sort.Group == GroupKey.Type) ApplySort(_sort);
            });
        }

        if (pendingSelect is { } targetSelect)
        {
            // For an explicit create/duplicate (Force == true), always select the new item.
            // For a rename (Force == false), select the renamed item unless the user already
            // clicked a different surviving row while the rename was in flight.
            bool keepOther = !targetSelect.Force
                             && previousSelection is not null
                             && !string.Equals(previousSelection, targetSelect.Path, StringComparison.OrdinalIgnoreCase)
                             && SelectByPath(previousSelection);

            if (!keepOther && !SelectByPath(targetSelect.Path))
                SelectedEntry = inPlace ? FindReplacementSelection(oldEntries, previousIndex, _entries) : null;
        }
        else if (previousSelection is not null)
        {
            // When the previously selected item disappeared during an in-place refresh (deleted
            // or moved out), advance to the next surviving neighbor as File Explorer does
            // instead of dropping selection and jumping back to index 0.
            if (!SelectByPath(previousSelection))
                SelectedEntry = inPlace ? FindReplacementSelection(oldEntries, previousIndex, _entries) : null;
        }
        else
        {
            SelectedEntry = null;
        }

        UpdateWatch(listing);

        if (inPlace) ListingReplaced?.Invoke(this, EventArgs.Empty);
        else if (!string.Equals(previousPath, listing.Path, StringComparison.OrdinalIgnoreCase))
            Navigated?.Invoke(this, previousPath, listing.Path);

        GoBackCommand.RaiseCanExecuteChanged();
        GoForwardCommand.RaiseCanExecuteChanged();
        GoUpCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
        OnPropertyChanged(nameof(CanGoUp));
    }

    // ---------------------------------------------------------------- live refresh

    /// <summary>
    /// Points the watcher at the folder just listed. A folder that could not be read is
    /// not watched; one already watched is left alone, so a refresh does not re-arm it.
    /// </summary>
    private void UpdateWatch(DirectoryListing listing)
    {
        if (listing.HasError || !_isTabVisible || _disposed)
        {
            _watcher.Stop();
            return;
        }

        if (!string.Equals(_watcher.Path, listing.Path, StringComparison.OrdinalIgnoreCase))
            _watcher.Watch(listing.Path);
    }

    /// <summary>
    /// Something in the folder changed -- us, another panel, File Explorer, a download.
    /// Rescans in place, which keeps scroll position and selection.
    /// </summary>
    private void OnDirectoryChanged(DirectoryChangeKind kind) => _ = OnDirectoryChangedAsync(kind);

    private async Task OnDirectoryChangedAsync(DirectoryChangeKind kind)
    {
        if (_disposed || !_isTabVisible || string.IsNullOrEmpty(CurrentPath)) return;

        // Defer ordinary folder-content changes before doing any filesystem probe when an
        // inline rename or file operation is active: we already know we will rescan once it
        // finishes, and probing mid-rename is wasted I/O. Only a Lost watch (the open folder
        // itself disappearing) still probes immediately.
        if (kind == DirectoryChangeKind.Changed && (RenamingEntry is not null || IsOperationRunning || _externalOperations > 0))
        {
            _changePending = true;
            return;
        }

        // The folder itself was deleted or renamed away: fall back to the nearest folder
        // that still exists instead of showing an error for a path that is gone.
        //
        // Every question here goes through the off-thread probe, so sleeping disks, cloud
        // mounts and down shares never stall the UI thread.
        string path = CurrentPath;
        bool missing = await NetworkPaths.ProbeAsync(path) == PathKind.Missing;
        if (!string.Equals(path, CurrentPath, StringComparison.OrdinalIgnoreCase) || _disposed) return;

        if (missing || kind == DirectoryChangeKind.Lost)
        {
            string? fallback = missing ? PathUtil.GetParent(path) : null;
            while (fallback is not null && await NetworkPaths.ProbeAsync(fallback) != PathKind.Directory)
                fallback = PathUtil.GetParent(fallback);

            if (!string.Equals(path, CurrentPath, StringComparison.OrdinalIgnoreCase) || _disposed) return;

            if (fallback is not null)
            {
                _ = NavigateAsync(fallback);
                return;
            }

            // Lost but still there (a share hiccup): rescan, which also re-arms the watch.
            if (kind == DirectoryChangeKind.Lost)
            {
                _ = RefreshAsync();
                return;
            }
        }

        // Re-check after awaiting the probe: a rename or operation may have started while
        // the worker checked whether the folder still exists.
        if (RenamingEntry is not null || IsOperationRunning || _externalOperations > 0)
        {
            _changePending = true;
            return;
        }

        _ = RefreshAsync();
    }

    internal void BeginExternalOperation() => _externalOperations++;

    internal void EndExternalOperation()
    {
        if (_externalOperations > 0) _externalOperations--;
        if (_externalOperations == 0 && !IsOperationRunning && RenamingEntry is null)
            FlushPendingChange();
    }

    private void DiscardWatcherPending()
    {
        _watcher.DiscardPending();
        Interlocked.Increment(ref _watcherToken);
    }

    private static bool ListingsEqual(IReadOnlyList<FsEntry> current, IReadOnlyList<FsEntry> incoming)
    {
        if (current.Count != incoming.Count) return false;

        for (int i = 0; i < current.Count; i++)
        {
            var a = current[i];
            var b = incoming[i];
            if (a.IsDirectory != b.IsDirectory
                || a.Size != b.Size
                || a.Attributes != b.Attributes
                || a.LastWriteUtc != b.LastWriteUtc
                || a.CreationUtc != b.CreationUtc
                || !string.Equals(a.Name, b.Name, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Applies a change that was held back while a rename was open.</summary>
    private void FlushPendingChange()
    {
        if (!_changePending) return;
        _changePending = false;
        _ = RefreshAsync();
    }

    private void ApplySort(SortSpec spec)
    {
        Sort = spec;

        var list = _allEntries;
        if (list.Count == 0) return;

        // Sorting operates on the full listing, never on the filtered view, so clearing
        // the filter afterwards reveals correctly ordered rows.
        if (list.Count < 4000)
        {
            // Small folders re-sort well under a frame, so keep it synchronous and avoid
            // the flash of an async round trip.
            var sorted = new List<FsEntry>(list);
            EntrySort.Sort(sorted, spec);
            _allEntries = sorted;
            ApplyFilter();
        }
        else
        {
            _ = ResortAsync(list, spec, ++_navigationId);
        }
    }

    private async Task ResortAsync(List<FsEntry> list, SortSpec spec, int id)
    {
        var sorted = await Task.Run(() =>
        {
            var copy = new List<FsEntry>(list);
            EntrySort.Sort(copy, spec);
            return copy;
        });

        if (id != _navigationId) return;

        _allEntries = sorted;
        ApplyFilter();
    }

    /// <summary>
    /// Recomputes <see cref="Entries"/> from the full listing and the filter text.
    /// </summary>
    /// <remarks>
    /// With no filter the full list is published by reference, so the common case costs
    /// nothing. Always assigning a new collection reference is what makes the binding
    /// refresh; mutating in place would leave the list stale.
    /// </remarks>
    private void ApplyFilter()
    {
        Entries = EntryFilter.Apply(_allEntries, _filterText);
        RebuildSections();
        StatusText = BuildStatus(_lastListing, Entries.Count, HasFilter);

        // A filtered-out selection would leave the list showing a highlight for a row
        // that is no longer there.
        if (SelectedEntry is not null && !Entries.Contains(SelectedEntry))
            SelectedEntry = null;
    }

    private bool SelectByPath(string fullPath)
    {
        foreach (var entry in _entries)
        {
            if (string.Equals(entry.FullPath, fullPath, StringComparison.OrdinalIgnoreCase))
            {
                SelectedEntry = entry;
                return true;
            }
        }

        return false;
    }

    private static int IndexOfPath(IReadOnlyList<FsEntry> entries, string fullPath)
    {
        for (int i = 0; i < entries.Count; i++)
        {
            if (string.Equals(entries[i].FullPath, fullPath, StringComparison.OrdinalIgnoreCase))
                return i;
        }

        return -1;
    }

    /// <summary>
    /// Picks the replacement selection after an in-place refresh when the previously
    /// focused entry no longer exists (deleted or moved out): prefers the nearest surviving
    /// item after it, then the nearest surviving item before it, matching File Explorer.
    /// </summary>
    private static FsEntry? FindReplacementSelection(
        IReadOnlyList<FsEntry> oldEntries,
        int anchorIndex,
        IReadOnlyList<FsEntry> newEntries)
    {
        if (newEntries.Count == 0 || anchorIndex < 0) return null;

        var byPath = new Dictionary<string, FsEntry>(newEntries.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var entry in newEntries) byPath.TryAdd(entry.FullPath, entry);

        for (int i = anchorIndex + 1; i < oldEntries.Count; i++)
        {
            if (byPath.TryGetValue(oldEntries[i].FullPath, out var next))
                return next;
        }

        for (int i = Math.Min(anchorIndex - 1, oldEntries.Count - 1); i >= 0; i--)
        {
            if (byPath.TryGetValue(oldEntries[i].FullPath, out var prev))
                return prev;
        }

        return newEntries[Math.Clamp(anchorIndex, 0, newEntries.Count - 1)];
    }

    private void RebuildBreadcrumbs(string path)
    {
        Breadcrumbs.Clear();

        var segments = PathUtil.Breadcrumbs(path);
        for (int i = 0; i < segments.Count; i++)
        {
            var (label, segmentPath) = segments[i];
            Breadcrumbs.Add(new BreadcrumbItem(label, segmentPath, i == segments.Count - 1));
        }
    }

    // ---------------------------------------------------------------- file operations

    /// <summary>
    /// Current multi-selection, or the single focused row when nothing is multi-selected.
    /// </summary>
    public IReadOnlyList<FsEntry> GetSelection()
    {
        var selection = Context.Selection?.Invoke();
        if (selection is { Count: > 0 }) return selection;

        return SelectedEntry is null ? [] : [SelectedEntry];
    }

    private IReadOnlyList<string> GetSelectedPaths()
    {
        var selection = GetSelection();
        if (selection.Count == 0) return [];

        var paths = new List<string>(selection.Count);
        foreach (var entry in selection) paths.Add(entry.FullPath);
        return paths;
    }

    public int SelectionCount
    {
        get => _selectionCount;
        set
        {
            if (SetProperty(ref _selectionCount, value))
                OnPropertyChanged(nameof(SelectionStatus));
        }
    }

    /// <summary>Right-hand status text: the selection count, or the focused row name.</summary>
    public string SelectionStatus => _selectionCount > 1
        ? Loc.Format("S_Status_Selected", _selectionCount.ToString("N0"))
        : SelectedEntry?.Name ?? string.Empty;

    /// <summary>True while a shell operation is in flight, so the UI can show it.</summary>
    public bool IsOperationRunning
    {
        get => _isOperationRunning;
        private set => SetProperty(ref _isOperationRunning, value);
    }

    private void PutOnClipboard(bool move)
    {
        var paths = GetSelectedPaths();
        if (paths.Count == 0) return;

        if (!FileClipboard.SetFiles(paths, move))
            ErrorText = Loc.Text("S_Error_Clipboard");
    }

    /// <summary>
    /// Paths the way Windows 11's "Copy as path" (Ctrl+Shift+C) writes them: each in double
    /// quotes, so one with spaces pastes into a command line whole, one per line.
    /// </summary>
    public static string FormatPathsAsText(IEnumerable<string> paths) =>
        string.Join("\r\n", paths.Select(path => "\"" + path + "\""));

    /// <summary>
    /// The selected items' paths as text; with nothing selected, the folder the panel shows,
    /// which is the path a user pressing the keys in an empty folder is after.
    /// </summary>
    private void CopyPathsAsText()
    {
        var paths = GetSelectedPaths();
        if (paths.Count == 0 && !string.IsNullOrEmpty(CurrentPath)) paths = [CurrentPath];
        if (paths.Count == 0) return;

        if (!FileClipboard.SetText(FormatPathsAsText(paths)))
            ErrorText = Loc.Text("S_Error_Clipboard");
    }

    private Task PasteAsync() => PasteIntoAsync(CurrentPath);

    private async Task PasteIntoAsync(string destination)
    {
        if (string.IsNullOrEmpty(destination)) return;
        if (!FileClipboard.TryGetFiles(out var paths, out bool move) || paths.Count == 0) return;

        if (move)
        {
            paths = ExcludeSameFolder(paths, destination);
            if (paths.Count == 0)
            {
                // Pasting cut items back into their own folder is a no-op in File Explorer;
                // clear the cut without invoking a self-collision shell prompt.
                FileClipboard.Clear();
                return;
            }
        }

        var result = await RunOperationAsync(new FileOperationRequest
        {
            Kind = move ? FileOperationKind.Move : FileOperationKind.Copy,
            Sources = paths,
            DestinationFolder = destination,
            OwnerWindow = Context.OwnerWindow(),
        });

        // A cut is consumed once. Leaving it on the clipboard would let a second paste
        // try to move files that are no longer at the recorded paths.
        if (move && result is { Succeeded: true, Aborted: false })
            FileClipboard.Clear();
    }

    private async Task DeleteSelectionAsync(bool permanent)
    {
        var paths = GetSelectedPaths();
        if (paths.Count == 0) return;

        // No confirmation of our own: the shell prompts for a permanent delete and, by
        // Windows 11 default, stays quiet for a Recycle Bin delete. Adding a second
        // dialog on top would be the wrong kind of helpful.
        await RunOperationAsync(new FileOperationRequest
        {
            Kind = FileOperationKind.Delete,
            Sources = paths,
            PermanentDelete = permanent,
            OwnerWindow = Context.OwnerWindow(),
        });
    }

    private async Task CreateFolderAsync()
    {
        string targetFolder = CurrentPath;
        if (string.IsNullOrEmpty(targetFolder)) return;

        string name = await Task.Run(() => NextAvailableFolderName(targetFolder));
        if (!string.Equals(targetFolder, CurrentPath, StringComparison.OrdinalIgnoreCase) || _disposed) return;

        string created = Path.Combine(targetFolder, name);
        var result = await RunOperationAsync(new FileOperationRequest
        {
            Kind = FileOperationKind.NewFolder,
            DestinationFolder = targetFolder,
            NewName = name,
            OwnerWindow = Context.OwnerWindow(),
        }, selectAfter: created, forceSelectAfter: true);

        if (result is not { Succeeded: true }) return;

        // Select the new folder and open it for renaming, the way Explorer does, so the
        // placeholder name never has to be kept.
        if (SelectedEntry is null || !string.Equals(SelectedEntry.FullPath, created, StringComparison.OrdinalIgnoreCase))
            SelectByPath(created);

        if (SelectedEntry is not null) BeginRename();
    }

    /// <summary>
    /// Unpacks an archive, either into a new folder named after it or into the folder it
    /// is already in.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Extraction is a copy out of the archive: the shell presents an archive as a folder,
    /// so handing its top-level items to <c>IFileOperation</c> is what unpacks them, with
    /// the native progress dialog, the per-conflict prompts and the undo record that every
    /// other copy in the app gets. There is no decompression code here, and none is wanted.
    /// </para>
    /// <para>
    /// The new folder is uniquified rather than merged into: "report (2)" beside an
    /// existing "report" is cheap to delete, where a merge would start asking about every
    /// conflicting file and could not be undone as one thing. Unpacking into the current
    /// folder is the other choice the user can make, and there the shell's own prompts are
    /// exactly right -- they were asked for.
    /// </para>
    /// <para>
    /// Only the top level is listed here (<c>maxDepth: 0</c>) -- the shell copies each
    /// folder's contents itself, so walking the whole archive first would be work thrown
    /// away.
    /// </para>
    /// </remarks>
    public async Task<FileOperationResult?> ExtractArchiveAsync(
        FsEntry? archive, ArchiveExtractTo target = ArchiveExtractTo.NewFolder)
    {
        if (archive is null || archive.IsDirectory) return null;

        string parent = archive.Directory;
        var listing = await ArchiveBrowser.ReadAsync(archive.FullPath, limit: int.MaxValue, maxDepth: 0);
        if (listing is null || listing.IsEmpty)
        {
            ErrorText = Loc.Text("S_Archive_NothingToExtract");
            return null;
        }

        string folder = parent;
        if (target == ArchiveExtractTo.NewFolder)
        {
            folder = Path.Combine(parent, NextAvailableName(parent, archive.BaseName));

            // The destination is made with its own shell call, deliberately outside
            // RunOperationAsync: the user asked for one thing, so one toast and one
            // history entry is what they get, for the copy that does the work.
            var made = await FileOperations.ExecuteAsync(new FileOperationRequest
            {
                Kind = FileOperationKind.NewFolder,
                DestinationFolder = parent,
                NewName = Path.GetFileName(folder),
                Silent = true,
                OwnerWindow = Context.OwnerWindow(),
            });

            if (!made.Succeeded)
            {
                ErrorText = made.Error;
                return made;
            }
        }

        var sources = new List<string>(listing.Roots.Count);
        foreach (var entry in listing.Roots) sources.Add(entry.ParsingPath);

        var result = await RunOperationAsync(new FileOperationRequest
        {
            Kind = FileOperationKind.Copy,
            Sources = sources,
            DestinationFolder = folder,
            OwnerWindow = Context.OwnerWindow(),
        });

        if (target != ArchiveExtractTo.NewFolder) return result;

        // Nothing arrived -- the copy failed, or the user cancelled it. An empty folder
        // left behind would be litter, so it goes; one with anything in it stays.
        try
        {
            if (IsEmptyFolder(folder)) Directory.Delete(folder);
        }
        catch (Exception)
        {
            // It was a courtesy; an undeletable folder is not worth an error.
        }

        if (result is { Succeeded: true } && Directory.Exists(folder)) SelectByPath(folder);
        return result;
    }

    private static bool IsEmptyFolder(string path)
    {
        try
        {
            return Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).GetEnumerator().MoveNext();
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// <paramref name="name"/> in <paramref name="parent"/>, or "name (2)", "name (3)"...
    /// if something is already there.
    /// </summary>
    private static string NextAvailableName(string parent, string name)
    {
        if (!Path.Exists(Path.Combine(parent, name))) return name;

        for (int i = 2; i < 1000; i++)
        {
            string candidate = $"{name} ({i})";
            if (!Path.Exists(Path.Combine(parent, candidate))) return candidate;
        }

        return name + " " + Guid.NewGuid().ToString("N")[..6];
    }

    private async Task TransferToOtherPanelAsync(FileOperationKind kind)
    {
        var other = Context.OtherPanel();
        if (other is null || string.IsNullOrEmpty(other.CurrentPath)) return;

        var paths = GetSelectedPaths();
        if (paths.Count == 0) return;

        if (kind == FileOperationKind.Move)
        {
            paths = ExcludeSameFolder(paths, other.CurrentPath);
            if (paths.Count == 0) return;
        }

        await RunOperationAsync(new FileOperationRequest
        {
            Kind = kind,
            Sources = paths,
            DestinationFolder = other.CurrentPath,
            OwnerWindow = Context.OwnerWindow(),
        });
    }

    /// <summary>
    /// Copies or moves dropped paths into <paramref name="destinationFolder"/>.
    /// Called by the view when a drag lands on this panel.
    /// </summary>
    public Task<FileOperationResult?> DropAsync(
        IReadOnlyList<string> paths, string destinationFolder, bool move)
    {
        if (paths.Count == 0 || string.IsNullOrEmpty(destinationFolder))
            return Task.FromResult<FileOperationResult?>(null);

        if (move)
        {
            paths = ExcludeSameFolder(paths, destinationFolder);
            if (paths.Count == 0) return Task.FromResult<FileOperationResult?>(null);
        }

        return RunOperationAsync(new FileOperationRequest
        {
            Kind = move ? FileOperationKind.Move : FileOperationKind.Copy,
            Sources = paths,
            DestinationFolder = destinationFolder,
            OwnerWindow = Context.OwnerWindow(),
        });
    }

    private static IReadOnlyList<string> ExcludeSameFolder(IReadOnlyList<string> paths, string destination)
    {
        List<string>? filtered = null;
        for (int i = 0; i < paths.Count; i++)
        {
            if (PathUtil.IsInDirectory(paths[i], destination))
            {
                if (filtered is null)
                {
                    filtered = new List<string>(paths.Count - 1);
                    for (int j = 0; j < i; j++) filtered.Add(paths[j]);
                }
            }
            else
            {
                filtered?.Add(paths[i]);
            }
        }

        return filtered ?? paths;
    }

    private async Task<FileOperationResult?> RunOperationAsync(
        FileOperationRequest request, string? selectAfter = null, bool forceSelectAfter = false)
    {
        IsOperationRunning = true;
        ErrorText = null;

        var affected = CollectAffectedFolders(request);
        var suspendedWatchers = Context.SuspendWatchersFor?.Invoke(affected);

        // A copy, move or delete gets a toast under the history button with its progress.
        var (tracked, toast) = OperationToasts.Instance.Begin(request);

        FileOperationResult result;
        try
        {
            result = await FileOperations.ExecuteAsync(tracked);
        }
        finally
        {
            IsOperationRunning = false;
        }

        OperationToasts.Instance.Finish(toast, result);
        OperationHistory.Instance.Record(request, result);

        if (!result.Succeeded)
        {
            // Release watcher deferral first so any affected panel (source or destination)
            // that observed partial changes before the failure refreshes once.
            suspendedWatchers?.Dispose();
            FlushPendingChange();
            ErrorText = result.Error;
            return result;
        }

        try
        {
            // The refresh below supersedes anything held back meanwhile.
            _changePending = false;

            if (selectAfter is not null && !result.Aborted)
                _pendingSelect = (selectAfter, forceSelectAfter);

            // Refresh only panels viewing folders touched by this operation so unrelated panels
            // in a multi-panel layout are never regenerated unnecessarily.
            if (Context.RefreshFolders is { } refreshFolders)
                await refreshFolders(affected);
            else
                await Context.RefreshAll();
        }
        finally
        {
            suspendedWatchers?.Dispose();
        }

        return result;
    }

    private HashSet<string> CollectAffectedFolders(FileOperationRequest request)
    {
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(CurrentPath)) folders.Add(CurrentPath);
        if (!string.IsNullOrEmpty(request.DestinationFolder)) folders.Add(request.DestinationFolder);

        foreach (string source in request.Sources)
        {
            string? parent = PathUtil.GetParent(source);
            if (!string.IsNullOrEmpty(parent)) folders.Add(parent);
        }

        return folders;
    }

    // ---------------------------------------------------------------- shell menu

    /// <summary>Ids of the app's own entries in the native menu.</summary>
    internal enum MenuCommand
    {
        OpenInNewTab,
        OpenInOtherPanel,
        CopyToOtherPanel,
        MoveToOtherPanel,
        Paste,
        Refresh,
        BatchRename,

        // Folder background submenus (optional via Settings -> View)
        ViewExtraLargeIcons,
        ViewLargeIcons,
        ViewMediumIcons,
        ViewSmallIcons,
        ViewList,
        ViewDetails,

        SortName,
        SortDateModified,
        SortType,
        SortSize,
        SortDateCreated,
        SortAscending,
        SortDescending,

        GroupNone,
        GroupName,
        GroupType,
        GroupSize,
        GroupDateModified,
        GroupDateCreated,
    }

    /// <summary>
    /// Verbs that never change the folder contents, so invoking them needs no reload.
    /// Anything else -- including third-party verbs we cannot know about, such as
    /// "Extract here" -- is followed by a refresh, which costs a few milliseconds.
    /// </summary>
    private static readonly HashSet<string> ReadOnlyVerbs = new(StringComparer.OrdinalIgnoreCase)
    {
        "open", "openas", "opennewwindow", "opennewprocess", "opennewtab", "explore", "edit",
        "print", "find", "properties", "runas", "runasuser", "pintohome", "pintostartscreen",
        "copyaspath", "windows.share", "share", "play", "preview",
    };

    /// <summary>
    /// Shows the native shell context menu at a screen position. Returns false when the
    /// menu could not be built (an unbindable path), so the view can fall back to its own.
    /// </summary>
    /// <param name="forSelection">True for the selected rows; false for the folder background.</param>
    /// <param name="extended">Shift was held: include extended verbs.</param>
    public bool ShowShellMenu(int screenX, int screenY, bool forSelection, bool extended)
    {
        if (string.IsNullOrEmpty(CurrentPath)) return false;

        var selection = forSelection ? GetSelection() : [];
        var other = Context.OtherPanel();
        bool hasOther = other is not null && !string.IsNullOrEmpty(other.CurrentPath);

        var commands = BuildShellCommands(selection, hasOther);

        var items = new List<string>(selection.Count);
        foreach (var entry in selection) items.Add(entry.FullPath);

        var result = ShellContextMenu.Show(new ShellMenuRequest
        {
            OwnerWindow = Context.OwnerWindow(),
            Folder = CurrentPath,
            Items = items,
            ScreenX = screenX,
            ScreenY = screenY,
            Extended = extended,
            Commands = commands,
            InterceptVerb = verb => InterceptVerb(verb, selection),
        });

        switch (result.Outcome)
        {
            case ShellMenuOutcome.Unavailable:
                return false;

            case ShellMenuOutcome.Command:
                RunMenuCommand((MenuCommand)result.CommandId, selection, other);
                break;

            case ShellMenuOutcome.Invoked when result.Verb is null || !ReadOnlyVerbs.Contains(result.Verb):
                _ = RefreshAsync();
                break;

            case ShellMenuOutcome.Failed:
                ErrorText = result.Verb is null
                    ? "The shell command failed."
                    : $"The shell command '{result.Verb}' failed.";
                break;
        }

        return true;
    }

    /// <summary>
    /// Builds the app-supplied commands merged into the native shell context menu.
    /// For the folder background (<paramref name="selection"/> empty), <c>IShellFolder.CreateViewObject</c>
    /// only provides folder extensions (New, Properties) and omits view-level items such as
    /// Paste and Refresh, so we supply both here.
    /// </summary>
    internal List<ShellMenuCommand> BuildShellCommands(IReadOnlyList<FsEntry> selection, bool hasOther)
    {
        var commands = new List<ShellMenuCommand>();
        if (selection.Count > 0)
        {
            if (selection is [{ IsDirectory: true }])
            {
                commands.Add(new((int)MenuCommand.OpenInNewTab, Loc.Text("S_Shell_OpenInNewTab"), Context.OpenInNewTab is not null));
                commands.Add(new((int)MenuCommand.OpenInOtherPanel, Loc.Text("S_Shell_OpenInOtherPanel"), hasOther));
            }

            commands.Add(new((int)MenuCommand.CopyToOtherPanel, Loc.Text("S_Shell_CopyToOtherPanel"), hasOther));
            commands.Add(new((int)MenuCommand.MoveToOtherPanel, Loc.Text("S_Shell_MoveToOtherPanel"), hasOther));
            commands.Add(new((int)MenuCommand.BatchRename, Loc.Text("S_Shell_BatchRename"), Context.BatchRename is not null));
        }
        else
        {
            var (showView, showSort, showGroup) = Context.ContextMenuOptions?.Invoke() ?? (true, true, true);
            bool addedSubmenu = false;

            if (showView)
            {
                commands.Add(new(0, Loc.Text("S_Shell_View"), Children: BuildViewSubmenu()));
                addedSubmenu = true;
            }

            if (showSort)
            {
                commands.Add(new(0, Loc.Text("S_Shell_SortBy"), Children: BuildSortSubmenu()));
                addedSubmenu = true;
            }

            if (showGroup)
            {
                commands.Add(new(0, Loc.Text("S_Shell_GroupBy"), Children: BuildGroupSubmenu()));
                addedSubmenu = true;
            }

            if (addedSubmenu)
                commands.Add(ShellMenuCommand.Separator);

            // Cheap format-availability check (no clipboard lock) so Paste is always
            // accurate even if WM_CLIPBOARDUPDATE has not yet been dispatched.
            ClipboardState.Refresh();
            commands.Add(new((int)MenuCommand.Paste, Loc.Text("S_Shell_Paste"), ClipboardState.HasFiles));
            commands.Add(new((int)MenuCommand.Refresh, Loc.Text("S_Shell_Refresh")));
            commands.Add(new((int)MenuCommand.OpenInOtherPanel, Loc.Text("S_Shell_OpenInOtherPanel"), hasOther));
        }

        return commands;
    }

    private List<ShellMenuCommand> BuildViewSubmenu()
    {
        var items = new List<ShellMenuCommand>(PanelViews.MenuOrder.Length + 1);
        foreach (var mode in PanelViews.MenuOrder)
        {
            items.Add(new((int)MenuCommandForView(mode), PanelViews.Label(mode), Checked: ViewMode == mode));
            if (mode == PanelViewMode.List) items.Add(ShellMenuCommand.Separator);
        }

        return items;
    }

    private List<ShellMenuCommand> BuildSortSubmenu()
    {
        var items = new List<ShellMenuCommand>(SortChoices.Length + 3);
        foreach (var key in SortChoices)
            items.Add(new((int)MenuCommandForSort(key), SortKeyLabel(key), Checked: Sort.Key == key));

        items.Add(ShellMenuCommand.Separator);
        items.Add(new((int)MenuCommand.SortAscending, Loc.Text("S_Sort_Ascending"), Checked: SortAscending));
        items.Add(new((int)MenuCommand.SortDescending, Loc.Text("S_Sort_Descending"), Checked: !SortAscending));
        return items;
    }

    private List<ShellMenuCommand> BuildGroupSubmenu()
    {
        var items = new List<ShellMenuCommand>(GroupChoices.Length + 1);
        foreach (var key in GroupChoices)
        {
            items.Add(new((int)MenuCommandForGroup(key), EntryGrouping.GetLabel(key), Checked: Group == key));
            if (key == GroupKey.None) items.Add(ShellMenuCommand.Separator);
        }

        return items;
    }

    private static MenuCommand MenuCommandForView(PanelViewMode mode) => mode switch
    {
        PanelViewMode.ExtraLargeIcons => MenuCommand.ViewExtraLargeIcons,
        PanelViewMode.LargeIcons => MenuCommand.ViewLargeIcons,
        PanelViewMode.MediumIcons => MenuCommand.ViewMediumIcons,
        PanelViewMode.SmallIcons => MenuCommand.ViewSmallIcons,
        PanelViewMode.List => MenuCommand.ViewList,
        _ => MenuCommand.ViewDetails,
    };

    private static MenuCommand MenuCommandForSort(SortKey key) => key switch
    {
        SortKey.Name => MenuCommand.SortName,
        SortKey.DateModified => MenuCommand.SortDateModified,
        SortKey.Type => MenuCommand.SortType,
        SortKey.Size => MenuCommand.SortSize,
        SortKey.DateCreated => MenuCommand.SortDateCreated,
        _ => MenuCommand.SortName,
    };

    private static MenuCommand MenuCommandForGroup(GroupKey key) => key switch
    {
        GroupKey.None => MenuCommand.GroupNone,
        GroupKey.Name => MenuCommand.GroupName,
        GroupKey.Type => MenuCommand.GroupType,
        GroupKey.Size => MenuCommand.GroupSize,
        GroupKey.DateModified => MenuCommand.GroupDateModified,
        GroupKey.DateCreated => MenuCommand.GroupDateCreated,
        _ => MenuCommand.GroupNone,
    };

    /// <summary>
    /// Takes over the verbs where the app has a better answer than the shell.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item><c>open</c> on a folder would start a File Explorer window; here it navigates the panel.</item>
    /// <item><c>rename</c> needs a shell view to edit in; outside File Explorer it does nothing,
    /// so it opens the inline rename instead.</item>
    /// <item><c>delete</c>, <c>paste</c> and <c>newfolder</c> go through our own operation path, which
    /// refreshes both panels, clears a consumed cut, and opens the new folder for renaming.</item>
    /// <item><c>cut</c> and <c>copy</c> use our clipboard writer, so the result is identical
    /// whichever way the user copied.</item>
    /// </list>
    /// </remarks>
    private bool InterceptVerb(string verb, IReadOnlyList<FsEntry> selection)
    {
        bool shift = (System.Windows.Input.Keyboard.Modifiers & System.Windows.Input.ModifierKeys.Shift) != 0;

        switch (verb)
        {
            case "open" or "explore" when selection is [{ IsDirectory: true } folder]:
                _ = NavigateAsync(folder.FullPath);
                return true;

            case "rename" when selection.Count == 1:
                SelectedEntry = selection[0];
                BeginRename();
                return true;

            case "delete" when selection.Count > 0:
                _ = DeleteSelectionAsync(permanent: shift);
                return true;

            case "cut" when selection.Count > 0:
                PutOnClipboard(move: true);
                return true;

            case "copy" when selection.Count > 0:
                PutOnClipboard(move: false);
                return true;

            case "paste":
                // On a folder row, paste goes into that folder, as in File Explorer.
                _ = PasteIntoAsync(selection is [{ IsDirectory: true } target] ? target.FullPath : CurrentPath);
                return true;

            case "newfolder" when selection.Count == 0:
                _ = CreateFolderAsync();
                return true;

            case "refresh":
                _ = RefreshAsync();
                return true;

            default:
                return false;
        }
    }

    internal void RunMenuCommand(MenuCommand command, IReadOnlyList<FsEntry> selection, FilePanelViewModel? other)
    {
        switch (command)
        {
            case MenuCommand.OpenInNewTab when selection is [{ IsDirectory: true } tabFolder]:
                Context.OpenInNewTab?.Invoke(tabFolder.FullPath, false);
                break;

            case MenuCommand.OpenInOtherPanel when other is not null:
                string target = selection is [{ IsDirectory: true } folder] ? folder.FullPath : CurrentPath;
                _ = other.NavigateAsync(target);
                break;

            case MenuCommand.CopyToOtherPanel:
                _ = TransferToOtherPanelAsync(FileOperationKind.Copy);
                break;

            case MenuCommand.MoveToOtherPanel:
                _ = TransferToOtherPanelAsync(FileOperationKind.Move);
                break;

            case MenuCommand.Paste:
                _ = PasteAsync();
                break;

            case MenuCommand.Refresh:
                _ = RefreshAsync();
                break;

            case MenuCommand.BatchRename when selection.Count > 0:
                Context.BatchRename?.Invoke(this, selection);
                break;

            case MenuCommand.ViewExtraLargeIcons: ViewMode = PanelViewMode.ExtraLargeIcons; break;
            case MenuCommand.ViewLargeIcons: ViewMode = PanelViewMode.LargeIcons; break;
            case MenuCommand.ViewMediumIcons: ViewMode = PanelViewMode.MediumIcons; break;
            case MenuCommand.ViewSmallIcons: ViewMode = PanelViewMode.SmallIcons; break;
            case MenuCommand.ViewList: ViewMode = PanelViewMode.List; break;
            case MenuCommand.ViewDetails: ViewMode = PanelViewMode.Details; break;

            case MenuCommand.SortName: SetSortKey(SortKey.Name); break;
            case MenuCommand.SortDateModified: SetSortKey(SortKey.DateModified); break;
            case MenuCommand.SortType: SetSortKey(SortKey.Type); break;
            case MenuCommand.SortSize: SetSortKey(SortKey.Size); break;
            case MenuCommand.SortDateCreated: SetSortKey(SortKey.DateCreated); break;
            case MenuCommand.SortAscending: SetSortDirection(SortDirection.Ascending); break;
            case MenuCommand.SortDescending: SetSortDirection(SortDirection.Descending); break;

            case MenuCommand.GroupNone: Group = GroupKey.None; break;
            case MenuCommand.GroupName: Group = GroupKey.Name; break;
            case MenuCommand.GroupType: Group = GroupKey.Type; break;
            case MenuCommand.GroupSize: Group = GroupKey.Size; break;
            case MenuCommand.GroupDateModified: Group = GroupKey.DateModified; break;
            case MenuCommand.GroupDateCreated: Group = GroupKey.DateCreated; break;
        }
    }

    private void ShowProperties()
    {
        if (string.IsNullOrEmpty(CurrentPath)) return;

        var paths = GetSelectedPaths();

        // Nothing selected: the folder itself, which is what Alt+Enter on empty space does
        // in File Explorer.
        IReadOnlyList<string> targets = paths.Count > 0 ? paths : [CurrentPath];

        if (!ShellActions.ShowProperties(Context.OwnerWindow(), targets))
            ErrorText = "Could not open Properties.";
    }

    private async Task OpenWithAsync()
    {
        var entry = SelectedEntry;
        if (entry is null || entry.IsDirectory) return;

        await ShellActions.OpenWithAsync(entry.FullPath, Context.OwnerWindow());
    }

    /// <summary>Finds an unused "New folder" name, matching Explorer's numbering.</summary>
    private static string NextAvailableFolderName(string parent)
    {
        const string baseName = "New folder";
        if (!Directory.Exists(Path.Combine(parent, baseName))) return baseName;

        for (int i = 2; i < 1000; i++)
        {
            string candidate = $"{baseName} ({i})";
            if (!Directory.Exists(Path.Combine(parent, candidate))) return candidate;
        }

        return baseName + " " + Guid.NewGuid().ToString("N")[..6];
    }

    // ---------------------------------------------------------------- rename

    /// <summary>The row currently being renamed in place, or null.</summary>
    public FsEntry? RenamingEntry
    {
        get => _renamingEntry;
        private set => SetProperty(ref _renamingEntry, value);
    }

    /// <summary>Text bound to the inline rename box.</summary>
    public string RenameText
    {
        get => _renameText;
        set => SetProperty(ref _renameText, value);
    }

    /// <summary>
    /// True while the inline name box is naming a copy (Ctrl+D) rather than renaming.
    /// </summary>
    public bool IsDuplicating
    {
        get => _isDuplicating;
        private set => SetProperty(ref _isDuplicating, value);
    }

    private void BeginRename()
    {
        var entry = SelectedEntry;
        if (entry is null) return;

        IsDuplicating = false;
        RenameText = entry.Name;
        RenamingEntry = entry;
    }

    /// <summary>
    /// "Duplicate as" (Ctrl+D, as in OneCommander): opens the inline name box on the
    /// selected item with a free name proposed; Enter copies the item into the same
    /// folder under the name in the box.
    /// </summary>
    private void BeginDuplicate()
    {
        var entry = SelectedEntry;
        if (entry is null || string.IsNullOrEmpty(CurrentPath)) return;

        IsDuplicating = true;
        RenameText = NextAvailableCopyName(entry);
        RenamingEntry = entry;
    }

    private void CancelRename()
    {
        RenamingEntry = null;
        RenameText = string.Empty;
        IsDuplicating = false;
        FlushPendingChange();
    }

    private async Task CommitRenameAsync()
    {
        var entry = RenamingEntry;
        string newName = RenameText.Trim();
        bool duplicate = IsDuplicating;

        CancelRename();

        if (entry is null) return;
        if (newName.Length == 0 || newName == entry.Name) return;

        if (duplicate)
        {
            await DuplicateAsync(entry, newName);
            return;
        }

        string renamedPath = Path.Combine(entry.Directory, newName);
        var result = await RunOperationAsync(new FileOperationRequest
        {
            Kind = FileOperationKind.Rename,
            Sources = [entry.FullPath],
            NewName = newName,
            OwnerWindow = Context.OwnerWindow(),
        }, selectAfter: renamedPath, forceSelectAfter: false);

        if (result is { Succeeded: true } && SelectedEntry is null)
            SelectByPath(renamedPath);
    }

    private async Task DuplicateAsync(FsEntry entry, string newName)
    {
        // A name that is already taken goes to the shell as is: IFileOperation then shows
        // its own replace / skip / keep-both prompt, the same as any copy.
        string copiedPath = Path.Combine(entry.Directory, newName);
        var result = await RunOperationAsync(new FileOperationRequest
        {
            Kind = FileOperationKind.Copy,
            Sources = [entry.FullPath],
            DestinationFolder = entry.Directory,
            NewName = newName,
            OwnerWindow = Context.OwnerWindow(),
        }, selectAfter: copiedPath, forceSelectAfter: true);

        if (result is { Succeeded: true, Aborted: false } && SelectedEntry is null)
            SelectByPath(copiedPath);
    }

    /// <summary>
    /// Proposes "name - Copy.ext", then "name - Copy (2).ext" and so on, the numbering
    /// File Explorer uses for a copy in the same folder.
    /// </summary>
    private static string NextAvailableCopyName(FsEntry entry)
    {
        string stem = entry.IsDirectory ? entry.Name : Path.GetFileNameWithoutExtension(entry.Name);
        string extension = entry.IsDirectory ? string.Empty : Path.GetExtension(entry.Name);

        // A dot-file such as ".gitignore" has no stem; keep the whole name in front.
        if (stem.Length == 0)
        {
            stem = entry.Name;
            extension = string.Empty;
        }

        for (int i = 1; i < 1000; i++)
        {
            string candidate = i == 1 ? $"{stem} - Copy{extension}" : $"{stem} - Copy ({i}){extension}";
            string path = Path.Combine(entry.Directory, candidate);
            if (!File.Exists(path) && !Directory.Exists(path)) return candidate;
        }

        return $"{stem} - Copy {Guid.NewGuid().ToString("N")[..6]}{extension}";
    }

    private static string BuildStatus(DirectoryListing listing, int shownCount, bool filtered)
    {
        // The shell's own error text, in the language Windows wrote it in.
        if (listing.HasError) return listing.Error!;
        if (listing.Count == 0) return Loc.Text("S_Status_Empty");

        // The counts are formatted first and passed in as text, so the strings file only
        // ever has to carry "{0}" and not a number format alongside it.
        if (filtered)
            return Loc.Format("S_Status_Filtered", shownCount.ToString("N0"), listing.Count.ToString("N0"));

        string items = listing.FolderCount > 0 && listing.FileCount > 0
            ? Loc.Format("S_Status_FoldersFiles", listing.FolderCount.ToString("N0"), listing.FileCount.ToString("N0"))
            : listing.FolderCount > 0
                ? Loc.Format("S_Status_Folders", listing.FolderCount.ToString("N0"))
                : Loc.Format("S_Status_Files", listing.FileCount.ToString("N0"));

        string size = listing.TotalSize > 0 ? "  ·  " + SizeFormatter.Format(listing.TotalSize) : string.Empty;

        // The scan time is shown deliberately: a visible number is the cheapest
        // regression alarm we have during development.
        return $"{items}{size}  ·  {listing.Elapsed.TotalMilliseconds:N0} ms";
    }
}
