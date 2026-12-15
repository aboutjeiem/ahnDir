using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Explorer.Core.Sorting;

namespace Explorer.App.Views;

/// <summary>
/// Lays identically sized tiles out in lines and realizes only the lines on screen.
/// </summary>
/// <remarks>
/// <para>
/// WPF ships no virtualizing wrap panel, and that single gap is why the icon views waited
/// this long: a plain <see cref="WrapPanel"/> realizes every item, so one folder of 50,000
/// files would build 50,000 tiles with an image request each. This panel is the one piece
/// that makes the icon views cost the same as the Details list.
/// </para>
/// <para>
/// What keeps it short is that every tile is the same size. The line a given index falls
/// on is then arithmetic rather than a layout pass, so the panel never measures an item it
/// is not about to show, and the extent is known from the item count alone -- the
/// scrollbar is right on the first frame instead of growing as the user scrolls.
/// </para>
/// <para>
/// <see cref="IScrollInfo"/> is implemented rather than inherited because item-level
/// scrolling is the whole point: a <c>ScrollViewer</c> with <c>CanContentScroll</c> hands
/// the panel its viewport and asks the panel where things are, which is what lets
/// virtualization work at all. Scrolling moves by whole tiles, as it does in File
/// Explorer.
/// </para>
/// </remarks>
public sealed class VirtualizingTilePanel : VirtualizingPanel, IScrollInfo
{
    /// <summary>
    /// Lines kept realized above and below the viewport, so a wheel notch lands on
    /// containers that already exist and their icons are already in flight.
    /// </summary>
    private const int CacheLines = 1;

