using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using Explorer.App.Operations;
using Explorer.App.Search;
using Explorer.App.Settings;
using Explorer.App.ViewModels;
using Explorer.Core.Model;
using Explorer.Shell;
using Explorer.Shell.Interop;

namespace Explorer.App.Views;

/// <summary>
/// The search window: a query box over a list of every matching file and folder.
/// </summary>
/// <remarks>
/// <para>
/// Modeless and single, like the history window: the toolbar button and the shortcut
/// bring the open one forward rather than stacking another.
/// </para>
/// <para>
/// What a row is for is to be opened or found. Enter opens it -- a file with its
/// program, a folder in the active panel -- and Ctrl+Enter shows it in the active panel,
/// selected, so the panel's own commands (copy to the other panel, rename ...) take over
/// from there. Rows also drag out to a panel or anywhere else that takes files, and
/// right-click gives the native shell menu.
/// </para>
/// <para>
/// Pinning (Ctrl+P) turns the query into a chip and empties the box: what is typed next
/// searches within the pinned results, and pins stack. Saving (the star, Ctrl+B) asks for
/// a name and keeps the pins and the query together; saved searches are the sidebar.
/// </para>
/// </remarks>
public partial class SearchWindow : Window
{
    private readonly SearchViewModel _viewModel;
    private readonly Action<string> _openFolder;
    private readonly Action<string> _reveal;
    private readonly MainViewModel? _saved;

    private Point? _dragOrigin;

    private enum MenuCommand { ShowInPanel = 1, CopyPath = 2 }

    /// <param name="openFolder">Opens a folder in the active panel.</param>
    /// <param name="reveal">Shows an item in the active panel, selected.</param>
    /// <param name="saved">Where saved searches live; null lists none and saves nothing.</param>
    public SearchWindow(SearchViewModel viewModel, Action<string> openFolder, Action<string> reveal,
        MainViewModel? saved = null)
    {
        _viewModel = viewModel;
        _openFolder = openFolder;
        _reveal = reveal;
        _saved = saved;

        InitializeComponent();
        DataContext = viewModel;

        SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(this).Handle;
            WindowBackdrop.TrySetDarkTitleBar(handle, App.IsDark);
            HwndSource.FromHwnd(handle)?.AddHook(WndProc);
        };
        Loaded += (_, _) => FocusQuery();

        FavoriteList.ItemsSource = saved?.SearchFavorites;

