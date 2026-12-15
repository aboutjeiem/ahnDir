using System;
using System.Linq;
using System.Collections.Generic;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Explorer.App.Operations;
using Explorer.App.Settings;
using Explorer.App.ViewModels;
using Explorer.App.Views;
using Explorer.Shell;

namespace Explorer.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private readonly string[] _rawArgs;
    private readonly string[] _startupPaths;
    private IntPtr _hwnd;

    /// <summary>Switches that consume the argument after them.</summary>
    private static readonly HashSet<string> ValueSwitches =
        new(StringComparer.OrdinalIgnoreCase) { "--theme", "--selftest", "--quicklook", "--groupby", "--settings", "--search", "--backup", "--batch-rename", "--zoom", "--view" };

    /// <summary>
    /// The positional folder arguments, with switches and their values removed.
    /// </summary>
    /// <remarks>
    /// Switches must not reach the panel loader. It treats any non-empty list as "the
    /// command line picked the folders" and skips restoring the saved session, so running
    /// with just <c>--theme light</c> threw away the user's tabs and layout and opened
    /// Home instead.
    /// </remarks>
    private static string[] ExtractPaths(string[] args)
    {
        var paths = new List<string>(args.Length);

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];

            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                paths.Add(arg);
                continue;
            }

            if (ValueSwitches.Contains(arg) && i + 1 < args.Length) i++;
        }

        return paths.ToArray();
    }

    /// <summary>One view per slot, kept across layout rebuilds so tabs keep their state.</summary>
    private readonly Dictionary<PanelSlotViewModel, PanelSlotView> _slotViews = new();

    public MainWindow() : this(Array.Empty<string>())
    {
    }

    public MainWindow(string[] startupPaths)
    {
        _rawArgs = startupPaths;
        _startupPaths = ExtractPaths(startupPaths);
        InitializeComponent();
        SetUpToasts();
        SyncProfile();

        // The self-test runs on default settings and never writes, so it is deterministic
        // and cannot clobber the user's bookmarks or saved tabs.
        bool selfTest = false;
#if DEBUG
        selfTest = Diagnostics.SelfTest.ShouldRun(startupPaths, out _);
#endif
        if (selfTest) SettingsStore.ReadOnly = true;

        // English is pinned for the self-test rather than left on System: half its
        // assertions are about words the app says, and on a Korean Windows the defaults
        // would otherwise be Korean and the run would depend on the machine it is on.
        var settings = selfTest
            ? new AppSettings { Language = AppLanguage.English }
            : SettingsStore.Load();

        // Before anything reads a string: the window's own text comes from the strings
        // dictionary, and the self-test runs on defaults rather than the user's choice.
        Loc.Apply(settings.Language);

        // The group headers are worded in Core, which has no resources of its own.
        Core.Sorting.EntryGrouping.Localizer = Loc.Find;

        // Lets a panel grouped by type label its headers with the shell's own description,
        // the same words the Type column shows. Core cannot reach the shell itself, and
        // this only ever reads the cache the background warm-up fills, so a sort never
        // blocks on it.
        Core.Sorting.EntryGrouping.TypeNameResolver = entry =>
            Imaging.ShellImageService.Instance.TryGetTypeName(entry);

        _viewModel = new MainViewModel(App.IsDark, settings);
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _viewModel.LayoutChanged += OnLayoutChanged;
        _viewModel.QuickLookToggled += ToggleQuickLook;
        _viewModel.BatchRenameRequested += (panel, items) => OpenBatchRename(panel, items);
        DataContext = _viewModel;

        // The session is written in OnClosing, which a crash never reaches. This hands
        // the crash log a way to save the tabs on the way out.
        Diagnostics.CrashLog.Rescue = () => _viewModel.SaveSession();

        // Before the window is shown, so it opens in place rather than appearing centred
        // and then jumping. The self-test uses throwaway settings, so it is unaffected.
        RestoreWindowPlacement();

        BuildLayout();

        Loaded += OnLoaded;
        PreviewKeyDown += OnPreviewKeyDown;

        // A file sent to the bin reaches the bin's change registration (measured), but one
        // taken out of $Recycle.Bin by anything other than the shell reaches it with
        // nothing, and a restore in File Explorer was not measured. Coming back to this
        // window is when the count is next looked at, so read it then too: under a
        // millisecond on a warm bin, on a worker, and coalesced with the events.
        Activated += (_, _) => _viewModel.RequestRecycleBinRefresh();
    }

    /// <summary>
    /// The HWND exists from here on, which is the earliest point the DWM attributes can
    /// be set. Doing it before the first frame avoids a visible flash of the wrong
    /// background colour.
    /// </summary>
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        _hwnd = new WindowInteropHelper(this).Handle;

        // The shell parents its progress, conflict and elevation dialogs to this handle,
        // so they behave as part of our window instead of floating free.
        _viewModel.OwnerWindow = _hwnd;

        // One hook serves two event sources: clipboard change notifications, and the
        // owner-drawn submenus of the native shell context menu ("Send to", "New"),
        // which only populate when their WM_INITMENUPOPUP reaches the handler.
        HwndSource.FromHwnd(_hwnd)?.AddHook(WndProc);

        if (ClipboardWatcher.TryAttach(_hwnd))
            ClipboardState.Refresh();

        // The shell's drive events, beside WM_DEVICECHANGE: a mounted ISO's disc becoming
        // ready raises no device message, and the sidebar would keep a drive with no label.
        _driveNotifications = DriveNotifications.Register(_hwnd, WmDriveNotify);
        WatchRecycleBin(_viewModel.ShowRecycleBin);

        ApplyWindowChrome();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        CaptureWindowPlacement();
        _viewModel.SaveSession();
        base.OnClosing(e);

        if (!e.Cancel && _quickLook is not null)
        {
            // Unload while this thread can still pump: the handler's window is a child of
            // the preview window and needs the UI thread to take itself down.
            CloseQuickLook();
        }
    }

    // ---------------------------------------------------------------- quick look

    private QuickLookWindow? _quickLook;
    private FilePanelViewModel? _quickLookPanel;
    private DispatcherTimer? _quickLookFollow;
    private Rect? _quickLookBounds;

    private bool IsQuickLookOpen => _quickLook is { IsVisible: true };

    /// <summary>
    /// Space in a panel. Opens the preview on that panel's selection; Space again in the
    /// same panel closes it, and Space in another panel moves the preview over there.
    /// </summary>
    private void ToggleQuickLook(FilePanelViewModel panel)
    {
        if (IsQuickLookOpen && ReferenceEquals(panel, _quickLookPanel))
        {
            CloseQuickLook();
            return;
        }

        if (_quickLook is null)
        {
            var window = new QuickLookWindow
            {
                Owner = this,
                AutoPlay = () => _viewModel.QuickLookAutoplay,
                PreferExcelHandler = () => _viewModel.QuickLookExcelPreview,
            };
            window.Dismissed += () =>
            {
                CloseQuickLook();
                Activate();
                FocusActivePanel();
            };
            window.Closing += (_, _) => CaptureQuickLookBounds(window);
            window.Closed += (_, _) =>
            {
                if (ReferenceEquals(_quickLook, window))
                {
                    _quickLook = null;
                    FollowPanel(null);
                }
            };

            // The extract button unpacks into the folder the archive is in, so it is the
            // panel showing that folder that runs it -- and refreshes to show the result.
            window.ExtractRequested += (entry, target) =>
                _ = (_quickLookPanel ?? _viewModel.ActivePanel).ExtractArchiveAsync(entry, target);

            if (_quickLookBounds is { } saved)
            {
                window.Left = saved.Left;
                window.Top = saved.Top;
                window.Width = saved.Width;
                window.Height = saved.Height;
            }
            else
            {
                // First time: centred over this window.
                window.Left = Left + Math.Max(0, (ActualWidth - window.Width) / 2);
                window.Top = Top + Math.Max(0, (ActualHeight - window.Height) / 2);
            }

            _quickLook = window;
        }

        FollowPanel(panel);
        if (!_quickLook.IsVisible) _quickLook.Show();
        _quickLook.ShowEntry(panel.SelectedEntry);
    }

    private void CloseQuickLook()
    {
        FollowPanel(null);
        var window = _quickLook;
        if (window is null) return;

        CaptureQuickLookBounds(window);
        _quickLook = null;

        // Destroy the HWND for real instead of Hide()-ing it: a hidden owned window stays
        // attached to MainWindow in DWM and lingers in the Windows taskbar hover preview.
        window.Close();
    }

    private void CaptureQuickLookBounds(QuickLookWindow window)
    {
        Rect bounds = window.WindowState == WindowState.Normal
            ? new Rect(
                window.Left,
                window.Top,
                window.ActualWidth > 0 ? window.ActualWidth : window.Width,
                window.ActualHeight > 0 ? window.ActualHeight : window.Height)
            : window.RestoreBounds;

        if (bounds.IsEmpty || double.IsNaN(bounds.Left) || double.IsNaN(bounds.Top)
            || bounds.Width <= 0 || bounds.Height <= 0)
            return;

        _quickLookBounds = bounds;
    }

    /// <summary>
    /// While the preview is open it tracks the selection of the panel it was opened from,
    /// so the arrow keys page through files. Updates are held back a moment, so holding an
    /// arrow key down does not start loading a spreadsheet for every row it passes.
    /// </summary>
    private void FollowPanel(FilePanelViewModel? panel)
    {
        if (_quickLookPanel is not null) _quickLookPanel.PropertyChanged -= OnQuickLookPanelChanged;
        _quickLookPanel = panel;
        if (panel is not null) panel.PropertyChanged += OnQuickLookPanelChanged;

        if (_quickLookFollow is null)
        {
            _quickLookFollow = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            _quickLookFollow.Tick += (_, _) =>
            {
                _quickLookFollow.Stop();
                if (IsQuickLookOpen && _quickLookPanel is not null)
                    _quickLook!.ShowEntry(_quickLookPanel.SelectedEntry);
            };
        }

        _quickLookFollow.Stop();
    }

    private void OnQuickLookPanelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(FilePanelViewModel.SelectedEntry) || !IsQuickLookOpen) return;

        _quickLookFollow!.Stop();
        _quickLookFollow.Start();
    }

    // ---------------------------------------------------------------- window placement

    /// <summary>
    /// Records where the window is, so the next launch opens in the same place.
    /// </summary>
    /// <remarks>
    /// <see cref="Window.RestoreBounds"/> is used whenever the window is not in its normal
    /// state. While maximized, Left, Top, Width and Height describe the maximized frame,
    /// so saving those would lose the size the user actually chose and un-maximizing after
    /// a restart would snap to the whole screen.
    /// </remarks>
    private void CaptureWindowPlacement()
    {
        Rect bounds = WindowState == WindowState.Normal
            ? new Rect(Left, Top, Width, Height)
            : RestoreBounds;

        // RestoreBounds is empty until the window has been shown, and Left/Top are NaN
        // before the first layout pass.
        if (bounds.IsEmpty || double.IsNaN(bounds.Width) || double.IsNaN(bounds.Left)) return;
        if (bounds.Width <= 0 || bounds.Height <= 0) return;

        _viewModel.WindowPlacement = new WindowPlacement
        {
            Left = bounds.Left,
            Top = bounds.Top,
            Width = bounds.Width,
            Height = bounds.Height,
            Maximized = WindowState == WindowState.Maximized,
        };
    }

    /// <summary>
    /// Puts the window back where it was, unless that is no longer a sensible place.
    /// </summary>
    /// <remarks>
    /// The saved rectangle is checked against the virtual screen first. A monitor that has
    /// been unplugged, or a laptop undocked since the last run, would otherwise restore
    /// the window onto coordinates that no longer exist, leaving it invisible with no way
    /// to drag it back. Enough of it has to land on a real display to be grabbed.
    /// </remarks>
    private void RestoreWindowPlacement()
    {
        if (_viewModel.WindowPlacement is not { } saved) return;
        if (saved.Width <= 0 || saved.Height <= 0) return;
        if (!IsReachable(saved)) return;

        WindowStartupLocation = WindowStartupLocation.Manual;

        Left = saved.Left;
        Top = saved.Top;
        Width = Math.Max(MinWidth, saved.Width);
        Height = Math.Max(MinHeight, saved.Height);

        if (saved.Maximized) WindowState = WindowState.Maximized;
    }

    private static bool IsReachable(WindowPlacement placement)
    {
        var desktop = new Rect(
            SystemParameters.VirtualScreenLeft,
            SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth,
            SystemParameters.VirtualScreenHeight);

        var window = new Rect(placement.Left, placement.Top, placement.Width, placement.Height);
        window.Intersect(desktop);

        // Roughly a grabbable piece of title bar.
        return window is { Width: >= 160, Height: >= 60 };
    }

    protected override void OnClosed(EventArgs e)
    {
        Diagnostics.CrashLog.Rescue = null;
        ClipboardWatcher.Detach(_hwnd);
        DriveNotifications.Unregister(_driveNotifications);
        WatchRecycleBin(false);
        Search.FileIndexService.SharedIfCreated?.Dispose();
        base.OnClosed(e);
    }

    /// <summary>The message the shell posts on a drive event (WM_APP + 0x51).</summary>
    private const int WmDriveNotify = 0x8051;

    /// <summary>The shell drive registration, 0 when the shell refused it.</summary>
    private uint _driveNotifications;

    /// <summary>Whether the shell accepted the drive registration (for the self-test).</summary>
    internal bool HasDriveNotifications => _driveNotifications != 0;

    /// <summary>The message the shell posts when the Recycle Bin changes (WM_APP + 0x52).</summary>
    private const int WmRecycleBinNotify = 0x8052;

    /// <summary>The shell registration on the Recycle Bin, 0 while the entry is hidden or the shell refused.</summary>
    private uint _recycleBinNotifications;

    /// <summary>Whether the window is listening to the Recycle Bin (for the self-test).</summary>
    internal bool IsWatchingRecycleBin => _recycleBinNotifications != 0;

    /// <summary>
    /// Listens to the Recycle Bin while the sidebar shows it, and not otherwise: a hidden
    /// entry costs nothing, not even a read when something is deleted.
    /// </summary>
    private void WatchRecycleBin(bool watch)
    {
        if (watch == (_recycleBinNotifications != 0)) return;

        if (watch)
        {
            if (_hwnd != IntPtr.Zero) _recycleBinNotifications = RecycleBin.Register(_hwnd, WmRecycleBinNotify);
        }
        else
        {
            RecycleBin.Unregister(_recycleBinNotifications);
            _recycleBinNotifications = 0;
        }
    }

    private const int WmDeviceChange = 0x0219;
    private const int DbtDeviceArrival = 0x8000;
    private const int DbtDeviceRemoveComplete = 0x8004;
    private const int DbtDevNodesChanged = 0x0007;

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == ClipboardWatcher.WmClipboardUpdate)
        {
            ClipboardState.Refresh();
            return IntPtr.Zero;
        }

        if (msg == WmDriveNotify)
        {
            // lParam is the SHCNE_ event; which drive does not matter, the list is read again.
            Diagnostics.DeviceLog.Line($"shell drive event 0x{lParam.ToInt64():X}");
            _viewModel.RequestDriveRefresh();
            return IntPtr.Zero;
        }

        if (msg == WmRecycleBinNotify)
        {
            // One message per item: emptying a full bin sends thousands. Coalesced there.
            Diagnostics.DeviceLog.Line($"recycle bin event 0x{lParam.ToInt64():X}");
            _viewModel.RequestRecycleBinRefresh();
            return IntPtr.Zero;
        }

        if (msg == WmDeviceChange)
        {
            int code = wParam.ToInt32();
            Diagnostics.DeviceLog.Message(code, lParam);

            // Asked for, not done here: one hub or one mounted image sends a burst of
            // these, and the view model coalesces them into a single reload.
            if (code is DbtDeviceArrival or DbtDeviceRemoveComplete or DbtDevNodesChanged)
                _viewModel.RequestDriveRefresh();

            return IntPtr.Zero;
        }

        if (ShellContextMenu.TryHandleMenuMessage(msg, wParam, lParam, out IntPtr result))
        {
            handled = true;
            return result;
        }

        return IntPtr.Zero;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        await _viewModel.InitializeAsync(_startupPaths);

        // Start with the keyboard in the active panel so arrow keys work immediately.
        FocusActivePanel();