    public static readonly DependencyProperty ItemWidthProperty = DependencyProperty.Register(
        nameof(ItemWidth), typeof(double), typeof(VirtualizingTilePanel),
        new FrameworkPropertyMetadata(208.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty ItemHeightProperty = DependencyProperty.Register(
        nameof(ItemHeight), typeof(double), typeof(VirtualizingTilePanel),
        new FrameworkPropertyMetadata(24.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    /// <summary>
    /// <see cref="Orientation.Horizontal"/> fills a row and wraps downwards, which is
    /// every icon view. <see cref="Orientation.Vertical"/> fills a column and wraps to the
    /// right, which is the List view, and it scrolls sideways.
    /// </summary>
    public static readonly DependencyProperty OrientationProperty = DependencyProperty.Register(
        nameof(Orientation), typeof(Orientation), typeof(VirtualizingTilePanel),
        new FrameworkPropertyMetadata(Orientation.Horizontal, FrameworkPropertyMetadataOptions.AffectsMeasure));

    /// <summary>
    /// Treat <see cref="ItemWidth"/> as a minimum and widen the tiles so a whole number of
    /// them fills the panel.
    /// </summary>
    /// <remarks>
    /// For the views whose tile is a name beside an icon, where the width is simply how
    /// much of the name you can read. A fixed width wastes whatever is left over at the
    /// right edge -- up to one tile less a pixel -- while truncating every name in the
    /// panel, which is the wrong way round.
    /// </remarks>
    public static readonly DependencyProperty StretchItemWidthProperty = DependencyProperty.Register(
        nameof(StretchItemWidth), typeof(bool), typeof(VirtualizingTilePanel),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty SectionsProperty = DependencyProperty.Register(
        nameof(Sections), typeof(IReadOnlyList<EntrySection>), typeof(VirtualizingTilePanel),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsMeasure));

    /// <summary>The template a group header is drawn with, when there are sections.</summary>
    public static readonly DependencyProperty HeaderTemplateProperty = DependencyProperty.Register(
        nameof(HeaderTemplate), typeof(DataTemplate), typeof(VirtualizingTilePanel),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty HeaderHeightProperty = DependencyProperty.Register(
        nameof(HeaderHeight), typeof(double), typeof(VirtualizingTilePanel),
        new FrameworkPropertyMetadata(34.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    private Size _extent;
    private Size _viewport;
    private Point _offset;

    /// <summary>Tiles across one row (horizontal) or down one column (vertical).</summary>
    private int _perLine = 1;

    /// <summary>
    /// The width a tile was last laid out at: <see cref="ItemWidth"/>, or the stretched
    /// width. Read by everything that positions a tile, so measure and arrange cannot
    /// disagree about where the columns are.
    /// </summary>
    private double _itemWidth = 1;

    public double ItemWidth
    {
        get => (double)GetValue(ItemWidthProperty);
        set => SetValue(ItemWidthProperty, value);
    }

    public double ItemHeight
    {
        get => (double)GetValue(ItemHeightProperty);
        set => SetValue(ItemHeightProperty, value);
    }

    public Orientation Orientation
    {
        get => (Orientation)GetValue(OrientationProperty);
        set => SetValue(OrientationProperty, value);
    }

    /// <summary>
    /// Where each group starts, when the view is grouped. Null or empty lays the tiles out
    /// in one run with no headers.
    /// </summary>
    /// <remarks>
    /// The panel draws the headers itself rather than leaving them to WPF's grouping,
    /// because a grouped ItemsControl hands each group's items to a panel that has no
    /// viewport of its own and therefore has to realize all of them: 5,000 files grouped
    /// in medium icons took 14 seconds and 800 MB that way. From a list of sections the
    /// layout is still arithmetic, so a grouped icon view realizes exactly what is on
    /// screen, like every other view here.
    /// </remarks>
    public IReadOnlyList<EntrySection>? Sections
    {
        get => (IReadOnlyList<EntrySection>?)GetValue(SectionsProperty);
        set => SetValue(SectionsProperty, value);
    }

    public bool StretchItemWidth
    {
        get => (bool)GetValue(StretchItemWidthProperty);
        set => SetValue(StretchItemWidthProperty, value);
    }

    public DataTemplate? HeaderTemplate
    {
        get => (DataTemplate?)GetValue(HeaderTemplateProperty);
        set => SetValue(HeaderTemplateProperty, value);
    }

    /// <summary>Room one header takes, headers being as uniform as the tiles.</summary>
    public double HeaderHeight
    {
        get => (double)GetValue(HeaderHeightProperty);
        set => SetValue(HeaderHeightProperty, value);
    }

    /// <summary>
    /// How many tiles one line holds, for a caller that has to move a selection by a line.
    /// </summary>
    /// <remarks>
    /// Read by the panel view's arrow-key handling: down means "one line on", and only the
    /// layout knows how wide a line turned out to be.
    /// </remarks>
    public int ItemsPerLine => Math.Max(1, _perLine);

    /// <summary>The width a tile was last laid out at, stretching included. For the self-test.</summary>
    internal double LaidOutItemWidth => _itemWidth;

    /// <summary>How many group headers the panel has on screen. For the self-test.</summary>
    internal int HeadersDrawn => _headersInTree;

    /// <summary>True while laying out in columns, so the keyboard can swap its axes.</summary>
    public bool IsColumnar => Orientation == Orientation.Vertical;

    // ---------------------------------------------------------------- bands

    /// <summary>One section as the layout sees it: where its header and its lines sit.</summary>
    private readonly record struct Band(int Start, int Count, string Label, double Top, int Lines);

    private readonly List<Band> _bands = [];

    /// <summary>Header visuals, kept between passes so scrolling does not rebuild them.</summary>
    private readonly List<ContentPresenter> _headerPool = [];

    /// <summary>How many of <see cref="Panel.InternalChildren"/> at the end are headers.</summary>
    private int _headersInTree;

    /// <summary>
    /// Works out where every section's header and lines go, down the panel.
    /// </summary>
    /// <remarks>
    /// Still arithmetic, which is the whole point: a section's height is its line count
    /// times the tile height, so the extent and the position of any index are known
    /// without measuring anything. That is what lets a grouped icon view keep realizing
    /// only the lines on screen, where WPF's own grouping would build every tile in the
    /// folder.
    /// </remarks>
    private double BuildBands(int count, double itemHeight, double headerHeight)
    {
        _bands.Clear();

        var sections = Sections;
        bool banded = !IsColumnar && sections is { Count: > 0 };

        if (!banded)
        {
            int flatLines = count == 0 ? 0 : (count + _perLine - 1) / _perLine;
            return flatLines * itemHeight;
        }

        double y = 0;
        foreach (var section in sections!)
        {
            if (section.Start >= count) break;

            int held = Math.Min(section.Count, count - section.Start);
            int lines = (held + _perLine - 1) / _perLine;

            _bands.Add(new Band(section.Start, held, section.Label, y, lines));
            y += headerHeight + (lines * itemHeight);
        }

        return y;
    }

    /// <summary>The band an index belongs to, or -1 when the panel is not banded.</summary>
    private int BandOf(int index)
    {
        int low = 0, high = _bands.Count - 1;

        while (low <= high)
        {
            int mid = (low + high) / 2;
            var band = _bands[mid];

            if (index < band.Start) high = mid - 1;
            else if (index >= band.Start + band.Count) low = mid + 1;
            else return mid;
        }

        return -1;
    }

    /// <summary>Where one item is drawn, in content coordinates.</summary>
    private Point PositionOf(int index, double itemWidth, double itemHeight, double headerHeight)
    {
        if (_bands.Count == 0)
        {
            int line = index / _perLine;
            int column = index % _perLine;

            return IsColumnar
                ? new Point(line * itemWidth, column * itemHeight)
                : new Point(column * itemWidth, line * itemHeight);
        }

        int which = BandOf(index);
        if (which < 0) return new Point(0, 0);

        var band = _bands[which];
        int relative = index - band.Start;

        return new Point(
            (relative % _perLine) * itemWidth,
            band.Top + headerHeight + ((relative / _perLine) * itemHeight));
    }

    // ---------------------------------------------------------------- measure and arrange

    protected override Size MeasureOverride(Size availableSize)
    {
        // Reading InternalChildren is what brings the item container generator to life.
        // Touch it before anything asks the generator a question, or the first measure of
        // a fresh panel realizes nothing at all.
        var children = InternalChildren;

        // Headers are children too, but they are not the generator's, so they come out
        // before any generator work and go back on at the end. Everything in between can
        // then assume that child number i is generated item number i.
        DropHeaders();

        var owner = ItemsControl.GetItemsOwner(this);

        // Not owner.Items.Count. A panel laying out one group's items is handed that
        // group's generator, while GetItemsOwner still points at the whole list, so the
        // list's count would make every group as tall as the entire folder.
        int count = owner is null
            ? children.Count
            : (ItemContainerGenerator as ItemContainerGenerator)?.Items.Count ?? owner.Items.Count;

        double itemWidth = Math.Max(1, ItemWidth);
        double itemHeight = Math.Max(1, ItemHeight);
        double headerHeight = Math.Max(0, HeaderHeight);
        bool columnar = IsColumnar;

        // An infinite constraint means nobody is scrolling us (a measure outside a
        // ScrollViewer, or a group that lays its items out whole). One line then holds
        // everything, which is the only answer that loses no items.
        double viewportWidth = double.IsInfinity(availableSize.Width)
            ? Math.Max(itemWidth, count * itemWidth)
            : availableSize.Width;
        double viewportHeight = double.IsInfinity(availableSize.Height)
            ? Math.Max(itemHeight, count * itemHeight)
            : availableSize.Height;

        // How many tiles fit across the panel, and how many down a column.
        int across = Math.Max(1, (int)Math.Floor(viewportWidth / itemWidth));
        int down = Math.Max(1, (int)Math.Floor(viewportHeight / itemHeight));

        if (StretchItemWidth && !double.IsInfinity(availableSize.Width) && viewportWidth > 0)
        {
            // The leftover at the right edge goes back to the tiles instead of being left
            // as a gap, because in these views the width is simply how much of the name
            // you can read. In the List view a short folder needs fewer columns than fit,
            // and then they share the whole width between them rather than huddling at
            // the left -- which is what File Explorer's content-sized columns look like.
            int used = across;
            if (columnar && count > 0) used = Math.Min(across, Math.Max(1, (count + down - 1) / down));

            itemWidth = Math.Max(itemWidth, viewportWidth / used);
        }

        _itemWidth = itemWidth;
        _perLine = columnar ? down : across;

        double along = BuildBands(count, itemHeight, headerHeight);

        var extent = columnar
            ? new Size(along, _perLine * itemHeight)
            : new Size(_perLine * itemWidth, along);

        var viewport = new Size(viewportWidth, viewportHeight);

        if (extent != _extent || viewport != _viewport)
        {
            _extent = extent;
            _viewport = viewport;
            ClampOffset();
            ScrollOwner?.InvalidateScrollInfo();
        }

        // What the viewport shows, plus a cache line either side -- but only when this
        // panel is the one being scrolled. Inside a group there is no viewport of our own:
        // the group is laid out whole and the list's own scroller moves it.
        bool scrolling = ScrollOwner is not null;

        int first = 0;
        int last = count - 1;

        if (scrolling && count > 0)
        {
            double offset = columnar ? _offset.X : _offset.Y;
            double span = columnar ? viewportWidth : viewportHeight;

            (first, last) = VisibleRange(offset, span, count, itemHeight, headerHeight);
        }

        var itemSize = new Size(itemWidth, itemHeight);

        if (owner is null)
        {
            // Not an items host: a panel handed its children directly, which is how the
            // self-test measures the arithmetic without a folder behind it.
            foreach (UIElement child in children) child.Measure(itemSize);
        }
        else if (count == 0)
        {
            CleanUp(0, -1, 0);
        }
        else
        {
            Realize(first, last, itemSize);
            CleanUp(first, last, count);
        }

        MeasureHeaders(first, last, viewportWidth, headerHeight);

        // Scrolling: never ask for more than the viewport. The extent is reported through
        // IScrollInfo, and returning it here would make the ScrollViewer scroll the panel
        // as one lump on top of the scrolling the panel is already doing.
        //
        // Not scrolling: the opposite. Asking for the viewport would make one group as
        // tall as the whole list and push every other header off the bottom.
        if (!scrolling) return extent;

        return new Size(
            double.IsInfinity(availableSize.Width) ? extent.Width : availableSize.Width,
            double.IsInfinity(availableSize.Height) ? extent.Height : availableSize.Height);
    }

    /// <summary>The first and last item index the viewport can show, cache lines included.</summary>
    private (int First, int Last) VisibleRange(
        double offset, double span, int count, double itemHeight, double headerHeight)
    {
        if (_bands.Count == 0)
        {
            double lineSize = IsColumnar ? _itemWidth : itemHeight;
            int lines = (count + _perLine - 1) / _perLine;

            int firstLine = Math.Max(0, (int)Math.Floor(offset / lineSize) - CacheLines);
            int lastLine = Math.Min(
                Math.Max(0, lines - 1),
                (int)Math.Floor(Math.Max(0, offset + span - 1) / lineSize) + CacheLines);

            return (firstLine * _perLine, Math.Min(count - 1, ((lastLine + 1) * _perLine) - 1));
        }

        double top = offset - (CacheLines * itemHeight);
        double bottom = offset + span + (CacheLines * itemHeight);

        int first = count;
        int last = -1;

        foreach (var band in _bands)
        {
            double itemsTop = band.Top + headerHeight;
            double itemsBottom = itemsTop + (band.Lines * itemHeight);

            if (itemsBottom <= top || itemsTop >= bottom) continue;

            int firstLine = Math.Max(0, (int)Math.Floor((top - itemsTop) / itemHeight));
            int lastLine = Math.Min(
                band.Lines - 1,
                (int)Math.Floor((bottom - itemsTop) / itemHeight));

            first = Math.Min(first, band.Start + (firstLine * _perLine));
            last = Math.Max(last, Math.Min(
                band.Start + band.Count - 1,
                band.Start + (((lastLine + 1) * _perLine) - 1)));
        }

        // Between two bands, with only headers on screen: realize nothing.
        return last < first ? (0, -1) : (first, last);
    }

    /// <summary>
    /// Puts a header visual on every band the viewport touches.
    /// </summary>
    /// <remarks>
    /// The presenters are pooled and appended after the generated children, so the
    /// generator's own index arithmetic -- which assumes child i is item i -- is never
    /// disturbed by them.
    /// </remarks>
    private void MeasureHeaders(int first, int last, double width, double headerHeight)
    {
        if (_bands.Count == 0 || HeaderTemplate is null || headerHeight <= 0) return;

        double top = IsColumnar ? _offset.X : _offset.Y;
        double bottom = top + (IsColumnar ? _viewport.Width : _viewport.Height);

        int used = 0;
        for (int i = 0; i < _bands.Count; i++)
        {
            var band = _bands[i];

            // A header is drawn when it is on screen itself, or when any of the items
            // realized below it are: a header scrolled just off the top stays visible
            // until its last line has gone.
            bool onScreen = band.Top < bottom && band.Top + headerHeight > top;
            bool ownsRealized = last >= first
                                && band.Start <= last
                                && band.Start + band.Count > first;

            if (!onScreen && !ownsRealized) continue;

            var presenter = used < _headerPool.Count ? _headerPool[used] : NewHeader();
            presenter.Content = new EntrySection(band.Start, band.Count, band.Label);
            presenter.Tag = i;

            AddInternalChild(presenter);
            presenter.Measure(new Size(Math.Max(0, width), headerHeight));

            used++;
            _headersInTree++;
        }
    }

    private ContentPresenter NewHeader()
    {
        var presenter = new ContentPresenter { ContentTemplate = HeaderTemplate };
        _headerPool.Add(presenter);
        return presenter;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        bool generated = ItemsControl.GetItemsOwner(this) is not null;
        var generator = ItemContainerGenerator;
        double itemWidth = _itemWidth;
        double itemHeight = Math.Max(1, ItemHeight);
        double headerHeight = Math.Max(0, HeaderHeight);

        int childCount = InternalChildren.Count;
        int itemChildren = childCount - _headersInTree;

        for (int i = 0; i < itemChildren; i++)
        {
            if (InternalChildren[i] is not UIElement child) continue;

            int index = generated
                ? generator.IndexFromGeneratorPosition(new GeneratorPosition(i, 0))
                : i;
            if (index < 0) continue;

            var at = PositionOf(index, itemWidth, itemHeight, headerHeight);
            child.Arrange(new Rect(at.X - _offset.X, at.Y - _offset.Y, itemWidth, itemHeight));
        }

        for (int i = itemChildren; i < childCount; i++)
        {
            if (InternalChildren[i] is not ContentPresenter header) continue;
            if (header.Tag is not int which || which >= _bands.Count) continue;

            header.Arrange(new Rect(
                -_offset.X,
                _bands[which].Top - _offset.Y,
                Math.Max(0, finalSize.Width),
                headerHeight));
        }

        return finalSize;
    }

    // ---------------------------------------------------------------- realization

    private void Realize(int first, int last, Size itemSize)
    {
        var generator = ItemContainerGenerator;
        var start = generator.GeneratorPositionFromIndex(first);

        // Offset 0 means the index is already realized at that child; anything else means
        // the new container goes after it.
        int childIndex = start.Offset == 0 ? start.Index : start.Index + 1;

        using (generator.StartAt(start, GeneratorDirection.Forward, allowStartAtRealizedItem: true))
        {
            for (int i = first; i <= last; i++, childIndex++)
            {
                if (generator.GenerateNext(out bool isNewlyRealized) is not UIElement child) break;

                if (isNewlyRealized)
                {
                    if (childIndex >= InternalChildren.Count) AddInternalChild(child);
                    else InsertInternalChild(childIndex, child);

                    generator.PrepareItemContainer(child);
                }
                else if (childIndex < InternalChildren.Count && !ReferenceEquals(InternalChildren[childIndex], child))
                {
                    // Recycling can hand back a container that is already a child, in the
                    // wrong place. Move it rather than add it twice.
                    int current = InternalChildren.IndexOf(child);
                    if (current >= 0)
                    {
                        RemoveInternalChildRange(current, 1);
                        InsertInternalChild(Math.Min(childIndex, InternalChildren.Count), child);
                    }
                }

                child.Measure(itemSize);
            }
        }
    }

    /// <summary>Hands back every container outside the live range.</summary>
    private void CleanUp(int first, int last, int count)
    {
        var generator = ItemContainerGenerator;
        bool recycling = GetVirtualizationMode(this) == VirtualizationMode.Recycling;

        for (int i = InternalChildren.Count - 1; i >= 0; i--)
        {
            var position = new GeneratorPosition(i, 0);
            int index = generator.IndexFromGeneratorPosition(position);

            if (index >= first && index <= last && index < count) continue;

            // Recycling is a second interface on the same generator: handing a container
            // back rather than destroying it is what keeps a fast scroll from building a
            // new tile, and a new image request, for every line it passes.
            if (recycling && generator is IRecyclingItemContainerGenerator recycler)
                recycler.Recycle(position, 1);
            else
                generator.Remove(position, 1);

            RemoveInternalChildRange(i, 1);
        }
    }

    /// <summary>
    /// Takes the header visuals back out of the children.
    /// </summary>
    /// <remarks>
    /// Called before anything touches the generator, because every piece of generator
    /// arithmetic here reads "child number i is item number i" and a header in the middle
    /// of that would silently shift it. The count is checked rather than trusted: WPF
    /// empties the children itself when the items are reset, and asking it to remove
    /// headers that have already gone threw the whole window away.
    /// </remarks>
    private void DropHeaders()
    {
        int start = InternalChildren.Count - _headersInTree;
        if (_headersInTree > 0 && start >= 0) RemoveInternalChildRange(start, _headersInTree);
        _headersInTree = 0;
    }

    protected override void OnItemsChanged(object sender, ItemsChangedEventArgs args)
    {
        DropHeaders();

        switch (args.Action)
        {
            case NotifyCollectionChangedAction.Remove:
            case NotifyCollectionChangedAction.Replace:
            case NotifyCollectionChangedAction.Move:
                RemoveInternalChildRange(args.Position.Index, args.ItemUICount);
                break;

            case NotifyCollectionChangedAction.Reset:
                RemoveInternalChildRange(0, InternalChildren.Count);
                break;
        }

        // A new listing is a different folder as far as the layout is concerned; the
        // caller that wants the old scroll position back sets it again afterwards, which
        // is what an in-place refresh does.
        InvalidateMeasure();
    }

    /// <summary>
    /// Scrolls so that one index is on screen, and realizes it.
    /// </summary>
    /// <remarks>
    /// This is what <c>ListView.ScrollIntoView</c> ends up calling on a virtualizing
    /// panel. Without it the base class does nothing at all, so selecting a row off screen
    /// -- after a search, a rename, or restoring a session -- would leave the list sitting
    /// where it was with no container for the selection.
    /// </remarks>
    protected override void BringIndexIntoView(int index)
    {
        if (index < 0) return;

        double lineSize = IsColumnar ? _itemWidth : Math.Max(1, ItemHeight);
        var at = PositionOf(index, _itemWidth, Math.Max(1, ItemHeight), Math.Max(0, HeaderHeight));
        double start = IsColumnar ? at.X : at.Y;
        double end = start + lineSize;

        double offset = IsColumnar ? _offset.X : _offset.Y;
        double span = IsColumnar ? _viewport.Width : _viewport.Height;

        double wanted = offset;
        if (start < offset) wanted = start;
        else if (end > offset + span) wanted = end - span;

        if (Math.Abs(wanted - offset) > 0.5)
        {
            if (IsColumnar) SetHorizontalOffset(wanted);
            else SetVerticalOffset(wanted);
        }

        UpdateLayout();
    }

    // ---------------------------------------------------------------- IScrollInfo

    public bool CanHorizontallyScroll { get; set; }

    public bool CanVerticallyScroll { get; set; }

    public double ExtentWidth => _extent.Width;

    public double ExtentHeight => _extent.Height;

    public double ViewportWidth => _viewport.Width;

    public double ViewportHeight => _viewport.Height;

    public double HorizontalOffset => _offset.X;

    public double VerticalOffset => _offset.Y;

    public ScrollViewer? ScrollOwner { get; set; }

    public void LineUp() => SetVerticalOffset(_offset.Y - ItemHeight);

    public void LineDown() => SetVerticalOffset(_offset.Y + ItemHeight);

    public void LineLeft() => SetHorizontalOffset(_offset.X - _itemWidth);

    public void LineRight() => SetHorizontalOffset(_offset.X + _itemWidth);

    /// <summary>
    /// The wheel moves whichever way the view flows, so the List view scrolls sideways on
    /// a plain wheel exactly as File Explorer does.
    /// </summary>
    public void MouseWheelUp()
    {
        if (IsColumnar) SetHorizontalOffset(_offset.X - (3 * _itemWidth));
        else SetVerticalOffset(_offset.Y - (3 * ItemHeight));
    }

    public void MouseWheelDown()
    {
        if (IsColumnar) SetHorizontalOffset(_offset.X + (3 * _itemWidth));
        else SetVerticalOffset(_offset.Y + (3 * ItemHeight));
    }

    public void MouseWheelLeft() => SetHorizontalOffset(_offset.X - (3 * _itemWidth));

    public void MouseWheelRight() => SetHorizontalOffset(_offset.X + (3 * _itemWidth));

    public void PageUp() => SetVerticalOffset(_offset.Y - _viewport.Height);

    public void PageDown() => SetVerticalOffset(_offset.Y + _viewport.Height);

    public void PageLeft() => SetHorizontalOffset(_offset.X - _viewport.Width);

    public void PageRight() => SetHorizontalOffset(_offset.X + _viewport.Width);

    public void SetHorizontalOffset(double offset) => SetOffset(offset, _offset.Y);

    public void SetVerticalOffset(double offset) => SetOffset(_offset.X, offset);

    /// <summary>
    /// Scrolls a child into view. Returns the rectangle it ended up at, which is what the
    /// focus machinery uses to decide whether anything moved.
    /// </summary>
    public Rect MakeVisible(Visual visual, Rect rectangle)
    {
        for (int i = 0; i < InternalChildren.Count; i++)
        {
            if (InternalChildren[i] is not UIElement child) continue;
            if (!ReferenceEquals(child, visual) && !child.IsAncestorOf(visual)) continue;

            int index = ItemContainerGenerator.IndexFromGeneratorPosition(new GeneratorPosition(i, 0));
            if (index >= 0) BringIndexIntoView(index);

            return new Rect(child.RenderSize);
        }

        return rectangle;
    }

    private void SetOffset(double x, double y)
    {
        var wanted = new Point(x, y);
        if (wanted == _offset) return;

        _offset = wanted;
        ClampOffset();

        ScrollOwner?.InvalidateScrollInfo();
        InvalidateMeasure();
    }

    private void ClampOffset()
    {
        double x = Math.Max(0, Math.Min(_offset.X, Math.Max(0, _extent.Width - _viewport.Width)));
        double y = Math.Max(0, Math.Min(_offset.Y, Math.Max(0, _extent.Height - _viewport.Height)));
        _offset = new Point(x, y);
    }
}
