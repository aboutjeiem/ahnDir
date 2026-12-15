using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Explorer.App.Settings;
using Explorer.App.ViewModels;
using Explorer.Core.Model;
using Explorer.Core.Sorting;
using Explorer.Core.Util;

namespace Explorer.App.Views;

/// <summary>
/// View for a single panel.
/// </summary>
/// <remarks>
/// Only genuinely view-level concerns live here: keyboard routing, focus, and scrolling
/// the selection into view. Anything that decides *what* happens stays in
/// <see cref="FilePanelViewModel"/>, so a second panel layout or a tab host can reuse the
/// same logic without dragging this code along.
/// </remarks>
public partial class FilePanelView : UserControl
{
    private FilePanelViewModel? _viewModel;
    private readonly MouseButtonEventHandler _windowMouseDownHandler;

    public FilePanelView()
    {
        InitializeComponent();

        _windowMouseDownHandler = OnWindowPreviewMouseDown;

        // The grippers live inside header templates that come and go, so the drag is
        // handled once on the list instead of wired per header.
        FileList.AddHandler(Thumb.DragDeltaEvent, new DragDeltaEventHandler(OnHeaderGripperDrag), true);
        DataContextChanged += OnDataContextChanged;
        Unloaded += (_, _) =>
        {
            _hoverExternalPaths = null;
            DetachRenameBox();
        };
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        DetachRenameBox();

        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.ListingReplacing -= OnListingReplacing;
            _viewModel.ListingReplaced -= OnListingReplaced;
        }

        _viewModel = DataContext as FilePanelViewModel;

        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            _viewModel.ListingReplacing += OnListingReplacing;
            _viewModel.ListingReplaced += OnListingReplaced;

            // The view model pulls the selection only when an operation runs, so Ctrl+A
            // in a huge folder costs nothing until it is actually used.
            _viewModel.Context.Selection = GetSelectedEntries;