#if DEBUG
        if (Diagnostics.SelfTest.ShouldRun(_rawArgs, out string sandbox))
        {
            await Diagnostics.SelfTest.RunAsync(_viewModel, sandbox);
            Close();
            return;
        }

        // --quicklook <file>: open straight into the preview of one file, for screenshots.
        int quickLookArg = Array.FindIndex(_rawArgs, a => string.Equals(a, "--quicklook", StringComparison.OrdinalIgnoreCase));
        if (quickLookArg >= 0 && quickLookArg + 1 < _rawArgs.Length)
        {
            string file = _rawArgs[quickLookArg + 1];
            var panel = _viewModel.ActivePanel;
            await panel.NavigateAsync(System.IO.Path.GetDirectoryName(file)!, recordHistory: false);
            panel.SelectedEntry = panel.Entries.FirstOrDefault(entry =>
                string.Equals(entry.Name, System.IO.Path.GetFileName(file), StringComparison.OrdinalIgnoreCase));
            ToggleQuickLook(panel);

            // --zoom <factor> with it: a picture zoomed about its centre, for a screenshot.
            int zoomArg = Array.FindIndex(_rawArgs, a => string.Equals(a, "--zoom", StringComparison.OrdinalIgnoreCase));
            if (zoomArg >= 0 && zoomArg + 1 < _rawArgs.Length && _quickLook is { } preview
                && double.TryParse(_rawArgs[zoomArg + 1], System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out double factor))
            {
                await System.Threading.Tasks.Task.Delay(1500);
                preview.ZoomAt(factor, new Point(preview.ImageHost.ActualWidth / 2, preview.ImageHost.ActualHeight / 2));
            }
        }

        // --groupby <key>: group the active panel on startup. Both of these exist for the
        // same reason --quicklook does: they put the window into a state that otherwise
        // needs a click, and screenshots are taken without sending input to this PC.
        int groupArg = Array.FindIndex(_rawArgs, a => string.Equals(a, "--groupby", StringComparison.OrdinalIgnoreCase));
        if (groupArg >= 0 && groupArg + 1 < _rawArgs.Length
            && Enum.TryParse(_rawArgs[groupArg + 1], ignoreCase: true, out Core.Sorting.GroupKey groupKey))
        {
            _viewModel.ActivePanel.Group = groupKey;
        }

        // --view <mode>: one of the six views on the active panel, for a screenshot
        // (Details, List, SmallIcons, MediumIcons, LargeIcons, ExtraLargeIcons).
        int viewArg = Array.FindIndex(_rawArgs, a => string.Equals(a, "--view", StringComparison.OrdinalIgnoreCase));
        if (viewArg >= 0 && viewArg + 1 < _rawArgs.Length
            && Enum.TryParse(_rawArgs[viewArg + 1], ignoreCase: true, out Settings.PanelViewMode viewMode))
        {
            _viewModel.ActivePanel.ViewMode = viewMode;
        }

        // --settings <page>: open the settings window on startup, at that page by index.
        int settingsArg = Array.FindIndex(_rawArgs, a => string.Equals(a, "--settings", StringComparison.OrdinalIgnoreCase));
        if (settingsArg >= 0)
        {
            SettingsButton_Click(this, new RoutedEventArgs());

            string page = settingsArg + 1 < _rawArgs.Length ? _rawArgs[settingsArg + 1] : "0";
            if (_settingsWindow is { } opened && int.TryParse(page, out int index)
                && index >= 0 && index < opened.Categories.Items.Count)
            {
                opened.Categories.SelectedIndex = index;
            }
        }

        // --search <text>: open the search window with that query. "pin >> pin >> query"
        // pins all but the last part, for a screenshot of the pins.
        int searchArg = Array.FindIndex(_rawArgs, a => string.Equals(a, "--search", StringComparison.OrdinalIgnoreCase));
        if (searchArg >= 0 && searchArg + 1 < _rawArgs.Length)
        {
            string[] parts = _rawArgs[searchArg + 1].Split(">>", StringSplitOptions.TrimEntries);
            var search = OpenSearchWindow();
            search.ViewModel.Load(parts[..^1], parts[^1]);
        }

        // --batch-rename "find=>replace": the batch rename window on the active folder's
        // files, as a regular expression, for a screenshot.
        int renameArg = Array.FindIndex(_rawArgs, a => string.Equals(a, "--batch-rename", StringComparison.OrdinalIgnoreCase));
        if (renameArg >= 0 && renameArg + 1 < _rawArgs.Length)
        {
            var panel = _viewModel.ActivePanel;
            await System.Threading.Tasks.Task.Delay(500);
            var files = panel.Entries.Where(e => !e.IsDirectory).Take(200).ToList();
            string[] parts = _rawArgs[renameArg + 1].Split("=>");
            var window = OpenBatchRename(panel, files, modal: false);
            window.RegexCheck.IsChecked = true;
            window.FindBox.Text = parts[0];
            window.ReplaceBox.Text = parts.Length > 1 ? parts[1] : string.Empty;
        }

        // --toast-demo: one toast in each state, for a screenshot; nothing is copied.
        if (Array.Exists(_rawArgs, a => string.Equals(a, "--toast-demo", StringComparison.OrdinalIgnoreCase)))
        {
            OperationToasts.SuccessLinger = OperationToasts.ProblemLinger = TimeSpan.FromMinutes(5);
            var toasts = OperationToasts.Instance;

            var (_, failed) = toasts.Begin(new Shell.Interop.FileOperationRequest
            {
                Kind = Shell.Interop.FileOperationKind.Move, Sources = [@"D:\work\locked.dwg"], DestinationFolder = @"E:\archive",
            });
            toasts.Finish(failed, Shell.Interop.FileOperationResult.Fail(5, "Access denied."));

            var (_, done) = toasts.Begin(new Shell.Interop.FileOperationRequest
            {
                Kind = Shell.Interop.FileOperationKind.Delete, Sources = [@"D:\work\old-1.txt", @"D:\work\old-2.txt", @"D:\work\old-3.txt"],
            });
            done?.Report(new Shell.Interop.FileOperationProgress(1, 3, null, true));
            toasts.Finish(done, Shell.Interop.FileOperationResult.Ok(false));

            var (_, running) = toasts.Begin(new Shell.Interop.FileOperationRequest
            {
                Kind = Shell.Interop.FileOperationKind.Copy,
                Sources = [@"D:\Projects\현장 사진", @"D:\Projects\도면"],
                DestinationFolder = @"E:\Backup\Projects",
            });
            running?.Report(new Shell.Interop.FileOperationProgress(0.42, 318, "현장 0142.jpg", false));
        }

        // --backup <profile index>: open the backup window on that profile and run the
        // scan, which stops at the comment prompt.
        int backupArg = Array.FindIndex(_rawArgs, a => string.Equals(a, "--backup", StringComparison.OrdinalIgnoreCase));
        if (backupArg >= 0)
        {
            var backup = OpenBackupWindow();
            if (backupArg + 1 < _rawArgs.Length && int.TryParse(_rawArgs[backupArg + 1], out int profile)
                && profile >= 0 && profile < _viewModel.BackupProfiles.Count)
            {
                backup.Select(_viewModel.BackupProfiles[profile]);
                _ = backup.PlanAsync();
            }
        }

        // Let the image workers drain, then record what the pipeline actually produced.
        // A missing icon leaves the placeholder glyph in place and looks fine, so without
        // these counters a silent interop failure would go unnoticed.
        await System.Threading.Tasks.Task.Delay(2500);
        System.Diagnostics.Trace.WriteLine(
            "# shell images: " + Imaging.ShellImageService.Instance.DescribeState());

        System.Diagnostics.Trace.WriteLine("# palette: " + App.DescribeResources());

