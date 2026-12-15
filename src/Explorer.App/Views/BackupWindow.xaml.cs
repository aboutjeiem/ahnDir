using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Explorer.App.Settings;
using Explorer.App.ViewModels;
using Explorer.Core.Backup;
using Explorer.Core.Util;
using Explorer.Shell;

namespace Explorer.App.Views;

/// <summary>
/// Backs a folder up into a dated folder under a target, and shows what changed.
/// </summary>
/// <remarks>
/// <para>
/// The sidebar holds profiles -- a name, a source and a target each -- so several backups
/// can be kept and switched between. The fields on the right edit the selected profile
/// directly; it is saved as soon as a field loses the focus or a folder is picked.
/// </para>
/// <para>
/// Start runs in two steps. First the source and the previous backup are read and
/// compared, off the UI thread, and the counts are put in front of the user with a box
/// for an optional comment. Enter (or Back up) then copies; Cancel drops the plan with
/// nothing written. The copy runs off the UI thread too, with progress and a Cancel that
/// stops between files. All the work is <see cref="BackupEngine"/>'s; this window only
/// asks, shows and words it.
/// </para>
/// </remarks>
public partial class BackupWindow : Window
{
    private readonly MainViewModel _main;
    private readonly Func<string?> _activeFolder;
    private readonly Action<string> _openFolder;

    private BackupProfile? _selected;
    private BackupPlan? _plan;
    private BackupResult? _lastResult;
    private CancellationTokenSource? _run;
    private bool _busy;

    /// <summary>The profile being renamed; null while the name box names a new one.</summary>
    private BackupProfile? _renaming;

    /// <summary>One row of the changes list.</summary>
    internal sealed record ChangeRow(BackupChangeKind Kind, string KindText, Brush Brush, string Path, string Detail);

    /// <summary>One row of the history list.</summary>
    internal sealed record HistoryRow(
        BackupRecord Record, string FolderName, string Time, string Counts, string StatusText, string Comment);

    /// <param name="main">Owns the profiles and saves them.</param>
    /// <param name="activeFolder">The active panel's folder, for "From panel".</param>
    /// <param name="openFolder">Opens a folder in the active panel.</param>
    public BackupWindow(MainViewModel main, Func<string?> activeFolder, Action<string> openFolder)
    {
        _main = main;
        _activeFolder = activeFolder;
        _openFolder = openFolder;

        InitializeComponent();

        SourceInitialized += (_, _) =>
            WindowBackdrop.TrySetDarkTitleBar(new WindowInteropHelper(this).Handle, App.IsDark);

        SyncText();
        Select(main.BackupProfiles.FirstOrDefault());

        main.BackupProfiles.CollectionChanged += OnProfilesChanged;
        Loc.Changed += SyncText;
        Closing += OnClosing;
        Closed += (_, _) =>
        {
            main.BackupProfiles.CollectionChanged -= OnProfilesChanged;
            Loc.Changed -= SyncText;
            _run?.Cancel();
        };
    }

    internal BackupProfile? SelectedProfile => _selected;
    internal BackupPlan? PendingPlan => _plan;
    internal BackupResult? LastResult => _lastResult;
    internal bool IsBusy => _busy;

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (!_busy) return;