        SyncHeaders();
        SyncSaveButton();
        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        viewModel.Pinned.CollectionChanged += OnSearchShapeChanged;
        Loc.Changed += SyncHeaders;
        Loc.Changed += SyncSaveButton;
        if (saved is not null) saved.SearchFavorites.CollectionChanged += OnSearchShapeChanged;
        Closed += (_, _) =>
        {
            viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            viewModel.Pinned.CollectionChanged -= OnSearchShapeChanged;
            Loc.Changed -= SyncHeaders;
            Loc.Changed -= SyncSaveButton;
            if (saved is not null) saved.SearchFavorites.CollectionChanged -= OnSearchShapeChanged;
            viewModel.Dispose();
        };
    }

    /// <summary>Searches for <paramref name="query"/> at once, with no pins.</summary>
    public void Run(string query)
    {
        _viewModel.Load([], query);
        FocusQuery();
    }

    // ---------------------------------------------------------------- saved searches

    private void OnSearchShapeChanged(object? sender, NotifyCollectionChangedEventArgs e) => SyncSaveButton();

    /// <summary>The saved search that is exactly what is on screen, if any.</summary>
    private SearchFavorite? CurrentFavorite => _saved?.FindFavorite(_viewModel.Pinned, _viewModel.Query);

    /// <summary>
    /// The star (filled while this search is saved), the pin, the sidebar's empty note
    /// and the placeholder, which all follow the pins, the query and the saved list.
    /// </summary>
    internal void SyncSaveButton()
    {
        bool saved = CurrentFavorite is not null;
        bool any = _saved is not null && _viewModel.HasSearch;

        SaveSearchButton.IsEnabled = any;
        AddFavoriteButton.IsEnabled = any;
        SaveSearchButton.Content = saved ? "\uE735" : "\uE734";
        SaveSearchButton.ToolTip = Loc.Text(saved ? "S_Search_Unsave" : "S_Search_Save");
        if (saved) SaveSearchButton.SetResourceReference(ForegroundProperty, "AccentBrush");
        else SaveSearchButton.ClearValue(ForegroundProperty);

        PinButton.IsEnabled = _viewModel.Query.Trim().Length > 0;
        NoFavoritesText.Visibility = _saved is { SearchFavorites.Count: > 0 } ? Visibility.Collapsed : Visibility.Visible;
        QueryPlaceholder.SetResourceReference(TextBlock.TextProperty,
            _viewModel.Pinned.Count > 0 ? "S_Search_PlaceholderPinned" : "S_Search_Placeholder");
    }

    /// <summary>
    /// The star and Ctrl+B: a saved search is forgotten; an unsaved one asks for a name.
    /// </summary>
    internal void ToggleSaved()
    {
        if (_saved is null || !_viewModel.HasSearch) return;

        if (CurrentFavorite is { } favorite)
        {
            _saved.RemoveFavorite(favorite);
            SyncSaveButton();
        }
        else
        {
            BeginNaming(null);
        }
    }

    private void SaveSearchButton_Click(object sender, RoutedEventArgs e) => ToggleSaved();

    /// <summary>The sidebar's +: save this search, or rename it when it is saved already.</summary>
    private void AddFavoriteButton_Click(object sender, RoutedEventArgs e)
    {
        if (_saved is null || !_viewModel.HasSearch) return;
        BeginNaming(CurrentFavorite);
    }

    /// <summary>The search the naming panel is renaming; null while it names a new one.</summary>
    private SearchFavorite? _renaming;

    internal bool IsNaming => NamingPanel.Visibility == Visibility.Visible;

    /// <summary>Opens the name box: empty of nothing, it proposes the search itself.</summary>
    internal void BeginNaming(SearchFavorite? renaming)
    {
        _renaming = renaming;
        NamingLabel.Text = Loc.Text(renaming is null ? "S_Search_NameLabel" : "S_Search_RenameLabel");
        NamingOkButton.Content = Loc.Text(renaming is null ? "S_Search_NameOk" : "S_Search_RenameOk");
        NameBox.Text = renaming?.Name
                       ?? new SearchFavorite(string.Empty, _viewModel.Pinned.ToList(), _viewModel.Query.Trim()).Description;
        NamingPanel.Visibility = Visibility.Visible;
        NameBox.Focus();
        NameBox.SelectAll();
    }

    /// <summary>Saves under the typed name, or renames; a blank name falls back to the search.</summary>
    internal void CommitNaming()
    {
        if (_saved is not null)
        {
            if (_renaming is { } target) _saved.RenameFavorite(target, NameBox.Text);
            else _saved.SaveFavorite(NameBox.Text, _viewModel.Pinned.ToList(), _viewModel.Query);
        }

        EndNaming();
        SyncSaveButton();
        FocusQuery();
    }

    private void EndNaming()
    {
        _renaming = null;
        NamingPanel.Visibility = Visibility.Collapsed;
    }

    private void NamingOk_Click(object sender, RoutedEventArgs e) => CommitNaming();

    private void NamingCancel_Click(object sender, RoutedEventArgs e)
    {
        EndNaming();
        FocusQuery();
    }

    /// <summary>A saved search runs with its pins and its query, as it was saved.</summary>
    internal void RunFavorite(SearchFavorite favorite)
    {
        EndNaming();
        _viewModel.Load(favorite.Pinned, favorite.Query);
        FocusQuery();
    }

    private void Favorite_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is SearchFavorite favorite) RunFavorite(favorite);
    }

    private void RenameFavorite_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is SearchFavorite favorite) BeginNaming(favorite);
    }

    private void RemoveFavorite_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is SearchFavorite favorite) _saved?.RemoveFavorite(favorite);
    }

    // ---------------------------------------------------------------- pins

    /// <summary>Pins the query (Ctrl+P): the box empties for a search within its results.</summary>
    internal void PinQuery()
    {
        _viewModel.PinQuery();
        SyncSaveButton();
        FocusQuery();
    }

    private void PinButton_Click(object sender, RoutedEventArgs e) => PinQuery();

    private void Unpin_Click(object sender, RoutedEventArgs e)
    {
        if (PinnedList.ContainerFromElement((DependencyObject)sender) is { } container)
            _viewModel.Unpin(PinnedList.ItemContainerGenerator.IndexFromContainer(container));
        FocusQuery();
    }

    internal SearchViewModel ViewModel => _viewModel;

    /// <summary>Puts the caret in the query box with its text selected, ready to retype.</summary>
    public void FocusQuery()
    {
        QueryBox.Focus();
        QueryBox.SelectAll();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // Owner-drawn and lazily filled submenus of the native menu need these forwarded.
        if (ShellContextMenu.TryHandleMenuMessage(msg, wParam, lParam, out IntPtr result))
        {
            handled = true;
            return result;
        }

        return IntPtr.Zero;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(SearchViewModel.Results):
                // A new search starts at the top, with nothing picked. Rows taken off after
                // a delete are not a new search: the list stays where the user was.
                if (!_keepPlace && ResultList.Items.Count > 0) ResultList.ScrollIntoView(ResultList.Items[0]);
                UpdateButtons();
                break;

            case nameof(SearchViewModel.Query):
                SyncSaveButton();
                break;

            case nameof(SearchViewModel.SortKey):
            case nameof(SearchViewModel.SortDescending):
                SyncHeaders();
                break;
        }
    }

    // ---------------------------------------------------------------- headers

    private void SyncHeaders()
    {
        NameColumn.Header = HeaderText("S_Col_Name", SearchSortKey.Name);
        FolderColumn.Header = HeaderText("S_Search_Col_Folder", SearchSortKey.Folder);
        SizeColumn.Header = HeaderText("S_Col_Size", SearchSortKey.Size);
        ModifiedColumn.Header = HeaderText("S_Col_DateModified", SearchSortKey.Modified);
    }

    private string HeaderText(string key, SearchSortKey column) =>
        _viewModel.SortKey != column
            ? Loc.Text(key)
            : Loc.Text(key) + (_viewModel.SortDescending ? "  ↓" : "  ↑");

    private void ColumnHeader_Click(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not GridViewColumnHeader { Column: { } column }) return;

        SearchSortKey? key =
            column == NameColumn ? SearchSortKey.Name :
            column == FolderColumn ? SearchSortKey.Folder :
            column == SizeColumn ? SearchSortKey.Size :
            column == ModifiedColumn ? SearchSortKey.Modified : null;

        if (key is { } k) _viewModel.SortBy(k);
    }

    // ---------------------------------------------------------------- query box

    private void QueryBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        bool hasText = QueryBox.Text.Length > 0;
        QueryPlaceholder.Visibility = hasText ? Visibility.Collapsed : Visibility.Visible;
        ClearQueryButton.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ClearQueryButton_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.Query = string.Empty;
        FocusQuery();
    }

    private void QueryBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Down:
                FocusList();
                e.Handled = true;
                break;

            // Backspace in an empty box takes the last pin off, as with tags anywhere else.
            case Key.Back when QueryBox.Text.Length == 0 && _viewModel.Pinned.Count > 0:
                _viewModel.Unpin(_viewModel.Pinned.Count - 1);
                e.Handled = true;
                break;

            // Enter in the box acts on the selected row, or the first one when none is.
            case Key.Enter:
                if (SelectedOrFirst() is { } entry)
                {
                    if (CtrlHeld) Reveal(entry);
                    else Open([entry]);
                }
                e.Handled = true;
                break;
        }
    }

    // ---------------------------------------------------------------- list

    private IReadOnlyList<FsEntry> SelectedEntries()
    {
        var list = new List<FsEntry>(ResultList.SelectedItems.Count);
        foreach (object item in ResultList.SelectedItems)
        {
            if (item is FsEntry entry) list.Add(entry);
        }

        return list;
    }

    private FsEntry? SelectedOrFirst() =>
        ResultList.SelectedItem as FsEntry ?? (_viewModel.Results.Count > 0 ? _viewModel.Results[0] : null);

    private void FocusList()
    {
        if (ResultList.Items.Count == 0) return;
        if (ResultList.SelectedIndex < 0) ResultList.SelectedIndex = 0;

        ResultList.UpdateLayout();
        if (ResultList.ItemContainerGenerator.ContainerFromIndex(ResultList.SelectedIndex) is ListViewItem row)
            row.Focus();
        else
            ResultList.Focus();
    }

    private void ResultList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateButtons();

    private void UpdateButtons()
    {
        bool any = ResultList.SelectedItems.Count > 0 || _viewModel.Results.Count > 0;
        OpenButton.IsEnabled = any;
        RevealButton.IsEnabled = any;
    }

    private void ResultList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ItemUnder(e.OriginalSource) is null) return;
        if (ResultList.SelectedItem is FsEntry entry) Open([entry]);
        e.Handled = true;
    }

    private void ResultList_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter:
                var selection = SelectedEntries();
                if (selection.Count > 0)
                {
                    if (CtrlHeld) Reveal(selection[0]);
                    else Open(selection);
                }
                e.Handled = true;
                break;

            // Up from the first row goes back to the query, the way it came.
            case Key.Up when ResultList.SelectedIndex <= 0:
                FocusQuery();
                e.Handled = true;
                break;

            case Key.C when Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift):
                var asText = SelectedEntries().Select(entry => entry.FullPath).ToList();
                if (asText.Count > 0) FileClipboard.SetText(FilePanelViewModel.FormatPathsAsText(asText));
                e.Handled = true;
                break;

            case Key.C when CtrlHeld:
                PutOnClipboard(move: false);
                e.Handled = true;
                break;

            case Key.X when Keyboard.Modifiers == ModifierKeys.Control:
                PutOnClipboard(move: true);
                e.Handled = true;
                break;

            // Del to the Recycle Bin, Shift+Del past it, as in the panels and File Explorer.
            case Key.Delete when Keyboard.Modifiers is ModifierKeys.None or ModifierKeys.Shift:
                _ = DeleteSelectionAsync(permanent: Keyboard.Modifiers == ModifierKeys.Shift);
                e.Handled = true;
                break;
        }
    }

    /// <summary>
    /// The selected rows on the clipboard as files, for a paste into a panel or anywhere
    /// else. They come from as many folders as the search found them in, which a file drop
    /// list carries as it is: every entry is a full path.
    /// </summary>
    internal void PutOnClipboard(bool move)
    {
        var paths = SelectedEntries().Select(entry => entry.FullPath).ToList();
        if (paths.Count > 0) FileClipboard.SetFiles(paths, move);
    }

    /// <summary>True while a delete from this window is running; a second Del waits for it.</summary>
    private bool _deleting;

    /// <summary>
    /// Deletes the selected rows through the shell, the way a panel does: one
    /// <c>IFileOperation</c> for all of them whatever folders they are in, the Recycle Bin
    /// unless <paramref name="permanent"/>, the shell's own confirmation for a permanent
    /// delete, a toast under the main window's history button and an entry in the history.
    /// Then the rows that are gone leave the list, and the selection moves to the row that
    /// took the first one's place.
    /// </summary>
    /// <param name="silent">No shell UI at all: the self-test, which cannot answer a dialog.</param>
    internal async Task<FileOperationResult?> DeleteSelectionAsync(bool permanent, bool silent = false)
    {
        if (_deleting) return null;

        var selection = SelectedEntries();
        if (selection.Count == 0) return null;

        int firstIndex = selection.Min(entry => IndexOf(entry));
        var request = new FileOperationRequest
        {
            Kind = FileOperationKind.Delete,
            Sources = selection.Select(entry => entry.FullPath).ToList(),
            PermanentDelete = permanent,
            Silent = silent,
            OwnerWindow = new WindowInteropHelper(this).Handle,
        };

        _deleting = true;
        FileOperationResult result;
        try
        {
            var (tracked, toast) = OperationToasts.Instance.Begin(request);
            result = await FileOperations.ExecuteAsync(tracked);
            OperationToasts.Instance.Finish(toast, result);
            OperationHistory.Instance.Record(request, result);
        }
        finally
        {
            _deleting = false;
        }

        // Cancelled at the shell's prompt, or partly done: only what is really gone goes.
        await ForgetGoneAsync(request.Sources, firstIndex);
        return result;
    }

    /// <summary>
    /// Takes the rows among <paramref name="paths"/> that no longer exist off the list,
    /// keeping the list where it was. Returns how many went.
    /// </summary>
    private async Task<int> ForgetGoneAsync(IReadOnlyList<string> paths, int selectAt)
    {
        // On a worker: a row from Everything may sit on a share.
        var gone = await Task.Run(() =>
            paths.Where(path => !System.IO.File.Exists(path) && !System.IO.Directory.Exists(path)).ToList());
        if (gone.Count == 0) return 0;

        _keepPlace = true;
        try
        {
            _viewModel.Forget(gone);
        }
        finally
        {
            _keepPlace = false;
        }

        if (ResultList.Items.Count > 0 && selectAt >= 0)
        {
            int index = Math.Min(selectAt, ResultList.Items.Count - 1);
            ResultList.SelectedItems.Clear();
            ResultList.SelectedIndex = index;
            ResultList.ScrollIntoView(ResultList.Items[index]);
            if (ResultList.IsKeyboardFocusWithin) FocusList();
        }

        UpdateButtons();
        return gone.Count;
    }

    private async Task ForgetOrRerunAsync(IReadOnlyList<string> paths, int selectAt)
    {
        if (await ForgetGoneAsync(paths, selectAt) == 0) _viewModel.RunNow();
    }

    private int IndexOf(FsEntry entry)
    {
        for (int i = 0; i < _viewModel.Results.Count; i++)
        {
            if (ReferenceEquals(_viewModel.Results[i], entry)) return i;
        }

        return -1;
    }

    /// <summary>Set while rows are being taken off, so the list does not jump to the top.</summary>
    private bool _keepPlace;

    private void OpenButton_Click(object sender, RoutedEventArgs e)
    {
        var selection = SelectedEntries();
        if (selection.Count > 0) Open(selection);
        else if (SelectedOrFirst() is { } first) Open([first]);
    }

    private void RevealButton_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedOrFirst() is { } entry) Reveal(entry);
    }

    private static bool CtrlHeld => (Keyboard.Modifiers & ModifierKeys.Control) != 0;

    // ---------------------------------------------------------------- actions

    /// <summary>
    /// Files open with their program; a folder opens in the active panel. Opening is
    /// capped, since Enter on a select-all of two thousand rows is never what was meant.
    /// </summary>
    private void Open(IReadOnlyList<FsEntry> entries)
    {
        foreach (var entry in entries.Take(10))
        {
            if (entry.IsDirectory)
            {
                _openFolder(entry.FullPath);
                return;
            }

            _ = ShellActions.OpenAsync(entry.FullPath);
        }
    }

    internal void Reveal(FsEntry entry) => _reveal(entry.FullPath);

    // ---------------------------------------------------------------- drag out

    private void ResultList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragOrigin = ItemUnder(e.OriginalSource) is not null ? e.GetPosition(ResultList) : null;
    }

    private void ResultList_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragOrigin is not { } origin || e.LeftButton != MouseButtonState.Pressed) return;

        var now = e.GetPosition(ResultList);
        if (Math.Abs(now.X - origin.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(now.Y - origin.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        _dragOrigin = null;

        var selected = SelectedEntries();
        if (selected.Count == 0) return;

        var paths = new StringCollection();
        var internalPaths = new string[selected.Count];
        for (int i = 0; i < selected.Count; i++)
        {
            paths.Add(selected[i].FullPath);
            internalPaths[i] = selected[i].FullPath;
        }

        var data = new DataObject();
        data.SetFileDropList(paths);

        using var dragScope = FilePanelView.BeginInternalDrag(internalPaths);
        try
        {
            DragDrop.DoDragDrop(ResultList, data, DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link);
        }
        catch (Exception)
        {
            // A drop target that misbehaves must not take the window down with it.
        }
    }

    // ---------------------------------------------------------------- shell menu

    private void ResultList_PreviewMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (ItemUnder(e.OriginalSource) is not { DataContext: FsEntry clicked } row) return;

        // Right-clicking outside the selection selects just that row, as Explorer does.
        if (!row.IsSelected)
        {
            ResultList.SelectedItems.Clear();
            row.IsSelected = true;
        }

        // The shell menu takes items from one folder; keep those beside the clicked one.
        var selection = SelectedEntries()
            .Where(entry => string.Equals(entry.Directory, clicked.Directory, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var screen = ResultList.PointToScreen(e.GetPosition(ResultList));
        var result = ShellContextMenu.Show(new ShellMenuRequest
        {
            OwnerWindow = new WindowInteropHelper(this).Handle,
            Folder = string.IsNullOrEmpty(clicked.Directory) ? clicked.FullPath : clicked.Directory,
            Items = selection.Select(entry => entry.FullPath).ToList(),
            ScreenX = (int)screen.X,
            ScreenY = (int)screen.Y,
            Extended = (Keyboard.Modifiers & ModifierKeys.Shift) != 0,
            Commands =
            [
                new((int)MenuCommand.ShowInPanel, Loc.Text("S_Shell_ShowInPanel")),
                new((int)MenuCommand.CopyPath, Loc.Text("S_Shell_CopyPath")),
            ],
            InterceptVerb = verb => InterceptVerb(verb, selection),
        });

        switch (result.Outcome)
        {
            case ShellMenuOutcome.Command when result.CommandId == (int)MenuCommand.ShowInPanel:
                Reveal(clicked);
                break;

            case ShellMenuOutcome.Command when result.CommandId == (int)MenuCommand.CopyPath:
                FileClipboard.SetText(string.Join(Environment.NewLine, selection.Select(entry => entry.FullPath)));
                break;

            // A delete from the menu takes its rows off, as Del does; asking again at once
            // would bring them back, since neither engine has heard of it yet. Anything
            // else the menu did may change what matches, so that asks again.
            case ShellMenuOutcome.Invoked:
                int at = selection.Count > 0 ? selection.Min(entry => IndexOf(entry)) : -1;
                _ = ForgetOrRerunAsync(selection.Select(entry => entry.FullPath).ToList(), at);
                break;
        }

        e.Handled = true;
    }

    /// <summary>
    /// Opening a folder goes to the active panel rather than a File Explorer window, and
    /// renaming -- which needs a view to edit in -- happens in the panel the item is shown in.
    /// </summary>
    private bool InterceptVerb(string verb, IReadOnlyList<FsEntry> selection)
    {
        switch (verb)
        {
            case "open" or "explore" when selection is [{ IsDirectory: true } folder]:
                _openFolder(folder.FullPath);
                return true;

            case "rename" when selection.Count == 1:
                Reveal(selection[0]);
                return true;

            default:
                return false;
        }
    }

    private static ListViewItem? ItemUnder(object source)
    {
        var node = source as DependencyObject;
        while (node is not null and not ListViewItem)
        {
            node = node is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D
                ? System.Windows.Media.VisualTreeHelper.GetParent(node)
                : LogicalTreeHelper.GetParent(node);
        }

        return node as ListViewItem;
    }

    // ---------------------------------------------------------------- window keys

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;

        // While a name is being typed, Enter keeps it and Esc drops it; nothing else here.
        if (IsNaming && Keyboard.FocusedElement == NameBox)
        {
            if (key == Key.Enter) CommitNaming();
            else if (key == Key.Escape) NamingCancel_Click(this, new RoutedEventArgs());
            else return;

            e.Handled = true;
            return;
        }

        // Esc empties the query, then takes the pins off, then closes the window.
        if (key == Key.Escape)
        {
            if (IsNaming) EndNaming();
            else if (_viewModel.Query.Length > 0) _viewModel.Query = string.Empty;
            else if (_viewModel.Pinned.Count > 0) _viewModel.Load([], string.Empty);
            else Close();

            if (IsLoaded) FocusQuery();
            e.Handled = true;
            return;
        }

        // Ctrl+B saves or forgets this search, as it bookmarks a folder in the main window.
        if (key == Key.B && Keyboard.Modifiers == ModifierKeys.Control)
        {
            ToggleSaved();
            e.Handled = true;
            return;
        }

        // Ctrl+P pins the query, to search within its results.
        if (key == Key.P && Keyboard.Modifiers == ModifierKeys.Control)
        {
            PinQuery();
            e.Handled = true;
            return;
        }

        // Back to the query from anywhere, with the keys a browser or Explorer uses.
        if ((key is Key.F or Key.L or Key.E && Keyboard.Modifiers == ModifierKeys.Control) ||
            (key == Key.F3 && Keyboard.Modifiers == ModifierKeys.None))
        {
            FocusQuery();
            e.Handled = true;
        }
    }
}