            // A tab being re-shown keeps the view and the grouping it was left with.
            ApplyViewMode();
        }
    }

    private IReadOnlyList<FsEntry> GetSelectedEntries()
    {
        var items = FileList.SelectedItems;
        var entries = new List<FsEntry>(items.Count);

        foreach (object? item in items)
        {
            if (item is FsEntry entry) entries.Add(entry);
        }

        return entries;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(FilePanelViewModel.CurrentPath):
                // Keep the END of the breadcrumb visible. The bar scrolls horizontally
                // with no visible scrollbar, so a deep path used to show "D: > _Dev >
                // WinApp" and cut off exactly the part that says where you actually are.
                // Queued at Loaded priority so the new crumbs have been laid out and the
                // scrollable extent is known.
                Dispatcher.BeginInvoke(
                    System.Windows.Threading.DispatcherPriority.Loaded,
                    () => BreadcrumbScroll.ScrollToRightEnd());
                break;

            case nameof(FilePanelViewModel.Group):
            case nameof(FilePanelViewModel.Sort):
                // The sort matters here too: it decides which way round the headers go.
                ApplyGrouping();
                break;

            case nameof(FilePanelViewModel.ViewMode):
                ApplyViewMode();
                break;

            case nameof(FilePanelViewModel.Entries):
            {
                // A new listing brings its own collection view, with no grouping on it.
                ApplyGrouping();

                // For an in-place refresh (_restore != null), OnListingReplaced restores
                // scroll offsets, multi-selection and keyboard focus in one pass once the
                // view model has settled SelectedEntry. Queueing FocusList() here too raced
                // with OnListingReplaced and could reset SelectedIndex to 0 before selection
                // was restored. Non-in-place navigations still restore focus here.
                if (_restore is null)
                {
                    bool hadFocus = FileList.IsKeyboardFocusWithin
                                    || DateTime.UtcNow < _restoreFocusUntil;

                    if (hadFocus)
                    {
                        Dispatcher.BeginInvoke(
                            System.Windows.Threading.DispatcherPriority.Loaded,
                            () =>
                            {
                                // The rename editor owns the focus while it is open.
                                if (_viewModel?.RenamingEntry is null) FocusList();
                            });
                    }
                }

                break;
            }

            case nameof(FilePanelViewModel.RenamingEntry):
                if (_viewModel!.RenamingEntry is not null) BeginAttachRenameBox();
                else DetachRenameBox();
                break;

            case nameof(FilePanelViewModel.RenameText):
                // Sync programmatic edits (such as tests) into the single live box without
                // ever needing TwoWay PropertyChanged bindings on every row.
                if (_renameBox is not null && _renameHost is not null
                    && _viewModel?.RenamingEntry is not null
                    && _renameBox.Text != _viewModel.RenameText)
                {
                    _renameBox.Text = _viewModel.RenameText;
                }
                break;

            case nameof(FilePanelViewModel.SelectedEntry):
                // Keeps the selection visible after Up navigation, where the folder we
                // came from is reselected somewhere down the list. Not during an in-place
                // refresh: a file appearing elsewhere must not yank the view around.
                //
                // Scroll to the entry this notification is about, NEVER to
                // FileList.SelectedItem. A click reaches here through the two-way
                // binding while the ListView is still in the middle of its own selection
                // change, so SelectedItem still reports the row selected BEFORE the
                // click. Reading it scrolled to that old row: sort a folder, so the
                // selected row moves far away, scroll somewhere else, click anything --
                // and the view jumped back to wherever the old selection had landed.
                if (_restore is null && _viewModel!.SelectedEntry is { } selected)
                    FileList.ScrollIntoView(selected);
                break;

            case nameof(FilePanelViewModel.IsEditingAddress):
                if (_viewModel!.IsEditingAddress)
                {
                    // The TextBox is still collapsed at this point; focus it once the
                    // visibility change has been applied.
                    Dispatcher.BeginInvoke(() =>
                    {
                        AddressBox.Focus();
                        AddressBox.SelectAll();
                    });
                }
                break;
        }
    }

    // ------------------------------------------------------------------ in-place refresh

    /// <summary>What an in-place refresh must put back. Null when no refresh is in progress.</summary>
    private sealed record RestoreState(
        double VerticalOffset,
        double HorizontalOffset,
        HashSet<string>? SelectedPaths,
        bool AllSelected,
        bool HadFocus,
        string? SelectedPath,
        bool SelectedWasVisible);

    private RestoreState? _restore;

    /// <summary>
    /// Above this, restoring a multi-selection row by row costs more than it is worth on a
    /// background refresh; only the focused row is kept. Select-all is restored regardless.
    /// </summary>
    private const int MaxRestoredSelection = 5000;

    private void OnListingReplacing(object? sender, EventArgs e)
    {
        // Capture focus BEFORE detaching any inline rename box, and honour the short
        // post-operation restore window (delete/rename/duplicate) so a brief toast or
        // shell dialog never drops focus out of the list.
        bool hadFocus = FileList.IsKeyboardFocusWithin
                        || DateTime.UtcNow < _restoreFocusUntil;

        DetachRenameBox();

        var scroller = FindDescendant<ScrollViewer>(FileList);
        int count = FileList.SelectedItems.Count;
        bool all = count > 0 && count == FileList.Items.Count;

        HashSet<string>? paths = null;
        if (!all && count > 1 && count <= MaxRestoredSelection)
        {
            paths = new HashSet<string>(count, StringComparer.OrdinalIgnoreCase);
            foreach (object? item in FileList.SelectedItems)
            {
                if (item is FsEntry entry) paths.Add(entry.FullPath);
            }
        }

        var selected = _viewModel?.SelectedEntry ?? FileList.SelectedItem as FsEntry;
        bool selectedWasVisible = selected is not null
                                  && FileList.ItemContainerGenerator.ContainerFromItem(selected) is FrameworkElement container
                                  && IsContainerVisible(container);

        // Both offsets: the List view scrolls sideways, so a refresh there would otherwise
        // jump back to the first column.
        _restore = new RestoreState(
            scroller?.VerticalOffset ?? 0,
            scroller?.HorizontalOffset ?? 0,
            paths,
            all,
            hadFocus,
            selected?.FullPath,
            selectedWasVisible);
        _pendingCollapse = null;
    }

    private void OnListingReplaced(object? sender, EventArgs e)
    {
        var state = _restore;
        if (state is null) return;

        // The view model has already reselected the focused row by path (or advanced to the
        // next surviving neighbor after a delete). Add the rest of any surviving multi-select.
        if (state.AllSelected)
        {
            FileList.SelectAll();
        }
        else if (state.SelectedPaths is { } paths)
        {
            foreach (object? item in FileList.Items)
            {
                if (item is FsEntry entry && paths.Contains(entry.FullPath) && !FileList.SelectedItems.Contains(entry))
                    FileList.SelectedItems.Add(entry);
            }
        }

        // Restore scroll offsets and focus BEFORE WPF enters the Render phase. Deferring to
        // DispatcherPriority.Loaded (lower priority than Render) caused a visible 1-frame
        // flash back to row 0 on every refresh, followed by a second jump when FocusSelectedRow
        // called ScrollIntoView before containers at the restored offset had been realized.
        if (FileList.IsLoaded && FindDescendant<ScrollViewer>(FileList) is { } scroller)
        {
            RestoreViewportAndFocus(state, scroller);
            _restore = null;
            return;
        }

        Dispatcher.BeginInvoke(() =>
        {
            RestoreViewportAndFocus(state, FindDescendant<ScrollViewer>(FileList));
            _restore = null;
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void RestoreViewportAndFocus(RestoreState state, ScrollViewer? scroller)
    {
        if (scroller is not null)
        {
            // Measure the new ItemsSource synchronously so extents reflect the updated list,
            // clamp and restore scroll offsets, then realize containers at that offset while
            // we are still ahead of Render.
            FileList.UpdateLayout();

            double maxV = Math.Max(0, scroller.ExtentHeight - scroller.ViewportHeight);
            double maxH = Math.Max(0, scroller.ExtentWidth - scroller.ViewportWidth);
            scroller.ScrollToVerticalOffset(Math.Clamp(state.VerticalOffset, 0, maxV));
            scroller.ScrollToHorizontalOffset(Math.Clamp(state.HorizontalOffset, 0, maxH));

            FileList.UpdateLayout();
        }

        // Replacing ItemsSource discards the focused container. Put keyboard focus back
        // on the selected row so arrow keys and repeated Delete carry on seamlessly.
        // Only scroll to an off-screen selection when it was already visible or changed
        // (delete/rename/create replacement); a background refresh must not yank the user
        // back to a row they had deliberately scrolled away from.
        if (state.HadFocus && _viewModel?.RenamingEntry is null)
        {
            string? currentSelected = (_viewModel?.SelectedEntry ?? FileList.SelectedItem as FsEntry)?.FullPath;
            bool selectionChanged = !string.Equals(state.SelectedPath, currentSelected, StringComparison.OrdinalIgnoreCase);
            FocusSelectedRow(scrollIfUnrealized: state.SelectedWasVisible || selectionChanged);
        }
    }

    private bool IsContainerVisible(FrameworkElement container)
    {
        if (FileList.ActualHeight <= 0 || FileList.ActualWidth <= 0) return false;
        if (!container.IsDescendantOf(FileList)) return false;

        var topLeft = container.TranslatePoint(new Point(0, 0), FileList);
        return topLeft.Y + container.ActualHeight > 0
               && topLeft.Y < FileList.ActualHeight
               && topLeft.X + container.ActualWidth > 0
               && topLeft.X < FileList.ActualWidth;
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        int count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            if (FindDescendant<T>(child) is { } nested) return nested;
        }

        return null;
    }

    /// <summary>Moves keyboard focus into this panel list. Used by the F6 panel switch.</summary>
    public void FocusList()
    {
        _viewModel?.Activate();

        if (FileList.SelectedItem is null && FileList.Items.Count > 0)
            FileList.SelectedIndex = 0;

        FocusSelectedRow(scrollIfUnrealized: true);
    }

    /// <summary>
    /// Places keyboard focus onto the currently selected row container (or the list itself
    /// when the folder is empty). Scrolls the selected item into view only when its
    /// container is not already realized, preserving scroll position on ordinary refreshes.
    /// </summary>
    private void FocusSelectedRow(bool scrollIfUnrealized)
    {
        var selected = _viewModel?.SelectedEntry ?? FileList.SelectedItem as FsEntry;
        if (selected is not null)
        {
            var container = FileList.ItemContainerGenerator.ContainerFromItem(selected) as ListViewItem;
            if (container is null && scrollIfUnrealized)
            {
                FileList.ScrollIntoView(selected);
                FileList.UpdateLayout();
                container = FileList.ItemContainerGenerator.ContainerFromItem(selected) as ListViewItem;
            }

            if (container is not null)
            {
                if (!scrollIfUnrealized && !IsContainerVisible(container))
                {
                    // Focusing a cached off-screen container triggers BringIntoView and
                    // yanks the scroll position; focus the list itself instead.
                    FileList.Focus();
                    Keyboard.Focus(FileList);
                    return;
                }

                container.Focus();
                Keyboard.Focus(container);
                return;
            }
        }

        FileList.Focus();
        Keyboard.Focus(FileList);
    }

    // ------------------------------------------------------------------ list

    private void FileList_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        => _viewModel?.Activate();

    private void FileList_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_viewModel is null) return;

        bool alt = (Keyboard.Modifiers & ModifierKeys.Alt) != 0;
        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;

        // With Alt held, WPF reports every key as Key.System and puts the real key in
        // SystemKey. Switching on e.Key alone would make every Alt+ case unreachable.
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;

        // PreviewKeyDown TUNNELS: it runs on the ListView before the focused child sees
        // the key. The inline rename box is a child, so Enter in that box was being
        // handled below as "open the selected row" and navigated into the folder the user
        // was still naming. While a rename is open this handler keeps its hands off,
        // except for Escape, which must still cancel even if focus never reached the box.
        if (_viewModel.RenamingEntry is not null)
        {
            if (key == Key.Escape)
            {
                _viewModel.CancelRenameCommand.Execute(null);
                e.Handled = true;
            }

            return;
        }

        // Any other editable child (a future in-place editor) gets its keys untouched.
        if (e.OriginalSource is TextBox) return;

        // Function keys whose meaning depends on the key scheme come first.
        switch (KeyMap.Resolve(_viewModel.Context.KeyScheme(), key, Keyboard.Modifiers))
        {
            case PanelKeyAction.Refresh:
                _ = _viewModel.RefreshAsync();
                e.Handled = true;
                return;

            case PanelKeyAction.CopyToOtherPanel:
                _viewModel.CopyToOtherPanelCommand.Execute(null);
                e.Handled = true;
                return;

            case PanelKeyAction.MoveToOtherPanel:
                _viewModel.MoveToOtherPanelCommand.Execute(null);
                e.Handled = true;
                return;

            case PanelKeyAction.NewFolder:
                _viewModel.NewFolderCommand.Execute(null);
                e.Handled = true;
                return;

            case PanelKeyAction.Delete:
                if (FileList.IsKeyboardFocusWithin) _restoreFocusUntil = DateTime.UtcNow.AddSeconds(2);
                _viewModel.DeleteCommand.Execute(false);
                e.Handled = true;
                return;

            case PanelKeyAction.DeletePermanently:
                if (FileList.IsKeyboardFocusWithin) _restoreFocusUntil = DateTime.UtcNow.AddSeconds(2);
                _viewModel.DeleteCommand.Execute(true);
                e.Handled = true;
                return;

            case PanelKeyAction.Rename:
                _viewModel.BeginRenameCommand.Execute(null);
                e.Handled = true;
                return;
        }

        switch (key)
        {
            case Key.Enter when alt:
                _viewModel.PropertiesCommand.Execute(null);
                e.Handled = true;
                break;

            case Key.Enter:
                _ = _viewModel.OpenAsync(FileList.SelectedItem as FsEntry);
                e.Handled = true;
                break;

            // Backspace only. Alt+Up, Alt+Left and Alt+Right are handled by the window,
            // which sees them first and so would make a copy here unreachable -- and they
            // have to be the window's, or they would not work while the focus is on a tab
            // header or a toolbar button.
            case Key.Back when !ctrl:
                _ = _viewModel.GoUpAsync();
                e.Handled = true;
                break;

            // The three shortcuts Windows accepts for "edit the path": Alt+D and Ctrl+L
            // from the browser lineage, F4 from File Explorer. Plain F4 only: with Alt held
            // it must reach the window so Alt+F4 still closes it.
            case Key.D when alt:
            case Key.L when ctrl:
            case Key.F4 when !alt && !ctrl:
                _viewModel.IsEditingAddress = true;
                e.Handled = true;
                break;

            // Ctrl +/- and Ctrl+0 are the window's too, for the same reason. The wheel
            // below is not: a wheel event goes to whatever is under the pointer, so it
            // zooms the panel being pointed at rather than the active one, which is what
            // a browser does and what the hand expects.

            case Key.F when ctrl:
                FilterBox.Focus();
                FilterBox.SelectAll();
                e.Handled = true;
                break;

            // Ctrl+Shift+C copies the paths as text, as in File Explorer; ahead of Ctrl+C,
            // which would otherwise take the key with Shift held too.
            case Key.C when ctrl && (Keyboard.Modifiers & ModifierKeys.Shift) != 0:
                _viewModel.CopyPathCommand.Execute(null);
                e.Handled = true;
                break;

            case Key.C when ctrl:
                _viewModel.CopyCommand.Execute(null);
                e.Handled = true;
                break;

            case Key.M when ctrl && (Keyboard.Modifiers & ModifierKeys.Shift) == 0:
                _viewModel.BatchRenameCommand.Execute(null);
                e.Handled = true;
                break;

            case Key.X when ctrl:
                _viewModel.CutCommand.Execute(null);
                e.Handled = true;
                break;

            case Key.V when ctrl:
                _viewModel.PasteCommand.Execute(null);
                e.Handled = true;
                break;

            case Key.Delete:
                // Shift bypasses the Recycle Bin, the same as in File Explorer.
                if (FileList.IsKeyboardFocusWithin) _restoreFocusUntil = DateTime.UtcNow.AddSeconds(2);
                _viewModel.DeleteCommand.Execute((Keyboard.Modifiers & ModifierKeys.Shift) != 0);
                e.Handled = true;
                break;

            case Key.F2:
                _viewModel.BeginRenameCommand.Execute(null);
                e.Handled = true;
                break;

            // Duplicate as: name a copy in place, Enter makes it (OneCommander's Ctrl+D).
            case Key.D when ctrl && !alt && (Keyboard.Modifiers & ModifierKeys.Shift) == 0:
                _viewModel.BeginDuplicateCommand.Execute(null);
                e.Handled = true;
                break;

            // Quick Look: Space previews the focused file; Space or Esc closes it again.
            case Key.Space when !ctrl && !alt && (Keyboard.Modifiers & ModifierKeys.Shift) == 0:
                _viewModel.Context.ToggleQuickLook?.Invoke(_viewModel);
                e.Handled = true;
                break;

            case Key.N when ctrl && (Keyboard.Modifiers & ModifierKeys.Shift) != 0:
                _viewModel.NewFolderCommand.Execute(null);
                e.Handled = true;
                break;

            case Key.Escape when _viewModel.RenamingEntry is not null:
                _viewModel.CancelRenameCommand.Execute(null);
                e.Handled = true;
                break;

            case Key.Escape when _viewModel.HasFilter:
                // Esc from the list clears an active filter, so the full folder comes
                // back without having to reach for the filter box.
                _viewModel.ClearFilterCommand.Execute(null);
                e.Handled = true;
                break;

            // In a wrapped layout the arrows have to be answered by whoever knows how
            // wide a line came out. Unmodified only: Shift and Ctrl keep the ListView's
            // own extend-and-add behaviour, anchor and all.
            case Key.Left or Key.Right or Key.Up or Key.Down
                when !ctrl && !alt && (Keyboard.Modifiers & ModifierKeys.Shift) == 0
                     && _viewModel.RenamingEntry is null:
                e.Handled = MoveTileSelection(e.Key);
                break;
        }
    }

    private void FilterBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (_viewModel is null) return;

        switch (e.Key)
        {
            case Key.Escape:
                _viewModel.ClearFilterCommand.Execute(null);
                FocusList();
                e.Handled = true;
                break;

            case Key.Enter:
            case Key.Down:
                // Hand keyboard control to the narrowed list; the filter text stays.
                FocusList();
                e.Handled = true;
                break;
        }
    }

    private void FileList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_viewModel is null || _viewModel.RenamingEntry is not null) return;

        // Only act on a double-click that landed on an actual row -- not on the inline
        // rename box (where double-click selects a word), column headers, scrollbar, or
        // empty space below the last item.
        if (e.OriginalSource is not DependencyObject source) return;
        if (FindAncestor<TextBox>(source) is not null) return;

        var row = FindAncestor<ListViewItem>(source);
        if (row?.DataContext is not FsEntry entry) return;

        _ = _viewModel.OpenAsync(entry);
        e.Handled = true;
    }

    // ------------------------------------------------------------------ context menu

    /// <summary>
    /// Replaces the WPF menu with the native shell menu.
    /// </summary>
    /// <remarks>
    /// The WPF <c>ContextMenu</c> stays assigned because WPF only raises this event for
    /// elements that have one; it doubles as the fallback when the shell cannot bind the
    /// path. The native menu is shown from a dispatcher callback rather than from inside
    /// this routed event, so its modal loop does not run nested in WPF input processing.
    /// </remarks>
    private void FileList_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (_viewModel is null || e.OriginalSource is not DependencyObject source) return;

        // The scrollbar and the inline rename box keep their own menus.
        if (FindAncestor<System.Windows.Controls.Primitives.ScrollBar>(source) is not null) return;
        if (FindAncestor<TextBox>(source) is not null) return;

        e.Handled = true;

        // Nothing to offer on a column header.
        if (FindAncestor<GridViewColumnHeader>(source) is not null) return;

        _viewModel.Activate();

        // Shift+F10 and the Menu key report the cursor as (-1, -1).
        bool fromKeyboard = e.CursorLeft < 0 && e.CursorTop < 0;
        bool forSelection;
        Point screen;

        if (fromKeyboard)
        {
            forSelection = FileList.SelectedItems.Count > 0;

            var anchor = FileList.SelectedItem is null
                ? null
                : FileList.ItemContainerGenerator.ContainerFromItem(FileList.SelectedItem) as FrameworkElement;

            screen = anchor is { IsVisible: true }
                ? anchor.PointToScreen(new Point(24, anchor.ActualHeight))
                : FileList.PointToScreen(new Point(24, 24));
        }
        else
        {
            var row = FindAncestor<ListViewItem>(source);
            if (row is null)
            {
                // Empty space: the folder background menu, with nothing selected, as in
                // File Explorer.
                FileList.UnselectAll();
                forSelection = false;
            }
            else
            {
                // Right-click on a row outside the selection retargets to that row; on a
                // row inside it, the whole selection is kept.
                if (!row.IsSelected) FileList.SelectedItem = row.DataContext;
                forSelection = true;
            }

            // Physical pixels, which is what TrackPopupMenuEx wants.
            screen = FileList.PointToScreen(Mouse.GetPosition(FileList));
        }

        bool extended = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        var viewModel = _viewModel;

        Dispatcher.BeginInvoke(() =>
        {
            if (viewModel.ShowShellMenu((int)screen.X, (int)screen.Y, forSelection, extended)) return;

            if (FileList.ContextMenu is { } fallback)
            {
                fallback.PlacementTarget = FileList;
                fallback.IsOpen = true;
            }
        }, System.Windows.Threading.DispatcherPriority.Input);
    }

    private void FileList_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        // Middle-click on a folder opens it in a background tab, as a browser does with links.
        if (_viewModel?.RenamingEntry is not null) return;
        if (e.ChangedButton != MouseButton.Middle || _viewModel?.Context.OpenInNewTab is not { } open) return;
        if (e.OriginalSource is not DependencyObject source) return;
        if (FindAncestor<ListViewItem>(source)?.DataContext is not FsEntry { IsDirectory: true } folder) return;

        open(folder.FullPath, false);
        e.Handled = true;
    }

    // ------------------------------------------------------------------ address bar

    private void AddressArea_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_viewModel is null || _viewModel.IsEditingAddress) return;

        // A press on a crumb is that crumb's click: go to the folder.
        if (e.OriginalSource is DependencyObject source &&
            FindAncestor<System.Windows.Controls.Primitives.ButtonBase>(source) is not null)
        {
            return;
        }

        _viewModel.Activate();
        _viewModel.IsEditingAddress = true;
        e.Handled = true;
    }

    private void AddressBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (_viewModel is null) return;

        switch (e.Key)
        {
            case Key.Enter:
                _viewModel.CommitAddressCommand.Execute(null);
                FocusList();
                e.Handled = true;
                break;

            case Key.Escape:
                _viewModel.IsEditingAddress = false;
                FocusList();
                e.Handled = true;
                break;
        }
    }

    private void AddressBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        // Clicking away abandons the edit rather than navigating; a half-typed path
        // committing itself on focus loss is a nasty surprise.
        if (_viewModel is not null) _viewModel.IsEditingAddress = false;
    }

    // ------------------------------------------------------------------ selection

    private void FileList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Only the count is pushed; the entries themselves are pulled on demand.
        if (_viewModel is not null) _viewModel.SelectionCount = FileList.SelectedItems.Count;
    }

    // ------------------------------------------------------------------ drag out

    /// <summary>
    /// While this is in the future, every listing swap hands focus back to the list.
    /// </summary>
    /// <remarks>
    /// A keyboard rename commit is followed by more than one listing swap: the explicit
    /// refresh, and then the watcher noticing the same rename. Restoring focus once was
    /// not enough, because the second swap arrived after focus had already been dropped,
    /// so the "was the focus in here before?" test came back false and gave up. A short
    /// window covers the whole burst without the view having to model it.
    /// </remarks>
    private DateTime _restoreFocusUntil = DateTime.MinValue;

    private Point? _dragOrigin;

    // ------------------------------------------------------------------ columns

    /// <summary>Smallest width a column can be dragged to.</summary>
    private const double MinColumnWidth = 48;

    /// <summary>Set once the user drags the Name column itself; it then stops auto-sizing.</summary>
    // ---------------------------------------------------------------- views

    /// <summary>
    /// The Details grid, kept while an icon view is on.
    /// </summary>
    /// <remarks>
    /// A <c>ListView</c> draws its columns when <c>View</c> holds a <c>GridView</c> and
    /// falls back to <c>ItemTemplate</c> when it holds null, which is how one list serves
    /// all six views. The grid itself is declared in the markup and stashed here on first
    /// use rather than looked up as a resource, so the Name column stays a field the
    /// column-sizing code can reach.
    /// </remarks>
    private GridView? _detailsView;

    /// <summary>
    /// Puts the tab's chosen view on the list: item template, container style, items panel
    /// and which way it scrolls.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Everything about a view is applied here, in one place, because the four things have
    /// to agree: a tile template with the stack panel would draw one tile per row, and the
    /// tile panel with the grid's row style would draw a GridViewRowPresenter with no
    /// columns to present. The listing is untouched -- same entries, same sort -- so
    /// switching view costs one layout pass and not a single disk read.
    /// </para>
    /// <para>
    /// The scrollbars are part of the view: the List view fills columns and scrolls
    /// sideways, so the vertical bar has to go, and an icon view scrolls down with no
    /// horizontal bar at all. Leaving both on Auto let a stray horizontal bar appear under
    /// the tiles whenever a line came out a pixel wider than the viewport.
    /// </para>
    /// </remarks>
    private void ApplyViewMode()
    {
        if (_viewModel is null) return;

        DetachRenameBox();

        _detailsView ??= FileList.View as GridView;

        var metrics = _viewModel.ViewMetrics;

        if (_viewModel.IsDetailsView)
        {
            FileList.ItemTemplate = null;
            FileList.ItemContainerStyle = (Style)FindResource("FileRowStyle");
            FileList.View = _detailsView;
            UpdateNameColumnWidth();
        }
        else
        {
            // View first: with a GridView still in place the ItemTemplate is ignored, and
            // the tiles would be built as rows for one frame.
            FileList.View = null;
            FileList.ItemTemplate = (DataTemplate)FindResource(
                metrics.NameBelowIcon ? "TileTemplate" : "TileRowTemplate");
            FileList.ItemContainerStyle = (Style)FindResource("FileTileStyle");
        }

        // The panels and the grouping decide each other, so they are applied together.
        ApplyGrouping();

        // The selection is still there but its container is new, so the list has nothing
        // scrolled to. Put the selected item back on screen in the new layout.
        if (FileList.SelectedItem is { } selected)
        {
            Dispatcher.BeginInvoke(
                System.Windows.Threading.DispatcherPriority.Loaded,
                () =>
                {
                    if (FileList.Items.Contains(selected)) FileList.ScrollIntoView(selected);
                });
        }

        if (_viewModel.RenamingEntry is not null) BeginAttachRenameBox();
    }

    /// <summary>What the list lays its items out with right now, so nothing is set twice.</summary>
    private string _itemsPanel = string.Empty;

    /// <summary>The panel in force. For the self-test.</summary>
    internal string PanelChoice => _itemsPanel;

    /// <summary>
    /// Chooses the panel the items are laid out with, and how the list scrolls.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Grouping turns the two panels of an ItemsControl inside out, and it is the opposite
    /// way round from what the names suggest: <c>GroupStyle.Panel</c> lays out the
    /// <em>groups</em>, and <c>ItemsPanel</c> lays out the items <em>inside</em> each
    /// group. So the tile panel stays on ItemsPanel whether or not the list is grouped --
    /// it is always the thing that arranges files -- and the group level is the stack the
    /// markup gives it. Setting those the other way round is what made a grouped icon view
    /// lay its headers out side by side, three to a row, each clipped to the size of a
    /// tile.
    /// </para>
    /// <para>
    /// A grouped icon view gives up item virtualization, which is what
    /// <c>IsVirtualizingWhenGrouping</c> switches off: keeping it on would ask the tile
    /// panel for hierarchical virtualization -- measuring itself in item units against a
    /// constraint handed down by the group -- which is a far larger piece of work than
    /// headers are worth. The cost is paid only while an icon view is grouped; the Details
    /// grid, where a 100k folder is actually read, keeps all of it.
    /// </para>
    /// <para>
    /// The List view is the exception that explains the arrangement. Its columns are
    /// filled against the viewport's height, and inside a group there is no viewport
    /// height to fill -- a group is as tall as it needs to be. Grouped, it therefore lays
    /// out in rows, like the small icons it is otherwise identical to, and the panel
    /// scrolls down instead of sideways.
    /// </para>
    /// </remarks>
    private void ApplyPanels()
    {
        if (_viewModel is null) return;

        bool details = _viewModel.IsDetailsView;
        bool sideways = _viewModel.ViewMetrics.Columns && !details && !_viewModel.IsGrouped;

        string items = details ? "RowsPanel" : sideways ? "ColumnsPanel" : "TilesPanel";

        if (_itemsPanel != items)
        {
            _itemsPanel = items;
            FileList.ItemsPanel = (ItemsPanelTemplate)FindResource(items);
        }

        ScrollViewer.SetHorizontalScrollBarVisibility(
            FileList, sideways ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled);
        ScrollViewer.SetVerticalScrollBarVisibility(
            FileList, sideways ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto);
    }

    /// <summary>
    /// Drops the View menu below the toolbar button.
    /// </summary>
    /// <remarks>
    /// Built on click, like Group by, so the tick is on the view that is on at the moment
    /// it opens. The font is taken from this view rather than inherited: the anchor is a
    /// toolbar button whose style sets the icon font so its glyph renders, and a
    /// ContextMenu inherits through its placement target, which would draw every label as
    /// an empty box.
    /// </remarks>
    private void ViewButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement anchor) OpenViewMenu(anchor);
    }

    /// <summary>Opens the View menu. Internal so the self-test, which cannot click, can too.</summary>
    internal void OpenViewMenu(FrameworkElement? anchor = null)
    {
        anchor ??= this;
        if (_viewModel is null) return;

        var menu = new ContextMenu
        {
            PlacementTarget = anchor,
            Placement = PlacementMode.Bottom,
            FontFamily = (System.Windows.Media.FontFamily)FindResource("AppFontFamily"),
            FontSize = 12.5,
        };

        foreach (var mode in PanelViews.MenuOrder)
        {
            var choice = mode;
            var item = new MenuItem
            {
                Header = PanelViews.Label(choice),
                InputGestureText = PanelViews.Gesture(choice),
                IsCheckable = true,
                IsChecked = _viewModel.ViewMode == choice,
            };

            item.Click += (_, _) => _viewModel?.SetViewCommand.Execute(choice);
            menu.Items.Add(item);

            // Details is the odd one out: it is the only view with columns, and the
            // separator says so.
            if (choice == PanelViewMode.List) menu.Items.Add(new Separator());
        }

        ViewMenu = menu;
        menu.IsOpen = true;
    }

    /// <summary>The View menu while it is open. For the self-test, which cannot click.</summary>
    internal ContextMenu? ViewMenu { get; private set; }

    private void SortButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement anchor) OpenSortMenu(anchor);
    }

    /// <summary>Opens the Sort by menu. Internal so the self-test can exercise it directly.</summary>
    internal void OpenSortMenu(FrameworkElement? anchor = null)
    {
        anchor ??= this;
        if (_viewModel is null) return;

        var menu = new ContextMenu
        {
            PlacementTarget = anchor,
            Placement = PlacementMode.Bottom,
            FontFamily = (System.Windows.Media.FontFamily)FindResource("AppFontFamily"),
            FontSize = 12.5,
        };

        foreach (var key in FilePanelViewModel.SortChoices)
        {
            var choice = key;
            var item = new MenuItem
            {
                Header = FilePanelViewModel.SortKeyLabel(choice),
                IsCheckable = true,
                IsChecked = _viewModel.Sort.Key == choice,
            };

            item.Click += (_, _) => _viewModel?.SetSortKey(choice);
            menu.Items.Add(item);
        }

        menu.Items.Add(new Separator());

        var asc = new MenuItem
        {
            Header = Loc.Text("S_Sort_Ascending"),
            IsCheckable = true,
            IsChecked = _viewModel.SortAscending,
        };
        asc.Click += (_, _) => _viewModel?.SetSortDirection(SortDirection.Ascending);
        menu.Items.Add(asc);

        var desc = new MenuItem
        {
            Header = Loc.Text("S_Sort_Descending"),
            IsCheckable = true,
            IsChecked = !_viewModel.SortAscending,
        };
        desc.Click += (_, _) => _viewModel?.SetSortDirection(SortDirection.Descending);
        menu.Items.Add(desc);

        SortMenu = menu;
        menu.IsOpen = true;
    }

    /// <summary>The Sort by menu while it is open. For the self-test.</summary>
    internal ContextMenu? SortMenu { get; private set; }

    /// <summary>
    /// Moves the selection by one tile or one line in an icon view.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A ListBox knows how to move a selection up and down a stack of rows. In a wrapped
    /// layout "down" means a whole line on, and how wide a line turned out to be is known
    /// only to the panel that laid it out -- so the keys are answered here, from the
    /// panel's own count, rather than left to a geometric search that can only reach the
    /// containers that happen to be realized.
    /// </para>
    /// <para>
    /// Only the unmodified arrows. Shift and Ctrl mean "extend" and "add", which the
    /// ListView's own handling does properly with its selection anchor, and taking those
    /// over here would mean reimplementing the anchor to no benefit.
    /// </para>
    /// </remarks>
    private bool MoveTileSelection(Key key)
    {
        if (_viewModel is null || _viewModel.IsDetailsView) return false;
        if (FileList.Items.Count == 0) return false;
        if (FindDescendant<VirtualizingTilePanel>(FileList) is not { } panel) return false;

        int line = panel.ItemsPerLine;
        int step = key switch
        {
            Key.Left => panel.IsColumnar ? -line : -1,
            Key.Right => panel.IsColumnar ? line : 1,
            Key.Up => panel.IsColumnar ? -1 : -line,
            Key.Down => panel.IsColumnar ? 1 : line,
            _ => 0,
        };

        if (step == 0) return false;

        int current = FileList.SelectedIndex;
        int target = current < 0
            ? 0
            : Math.Clamp(current + step, 0, FileList.Items.Count - 1);

        if (target == current) return true;

        FileList.SelectedIndex = target;
        FileList.ScrollIntoView(FileList.Items[target]);

        if (FileList.ItemContainerGenerator.ContainerFromIndex(target) is ListViewItem container)
            container.Focus();

        return true;
    }
    // ---------------------------------------------------------------- grouping

    /// <summary>
    /// Puts the panel's grouping on the collection view behind the list.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The description goes on the default view of the entry list itself, not on
    /// <c>FileList.ItemsSource</c>. Both are the same view object -- an ItemsControl uses
    /// the default view of whatever it is given -- but reaching it through the list would
    /// depend on the binding having pushed the new listing first, and the order in which a
    /// view model's subscribers run is not ours to decide. Through the collection it is
    /// the same answer whichever runs first.
    /// </para>
    /// <para>
    /// Called again for every new listing, because a sort or a refresh publishes a new
    /// list, which has a view of its own with no grouping on it yet.
    /// </para>
    /// </remarks>
    private void ApplyGrouping()
    {
        if (_viewModel is null) return;

        // Which panel lays the items out depends on whether there are groups, so this
        // goes first and runs even for an empty folder.
        ApplyPanels();

        // Nothing to group, and the empty listing is a shared static array -- putting a
        // description on its view would reach every other panel that is also empty.
        if (_viewModel.Entries.Count == 0) return;

        var view = System.Windows.Data.CollectionViewSource.GetDefaultView(_viewModel.Entries);
        if (view?.GroupDescriptions is not { } descriptions) return;

        // WPF's grouping is the grid's. An icon view is grouped by the tile panel, from
        // the view model's sections, because a wrapped layout cannot virtualize inside a
        // GroupItem -- so the collection itself stays flat there and the headers are drawn
        // by the panel.
        bool wanted = _viewModel.Group != GroupKey.None && _viewModel.IsDetailsView;
        if (descriptions.Count == 0 && !wanted) return;

        // One refresh for the clear and the add together, so an ungrouped list is never
        // built in between.
        using (view.DeferRefresh())
        {
            descriptions.Clear();
            if (wanted) descriptions.Add(new EntryGroupDescription(_viewModel.Group, _viewModel.Sort));
        }
    }

    /// <summary>
    /// Drops the Group by menu below the toolbar button.
    /// </summary>
    /// <remarks>
    /// Built here instead of declared in XAML so the tick is on the key that is grouped at
    /// the moment it opens, with no converter to compare an enum against a parameter.
    /// </remarks>
    private void GroupButton_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel is null || sender is not FrameworkElement anchor) return;

        var menu = new ContextMenu
        {
            PlacementTarget = anchor,
            Placement = PlacementMode.Bottom,

            // The anchor is a toolbar button, and ToolButtonStyle sets its FontFamily to
            // the icon font so the glyph renders. A ContextMenu inherits the font of its
            // placement target, and an icon font has no Latin glyphs, so every label here
            // would come out as an empty box.
            FontFamily = (System.Windows.Media.FontFamily)FindResource("AppFontFamily"),
            FontSize = 12.5,
        };

        foreach (var key in FilePanelViewModel.GroupChoices)
        {
            var choice = key;
            var item = new MenuItem
            {
                Header = EntryGrouping.GetLabel(choice),
                IsCheckable = true,
                IsChecked = _viewModel.Group == choice,
            };

            item.Click += (_, _) => _viewModel?.GroupByCommand.Execute(choice);
            menu.Items.Add(item);

            if (choice == GroupKey.None) menu.Items.Add(new Separator());
        }

        menu.IsOpen = true;
    }

    private bool _nameColumnUserSized;

    /// <summary>
    /// Gives the Name column whatever width the other columns leave over.
    /// </summary>
    /// <remarks>
    /// GridView has no star sizing, so without this the last column is clipped or a gap
    /// opens on the right as the panel is resized. It reads the other columns live rather
    /// than assuming a fixed total, so dragging Size or Type re-flows Name to match.
    /// Once the user drags Name itself, their width wins and this stops interfering.
    /// </remarks>
    private void UpdateNameColumnWidth()
    {
        if (_nameColumnUserSized || FileList.View is not GridView grid) return;

        double others = 0;
        foreach (var column in grid.Columns)
        {
            if (ReferenceEquals(column, NameColumn)) continue;
            others += double.IsNaN(column.Width) ? column.ActualWidth : column.Width;
        }

        // Room for the vertical scrollbar and the row insets.
        double available = FileList.ActualWidth - others - 28;
        NameColumn.Width = Math.Max(120, available);
    }

    private void FileList_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged) UpdateNameColumnWidth();
    }

    /// <summary>
    /// Clamps a column being dragged and keeps Name filling the rest.
    /// </summary>
    /// <remarks>
    /// Handled on the list rather than per header because the grippers live inside
    /// templates that are created and recycled with the headers.
    /// </remarks>
    private void OnHeaderGripperDrag(object sender, DragDeltaEventArgs e)
    {
        if (e.OriginalSource is not Thumb thumb) return;
        if (thumb.TemplatedParent is not GridViewColumnHeader header) return;
        if (header.Column is not { } column) return;

        if (column.Width < MinColumnWidth) column.Width = MinColumnWidth;

        if (ReferenceEquals(column, NameColumn)) _nameColumnUserSized = true;
        else UpdateNameColumnWidth();
    }

    /// <summary>
    /// Ctrl and the wheel scales this panel.
    /// </summary>
    /// <remarks>
    /// On the card and not on the list, so the gap beside the rows, the toolbar and the
    /// status bar all zoom too, and handled here rather than left to bubble: the list's
    /// ScrollViewer would otherwise scroll by the same wheel notch that resized it.
    /// Wheel events go to whatever is under the pointer, so this zooms the panel being
    /// pointed at even when the keyboard is somewhere else.
    /// </remarks>
    private void PanelCard_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) == 0 || e.Delta == 0) return;
        if (_viewModel?.Context.AdjustZoom is not { } adjust) return;

        adjust(e.Delta > 0 ? 1 : -1);
        e.Handled = true;
    }

    private void PanelCard_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        => _viewModel?.Activate();

    private void FileList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragOrigin = null;

        // Never start a drag while an inline rename is open, and never from the column
        // header or the scrollbar.
        if (_viewModel?.RenamingEntry is not null) return;

        // Any press in this list makes its panel the active one.
        _viewModel?.Activate();

        if (e.OriginalSource is not DependencyObject source) return;

        if (FindAncestor<ListViewItem>(source) is not { } row)
        {
            // Empty space below or between the rows: begin a rubber band instead.
            BeginMarquee(source, e);
            return;
        }

        _dragOrigin = e.GetPosition(FileList);

        // A press on a row that is already part of a multi-selection must leave that
        // selection alone: the press is how a drag of all those files begins. An Extended
        // ListView collapses to the pressed row on the way DOWN, so by the time the drag
        // started only one file was left to drag. Explorer defers that collapse until the
        // button comes up, and so does this.
        //
        // Only a plain single press is held back. Ctrl and Shift are the user extending
        // the selection by hand, and a double-click is reported with ClickCount 2 -- that
        // one has to reach the ListView, or MouseDoubleClick never fires and rows stop
        // opening.
        if (row.DataContext is FsEntry entry
            && e.ClickCount <= 1
            && (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) == 0
            && FileList.SelectedItems.Count > 1
            && FileList.SelectedItems.Contains(entry))
        {
            _pendingCollapse = entry;

            // The ListView would have focused the row itself; without this the arrow keys
            // would have nothing to move from. Focusing a row does not select it in
            // Extended mode, so the held-back selection survives.
            row.Focus();
            e.Handled = true;
        }
    }

    /// <summary>
    /// The row whose press was held back, waiting to see whether a drag follows.
    /// </summary>
    private FsEntry? _pendingCollapse;

    /// <summary>
    /// Finishes a held-back press. No drag came, so the gesture was an ordinary click and
    /// the selection collapses to the pressed row now instead of on the way down.
    /// </summary>
    private void ApplyPendingCollapse()
    {
        if (_pendingCollapse is not { } entry) return;
        _pendingCollapse = null;

        // The listing may have been replaced while the button was down.
        if (!FileList.Items.Contains(entry)) return;

        FileList.SelectedItems.Clear();
        FileList.SelectedItem = entry;
    }

    // ------------------------------------------------------------------ rubber band

    private Point? _marqueeOrigin;
    private List<FsEntry>? _marqueeBase;

    /// <summary>
    /// Starts a rubber-band selection from empty space in the list.
    /// </summary>
    /// <remarks>
    /// A ListView has no marquee of its own: pressing in empty space just clears the
    /// selection, so dragging a box over several rows did nothing. The press is only
    /// treated as a band when it misses every row and is inside the scrollable area --
    /// the column headers and the scrollbars keep their own behaviour.
    /// </remarks>
    private void BeginMarquee(DependencyObject source, MouseButtonEventArgs e)
    {
        if (FindAncestor<System.Windows.Controls.Primitives.ScrollBar>(source) is not null) return;
        if (FindAncestor<GridViewColumnHeader>(source) is not null) return;

        // Pressing empty space never reaches GotKeyboardFocus, because no row takes the
        // focus, so without this the panel stayed inactive and the keyboard kept going to
        // whichever panel was active before.
        FileList.Focus();

        _marqueeOrigin = e.GetPosition(MarqueeLayer);

        // Ctrl keeps what is already selected and adds to it, as it does in Explorer.
        bool additive = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        _marqueeBase = additive ? [.. GetSelectedEntries()] : [];

        if (!additive) FileList.SelectedItems.Clear();

        MarqueeBox.Visibility = Visibility.Collapsed;
        FileList.CaptureMouse();
    }

    private void UpdateMarquee(Point current)
    {
        if (_marqueeOrigin is not { } origin) return;

        var band = new Rect(origin, current);

        // Below the system drag threshold this is still a click, not a band.
        if (band.Width < SystemParameters.MinimumHorizontalDragDistance &&
            band.Height < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        Canvas.SetLeft(MarqueeBox, band.X);
        Canvas.SetTop(MarqueeBox, band.Y);
        MarqueeBox.Width = band.Width;
        MarqueeBox.Height = band.Height;
        MarqueeBox.Visibility = Visibility.Visible;

        SelectWithin(band);
    }

    /// <summary>
    /// Selects every realized row the band touches, plus whatever Ctrl preserved.
    /// </summary>
    /// <remarks>
    /// Only realized containers are tested. Rows scrolled out of view have no visual to
    /// intersect, and the band does not auto-scroll, so the selection is exactly what the
    /// user can see themselves dragging over.
    /// </remarks>
    private void SelectWithin(Rect band)
    {
        var wanted = new HashSet<FsEntry>(_marqueeBase ?? []);

        for (int i = 0; i < FileList.Items.Count; i++)
        {
            if (FileList.ItemContainerGenerator.ContainerFromIndex(i) is not ListViewItem container) continue;
            if (!container.IsVisible || FileList.Items[i] is not FsEntry entry) continue;

            var topLeft = container.TranslatePoint(new Point(0, 0), MarqueeLayer);
            var bounds = new Rect(topLeft, new Size(container.ActualWidth, container.ActualHeight));

            if (band.IntersectsWith(bounds)) wanted.Add(entry);
        }

        var selected = FileList.SelectedItems;

        for (int i = selected.Count - 1; i >= 0; i--)
        {
            if (selected[i] is FsEntry entry && !wanted.Contains(entry)) selected.RemoveAt(i);
        }

        foreach (var entry in wanted)
        {
            if (!selected.Contains(entry)) selected.Add(entry);
        }
    }

    private void EndMarquee()
    {
        if (_marqueeOrigin is null) return;

        _marqueeOrigin = null;
        _marqueeBase = null;
        MarqueeBox.Visibility = Visibility.Collapsed;

        if (FileList.IsMouseCaptured) FileList.ReleaseMouseCapture();
    }

    private void FileList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        EndMarquee();
        ApplyPendingCollapse();
    }

    private void FileList_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        // A rubber band in progress owns the mouse until the button comes up.
        if (_marqueeOrigin is not null)
        {
            if (e.LeftButton != MouseButtonState.Pressed) EndMarquee();
            else UpdateMarquee(e.GetPosition(MarqueeLayer));

            return;
        }

        if (_dragOrigin is not { } origin) return;

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            _dragOrigin = null;
            _pendingCollapse = null;
            return;
        }

        var current = e.GetPosition(FileList);

        // The system drag threshold. Below it the gesture is still a click, and treating
        // it as a drag would make ordinary selection feel broken.
        if (Math.Abs(current.X - origin.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(current.Y - origin.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        _dragOrigin = null;

        // A drag did follow, so the whole selection travels and must not collapse when
        // the button comes up. DoDragDrop swallows that button-up anyway.
        _pendingCollapse = null;

        var selection = GetSelectedEntries();
        if (selection.Count == 0) return;

        var paths = new StringCollection();
        var internalPaths = new string[selection.Count];
        for (int i = 0; i < selection.Count; i++)
        {
            paths.Add(selection[i].FullPath);
            internalPaths[i] = selection[i].FullPath;
        }

        var data = new DataObject();
        data.SetFileDropList(paths);

        using var dragScope = BeginInternalDrag(internalPaths);
        try
        {
            // Blocks until the drop completes; the shell drives the loop from here.
            DragDrop.DoDragDrop(FileList, data, DragDropEffects.Copy | DragDropEffects.Move);
        }
        catch (Exception)
        {
            // A drop target that misbehaves must not take the panel down with it.
        }
    }

    // ------------------------------------------------------------------ drop in

    /// <summary>
    /// Paths of an in-process drag started by this app (panel or search window). Null while
    /// dragging from an external process. Avoids redundant OLE GetData calls during DragOver
    /// and distinguishes internal drags from external temp-file sources such as 7-Zip.
    /// </summary>
    private static string[]? _internalDragPaths;

    /// <summary>
    /// External drag paths read once on DragEnter for hover cursor feedback only. Always
    /// cleared on DragLeave/Drop so Drop calls GetData fresh to trigger delayed extraction.
    /// </summary>
    private string[]? _hoverExternalPaths;

    internal static IDisposable BeginInternalDrag(string[] paths)
    {
        _internalDragPaths = paths;
        return new InternalDragScope();
    }

    private sealed class InternalDragScope : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _internalDragPaths = null;
        }
    }

    private void FileList_DragEnter(object sender, DragEventArgs e)
    {
        _hoverExternalPaths = null;
        if (_internalDragPaths is null && e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            try
            {
                _hoverExternalPaths = e.Data.GetData(DataFormats.FileDrop) as string[];
            }
            catch (Exception)
            {
                // A delayed-render source may decline GetData before Drop; fall back cleanly.
            }
        }

        e.Effects = ResolveDropEffect(
            e.Data, e.AllowedEffects, e.KeyStates, e.OriginalSource as DependencyObject,
            _internalDragPaths ?? _hoverExternalPaths, out _);
        e.Handled = true;
    }

    private void FileList_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = ResolveDropEffect(
            e.Data, e.AllowedEffects, e.KeyStates, e.OriginalSource as DependencyObject,
            _internalDragPaths ?? _hoverExternalPaths, out _);
        e.Handled = true;
    }

    private void FileList_DragLeave(object sender, DragEventArgs e)
    {
        _hoverExternalPaths = null;
    }

    private void FileList_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        e.Effects = PerformDrop(e.Data, e.AllowedEffects, e.KeyStates, e.OriginalSource as DependencyObject);
    }

    /// <summary>
    /// Executes a file drop from an OLE <see cref="IDataObject"/> and returns the resulting
    /// drop effect. Exposed internally so the self-test can verify delayed-extraction external
    /// drop sources (7-Zip, WinRAR, Bandizip) that delete their temp folder on Drop return.
    /// </summary>
    internal DragDropEffects PerformDrop(
        IDataObject data,
        DragDropEffects allowedEffects,
        DragDropKeyStates keyStates,
        DependencyObject? originalSource)
    {
        _hoverExternalPaths = null;

        if (_viewModel is null || !data.GetDataPresent(DataFormats.FileDrop))
            return DragDropEffects.None;

        // Always read CF_HDROP fresh ONCE on Drop (never reuse DragEnter paths): archive
        // managers such as 7-Zip perform delayed extraction only when GetData is called
        // during Drop, returning the final extracted paths here.
        string[]? paths;
        try
        {
            paths = data.GetData(DataFormats.FileDrop) as string[];
        }
        catch (Exception)
        {
            return DragDropEffects.None;
        }

        if (paths is null || paths.Length == 0)
            return DragDropEffects.None;

        var effect = ResolveDropEffect(data, allowedEffects, keyStates, originalSource, paths, out string? destination);
        if (effect == DragDropEffects.None || destination is null)
            return DragDropEffects.None;

        bool isExternal = _internalDragPaths is null;
        Task dropTask = _viewModel.DropAsync(paths, destination, move: effect == DragDropEffects.Move);

        // External drag sources such as 7-Zip, WinRAR and Bandizip extract archive items
        // into a temp folder (%TEMP%\7zE...) and delete that folder the moment DoDragDrop()
        // returns. Keep IDropTarget::Drop alive while pumping WPF messages (so toasts,
        // repainting and shell dialogs stay responsive) until the shell finishes moving or
        // copying the files out of the source's temp folder.
        if (isExternal)
            PumpUntilCompleted(dropTask);

        return effect;
    }

    /// <summary>
    /// Waits for <paramref name="task"/> without blocking the UI thread, using a nested
    /// dispatcher frame so progress toasts, repainting and shell dialogs remain responsive.
    /// </summary>
    private void PumpUntilCompleted(Task task)
    {
        if (task.IsCompleted) return;

        try
        {
            var frame = new System.Windows.Threading.DispatcherFrame();
            var dispatcher = Dispatcher;
            task.ContinueWith(
                _ => dispatcher.BeginInvoke(() => frame.Continue = false),
                TaskScheduler.Default);
            if (!task.IsCompleted)
                System.Windows.Threading.Dispatcher.PushFrame(frame);
        }
        catch (InvalidOperationException)
        {
            // Dispatcher processing is suspended (mid-layout): let the operation finish asynchronously.
        }
    }

    /// <summary>
    /// Works out what a drop would do and where it would land.
    /// </summary>
    /// <remarks>
    /// Mirrors File Explorer: Ctrl forces a copy, Shift forces a move, and with no
    /// modifier the default follows the volume -- a move within one drive, because that is
    /// just a rename and therefore instant, and a copy across drives, because that is not.
    /// A folder row under the cursor is the target; anywhere else targets the panel folder.
    /// </remarks>
    private DragDropEffects ResolveDropEffect(
        IDataObject data,
        DragDropEffects allowedEffects,
        DragDropKeyStates keyStates,
        DependencyObject? originalSource,
        string[]? paths,
        out string? destination)
    {
        destination = null;

        if (_viewModel is null || !data.GetDataPresent(DataFormats.FileDrop))
            return DragDropEffects.None;

        string target = _viewModel.CurrentPath;
        if (originalSource is not null &&
            FindAncestor<ListViewItem>(originalSource)?.DataContext is FsEntry row &&
            row.IsDirectory)
        {
            target = row.FullPath;
        }

        if (string.IsNullOrEmpty(target)) return DragDropEffects.None;

        DragDropEffects wanted = (keyStates & DragDropKeyStates.ControlKey) != 0
            ? DragDropEffects.Copy
            : (keyStates & DragDropKeyStates.ShiftKey) != 0
                ? DragDropEffects.Move
                : paths is { Length: > 0 }
                    ? (IsSameVolume(paths[0], target) ? DragDropEffects.Move : DragDropEffects.Copy)
                    : DragDropEffects.Copy;

        var effect = ConstrainEffect(wanted, allowedEffects);
        if (effect == DragDropEffects.None) return DragDropEffects.None;

        if (paths is { Length: > 0 })
        {
            foreach (string path in paths)
            {
                // Moving an item into the folder it already lives in is a no-op; copying into
                // the same folder (Ctrl+drag) creates a duplicate, matching File Explorer.
                if (effect == DragDropEffects.Move && PathUtil.IsInDirectory(path, target))
                    return DragDropEffects.None;

                // Dropping a folder onto itself, or into its own subtree, would be
                // destructive, so refuse the gesture rather than letting the shell try.
                string prefix = path.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (string.Equals(path, target, StringComparison.OrdinalIgnoreCase) ||
                    target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    return DragDropEffects.None;
                }
            }
        }

        destination = target;
        return effect;
    }

    private static DragDropEffects ConstrainEffect(DragDropEffects wanted, DragDropEffects allowed)
    {
        if ((wanted & allowed) != 0) return wanted;
        if ((allowed & DragDropEffects.Copy) != 0) return DragDropEffects.Copy;
        if ((allowed & DragDropEffects.Move) != 0) return DragDropEffects.Move;
        return DragDropEffects.None;
    }

    private static bool IsSameVolume(string a, string b)
    {
        try
        {
            string? rootA = Path.GetPathRoot(Path.GetFullPath(a));
            string? rootB = Path.GetPathRoot(Path.GetFullPath(b));

            return !string.IsNullOrEmpty(rootA)
                   && string.Equals(rootA, rootB, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    // ------------------------------------------------------------------ inline rename

    /// <summary>
    /// Single inline rename TextBox owned by this panel and mounted into the active row's
    /// <c>RenameHost</c> only while renaming.
    /// </summary>
    /// <remarks>
    /// Previously every realized row template carried its own hidden TextBox two-way bound
    /// to <c>RenameText</c> with <c>UpdateSourceTrigger=PropertyChanged</c>. With three
    /// virtualized pages realized, every keystroke (and every Korean IME composition step)
    /// mutated 100+ hidden TextBoxes on the UI thread and triggered a UIA/AutomationPeer
    /// event storm, causing multi-millisecond lag and occasional 3-4 second freezes.
    /// Mounting one lightweight TextBox on demand eliminates both per-row TextBox overhead
    /// and keystroke fan-out; the typed text is pushed back to the view model only on commit.
    /// </remarks>
    private TextBox? _renameBox;
    private Panel? _renameHost;
    private UIElement? _hiddenRenameLabel;
    private Window? _renameOwnerWindow;
    private bool _detachingRenameBox;
    private int _renameSessionId;

    private TextBox EnsureRenameBox()
    {
        if (_renameBox is not null) return _renameBox;

        var box = new TextBox
        {
            Style = (Style)FindResource("RenameBoxStyle"),
        };
        box.KeyDown += RenameBox_KeyDown;
        box.LostKeyboardFocus += RenameBox_LostKeyboardFocus;
        _renameBox = box;
        return box;
    }

    private void AttachOutsideClickListener()
    {
        var window = Window.GetWindow(this);
        if (window is null || ReferenceEquals(window, _renameOwnerWindow)) return;

        DetachOutsideClickListener();
        window.AddHandler(Mouse.PreviewMouseDownEvent, _windowMouseDownHandler, handledEventsToo: true);
        _renameOwnerWindow = window;
    }

    private void DetachOutsideClickListener()
    {
        if (_renameOwnerWindow is null) return;

        _renameOwnerWindow.RemoveHandler(Mouse.PreviewMouseDownEvent, _windowMouseDownHandler);
        _renameOwnerWindow = null;
    }

    private void DetachRenameBox(bool restoreFocus = false)
    {
        _renameSessionId++;
        _detachingRenameBox = true;
        try
        {
            DetachOutsideClickListener();

            // Transfer focus back to the row BEFORE removing the focused TextBox from the
            // visual tree so Keyboard.FocusedElement never transiently drops to null.
            if (restoreFocus && _renameBox is { IsKeyboardFocusWithin: true })
                FocusSelectedRow(scrollIfUnrealized: false);

            if (_renameBox is not null && _renameBox.Parent is Panel parent)
                parent.Children.Remove(_renameBox);

            if (_hiddenRenameLabel is not null)
            {
                _hiddenRenameLabel.Visibility = Visibility.Visible;
                _hiddenRenameLabel = null;
            }

            _renameHost = null;
        }
        finally
        {
            _detachingRenameBox = false;
        }
    }

    /// <summary>
    /// Single exit path for user-driven inline rename completion (Enter, Escape, clicking
    /// outside the box, or focus loss). Prevents duplicate commit/cancel code and guarantees
    /// focus hand-off and listener teardown happen consistently.
    /// </summary>
    private void FinishInlineRename(bool commit, bool keepListFocus)
    {
        if (_detachingRenameBox || _viewModel?.RenamingEntry is null) return;

        if (keepListFocus)
            _restoreFocusUntil = DateTime.UtcNow.AddSeconds(2);

        string? typed = _renameBox?.Text;
        DetachRenameBox(restoreFocus: keepListFocus);

        if (commit)
        {
            if (typed is not null) _viewModel.RenameText = typed;
            _viewModel.CommitRenameCommand.Execute(null);
        }
        else
        {
            _viewModel.CancelRenameCommand.Execute(null);
        }
    }

    private void OnWindowPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_detachingRenameBox || _renameBox is null || _viewModel?.RenamingEntry is null) return;

        var source = e.OriginalSource as DependencyObject;

        // Clicks inside the rename box itself (caret move, drag-select, double-click word
        // select, right-click menu) belong to the TextBox.
        if (source is not null && IsInside(source, _renameBox)) return;

        bool insideThisList = source is not null && IsInside(source, FileList);
        bool onRow = insideThisList && FindAncestor<ListViewItem>(source!) is not null;
        bool onScrollOrHeader = insideThisList
                                && (FindAncestor<ScrollBar>(source!) is not null
                                    || FindAncestor<GridViewColumnHeader>(source!) is not null);
        bool emptySpaceInThisList = insideThisList && !onRow && !onScrollOrHeader;

        // Clicking outside commits a rename (and abandons a Ctrl+D duplicate, matching Explorer).
        FinishInlineRename(commit: !_viewModel.IsDuplicating, keepListFocus: emptySpaceInThisList || onRow);

        // Swallow a press on empty list space so it commits cleanly without immediately
        // starting a marquee drag that would clear the selection.
        if (emptySpaceInThisList) e.Handled = true;
    }

    private void BeginAttachRenameBox()
    {
        DetachRenameBox();
        int session = _renameSessionId;

        // Fast path: when the selected row is already realized (ordinary F2 on a visible
        // row), mount and focus immediately without forcing a full-tree UpdateLayout pass.
        if (TryMountRenameBox(allowLayoutForce: false, out bool focused))
        {
            if (!focused) RetryFocusRenameBox(session, attempt: 0);
            return;
        }

        // Slow path: row not yet realized (e.g. a freshly created folder scrolled off screen).
        RetryAttachRenameBox(session, attempt: 0);
    }

    private void RetryAttachRenameBox(int session, int attempt)
    {
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
        {
            if (session != _renameSessionId || _viewModel?.RenamingEntry is null) return;

            if (TryMountRenameBox(allowLayoutForce: true, out bool focused))
            {
                if (!focused) RetryFocusRenameBox(session, attempt: 0);
                return;
            }

            if (attempt < 5) RetryAttachRenameBox(session, attempt + 1);
        });
    }

    private void RetryFocusRenameBox(int session, int attempt)
    {
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
        {
            if (session != _renameSessionId || _viewModel?.RenamingEntry is null) return;
            if (_renameBox is not { IsVisible: true } box || _renameHost is null) return;

            if (FocusAndSelectRenameBox(box, _viewModel.RenamingEntry, preserveUserEdit: true))
                return;

            if (attempt < 3) RetryFocusRenameBox(session, attempt + 1);
        });
    }

    private bool TryMountRenameBox(bool allowLayoutForce, out bool focused)
    {
        focused = false;
        var entry = _viewModel?.RenamingEntry;
        if (entry is null) return false;

        var container = FileList.ItemContainerGenerator.ContainerFromItem(entry) as ListViewItem;
        if (container is null)
        {
            if (!allowLayoutForce) return false;

            FileList.ScrollIntoView(entry);
            FileList.UpdateLayout();
            container = FileList.ItemContainerGenerator.ContainerFromItem(entry) as ListViewItem;
            if (container is null) return false;
        }

        var host = FindDescendantByName<Grid>(container, "RenameHost");
        if (host is null)
        {
            if (!allowLayoutForce) return false;

            container.ApplyTemplate();
            container.UpdateLayout();
            host = FindDescendantByName<Grid>(container, "RenameHost");
            if (host is null) return false;
        }

        container.BringIntoView();

        var label = FindDescendantByName<TextBlock>(host, "NameLabel");
        var box = EnsureRenameBox();

        if (box.Parent is Panel previous && !ReferenceEquals(previous, host))
            previous.Children.Remove(box);

        bool centered = !_viewModel!.IsDetailsView && _viewModel.ViewMetrics.NameBelowIcon;
        box.HorizontalAlignment = HorizontalAlignment.Stretch;
        box.TextAlignment = centered ? TextAlignment.Center : TextAlignment.Left;
        box.Text = _viewModel.RenameText;

        if (label is not null)
        {
            label.Visibility = Visibility.Collapsed;
            _hiddenRenameLabel = label;
        }

        if (!host.Children.Contains(box))
            host.Children.Add(box);

        _renameHost = host;
        AttachOutsideClickListener();

        focused = FocusAndSelectRenameBox(box, entry, preserveUserEdit: false);
        return true;
    }

    private bool FocusAndSelectRenameBox(TextBox box, FsEntry entry, bool preserveUserEdit)
    {
        box.Focus();
        Keyboard.Focus(box);

        // Preselect the base name only, so typing replaces the name and leaves the
        // extension alone, matching how renaming works in File Explorer. Never clobber
        // text if the user has already started typing before a deferred focus retry ran.
        if (!preserveUserEdit || (_viewModel is not null && box.Text == _viewModel.RenameText))
        {
            string text = box.Text;
            int dot = text.LastIndexOf('.');

            if (dot > 0 && !entry.IsDirectory) box.Select(0, dot);
            else box.SelectAll();
        }

        return box.IsKeyboardFocused;
    }

    private static T? FindDescendantByName<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        int count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T match && match.Name == name) return match;
            if (FindDescendantByName<T>(child, name) is { } nested) return nested;
        }

        return null;
    }

    private void RenameBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (_viewModel is null) return;

        switch (e.Key)
        {
            case Key.Enter:
                FinishInlineRename(commit: true, keepListFocus: true);
                e.Handled = true;
                break;

            case Key.Escape:
                FinishInlineRename(commit: false, keepListFocus: true);
                e.Handled = true;
                break;
        }
    }

    private void RenameBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        // Clicking away or Alt+Tabbing commits a rename, which is what File Explorer does.
        // Keep editing open if focus merely moved to the TextBox's own right-click menu.
        if (_detachingRenameBox || _viewModel?.RenamingEntry is null) return;
        if (e.NewFocus is DependencyObject target && FindAncestor<ContextMenu>(target) is not null) return;

        FinishInlineRename(commit: !_viewModel.IsDuplicating, keepListFocus: false);
    }

    private static bool IsInside(DependencyObject? node, DependencyObject ancestor)
    {
        while (node is not null)
        {
            if (ReferenceEquals(node, ancestor)) return true;
            node = ParentOf(node);
        }

        return false;
    }

    private static T? FindAncestor<T>(DependencyObject start) where T : DependencyObject
    {
        var current = start;
        while (current is not null)
        {
            if (current is T match) return match;
            current = ParentOf(current);
        }

        return null;
    }

    private static DependencyObject? ParentOf(DependencyObject node) =>
        node is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D
            ? System.Windows.Media.VisualTreeHelper.GetParent(node) ?? LogicalTreeHelper.GetParent(node)
            : LogicalTreeHelper.GetParent(node);
}
