using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Explorer.App.ViewModels;

namespace Explorer.App.Views;

/// <summary>One panel position: a tab strip over a stack of <see cref="FilePanelView"/>s.</summary>
public partial class PanelSlotView : UserControl
{
    private PanelSlotViewModel? _watched;

    public PanelSlotView()
    {
        InitializeComponent();
        DataContextChanged += OnSlotChanged;
    }

    private PanelSlotViewModel? Slot => DataContext as PanelSlotViewModel;

    /// <summary>Whether the strip is too narrow for its tabs. For tests.</summary>
    internal bool TabsOverflow => TabListButton.Visibility == Visibility.Visible;

    /// <summary>The tab list button's menu, built on demand. For tests.</summary>
    internal ContextMenu? TabListMenu { get; private set; }

    /// <summary>How far the strip has scrolled, in pixels. For tests.</summary>
    internal double TabScrollOffset => TabScroll.HorizontalOffset;

    /// <summary>
    /// Follows whichever slot this view is showing, so the active tab can be scrolled
    /// back into the strip when something other than a click chooses it.
    /// </summary>
    private void OnSlotChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_watched is not null)
        {
            _watched.SelectedTabChanged -= OnSelectedTabChanged;
            _watched.TabOpened -= OnTabOpened;
        }

        _watched = DataContext as PanelSlotViewModel;

        if (_watched is not null)
        {
            _watched.SelectedTabChanged += OnSelectedTabChanged;
            _watched.TabOpened += OnTabOpened;
        }
    }

    /// <summary>
    /// A tab this strip opened becomes the active panel and takes the keyboard, as a click
    /// on its header would.
    /// </summary>
    private void OnTabOpened(FilePanelViewModel tab)
    {
        if (Slot is not { } slot || !ReferenceEquals(slot.SelectedTab, tab)) return;

        tab.Activate();
        FocusActiveTab();
    }

    private void OnSelectedTabChanged(PanelSlotViewModel slot) => BringSelectedTabIntoView();

    /// <summary>
    /// Scrolls the active tab back into sight. Ctrl+Tab, a restored session and the
    /// tab list can all choose a tab that is nowhere near the visible part of a long
    /// strip, and the active tab the user cannot see is the one they most need to.
    /// </summary>
    internal void BringSelectedTabIntoView()
    {
        if (Slot is not { } slot) return;

        // At Loaded priority: a tab chosen the instant it is created has no container
        // yet, and BringIntoView on nothing does nothing.
        Dispatcher.BeginInvoke(() =>
            (TabStrip.ItemContainerGenerator.ContainerFromItem(slot.SelectedTab) as FrameworkElement)
                ?.BringIntoView(),
            System.Windows.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>
    /// Shows the button only while tabs are out of sight.
    /// </summary>
    /// <remarks>
    /// ScrollChanged carries a change of extent and of viewport as well as of offset,
    /// so opening or closing a tab and resizing the panel all arrive here, and nothing
    /// arrives while the window sits still.
    /// </remarks>
    private void TabScroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        TabListButton.Visibility = e.ExtentWidth > e.ViewportWidth + 0.5
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    /// <summary>Opens the list of every tab in this slot, hidden ones included.</summary>
    /// <remarks>
    /// Built here rather than in XAML because the entries are one per tab and carry a
    /// mark for the active one; a ContextMenu is outside the visual tree, so the tab
    /// travels on each entry's Tag.
    /// </remarks>
    private void TabList_Click(object sender, RoutedEventArgs e) => OpenTabList();

    /// <summary>
    /// A double-click on the empty part of the tab strip opens a tab, as the "+" does.
    /// </summary>
    /// <remarks>
    /// The same gesture every browser has, and the empty strip is the obvious place for
    /// it. The original source is checked because a ContentControl raises MouseDoubleClick
    /// for clicks on its children too, and double-clicking a tab -- or the chevron, or the
    /// "+" itself -- must not also open one.
    /// </remarks>
    private void TabScroll_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || Slot is not { } slot) return;

        if (e.OriginalSource is DependencyObject source
            && FindAncestor<System.Windows.Controls.Primitives.ButtonBase>(source) is not null)
        {
            return;
        }

        slot.AppendTabCommand.Execute(null);
        e.Handled = true;
    }

    /// <summary>Opens that list. Internal so a test can open it without a click.</summary>
    internal void OpenTabList()
    {
        if (Slot is not { } slot) return;

        var menu = new ContextMenu
        {
            PlacementTarget = TabListButton,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,

            // The button's content is a glyph, so its style puts it in the icon font,
            // and a ContextMenu inherits through its PlacementTarget: every tab name
            // came out as a row of empty boxes. Take the font from the panel instead.
            FontFamily = System.Windows.Documents.TextElement.GetFontFamily(this),
            FontSize = System.Windows.Documents.TextElement.GetFontSize(this),
        };

        foreach (var tab in slot.Tabs)
        {
            var item = new MenuItem
            {
                Header = tab.FolderName,
                ToolTip = tab.CurrentPath,
                IsCheckable = true,
                IsChecked = ReferenceEquals(tab, slot.SelectedTab),
                Tag = tab,
            };
            item.Click += TabListEntry_Click;
            menu.Items.Add(item);
        }

        TabListMenu = menu;
        menu.IsOpen = true;
    }

    private void TabListEntry_Click(object sender, RoutedEventArgs e)
    {
        if (Slot is not { } slot || (sender as FrameworkElement)?.Tag is not FilePanelViewModel tab) return;

        slot.SelectedTab = tab;
        tab.Activate();
        FocusActiveTab();
    }

    /// <summary>Moves keyboard focus into the visible tab's list.</summary>
    public void FocusActiveTab()
    {
        if (Slot is not { } slot) return;

        // The container may not exist yet if the tab was created this instant.
        if (FindPanelView(slot.SelectedTab) is { } view)
        {
            view.FocusList();
            return;
        }

        Dispatcher.BeginInvoke(() => FindPanelView(slot.SelectedTab)?.FocusList(),
            System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private FilePanelView? FindPanelView(FilePanelViewModel tab)
    {
        if (TabHost.ItemContainerGenerator.ContainerFromItem(tab) is not DependencyObject container) return null;
        return FindDescendant<FilePanelView>(container);
    }

    private void TabHeader_Click(object sender, RoutedEventArgs e)
    {
        if (Slot is not { } slot || (sender as FrameworkElement)?.DataContext is not FilePanelViewModel tab) return;

        slot.SelectedTab = tab;
        tab.Activate();
        FocusActiveTab();
    }

    /// <summary>
    /// Applies a colour chosen from the tab context menu.
    /// </summary>
    /// <remarks>
    /// Done here rather than through a command because the action needs two values at
    /// once -- which tab, and which colour -- and a single CommandParameter carries only
    /// one. The colour arrives as the menu row's own DataContext, the tab as the context
    /// menu's.
    /// </remarks>
    private void TabColor_Click(object sender, RoutedEventArgs e)
    {
        if (Slot is not { } slot) return;
        if (sender is not MenuItem item || item.DataContext is not TabColorChoice choice) return;

        // The tab comes from the "Tab colour" entry that generated this one, not from
        // walking up to the ContextMenu. A submenu is hosted in a popup with a visual tree
        // of its own, so that walk ended at the popup and found no menu at all -- every
        // colour click was silently dropped here. The parent entry's DataContext is the
        // menu's, which is the tab.
        if (ItemsControl.ItemsControlFromItemContainer(item)?.DataContext is not FilePanelViewModel tab) return;

        slot.SetTabColor(tab, choice.Color);
    }

    private void TabHeader_MouseUp(object sender, MouseButtonEventArgs e)
    {
        // Middle-click closes, as in every browser.
        if (e.ChangedButton != MouseButton.Middle) return;
        if (Slot is not { } slot || (sender as FrameworkElement)?.DataContext is not FilePanelViewModel tab) return;

        slot.CloseTab(tab);
        e.Handled = true;
    }

    // ------------------------------------------------------------------ tab drag

    private FilePanelViewModel? _dragTab;
    private Point _dragStart;
    private bool _dragging;

    private void TabStrip_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragging = false;
        _dragTab = null;

        // Only a press on the header itself starts a drag, not one on its close button.
        if (FindAncestor<Button>(e.OriginalSource as DependencyObject) is not { } button) return;
        if (!ReferenceEquals(button.Style, TryFindResource("TabHeaderStyle"))) return;
        if (button.DataContext is not FilePanelViewModel tab) return;

        _dragTab = tab;
        _dragStart = e.GetPosition(TabStrip);
    }

    /// <summary>
    /// Reorders live while the mouse moves, as browsers do: the dragged header swaps with
    /// a neighbour once the pointer is far enough into it. No drag-and-drop session is
    /// started, because nothing leaves the strip.
    /// </summary>
    private void TabStrip_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragTab is null || Slot is not { } slot) return;

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            EndTabDrag();
            return;
        }

        Point position = e.GetPosition(TabStrip);
        if (!_dragging)
        {
            if (Math.Abs(position.X - _dragStart.X) < SystemParameters.MinimumHorizontalDragDistance) return;
            _dragging = true;
        }

        int from = slot.Tabs.IndexOf(_dragTab);
        if (from < 0 || TabBounds(from) is not { } dragged) return;

        int target = from;
        if (position.X > dragged.Right)
        {
            // Moving right: go past a neighbour only once the dragged header, re-placed
            // so it ends where that neighbour ends, would still be under the pointer.
            // Comparing against the dragged width (not the neighbour's midpoint) stops
            // tabs of different widths from swapping back and forth.
            for (int i = from + 1; i < slot.Tabs.Count; i++)
            {
                if (TabBounds(i) is not { } next || position.X < next.Right - dragged.Width) break;
                target = i;
            }
        }
        else if (position.X < dragged.Left)
        {
            for (int i = from - 1; i >= 0; i--)
            {
                if (TabBounds(i) is not { } previous || position.X >= previous.Left + dragged.Width) break;
                target = i;
            }
        }

        if (target != from && slot.MoveTab(_dragTab, target))
        {
            // Measure now, so the next mouse move compares against the new positions.
            TabStrip.UpdateLayout();
            (TabStrip.ItemContainerGenerator.ContainerFromItem(_dragTab) as FrameworkElement)?.BringIntoView();
        }
    }

    private void TabStrip_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e) => EndTabDrag();

    private void TabStrip_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (Mouse.LeftButton != MouseButtonState.Pressed) EndTabDrag();
    }

    private void EndTabDrag()
    {
        _dragTab = null;
        _dragging = false;
    }

    /// <summary>The header at <paramref name="index"/>, in strip coordinates.</summary>
    private Rect? TabBounds(int index)
    {
        if (TabStrip.ItemContainerGenerator.ContainerFromIndex(index) is not FrameworkElement container ||
            !container.IsVisible)
        {
            return null;
        }

        return container.TransformToAncestor(TabStrip).TransformBounds(new Rect(container.RenderSize));
    }

    private static T? FindAncestor<T>(DependencyObject? node) where T : DependencyObject
    {
        while (node is not null)
        {
            if (node is T match) return match;
            node = node is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(node)
                : LogicalTreeHelper.GetParent(node);
        }

        return null;
    }

    private void TabScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        // The strip only scrolls sideways; let the wheel do that.
        if (sender is not ScrollViewer scroller) return;

        scroller.ScrollToHorizontalOffset(scroller.HorizontalOffset - e.Delta / 3.0);
        e.Handled = true;
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T self) return self;

        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            if (FindDescendant<T>(VisualTreeHelper.GetChild(root, i)) is { } match) return match;
        }

        return null;
    }
}
