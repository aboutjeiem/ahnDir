using System;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using Explorer.App.Operations;
using Explorer.App.Settings;
using Explorer.Shell;
using Explorer.Shell.Interop;

namespace Explorer.App.Views;

/// <summary>
/// Modeless log of file operations (copy, move, delete, rename, new folder) performed
/// in ahnDir. Stays live while open so new operations appear immediately.
/// </summary>
public partial class OperationHistoryWindow : Window
{
    private readonly OperationHistory _history;
    private readonly Action<string>? _navigateToFolder;
    private readonly ICollectionView _view;

    private FileOperationKind? _kindFilter;

    public OperationHistoryWindow(OperationHistory history, Action<string>? navigateToFolder)
    {
        _history = history;
        _navigateToFolder = navigateToFolder;

        InitializeComponent();

        SourceInitialized += (_, _) =>
            WindowBackdrop.TrySetDarkTitleBar(new WindowInteropHelper(this).Handle, App.IsDark);

        _view = new CollectionViewSource { Source = _history.Entries }.View;
        _view.Filter = FilterEntry;
        HistoryList.ItemsSource = _view;

        BuildKindFilterItems();
        UpdateEmptyState();

        _history.Entries.CollectionChanged += OnHistoryCollectionChanged;
        Loc.Changed += OnLanguageChanged;
        Closed += OnWindowClosed;
    }

    private OperationHistoryEntry? SelectedEntry => HistoryList.SelectedItem as OperationHistoryEntry;

    private sealed record KindOption(FileOperationKind? Kind, string Label)
    {
        public override string ToString() => Label;
    }

    private void BuildKindFilterItems()
    {
        FileOperationKind? current = _kindFilter;
        KindFilterBox.ItemsSource = new KindOption[]
        {
            new(null, Loc.Text("S_History_Filter_All")),
            new(FileOperationKind.Copy, Loc.Text("S_History_Kind_Copy")),
            new(FileOperationKind.Move, Loc.Text("S_History_Kind_Move")),
            new(FileOperationKind.Delete, Loc.Text("S_History_Kind_Delete")),
            new(FileOperationKind.Rename, Loc.Text("S_History_Kind_Rename")),
            new(FileOperationKind.NewFolder, Loc.Text("S_History_Kind_NewFolder")),
        };

        int selectedIndex = 0;
        for (int i = 0; i < KindFilterBox.Items.Count; i++)
        {
            if (KindFilterBox.Items[i] is KindOption opt && opt.Kind == current)
            {
                selectedIndex = i;
                break;
            }
        }

        KindFilterBox.SelectedIndex = selectedIndex;
    }

    private bool FilterEntry(object obj)
        => obj is OperationHistoryEntry entry && entry.Matches(SearchBox.Text, _kindFilter);

    private void RefreshFilter()
    {
        _view.Refresh();
        UpdateEmptyState();
        UpdateSelectionDetail();
    }

    private void UpdateEmptyState()
    {
        EmptyText.Visibility = _view.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
        ClearHistoryButton.IsEnabled = _history.Entries.Count > 0;
    }

    private void UpdateSelectionDetail()
    {
        var entry = SelectedEntry;
        if (entry is null)
        {
            DetailBox.Text = string.Empty;
            CopyDetailButton.IsEnabled = false;
            OpenFolderButton.IsEnabled = false;
            return;
        }

        DetailBox.Text = entry.DetailText;
        CopyDetailButton.IsEnabled = true;
        OpenFolderButton.IsEnabled = _navigateToFolder is not null &&
                                     !string.IsNullOrEmpty(entry.TargetFolder) &&
                                     Directory.Exists(entry.TargetFolder);
    }

    private void OnHistoryCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        UpdateEmptyState();
    }

    private void OnLanguageChanged()
    {
        BuildKindFilterItems();
        _view.Refresh();
        UpdateSelectionDetail();
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _history.Entries.CollectionChanged -= OnHistoryCollectionChanged;
        Loc.Changed -= OnLanguageChanged;
    }

    private void KindFilterBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (KindFilterBox.SelectedItem is not KindOption option) return;
        _kindFilter = option.Kind;
        RefreshFilter();
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        bool hasText = !string.IsNullOrEmpty(SearchBox.Text);
        FilterPlaceholder.Visibility = hasText ? Visibility.Collapsed : Visibility.Visible;
        ClearSearchButton.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;
        RefreshFilter();
    }

    private void ClearSearchButton_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Clear();
        SearchBox.Focus();
    }

    private void HistoryList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => UpdateSelectionDetail();

    private void HistoryList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        => OpenSelectedFolder();

    private void OpenFolderButton_Click(object sender, RoutedEventArgs e)
        => OpenSelectedFolder();

    private void OpenSelectedFolder()
    {
        string? folder = SelectedEntry?.TargetFolder;
        if (_navigateToFolder is null || string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) return;

        _navigateToFolder(folder);
    }

    private void CopyDetailButton_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedEntry is { } entry)
            FileClipboard.SetText(entry.DetailText);
    }

    private void ClearHistoryButton_Click(object sender, RoutedEventArgs e)
    {
        _history.Clear();
        UpdateEmptyState();
        UpdateSelectionDetail();
    }

    private void HistoryList_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // Let the Path column absorb leftover width, just like NameColumn in FilePanelView.
        double fixedWidth = TimeColumn.ActualWidth + ActionColumn.ActualWidth + ItemColumn.ActualWidth + 32;
        double remaining = HistoryList.ActualWidth - fixedWidth;
        if (remaining > 180) PathColumn.Width = remaining;
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;

        if (!string.IsNullOrEmpty(SearchBox.Text))
        {
            SearchBox.Clear();
            e.Handled = true;
            return;
        }

        Close();
        e.Handled = true;
    }
}
