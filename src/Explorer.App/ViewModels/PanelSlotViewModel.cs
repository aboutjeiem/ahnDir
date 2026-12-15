using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using Explorer.App.Mvvm;
using Explorer.App.Operations;

namespace Explorer.App.ViewModels;

/// <summary>
/// One entry in the tab colour menu; a null <see cref="Color"/> clears the mark.
/// </summary>
/// <remarks>
/// The name is looked up on every read and re-announced when the language changes, because
/// these eight live for the life of the app: the menu entries are generated from them once,
/// when the submenu is first opened, and would otherwise keep the words they were born
/// with. Nothing unsubscribes, which is correct here and only here -- they are static.
/// </remarks>
public sealed class TabColorChoice : Mvvm.ObservableObject
{
    private readonly string _key;

    public TabColorChoice(string key, string? color)
    {
        _key = key;
        Color = color;
        Settings.Loc.Changed += () => OnPropertyChanged(nameof(Name));
    }

    public string Name => Settings.Loc.Text(_key);

    public string? Color { get; }
}

/// <summary>
/// One panel position in the layout, holding one or more tabs.
/// </summary>
/// <remarks>
/// Each tab is a complete <see cref="FilePanelViewModel"/> with its own folder, history,
/// sort, filter and watcher. Only the selected tab is visible; the others keep their state
/// but stop watching their folder until they are shown again.
/// </remarks>
public sealed class PanelSlotViewModel : ObservableObject
{
    private readonly Func<PanelSlotViewModel, FilePanelViewModel> _createTab;
    private FilePanelViewModel _selectedTab;
    private bool _isActive;

    public PanelSlotViewModel(int index, Func<PanelSlotViewModel, FilePanelViewModel> createTab)
    {
        Index = index;
        _createTab = createTab;

        _selectedTab = createTab(this);
        Tabs.Add(_selectedTab);

        AppendTabCommand = new RelayCommand(() => Opened(AddTab(SelectedTab.CurrentPath, activate: true, atEnd: true)));
        CloseTabCommand = new RelayCommand(
            p => CloseTab(p as FilePanelViewModel ?? SelectedTab),
            p => Tabs.Count > 1 && (p as FilePanelViewModel ?? SelectedTab) is { IsPinned: false });
        SelectTabCommand = new RelayCommand(p =>
        {
            if (p is FilePanelViewModel tab) SelectedTab = tab;
        });

        DuplicateTabCommand = new RelayCommand(p => Opened(DuplicateTab(p as FilePanelViewModel ?? SelectedTab)));
        TogglePinCommand = new RelayCommand(p => TogglePin(p as FilePanelViewModel ?? SelectedTab));
        CloseUnpinnedCommand = new RelayCommand(
            p => CloseUnpinned(p as FilePanelViewModel ?? SelectedTab),
            _ => Tabs.Count > 1);
        CopyTabPathCommand = new RelayCommand(p => CopyTabPath(p as FilePanelViewModel ?? SelectedTab));
    }

    public int Index { get; }

    /// <summary>
    /// Raised for a tab this slot's own strip opened -- the "+", a double-click on the
    /// empty strip, Duplicate on a tab's menu -- so the view can make this the active panel
    /// and give the new tab the keyboard.
    /// </summary>
    /// <remarks>
    /// Only for those. A tab opened in the background (a middle-click), restored with the
    /// session or opened by Ctrl+T, which already acts on the active panel and focuses it,
    /// does not come through here. Clicking a slot's "+" while another panel was active
    /// used to leave the new tab with no focus and the other panel still active.
    /// </remarks>
    public event Action<FilePanelViewModel>? TabOpened;

    private void Opened(FilePanelViewModel tab) => TabOpened?.Invoke(tab);

    // ---------------------------------------------------------------- zoom

    /// <summary>
    /// The sizes the panel steps through: 5% steps from 100% up to 150%, then 10% steps
    /// up to 200%.
    /// </summary>
    public static readonly int[] ZoomSteps =
        [100, 105, 110, 115, 120, 125, 130, 135, 140, 145, 150, 160, 170, 180, 190, 200];

    private int _zoom = 100;

    /// <summary>
    /// How large this panel draws itself, in percent. Never below 100.
    /// </summary>
    /// <remarks>
    /// On the slot rather than on a tab: it is about how much of the screen this corner of
    /// the window gives to a row, so switching tabs must not change it. One source of
    /// truth, with the panel views reading it through their slot.
    /// </remarks>
    public int Zoom
    {
        get => _zoom;
        set
        {
            int clamped = Math.Clamp(value, ZoomSteps[0], ZoomSteps[^1]);
            if (!SetProperty(ref _zoom, clamped)) return;

            OnPropertyChanged(nameof(ZoomScale));
            OnPropertyChanged(nameof(ZoomLabel));
            OnPropertyChanged(nameof(IsZoomed));
        }
    }