#endif
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.ShowRecycleBin))
        {
            WatchRecycleBin(_viewModel.ShowRecycleBin);
            return;
        }

        if (e.PropertyName != nameof(MainViewModel.IsDarkMode)) return;

        App.ApplyPalette(_viewModel.IsDarkMode);
        ApplyWindowChrome();
    }

    private void ApplyWindowChrome()
    {
        if (_hwnd == IntPtr.Zero) return;

        WindowBackdrop.TrySetDarkTitleBar(_hwnd, _viewModel.IsDarkMode);
        WindowBackdrop.TryResetBorderColor(_hwnd);

        // Solid themed background. A Mica backdrop was implemented and measured here and
        // is gone again: every DWM call reported success and the attribute read back as
        // Mica, but nothing reached the screen, while the transparent composition target
        // it needs cost 0.31-0.39% of a core at idle against 0.00% without it. The user
        // asked for light and dark only, so the window is simply opaque. Recoverable from
        // history if it is ever wanted: see the commit that added TryEnableMica.
        Background = (Brush)FindResource("AppFallbackBackgroundBrush");
    }


    // ---------------------------------------------------------------- layout

    private void OnLayoutChanged()
    {
        BuildLayout();
        FocusActivePanel();
    }

    /// <summary>
    /// Arranges one <see cref="PanelSlotView"/> per slot in <c>SlotHost</c>, with splitters.
    /// </summary>
    /// <remarks>
    /// Views are cached per slot, so switching from four panels to two and back to three
    /// keeps the surviving panels' tabs, scroll positions and selections intact.
    /// </remarks>
    private void BuildLayout()
    {
        var slots = _viewModel.Slots;

        foreach (var stale in new List<PanelSlotViewModel>(_slotViews.Keys))
        {
            if (!slots.Contains(stale)) _slotViews.Remove(stale);
        }

        var views = new List<PanelSlotView>(slots.Count);
        foreach (var slot in slots)
        {
            if (!_slotViews.TryGetValue(slot, out var view))
            {
                view = new PanelSlotView { DataContext = slot };
                _slotViews[slot] = view;
            }

            views.Add(view);
        }

        SlotHost.Children.Clear();
        SlotHost.ColumnDefinitions.Clear();
        SlotHost.RowDefinitions.Clear();

        switch (_viewModel.Layout)
        {
            case PanelLayout.Single:
                Place(views[0], 0, 0);
                break;

            case PanelLayout.Rows2:
                for (int i = 0; i < views.Count; i++)
                {
                    if (i > 0) AddRowSplitter(SlotHost.RowDefinitions.Count, columnSpan: 1);
                    SlotHost.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star), MinHeight = 160 });
                    Place(views[i], row: SlotHost.RowDefinitions.Count - 1, column: 0);
                }
                break;

            case PanelLayout.Grid4:
                SlotHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 240 });
                SlotHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
                SlotHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 240 });
                SlotHost.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star), MinHeight = 160 });
                SlotHost.RowDefinitions.Add(new RowDefinition { Height = new GridLength(6) });
                SlotHost.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star), MinHeight = 160 });

                Place(views[0], 0, 0);
                Place(views[1], 0, 2);
                Place(views[2], 2, 0);
                Place(views[3], 2, 2);

                AddColumnSplitter(1, rowSpan: 3);
                AddRowSplitter(1, columnSpan: 3);
                break;

            case PanelLayout.MainLeft3:
            case PanelLayout.MainRight3:
            {
                // Slot 0 is the full-height panel; slots 1 and 2 share the other column,
                // with a splitter of their own so it resizes only that column.
                bool mainLeft = _viewModel.Layout == PanelLayout.MainLeft3;
                int mainCol = mainLeft ? 0 : 2;
                int stackCol = mainLeft ? 2 : 0;

                SlotHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 240 });
                SlotHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
                SlotHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 240 });
                SlotHost.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star), MinHeight = 160 });
                SlotHost.RowDefinitions.Add(new RowDefinition { Height = new GridLength(6) });
                SlotHost.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star), MinHeight = 160 });

                Place(views[0], 0, mainCol);
                Grid.SetRowSpan(views[0], 3);
                Place(views[1], 0, stackCol);
                Place(views[2], 2, stackCol);

                AddColumnSplitter(1, rowSpan: 3);
                AddRowSplitter(1, columnSpan: 1, column: stackCol);
                break;
            }

            default: // Columns2, Columns3
                for (int i = 0; i < views.Count; i++)
                {
                    if (i > 0) AddColumnSplitter(SlotHost.ColumnDefinitions.Count, rowSpan: 1);
                    SlotHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 240 });
                    Place(views[i], row: 0, column: SlotHost.ColumnDefinitions.Count - 1);
                }
                break;
        }
    }

    private void Place(UIElement element, int row, int column)
    {
        Grid.SetRow(element, row);
        Grid.SetColumn(element, column);
        // Views are cached across layouts, so clear any span an earlier layout gave them.
        Grid.SetRowSpan(element, 1);
        Grid.SetColumnSpan(element, 1);
        SlotHost.Children.Add(element);
    }

    private void AddColumnSplitter(int column, int rowSpan)
    {
        if (column >= SlotHost.ColumnDefinitions.Count)
            SlotHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });

        var splitter = new GridSplitter
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Background = Brushes.Transparent,
            ShowsPreview = false,
            ResizeDirection = GridResizeDirection.Columns,
            ResizeBehavior = GridResizeBehavior.PreviousAndNext,
        };
        Grid.SetColumn(splitter, column);
        Grid.SetRowSpan(splitter, Math.Max(1, rowSpan));
        SlotHost.Children.Add(splitter);
    }

    private void AddRowSplitter(int row, int columnSpan, int column = 0)
    {
        if (row >= SlotHost.RowDefinitions.Count)
            SlotHost.RowDefinitions.Add(new RowDefinition { Height = new GridLength(6) });

        var splitter = new GridSplitter
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Background = Brushes.Transparent,
            ShowsPreview = false,
            ResizeDirection = GridResizeDirection.Rows,
            ResizeBehavior = GridResizeBehavior.PreviousAndNext,
        };
        Grid.SetRow(splitter, row);
        Grid.SetColumn(splitter, column);
        Grid.SetColumnSpan(splitter, Math.Max(1, columnSpan));
        SlotHost.Children.Add(splitter);
    }

    private void FocusActivePanel()
    {
        if (_slotViews.TryGetValue(_viewModel.ActiveSlot, out var view))
            view.FocusActiveTab();
    }

    // ---------------------------------------------------------------- menus

    private void LayoutButton_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();
        foreach (var (layout, key) in MainViewModel.LayoutChoices)
        {
            var item = new MenuItem
            {
                Header = Loc.Text(key),
                Icon = LayoutGlyph.Create(layout),
                IsCheckable = true,
                IsChecked = _viewModel.Layout == layout,
            };
            item.Click += (_, _) => _viewModel.SetLayout(layout);
            menu.Items.Add(item);
        }

        OpenBelow(menu, (FrameworkElement)sender);
    }

    /// <summary>
    /// Opens the settings window, or brings the open one forward.
    /// </summary>
    /// <remarks>
    /// Modeless and owned by this window: everything it changes takes effect as it is
    /// clicked, so there is nothing to hold the user in a dialog for, and leaving it open
    /// beside the panels is how you see what a view setting actually did.
    /// </remarks>
    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsWindow is { IsLoaded: true } open)
        {
            open.Activate();
            return;
        }

        _settingsWindow = new SettingsWindow(_viewModel) { Owner = this };
        _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow.Show();
    }

    private SettingsWindow? _settingsWindow;
    private OperationHistoryWindow? _historyWindow;

    // ---------------------------------------------------------------- profiles

    /// <summary>The title and the name beside the profile button, for the profile this window runs.</summary>
    internal void SyncProfile()
    {
        string id = ProfileStore.Current;
        Title = ProfileWindows.TitleFor(id);

        bool other = id != ProfileStore.DefaultId;
        ProfileNameText.Text = other ? ProfileStore.Find(id)?.Name ?? id : string.Empty;
        ProfileNameText.Visibility = other ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ProfileButton_Click(object sender, RoutedEventArgs e) => OpenBelow(BuildProfileMenu(), ProfileButton);

    /// <summary>
    /// Every profile (this one ticked; any other opens in a window of its own), then saving
    /// this window as a new profile, renaming this one, and deleting another.
    /// </summary>
    internal ContextMenu BuildProfileMenu()
    {
        var menu = new ContextMenu();
        string current = ProfileStore.Current;
        var profiles = ProfileStore.List(Loc.Text("S_Profile_Default"));

        foreach (var profile in profiles)
        {
            // A TextBlock header, so an underscore in a name is not taken as an access key.
            var item = new MenuItem
            {
                Header = new TextBlock { Text = profile.Name },
                IsChecked = profile.Id == current,
                Tag = profile.Id,
            };
            string id = profile.Id;
            item.Click += (_, _) =>
            {
                if (id != ProfileStore.Current) ProfileWindows.Open(id);
            };
            menu.Items.Add(item);
        }

        menu.Items.Add(new Separator());

        var saveAs = new MenuItem { Header = Loc.Text("S_Profile_SaveAsNew"), Tag = "save-as" };
        saveAs.Click += (_, _) => SaveAsNewProfile();
        menu.Items.Add(saveAs);

        var rename = new MenuItem { Header = Loc.Text("S_Profile_Rename"), Tag = "rename" };
        rename.Click += (_, _) => RenameProfile();
        menu.Items.Add(rename);

        var delete = new MenuItem { Header = Loc.Text("S_Profile_Delete"), Tag = "delete" };
        var others = profiles.Where(p => p.Id != ProfileStore.DefaultId && p.Id != current).ToList();
        if (others.Count == 0)
        {
            delete.Items.Add(new MenuItem { Header = Loc.Text("S_Profile_NoOthers"), IsEnabled = false });
        }
        else
        {
            foreach (var profile in others)
            {
                var entry = new MenuItem { Header = new TextBlock { Text = profile.Name } };
                var target = profile;
                entry.Click += (_, _) => _ = DeleteProfileAsync(target);
                delete.Items.Add(entry);
            }
        }

        menu.Items.Add(delete);
        return menu;
    }

    /// <summary>
    /// Branches off: this window's state is saved first (open tabs, layout, placement), then
    /// copied into a new profile, which opens in a window of its own.
    /// </summary>
    internal ProfileInfo? SaveAsNewProfile(string? name = null, bool open = true)
    {
        name ??= TextPromptWindow.Ask(this, Loc.Text("S_Profile_NewTitle"), Loc.Text("S_Profile_NameLabel"),
            Loc.Format("S_Profile_NewDefaultName", ProfileStore.List().Count + 1));
        if (name is null) return null;

        CaptureWindowPlacement();
        _viewModel.SaveSession();

        var profile = ProfileStore.Create(name, ProfileStore.Current);
        if (open) ProfileWindows.Open(profile.Id);
        return profile;
    }

    private void RenameProfile()
    {
        string id = ProfileStore.Current;
        string? name = TextPromptWindow.Ask(this, Loc.Text("S_Profile_RenameTitle"), Loc.Text("S_Profile_NameLabel"),
            ProfileStore.Find(id)?.Name ?? Loc.Text("S_Profile_Default"));
        if (name is null) return;

        ProfileStore.Rename(id, name);
        SyncProfile();
    }

    /// <summary>
    /// Deletes another profile: off the list, and its folder to the Recycle Bin through the
    /// shell, so a mistake can be undone. A profile open in another window is refused.
    /// </summary>
    private async Task DeleteProfileAsync(ProfileInfo profile)
    {
        if (ProfileWindows.IsOpenElsewhere(profile.Id))
        {
            MessageBox.Show(this, Loc.Format("S_Profile_DeleteOpen", profile.Name), Title,
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (MessageBox.Show(this, Loc.Format("S_Profile_DeleteConfirm", profile.Name), Title,
                MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
        {
            return;
        }

        string folder = ProfileStore.DirectoryOf(profile.Id);
        ProfileStore.Remove(profile.Id);
        if (System.IO.Directory.Exists(folder))
        {
            await Shell.Interop.FileOperations.ExecuteAsync(new Shell.Interop.FileOperationRequest
            {
                Kind = Shell.Interop.FileOperationKind.Delete,
                Sources = [folder],
                OwnerWindow = _hwnd,
            });
        }
    }

    /// <summary>
    /// The batch rename window, modal: it works on the selection as it was when asked, and
    /// the panel should not change under it.
    /// </summary>
    internal BatchRenameWindow OpenBatchRename(FilePanelViewModel panel, IReadOnlyList<Core.Model.FsEntry> items, bool modal = true)
    {
        var window = new BatchRenameWindow(panel, items) { Owner = this };
        if (modal) window.ShowDialog();
        else window.Show();
        return window;
    }

    // ---------------------------------------------------------------- operation toasts

    /// <summary>
    /// Shows the toasts and keeps them lined up under the history button, whose distance
    /// from the right edge only changes with the window's width.
    /// </summary>
    private void SetUpToasts()
    {
        ToastHost.ItemsSource = OperationToasts.Instance.Items;
        if (ToastHost.Parent is FrameworkElement host) host.SizeChanged += (_, _) => AlignToasts();
    }

    private void AlignToasts()
    {
        if (!HistoryButton.IsVisible || ToastHost.Parent is not FrameworkElement host || host.ActualWidth <= 0) return;

        double right = host.ActualWidth - HistoryButton.TranslatePoint(new Point(HistoryButton.ActualWidth, 0), host).X;
        right = Math.Max(8, right - 2);
        if (Math.Abs(ToastHost.Margin.Right - right) > 0.5) ToastHost.Margin = new Thickness(0, 2, right, 0);
    }

    private void Toast_MouseLeftButtonUp(object sender, MouseButtonEventArgs e) => OpenHistoryWindow();

    private void ToastClose_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is OperationToast toast) OperationToasts.Instance.Dismiss(toast);
        e.Handled = true;
    }
    private SearchWindow? _searchWindow;

    private void SearchButton_Click(object sender, RoutedEventArgs e) => OpenSearchWindow();

    /// <summary>
    /// Opens the search window, or brings the open one forward with its query selected.
    /// </summary>
    /// <remarks>
    /// The Everything connection is a window of its own, so it is made here with the
    /// search window and goes away with it: nothing of search exists while it is closed.
    /// The folder walk that stands in for Everything searches the panel that is active at
    /// the moment the search runs, not the one that was active when the window opened.
    /// </remarks>
    private BackupWindow? _backupWindow;

    private void BackupButton_Click(object sender, RoutedEventArgs e) => OpenBackupWindow();

    /// <summary>Opens the backup window, or brings the open one forward.</summary>
    public BackupWindow OpenBackupWindow()
    {
        if (_backupWindow is { IsLoaded: true } open)
        {
            open.Activate();
            return open;
        }

        _backupWindow = new BackupWindow(
            _viewModel,
            () => _viewModel.ActivePanel.CurrentPath,
            folder =>
            {
                _ = _viewModel.ActivePanel.NavigateAsync(folder);
                Activate();
                FocusActivePanel();
            })
        {
            Owner = this,
        };
        _backupWindow.Closed += (_, _) => _backupWindow = null;
        _backupWindow.Show();
        return _backupWindow;
    }

    public SearchWindow OpenSearchWindow(string? query = null)
    {
        if (_searchWindow is { IsLoaded: true } open)
        {
            open.Activate();
            open.FocusQuery();
            if (query is not null) open.Run(query);
            return open;
        }

        var search = new Search.SearchViewModel(
            Search.FileIndexService.Shared,
            () => _viewModel.ShowHiddenItems,
            new Search.EverythingConnection());

        _searchWindow = new SearchWindow(
            search,
            folder =>
            {
                _ = _viewModel.ActivePanel.NavigateAsync(folder);
                Activate();
                FocusActivePanel();
            },
            path =>
            {
                _ = _viewModel.ActivePanel.RevealAsync(path);
                Activate();
                FocusActivePanel();
            },
            _viewModel)
        {
            Owner = this,
        };
        _searchWindow.Closed += (_, _) => _searchWindow = null;
        _searchWindow.Show();

        // Start reading the drives now, so the index is warming while the user types.
        Search.FileIndexService.Shared.EnsureStarted();
        if (query is not null) _searchWindow.Run(query);
        return _searchWindow;
    }

    private void HistoryButton_Click(object sender, RoutedEventArgs e) => OpenHistoryWindow();

    /// <summary>Opens the modeless file operation history window, or activates it if open.</summary>
    public void OpenHistoryWindow()
    {
        if (_historyWindow is { IsLoaded: true } open)
        {
            open.Activate();
            return;
        }

        _historyWindow = new OperationHistoryWindow(
            Operations.OperationHistory.Instance,
            folder =>
            {
                _ = _viewModel.ActivePanel.NavigateAsync(folder);
                Activate();
                FocusActivePanel();
            })
        {
            Owner = this,
        };
        _historyWindow.Closed += (_, _) => _historyWindow = null;
        _historyWindow.Show();
    }

    /// <summary>
    /// Drops a menu below the toolbar button that opened it.
    /// </summary>
    /// <remarks>
    /// The font has to be pinned here. These anchors are toolbar buttons, and
    /// <c>ToolButtonStyle</c> sets their FontFamily to the icon font so that
    /// <c>Content="&amp;#xE713;"</c> renders as a glyph. A ContextMenu inherits font
    /// properties from its PlacementTarget, and an icon font has no Latin glyphs, so
    /// every label in the layout and settings menus rendered as an empty box.
    /// </remarks>
    private void OpenBelow(ContextMenu menu, FrameworkElement anchor)
    {
        menu.PlacementTarget = anchor;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;

        menu.FontFamily = (FontFamily)FindResource("AppFontFamily");
        menu.FontSize = 12.5;

        menu.IsOpen = true;
    }

    private void RemoveBookmark_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is BookmarkItem item)
            _viewModel.RemoveBookmarkCommand.Execute(item);
    }

    private void DriveButton_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: Core.FileSystem.DriveEntry drive } button)
            return;

        e.Handled = true;

        bool fromKeyboard = e.CursorLeft < 0 && e.CursorTop < 0;
        Point screen = fromKeyboard
            ? button.PointToScreen(new Point(24, button.ActualHeight))
            : button.PointToScreen(Mouse.GetPosition(button));

        bool extended = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;

        Dispatcher.BeginInvoke(() =>
        {
            if (_viewModel.ShowDriveMenu(drive.Path, (int)screen.X, (int)screen.Y, extended)) return;

            // The shell could not bind the drive -- a disconnected network drive, an empty
            // card reader. Show our own entries rather than nothing at all, which is what
            // the file list does when its menu cannot be built either.
            if (button.ContextMenu is { } fallback)
            {
                BuildDriveFallbackMenu(fallback, drive);
                fallback.PlacementTarget = button;
                fallback.IsOpen = true;
            }
        }, DispatcherPriority.Input);
    }

    /// <summary>
    /// Fills the drive button's menu with the entries this app adds, without the shell's.
    /// </summary>
    /// <remarks>
    /// Built here rather than declared in XAML because the labels are shared with the
    /// native menu, where the accelerator is marked with "&amp;" -- WPF marks it with "_"
    /// and shows an "&amp;" as itself, so the same string has to be stripped on the way in.
    /// </remarks>
    internal void BuildDriveFallbackMenu(ContextMenu menu, Core.FileSystem.DriveEntry drive)
    {
        menu.Items.Clear();
        menu.FontFamily = (FontFamily)FindResource("AppFontFamily");
        menu.FontSize = 12.5;

        var open = new MenuItem { Header = MenuText("S_Menu_Open") };
        open.Click += (_, _) => _ = _viewModel.ActivePanel.NavigateAsync(drive.Path);
        menu.Items.Add(open);

        var newTab = new MenuItem { Header = MenuText("S_Shell_OpenInNewTab") };
        newTab.Click += (_, _) => _viewModel.ActiveSlot.AddTab(drive.Path, activate: true);
        menu.Items.Add(newTab);

        var otherPanel = new MenuItem
        {
            Header = MenuText("S_Shell_OpenInOtherPanel"),
            IsEnabled = _viewModel.OtherSlot(_viewModel.ActiveSlot) is not null,
        };
        otherPanel.Click += (_, _) =>
        {
            if (_viewModel.OtherSlot(_viewModel.ActiveSlot)?.SelectedTab is { } panel)
                _ = panel.NavigateAsync(drive.Path);
        };
        menu.Items.Add(otherPanel);

        // A mapped drive whose server is gone is exactly the one the shell cannot build a
        // menu for, and with it goes the shell's "Disconnect". Offer it here instead.
        if (drive.Type == System.IO.DriveType.Network)
        {
            menu.Items.Add(new Separator());
            var disconnect = new MenuItem { Header = MenuText("S_Menu_DisconnectDrive") };
            disconnect.Click += (_, _) =>
            {
                if (_viewModel.DisconnectNetworkDrive(drive.Path) is { } error)
                    MessageBox.Show(this, error, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            };
            menu.Items.Add(disconnect);
        }
    }

    private void MapDriveButton_Click(object sender, RoutedEventArgs e) => _viewModel.MapNetworkDrive();

    private void RecycleBinButton_Click(object sender, RoutedEventArgs e) => _viewModel.OpenRecycleBin();

    private void EmptyRecycleBin_Click(object sender, RoutedEventArgs e) => _viewModel.EmptyRecycleBin();

    /// <summary>A shared menu label with the Win32 accelerator mark taken out.</summary>
    private static string MenuText(string key) => Loc.Text(key).Replace("&", string.Empty);

    // ---------------------------------------------------------------- global filter

    /// <summary>
    /// Enter or Down hands the keyboard back to the active panel's list, with the filter
    /// still applied. Esc clears the text first; a second Esc on an empty box goes back to
    /// the list as well.
    /// </summary>
    private void GlobalFilterBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter:
            case Key.Down:
                FocusActivePanel();
                e.Handled = true;
                break;

            case Key.Escape:
                if (_viewModel.HasGlobalFilter) _viewModel.GlobalFilterText = string.Empty;
                else FocusActivePanel();
                e.Handled = true;
                break;
        }
    }

    private void ClearGlobalFilter_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.GlobalFilterText = string.Empty;
        GlobalFilterBox.Focus();
    }

    // ---------------------------------------------------------------- keys

    /// <summary>
    /// Runs the shortcut the user chose for this key press, if any, against the active
    /// panel. Tested ahead of every other key, which is why recording one checks
    /// <see cref="KeyMap.FindConflict"/> first.
    /// </summary>
    internal bool RunChosenShortcut(Key key, ModifierKeys modifiers)
    {
        foreach (var (action, gesture) in _viewModel.ChosenShortcuts)
        {
            if (!KeyMap.MatchesGesture(gesture, key, modifiers)) continue;

            if (action == ChosenShortcut.Search)
            {
                OpenSearchWindow();
                return true;
            }

            if (action == ChosenShortcut.Backup)
            {
                OpenBackupWindow();
                return true;
            }

            var panel = _viewModel.ActivePanel;
            var command = action switch
            {
                ChosenShortcut.CopyToOtherPanel => panel.CopyToOtherPanelCommand,
                ChosenShortcut.MoveToOtherPanel => panel.MoveToOtherPanelCommand,
                _ => panel.OpenTerminalCommand,
            };

            command.Execute(null);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Window-wide keys: tabs, panel switching, bookmarks. Panel-local keys (Enter, Delete,
    /// F2, Ctrl+C ...) live in <see cref="FilePanelView"/>.
    /// </summary>
    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var modifiers = Keyboard.Modifiers;
        bool ctrl = (modifiers & ModifierKeys.Control) != 0;
        bool shift = (modifiers & ModifierKeys.Shift) != 0;
        bool alt = (modifiers & ModifierKeys.Alt) != 0;
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;

        var slot = _viewModel.ActiveSlot;
        var panel = _viewModel.ActivePanel;

        // Esc closes an open preview before it does anything else (clearing a filter).
        if (key == Key.Escape && modifiers == ModifierKeys.None && IsQuickLookOpen)
        {
            CloseQuickLook();
            e.Handled = true;
            return;
        }

        // The shortcuts chosen on the settings page work window-wide, unless the user is
        // typing in a TextBox (a rename, the path box, a filter).
        if (Keyboard.FocusedElement is not TextBox && RunChosenShortcut(key, modifiers))
        {
            e.Handled = true;
            return;
        }

        switch (key)
        {
            case Key.Tab when ctrl:
                slot.CycleTab(shift ? -1 : 1);
                FocusActivePanel();
                e.Handled = true;
                return;

            case Key.T when ctrl && !shift:
                _viewModel.NewTabCommand.Execute(null);
                FocusActivePanel();
                e.Handled = true;
                return;

            case Key.W when ctrl && !shift:
                _viewModel.CloseTabCommand.Execute(null);
                FocusActivePanel();
                e.Handled = true;
                return;

            // Ctrl+B, not the browser's Ctrl+D: Ctrl+D in the file list is "duplicate as".
            case Key.B when ctrl && !shift:
                _viewModel.ToggleBookmarkCommand.Execute(null);
                e.Handled = true;
                return;

            case Key.H when ctrl && !shift:
                OpenHistoryWindow();
                e.Handled = true;
                return;

            case >= Key.D1 and <= Key.D9 when ctrl && !shift:
                slot.SelectTabAt(key - Key.D1);
                FocusActivePanel();
                e.Handled = true;
                return;

            // Ctrl+Shift+1..6 choose a view, in the order File Explorer puts them in:
            // 1 is the largest icons and 6 is Details. Handled by the window rather than
            // the panel so they also work with the focus on a tab header or a toolbar
            // button, like the other view keys.
            case >= Key.D1 and <= Key.D6 when ctrl && shift:
                slot.SelectedTab.ViewMode = Settings.PanelViews.MenuOrder[key - Key.D1];
                e.Handled = true;
                return;

            case Key.Right when ctrl && !shift:
                _viewModel.OpenInOtherPanelCommand.Execute(null);
                e.Handled = true;
                return;

            case Key.F when ctrl && shift:
                GlobalFilterBox.Focus();
                GlobalFilterBox.SelectAll();
                e.Handled = true;
                return;

            // Navigation and zoom keys work even when keyboard focus is on a tab header or
            // toolbar button rather than inside the panel's ListView.
            case Key.Up when alt && !ctrl && !shift && Keyboard.FocusedElement is not TextBox:
                _ = panel.GoUpAsync();
                e.Handled = true;
                return;

            case Key.Left when alt && !ctrl && !shift && Keyboard.FocusedElement is not TextBox:
                _ = panel.GoBackAsync();
                e.Handled = true;
                return;

            case Key.Right when alt && !ctrl && !shift && Keyboard.FocusedElement is not TextBox:
                _ = panel.GoForwardAsync();
                e.Handled = true;
                return;

            case Key.OemPlus when ctrl && !alt && Keyboard.FocusedElement is not TextBox:
            case Key.Add when ctrl && !alt && Keyboard.FocusedElement is not TextBox:
                slot.AdjustZoom(1);
                e.Handled = true;
                return;

            case Key.OemMinus when ctrl && !alt && Keyboard.FocusedElement is not TextBox:
            case Key.Subtract when ctrl && !alt && Keyboard.FocusedElement is not TextBox:
                slot.AdjustZoom(-1);
                e.Handled = true;
                return;

            case Key.D0 when ctrl && !alt && Keyboard.FocusedElement is not TextBox:
            case Key.NumPad0 when ctrl && !alt && Keyboard.FocusedElement is not TextBox:
                slot.AdjustZoom(0);
                e.Handled = true;
                return;
        }

        if (KeyMap.Resolve(_viewModel.KeyScheme, key, modifiers) == PanelKeyAction.SwitchPanel)
        {
            // Tab only switches panels from the file list; in a text box it must still move
            // focus, or the box could never be left with the keyboard.
            if (key == Key.Tab && Keyboard.FocusedElement is TextBox) return;

            _viewModel.FocusNextSlot();
            FocusActivePanel();
            e.Handled = true;
        }
    }
}