        // A copy half done would leave a backup that says nothing about itself. Cancel
        // first; the log is written either way.
        e.Cancel = true;
        SetStatus(Loc.Text("S_Backup_BusyClose"), "ErrorBrush");
    }

    private void OnProfilesChanged(object? sender, NotifyCollectionChangedEventArgs e) => BuildProfiles();

    /// <summary>Everything worded in code, again after a language change.</summary>
    private void SyncText()
    {
        KindColumn.Header = Loc.Text("S_Backup_Col_Kind");
        PathColumn.Header = Loc.Text("S_Backup_Col_Path");
        DetailColumn.Header = Loc.Text("S_Backup_Col_Detail");
        HistFolderColumn.Header = Loc.Text("S_Backup_Col_Folder");
        HistTimeColumn.Header = Loc.Text("S_Backup_Col_Time");
        HistCountsColumn.Header = Loc.Text("S_Backup_Col_Counts");
        HistStatusColumn.Header = Loc.Text("S_Backup_Col_Status");
        HistCommentColumn.Header = Loc.Text("S_Backup_Col_Comment");

        BuildProfiles();
        if (_lastResult is not null) ShowChanges(_lastResult.Plan);
        else if (_plan is not null) ShowChanges(_plan);
        else ShowChanges(null);
        RefreshHistory();
    }

    // ---------------------------------------------------------------- profiles

    /// <summary>The sidebar, rebuilt whole: a handful of rows, and the selection drawn in.</summary>
    private void BuildProfiles()
    {
        ProfileList.Children.Clear();
        var itemStyle = (Style)FindResource("SidebarItemStyle");

        foreach (var profile in _main.BackupProfiles)
        {
            var name = new TextBlock { Text = profile.Name, TextTrimming = TextTrimming.CharacterEllipsis };
            name.SetResourceReference(StyleProperty, "BodyTextStyle");
            var folders = new TextBlock
            {
                Text = Describe(profile),
                FontSize = 11,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            folders.SetResourceReference(StyleProperty, "StatusTextStyle");
            folders.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiaryBrush");

            var button = new Button
            {
                Style = itemStyle,
                Height = double.NaN,
                Padding = new Thickness(8, 5, 8, 5),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Content = new StackPanel { Children = { name, folders } },
                ToolTip = Describe(profile),
                DataContext = profile,
            };
            if (profile == _selected) button.SetResourceReference(BackgroundProperty, "SelectionFillBrush");
            button.Click += (_, _) => Select(profile);

            var rename = new MenuItem();
            rename.SetResourceReference(HeaderedItemsControl.HeaderProperty, "S_Backup_Rename");
            rename.Click += (_, _) => BeginNaming(profile);
            var delete = new MenuItem();
            delete.SetResourceReference(HeaderedItemsControl.HeaderProperty, "S_Backup_Delete");
            delete.Click += (_, _) => DeleteProfile(profile);
            button.ContextMenu = new ContextMenu { Items = { rename, delete } };

            ProfileList.Children.Add(button);
        }

        NoProfilesText.Visibility = _main.BackupProfiles.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static string Describe(BackupProfile profile) =>
        (profile.Source.Length > 0 ? profile.Source : "?") + "  →  " + (profile.Target.Length > 0 ? profile.Target : "?");

    /// <summary>Shows a profile's folders and its history; null shows none and locks the fields.</summary>
    internal void Select(BackupProfile? profile)
    {
        if (_busy) return;

        CommitFields();
        _selected = profile is not null && _main.BackupProfiles.Contains(profile) ? profile : null;
        _plan = null;
        _lastResult = null;
        CommentPanel.Visibility = Visibility.Collapsed;

        SourceBox.Text = _selected?.Source ?? string.Empty;
        TargetBox.Text = _selected?.Target ?? string.Empty;
        ExcludeExtensionsBox.Text = _selected?.ExcludeExtensions ?? string.Empty;
        ExcludeFilesBox.Text = _selected?.ExcludeFileNames ?? string.Empty;
        ExcludeFoldersBox.Text = _selected?.ExcludeFolderNames ?? string.Empty;
        ProfileTitle.Text = _selected?.Name ?? Loc.Text("S_Backup_NoProfileSelected");
        FolderFields.IsEnabled = _selected is not null;
        StartButton.IsEnabled = _selected is not null;
        OpenFolderButton.IsEnabled = OpenLogButton.IsEnabled = false;
        SetStatus(string.Empty, null);

        BuildProfiles();
        ShowChanges(null);
        RefreshHistory();
    }

    /// <summary>The profile as the boxes now stand.</summary>
    private BackupProfile Edited(BackupProfile profile) => profile with
    {
        Source = SourceBox.Text.Trim(),
        Target = TargetBox.Text.Trim(),
        ExcludeExtensions = ExcludeExtensionsBox.Text.Trim(),
        ExcludeFileNames = ExcludeFilesBox.Text.Trim(),
        ExcludeFolderNames = ExcludeFoldersBox.Text.Trim(),
    };

    /// <summary>Writes the boxes into the selected profile when they differ from it.</summary>
    internal void CommitFields()
    {
        if (_selected is null) return;

        var edited = Edited(_selected);
        if (edited == _selected) return;

        bool targetChanged = _selected.Target != edited.Target;
        _selected = _main.UpdateBackupProfile(_selected, edited) ?? _selected;
        BuildProfiles();
        if (targetChanged) RefreshHistory();
    }

    private void FolderBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => CommitFields();

    private void FromPanel_Click(object sender, RoutedEventArgs e)
    {
        if (_activeFolder() is not { Length: > 0 } folder) return;
        BoxFor(sender).Text = folder;
        CommitFields();
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var box = BoxFor(sender);
        var dialog = new Microsoft.Win32.OpenFolderDialog { Multiselect = false };
        if (Directory.Exists(box.Text.Trim())) dialog.InitialDirectory = box.Text.Trim();

        if (dialog.ShowDialog(this) != true) return;
        box.Text = dialog.FolderName;
        CommitFields();
    }

    private TextBox BoxFor(object sender) =>
        (sender as FrameworkElement)?.Tag as string == "target" ? TargetBox : SourceBox;

    private void AddProfileButton_Click(object sender, RoutedEventArgs e) => BeginNaming(null);

    internal bool IsNaming => NamingPanel.Visibility == Visibility.Visible;

    /// <summary>Opens the name box, for a new profile (null) or to rename one.</summary>
    internal void BeginNaming(BackupProfile? renaming)
    {
        _renaming = renaming;
        NamingLabel.Text = Loc.Text(renaming is null ? "S_Backup_NameLabel" : "S_Backup_RenameLabel");
        NamingOkButton.Content = Loc.Text(renaming is null ? "S_Search_NameOk" : "S_Search_RenameOk");
        NameBox.Text = renaming?.Name ?? Loc.Text("S_Backup_NewProfileName");
        NamingPanel.Visibility = Visibility.Visible;
        NameBox.Focus();
        NameBox.SelectAll();
    }

    /// <summary>
    /// Makes the profile, or renames it. A new profile starts from the active panel's
    /// folder as its source, the likeliest answer, and no target.
    /// </summary>
    internal void CommitNaming()
    {
        string name = NameBox.Text.Trim();
        if (name.Length == 0) name = Loc.Text("S_Backup_NewProfileName");

        if (_renaming is { } target)
        {
            CommitFields();
            var current = _selected == target ? _selected : target;
            var renamed = _main.UpdateBackupProfile(current, current with { Name = name });
            if (_selected == target) _selected = renamed;
            EndNaming();
            Select(_selected);
            return;
        }

        var profile = _main.AddBackupProfile(name, _activeFolder() ?? string.Empty, string.Empty);
        EndNaming();
        Select(profile);
        TargetBox.Focus();
    }

    private void EndNaming()
    {
        _renaming = null;
        NamingPanel.Visibility = Visibility.Collapsed;
    }

    private void NamingOk_Click(object sender, RoutedEventArgs e) => CommitNaming();

    private void NamingCancel_Click(object sender, RoutedEventArgs e) => EndNaming();

    internal void DeleteProfile(BackupProfile profile)
    {
        if (_busy) return;

        bool wasSelected = profile == _selected;
        if (wasSelected) _selected = null;
        _main.RemoveBackupProfile(profile);
        if (wasSelected) Select(_main.BackupProfiles.FirstOrDefault());
        else BuildProfiles();
    }

    // ---------------------------------------------------------------- planning

    private async void StartButton_Click(object sender, RoutedEventArgs e) => await PlanAsync();

    /// <summary>
    /// Step one: read and compare, then ask for a comment. False when the folders are not
    /// usable or the user cancelled; the reason is on the status line.
    /// </summary>
    internal async Task<bool> PlanAsync()
    {
        if (_busy || _selected is null) return false;
        CommitFields();

        string source = SourceBox.Text.Trim(), target = TargetBox.Text.Trim();
        if (BackupEngine.Validate(source, target) is { } error)
        {
            SetStatus(Loc.Text(error), "ErrorBrush");
            return false;
        }

        _lastResult = null;
        OpenFolderButton.IsEnabled = OpenLogButton.IsEnabled = false;
        var run = BeginBusy(Loc.Text("S_Backup_Scanning"), determinate: false);

        try
        {
            var exclude = new Core.Backup.BackupExclusions(
                Core.Backup.BackupExclusions.Parse(_selected?.ExcludeExtensions),
                Core.Backup.BackupExclusions.Parse(_selected?.ExcludeFileNames),
                Core.Backup.BackupExclusions.Parse(_selected?.ExcludeFolderNames));

            _plan = await Task.Run(
                () => BackupEngine.Plan(source, target, DateTime.Now, run.Token, exclude), run.Token);
        }
        catch (OperationCanceledException)
        {
            EndBusy();
            SetStatus(Loc.Text("S_Backup_PlanCancelled"), null);
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            EndBusy();
            SetStatus(Loc.Format("S_Backup_Failed", ex.Message), "ErrorBrush");
            return false;
        }

        EndBusy();
        SetStatus(string.Empty, null);
        ShowChanges(_plan);

        PlanSummary.Text = Loc.Format("S_Backup_PlanSummary",
            _plan.FileCount.ToString("N0"), SizeFormatter.Format(_plan.TotalBytes), Path.GetFileName(_plan.Destination),
            _plan.Count(BackupChangeKind.Added), _plan.Count(BackupChangeKind.Deleted), _plan.Count(BackupChangeKind.Changed),
            _plan.Previous is null ? Loc.Text("S_Backup_FirstBackup") : Path.GetFileName(_plan.Previous));
        CommentBox.Text = string.Empty;
        CommentPanel.Visibility = Visibility.Visible;
        StartButton.IsEnabled = false;
        CommentBox.Focus();
        return true;
    }

    private void CancelPlan_Click(object sender, RoutedEventArgs e) => CancelPlan();

    /// <summary>Drops a plan waiting for its comment; nothing has been written.</summary>
    internal void CancelPlan()
    {
        if (_plan is null) return;

        _plan = null;
        CommentPanel.Visibility = Visibility.Collapsed;
        StartButton.IsEnabled = _selected is not null;
        ShowChanges(null);
        SetStatus(Loc.Text("S_Backup_PlanCancelled"), null);
    }

    // ---------------------------------------------------------------- copying

    private async void Confirm_Click(object sender, RoutedEventArgs e) => await ConfirmAsync();

    /// <summary>
    /// Step two: copy, write the log, show the result. <paramref name="comment"/> is the
    /// comment box's text unless given; an empty one is simply no comment.
    /// </summary>
    internal async Task<BackupResult?> ConfirmAsync(string? comment = null)
    {
        if (_plan is not { } plan || _busy) return null;

        comment ??= CommentBox.Text;
        CommentPanel.Visibility = Visibility.Collapsed;

        // The log's words, looked up here: the copy runs on a pool thread, and the
        // dictionaries live with the UI.
        var words = LogWords();
        var run = BeginBusy(Loc.Text("S_Backup_Copying0"), determinate: true);
        var progress = new Progress<BackupProgress>(p =>
        {
            Progress.Value = p.BytesTotal > 0 ? (double)p.BytesDone / p.BytesTotal
                : p.FilesTotal > 0 ? (double)p.FilesDone / p.FilesTotal : 1;
            StatusText.Text = Loc.Format("S_Backup_Copying",
                p.FilesDone.ToString("N0"), p.FilesTotal.ToString("N0"),
                SizeFormatter.Format(p.BytesDone), SizeFormatter.Format(p.BytesTotal), p.Current ?? string.Empty);
        });

        BackupResult result;
        try
        {
            result = await Task.Run(() => BackupEngine.Run(plan, comment, progress, run.Token,
                key => words.TryGetValue(key, out string? word) ? word : key));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            EndBusy();
            _plan = null;
            StartButton.IsEnabled = true;
            SetStatus(Loc.Format("S_Backup_Failed", ex.Message), "ErrorBrush");
            return null;
        }

        EndBusy();
        _plan = null;
        _lastResult = result;
        StartButton.IsEnabled = true;
        OpenFolderButton.IsEnabled = OpenLogButton.IsEnabled = true;

        double seconds = (result.FinishedLocal - result.StartedLocal).TotalSeconds;
        string summary = Loc.Format(result.Status switch
            {
                BackupStatus.Cancelled => "S_Backup_Cancelled",
                BackupStatus.CompletedWithErrors => "S_Backup_DoneErrors",
                _ => "S_Backup_Done",
            },
            Path.GetFileName(plan.Destination), result.FilesCopied.ToString("N0"), SizeFormatter.Format(result.BytesCopied),
            plan.Count(BackupChangeKind.Added), plan.Count(BackupChangeKind.Deleted), plan.Count(BackupChangeKind.Changed),
            result.Errors.Count, seconds.ToString("0.0"));
        SetStatus(summary, result.Status switch
        {
            BackupStatus.Completed => "SuccessBrush",
            BackupStatus.CompletedWithErrors => "WarningBrush",
            _ => "ErrorBrush",
        });

        ShowChanges(plan);
        RefreshHistory();
        return result;
    }

    private static readonly string[] LogKeys =
    [
        "Started", "Finished", "Status", "Source", "Destination", "Comment", "ComparedWith", "FirstBackup",
        "Copied", "CopiedValue", "Added", "Deleted", "Changed", "Errors", "Excluded", "Skipped",
        "StatusCompleted", "StatusCompletedWithErrors", "StatusCancelled",
    ];

    private static Dictionary<string, string> LogWords() =>
        LogKeys.ToDictionary(key => key, key => Loc.Text("S_BackupLog_" + key));

    private void CancelRun_Click(object sender, RoutedEventArgs e) => _run?.Cancel();

    private CancellationTokenSource BeginBusy(string status, bool determinate)
    {
        _busy = true;
        _run = new CancellationTokenSource();
        StartButton.IsEnabled = false;
        FolderFields.IsEnabled = false;
        ProfileList.IsEnabled = false;
        AddProfileButton.IsEnabled = false;
        CancelRunButton.Visibility = Visibility.Visible;
        Progress.Visibility = Visibility.Visible;
        Progress.IsIndeterminate = !determinate;
        Progress.Value = 0;
        SetStatus(status, null);
        return _run;
    }

    private void EndBusy()
    {
        _busy = false;
        StartButton.IsEnabled = _selected is not null;
        FolderFields.IsEnabled = _selected is not null;
        ProfileList.IsEnabled = true;
        AddProfileButton.IsEnabled = true;
        CancelRunButton.Visibility = Visibility.Collapsed;
        Progress.Visibility = Visibility.Collapsed;
        Progress.IsIndeterminate = false;
    }

    private void SetStatus(string text, string? brushKey)
    {
        StatusText.Text = text;
        if (brushKey is null) StatusText.ClearValue(TextBlock.ForegroundProperty);
        else StatusText.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
    }

    // ---------------------------------------------------------------- lists

    /// <summary>The changes of a plan (before or after copying); null clears the list.</summary>
    private void ShowChanges(BackupPlan? plan)
    {
        if (plan is null)
        {
            ChangeList.ItemsSource = null;
            ChangesHeader.Text = Loc.Text("S_Backup_ChangesIdle");
            NoChangesText.Text = string.Empty;
            return;
        }

        ChangesHeader.Text = plan.Previous is null
            ? Loc.Text("S_Backup_ChangesFirst")
            : Loc.Format("S_Backup_ChangesSince", Path.GetFileName(plan.Previous),
                plan.Count(BackupChangeKind.Added), plan.Count(BackupChangeKind.Deleted), plan.Count(BackupChangeKind.Changed));

        // A first backup "adds" everything; listing every file of it says nothing new.
        // Grouped as the log is -- added, deleted, changed -- each in path order.
        var rows = plan.Previous is null ? [] : plan.Changes.OrderBy(c => c.Kind).Select(ToRow).ToList();
        ChangeList.ItemsSource = rows;
        NoChangesText.Text = plan.Previous is null ? Loc.Format("S_Backup_FirstBackupNote", plan.FileCount.ToString("N0"))
            : rows.Count == 0 ? Loc.Text("S_Backup_NoChanges") : string.Empty;
    }

    private ChangeRow ToRow(BackupChange change)
    {
        string kind = change.Kind switch
        {
            BackupChangeKind.Added => "S_Backup_Kind_Added",
            BackupChangeKind.Deleted => "S_Backup_Kind_Deleted",
            _ => "S_Backup_Kind_Changed",
        };
        var brush = (Brush)FindResource(change.Kind switch
        {
            BackupChangeKind.Added => "SuccessBrush",
            BackupChangeKind.Deleted => "ErrorBrush",
            _ => "WarningBrush",
        });

        string detail = change switch
        {
            { IsDirectory: true } => Loc.Text("S_Backup_FolderItem"),
            { Kind: BackupChangeKind.Changed, Before: { } before, After: { } after } =>
                $"{SizeFormatter.Format(before.Size)} → {SizeFormatter.Format(after.Size)}  ·  " +
                $"{before.ModifiedUtc.ToLocalTime():yyyy-MM-dd HH:mm} → {after.ModifiedUtc.ToLocalTime():yyyy-MM-dd HH:mm}",
            { After: { } now } => SizeFormatter.Format(now.Size) + "  ·  " + now.ModifiedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),
            { Before: { } was } => SizeFormatter.Format(was.Size) + "  ·  " + was.ModifiedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),
            _ => string.Empty,
        };

        string path = change.IsDirectory ? change.RelativePath + "\\" : change.RelativePath;
        return new ChangeRow(change.Kind, Loc.Text(kind), brush, path, detail);
    }

    /// <summary>The backups already under the selected profile's target, newest first.</summary>
    internal void RefreshHistory()
    {
        string? target = _selected?.Target;
        var rows = BackupEngine.History(target).Select(record => new HistoryRow(
            record,
            Path.GetFileName(record.Folder),
            record.StartedLocal == default ? string.Empty : record.StartedLocal.ToString("yyyy-MM-dd HH:mm"),
            $"+{record.Added}  −{record.Deleted}  ~{record.Changed}",
            Loc.Text("S_Backup_Status_" + record.Status),
            record.Comment)).ToList();

        HistoryList.ItemsSource = rows;
        NoHistoryText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void HistoryList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (HistoryList.SelectedItem is HistoryRow row) _openFolder(row.Record.Folder);
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_lastResult is { } result) _openFolder(result.Plan.Destination);
    }

    private void OpenLog_Click(object sender, RoutedEventArgs e)
    {
        if (_lastResult is { } result && File.Exists(result.LogFile)) _ = ShellActions.OpenAsync(result.LogFile);
    }

    // ---------------------------------------------------------------- keys

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (IsNaming && Keyboard.FocusedElement == NameBox)
        {
            if (key == Key.Enter) CommitNaming();
            else if (key == Key.Escape) EndNaming();
            else return;

            e.Handled = true;
            return;
        }

        // The comment step: Enter backs up (with or without a comment), Esc drops the plan.
        if (CommentPanel.Visibility == Visibility.Visible)
        {
            if (key == Key.Enter && Keyboard.FocusedElement == CommentBox) _ = ConfirmAsync();
            else if (key == Key.Escape) CancelPlan();
            else return;

            e.Handled = true;
            return;
        }

        if (key == Key.Escape && !_busy)
        {
            Close();
            e.Handled = true;
        }
    }
}