    /// <summary>The zoom as a scale factor for the panel's layout transform.</summary>
    public double ZoomScale => _zoom / 100.0;

    public string ZoomLabel => _zoom + "%";

    public bool IsZoomed => _zoom != 100;

    /// <summary>
    /// Ctrl +, Ctrl - and Ctrl 0: one step bigger, one step smaller, or back to 100.
    /// </summary>
    public void AdjustZoom(int step)
    {
        if (step == 0)
        {
            Zoom = ZoomSteps[0];
            return;
        }

        int index = NearestStep(_zoom) + Math.Sign(step);
        Zoom = ZoomSteps[Math.Clamp(index, 0, ZoomSteps.Length - 1)];
    }

    /// <summary>
    /// The step closest to a value, so a size hand-edited into settings.json still steps
    /// sensibly instead of jumping back to the start of the ladder.
    /// </summary>
    private static int NearestStep(int zoom)
    {
        int best = 0;
        for (int i = 1; i < ZoomSteps.Length; i++)
        {
            if (Math.Abs(ZoomSteps[i] - zoom) < Math.Abs(ZoomSteps[best] - zoom)) best = i;
        }

        return best;
    }

    public ObservableCollection<FilePanelViewModel> Tabs { get; } = new();

    /// <summary>
    /// The "+" at the end of the strip: a new tab at the end, where the button is.
    /// </summary>
    /// <remarks>
    /// Ctrl+T and "duplicate tab" put their tab next to the one you are on, because they
    /// are about the tab you are on. The "+" is not: it sits after the last tab, and a
    /// tab that appeared somewhere else in the strip was a surprise every time.
    /// </remarks>
    public RelayCommand AppendTabCommand { get; }
    public RelayCommand CloseTabCommand { get; }
    public RelayCommand SelectTabCommand { get; }
    public RelayCommand DuplicateTabCommand { get; }
    public RelayCommand TogglePinCommand { get; }
    public RelayCommand CloseUnpinnedCommand { get; }
    public RelayCommand CopyTabPathCommand { get; }

    /// <summary>The colours offered for marking a tab, with null first for "no colour".</summary>
    public static IReadOnlyList<TabColorChoice> TabColors { get; } =
    [
        new("S_Color_None", null),
        new("S_Color_Red", "#E05561"),
        new("S_Color_Orange", "#D98A30"),
        new("S_Color_Yellow", "#D9B430"),
        new("S_Color_Green", "#4FA85E"),
        new("S_Color_Blue", "#3C93E0"),
        new("S_Color_Purple", "#9A6BD4"),
        new("S_Color_Grey", "#8A8A8A"),
    ];

    /// <summary>Raised when the visible tab changes, so the window can retarget its shortcuts.</summary>
    public event Action<PanelSlotViewModel>? SelectedTabChanged;

    public FilePanelViewModel SelectedTab
    {
        get => _selectedTab;
        set
        {
            if (!Tabs.Contains(value)) return;
            var previous = _selectedTab;
            if (!SetProperty(ref _selectedTab, value)) return;

            // Show the new one first so there is never a moment with no watched folder
            // in this slot, then park the old one.
            value.IsTabVisible = true;
            previous.IsTabVisible = false;
            value.IsActive = IsActive;
            previous.IsActive = false;

            SelectedTabChanged?.Invoke(this);
        }
    }

    private bool _isTransferTarget;

    /// <summary>
    /// True when this slot is the one copy-to, move-to and Ctrl+Right would use.
    /// </summary>
    /// <remarks>
    /// Only ever set on one slot, and only when there are three or more: with two panels
    /// "the other panel" is the one you are not in, and saying so would be noise.
    /// </remarks>
    public bool IsTransferTarget
    {
        get => _isTransferTarget;
        set => SetProperty(ref _isTransferTarget, value);
    }

