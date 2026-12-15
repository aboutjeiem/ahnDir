using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Explorer.App.Settings;
using Explorer.App.ViewModels;
using Explorer.Core.Model;
using Explorer.Core.Rename;
using Explorer.Shell;

namespace Explorer.App.Views;

/// <summary>
/// Renames many files and folders at once: find and replace, plain or regular expression,
/// with a numbering token, over a live preview of every new name.
/// </summary>
/// <remarks>
/// <para>
/// The names are worked out by <see cref="BatchRename"/>, which also checks every row; the
/// rename itself goes through the panel to the shell (<c>IFileOperation</c>), as one
/// operation with one undo record, so Ctrl+Z in File Explorer reverses the whole batch.
/// </para>
/// <para>
/// The preview is rebuilt on every keystroke. That is a string operation per row plus a
/// look at the disk for the rows whose name changes; a selection of a few thousand still
/// keeps up with typing.
/// </para>
/// </remarks>
public partial class BatchRenameWindow : Window
{
    private readonly FilePanelViewModel _panel;
    private readonly IReadOnlyList<RenameItem> _items;
    private IReadOnlyList<RenamePreview> _preview = [];
    private bool _running;

    /// <summary>One row as the list shows it.</summary>
    internal sealed record Row(RenamePreview Preview, string Glyph, string OldName, string NewName,
        FontWeight Weight, string StatusText, Brush Brush);

    public BatchRenameWindow(FilePanelViewModel panel, IReadOnlyList<FsEntry> items)
    {
        _panel = panel;
        _items = items.Select(entry => new RenameItem(entry.FullPath, entry.IsDirectory)).ToList();

        InitializeComponent();

        SourceInitialized += (_, _) =>
            WindowBackdrop.TrySetDarkTitleBar(new WindowInteropHelper(this).Handle, App.IsDark);
        Loaded += (_, _) => FindBox.Focus();

        SyncText();
        Loc.Changed += SyncText;
        Closed += (_, _) => Loc.Changed -= SyncText;
    }

    internal IReadOnlyList<RenamePreview> Preview => _preview;

    private void SyncText()
    {
        Title = Loc.Format("S_Rename_Title", _items.Count.ToString("N0"));
        OldColumn.Header = Loc.Text("S_Rename_Col_Old");
        NewColumn.Header = Loc.Text("S_Rename_Col_New");
        StatusColumn.Header = Loc.Text("S_Rename_Col_Status");
        Refresh();
    }

    private void Input_Changed(object sender, RoutedEventArgs e)
    {
        if (IsLoaded || PreviewList is not null) Refresh();
    }

    /// <summary>The options as the fields and boxes stand.</summary>
    internal RenameOptions Options => new(
        FindBox.Text,
        ReplaceBox.Text,
        RegexCheck.IsChecked == true,
        MatchCaseCheck.IsChecked == true,
        ExtensionCheck.IsChecked == true,
        int.TryParse(StartBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int start) ? start : 1);

    /// <summary>Works the names out again and redraws the list, the summary and the button.</summary>
    internal void Refresh()
    {
        if (FindBox is null || ReplaceBox is null || StartBox is null || PreviewList is null) return;

        _preview = BatchRename.Preview(_items, Options, out string? error);

        PatternError.Visibility = error is null ? Visibility.Collapsed : Visibility.Visible;
        PatternError.Text = error is null ? string.Empty : Loc.Format("S_Rename_RegexError", error);

        PreviewList.ItemsSource = _preview.Select(ToRow).ToList();

        int ready = _preview.Count(r => r.Status == RenameStatus.Ready);
        int unchanged = _preview.Count(r => r.Status == RenameStatus.Unchanged);
        int problems = _preview.Count - ready - unchanged;
        SummaryText.Text = Loc.Format("S_Rename_Summary", ready, unchanged, problems);
        if (problems > 0) SummaryText.SetResourceReference(TextBlock.ForegroundProperty, "ErrorBrush");
        else SummaryText.ClearValue(TextBlock.ForegroundProperty);

        RunButton.IsEnabled = !_running && error is null && BatchRename.CanRun(_preview);
    }

    private Row ToRow(RenamePreview preview)
    {
        string brushKey = preview.Status switch
        {
            RenameStatus.Ready => "SuccessBrush",
            RenameStatus.Unchanged => "TextTertiaryBrush",
            _ => "ErrorBrush",
        };

        return new Row(
            preview,
            preview.Item.IsDirectory ? "" : "",
            preview.OldName,
            preview.NewName,
            preview.Status == RenameStatus.Ready ? FontWeights.SemiBold : FontWeights.Normal,
            Loc.Text("S_Rename_Status_" + preview.Status),
            (Brush)FindResource(brushKey));
    }

    private async void Run_Click(object sender, RoutedEventArgs e) => await RunAsync();

    /// <summary>
    /// Renames, and closes on success. On a failure the window stays, with the shell's
    /// error and the preview worked out again against what is now on disk.
    /// </summary>
    internal async Task<bool> RunAsync()
    {
        if (_running || !BatchRename.CanRun(_preview)) return false;

        var plan = BatchRename.Plan(_preview);
        _running = true;
        RunButton.IsEnabled = false;
        SummaryText.Text = Loc.Text("S_Rename_Working");

        var result = await _panel.RenameManyAsync(plan);
        _running = false;

        if (result is { Succeeded: true, Aborted: false })
        {
            if (IsVisible) Close();
            return true;
        }

        Refresh();
        if (result is { Succeeded: false })
        {
            SummaryText.Text = Loc.Format("S_Rename_Failed", result.Error ?? string.Empty);
            SummaryText.SetResourceReference(TextBlock.ForegroundProperty, "ErrorBrush");
        }

        return false;
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Enter runs from either box (the button is the default one), Esc closes (IsCancel).
        if (e.Key == Key.Escape && _running) e.Handled = true;
    }
}