    /// <summary>True when this slot holds the active panel of the window.</summary>
    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (!SetProperty(ref _isActive, value)) return;
            SelectedTab.IsActive = value;
        }
    }

    /// <summary>
    /// Opens <paramref name="path"/> in a new tab after the selected one, or at the end
    /// of the strip when <paramref name="atEnd"/> is set.
    /// </summary>
    public FilePanelViewModel AddTab(string path, bool activate, bool atEnd = false)
    {
        var tab = _createTab(this);
        tab.IsTabVisible = false;

        // A new tab reads the way the one it was opened from reads. Set before the
        // navigation, so the first listing is laid out in that view rather than drawn as a
        // grid for one frame. A restored session overwrites this with what it saved.
        tab.ViewMode = SelectedTab.ViewMode;
        Tabs.Insert(atEnd ? Tabs.Count : Tabs.IndexOf(SelectedTab) + 1, tab);

        if (!string.IsNullOrEmpty(path)) _ = tab.NavigateAsync(path, recordHistory: false);

        if (activate) SelectedTab = tab;

        CloseTabCommand.RaiseCanExecuteChanged();
        return tab;
    }

    /// <summary>
    /// Opens a second tab on the same folder, right beside the one it came from.
    /// </summary>
    /// <remarks>
    /// Placed next to its source rather than after the selected tab, which is where
    /// <see cref="AddTab"/> puts a new tab: a duplicate that appears somewhere else in
    /// the strip reads as a different tab entirely.
    /// </remarks>
    public FilePanelViewModel DuplicateTab(FilePanelViewModel tab)
    {
        var copy = AddTab(tab.CurrentPath, activate: true);

        int source = Tabs.IndexOf(tab);
        if (source >= 0) MoveTab(copy, source + 1);

        copy.TabColor = tab.TabColor;
        copy.ViewMode = tab.ViewMode;
        return copy;
    }

    public void TogglePin(FilePanelViewModel tab)
    {
        tab.IsPinned = !tab.IsPinned;

        CloseTabCommand.RaiseCanExecuteChanged();
        CloseUnpinnedCommand.RaiseCanExecuteChanged();
    }

    /// <summary>
    /// Closes every tab that is not pinned.
    /// </summary>
    /// <remarks>
    /// A slot must keep at least one tab, so when nothing is pinned the tab the menu was
    /// opened on is the one that stays. Otherwise the command would empty the panel.
    /// </remarks>
    public void CloseUnpinned(FilePanelViewModel keepIfNonePinned)
    {
        bool anyPinned = false;
        foreach (var tab in Tabs)
        {
            if (tab.IsPinned) anyPinned = true;
        }

        // Copied first: closing mutates the collection being walked.
        var doomed = new List<FilePanelViewModel>();
        foreach (var tab in Tabs)
        {
            if (tab.IsPinned) continue;
            if (!anyPinned && ReferenceEquals(tab, keepIfNonePinned)) continue;

            doomed.Add(tab);
        }

        foreach (var tab in doomed) CloseTab(tab);
    }

    /// <summary>Puts the tab's folder path on the clipboard as plain text.</summary>
    public bool CopyTabPath(FilePanelViewModel tab) =>
        !string.IsNullOrEmpty(tab.CurrentPath) && FileClipboard.SetText(tab.CurrentPath);

    public void SetTabColor(FilePanelViewModel tab, string? color) => tab.TabColor = color;

    /// <summary>Closes a tab. Pinned tabs, and the last tab of a slot, are not closed.</summary>
    public void CloseTab(FilePanelViewModel tab)
    {
        if (Tabs.Count <= 1 || tab.IsPinned) return;

        int index = Tabs.IndexOf(tab);
        if (index < 0) return;

        if (ReferenceEquals(tab, SelectedTab))
            SelectedTab = Tabs[index + 1 < Tabs.Count ? index + 1 : index - 1];

        Tabs.RemoveAt(index);
        tab.Dispose();
        CloseTabCommand.RaiseCanExecuteChanged();
    }

    /// <summary>
    /// Moves <paramref name="tab"/> to position <paramref name="index"/> in the strip.
    /// </summary>
    /// <remarks>
    /// Uses <see cref="ObservableCollection{T}.Move"/>, which the tab host turns into a
    /// reorder of its existing views, so the moved tab keeps its scroll position and
    /// selection. Which tab is visible does not change.
    /// </remarks>
    public bool MoveTab(FilePanelViewModel tab, int index)
    {
        int from = Tabs.IndexOf(tab);
        if (from < 0) return false;

        index = Math.Clamp(index, 0, Tabs.Count - 1);
        if (index == from) return false;

        Tabs.Move(from, index);
        return true;
    }

    /// <summary>Cycles the visible tab; <paramref name="step"/> is +1 or -1.</summary>
    public void CycleTab(int step)
    {
        if (Tabs.Count < 2) return;

        int index = Tabs.IndexOf(SelectedTab);
        SelectedTab = Tabs[((index + step) % Tabs.Count + Tabs.Count) % Tabs.Count];
    }

    public void SelectTabAt(int index)
    {
        if (index >= 0 && index < Tabs.Count) SelectedTab = Tabs[index];
    }

    /// <summary>Closes every tab. Called when the layout drops this slot.</summary>
    public void DisposeTabs()
    {
        foreach (var tab in Tabs) tab.Dispose();
    }
}
