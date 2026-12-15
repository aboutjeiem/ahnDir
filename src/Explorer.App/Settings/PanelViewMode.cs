using System;
using System.Linq;

namespace Explorer.App.Settings;

/// <summary>
/// How one tab draws its folder: the Details grid, or one of File Explorer's icon views.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Details"/> is 0 deliberately. A settings file written before this existed
/// has no value to read, which comes back as the default of the enum, and the default has
/// to be the view the app always had.
/// </para>
/// <para>
/// Tiles and Content are not here. They say more about each file than its name, and the
/// extra lines are exactly what a dual-pane manager has little room for; the five views
/// below are the ones that change how much you can see at once.
/// </para>
/// </remarks>
public enum PanelViewMode
{
    Details = 0,
    List = 1,
    SmallIcons = 2,
    MediumIcons = 3,
    LargeIcons = 4,
    ExtraLargeIcons = 5,
}

/// <summary>The measurements one view draws with.</summary>
/// <param name="Mode">Which view this describes.</param>
/// <param name="LabelKey">Its name in <c>Strings.*.xaml</c>.</param>
/// <param name="IconPixels">
/// The image size asked of the shell. Not the drawn size: a 16 px icon in a 20 px box
/// looks soft, so each view asks for the next size up where Windows has one (16, 32, 48,
/// 96, 256 are the sizes the system icon lists actually hold).
/// </param>
/// <param name="IconBox">The drawn side of the icon, in device-independent units.</param>
/// <param name="TileWidth">
/// Width of one item's slot, or its minimum where <see cref="PanelViewMetrics.StretchWidth"/>
/// is on.
/// </param>
/// <param name="TileHeight">Height of one item's slot.</param>
/// <param name="Columns">
/// True for the List view, which fills a column and wraps to the next one, so the panel
/// scrolls sideways. The icon views fill a row and wrap downwards.
/// </param>
public sealed record PanelViewMetrics(
    PanelViewMode Mode,
    string LabelKey,
    int IconPixels,
    double IconBox,
    double TileWidth,
    double TileHeight,
    bool Columns)
{
    /// <summary>True when the name sits under the icon rather than beside it.</summary>
    public bool NameBelowIcon => IconBox >= 32;

    /// <summary>
    /// Whether <see cref="TileWidth"/> is a minimum to be stretched to fill the panel
    /// rather than a fixed width.
    /// </summary>
    /// <remarks>
    /// On for the two views that put the name beside the icon, where the width is the
    /// room the name has and a fixed one leaves a gap at the right edge while truncating
    /// the names. Off for the icon tiles, whose width is the picture's and has nothing to
    /// do with how much of the folder fits across.
    /// </remarks>
    public bool StretchWidth => !NameBelowIcon;

    /// <summary>
    /// Whether pictures and video draw themselves here even with previews off. True from
    /// medium icons up: a tile that size exists to be looked at, and twenty identical PNG
    /// icons are not a view of a folder of photographs. A 16 px row keeps its cheap
    /// association icon.
    /// </summary>
    public bool PreviewsMedia => IconBox >= 48;

    /// <summary>
    /// Size of the placeholder glyph, which stands in until the shell image arrives. Tied
    /// to the icon box so the tile does not jump when the real image replaces it.
    /// </summary>
    public double GlyphSize => Math.Max(14, Math.Round(IconBox * 0.68));

    /// <summary>
    /// Room for the name under a tile: two lines, which is what File Explorer allows. A
    /// third line would make the tiles taller than the longest name is common.
    /// </summary>
    public double LabelHeight => 34;
}

/// <summary>The views on offer, in the order File Explorer offers them.</summary>
public static class PanelViews
{
    /// <summary>
    /// Menu order, which is not enum order: Explorer lists the largest first and Details
    /// last, and the Ctrl+Shift+1..6 shortcuts follow the same order.
    /// </summary>
    public static readonly PanelViewMode[] MenuOrder =
    [
        PanelViewMode.ExtraLargeIcons,
        PanelViewMode.LargeIcons,
        PanelViewMode.MediumIcons,
        PanelViewMode.SmallIcons,
        PanelViewMode.List,
        PanelViewMode.Details,
    ];

    private static readonly PanelViewMetrics[] All =
    [
        new(PanelViewMode.Details, "S_View_Details", 32, 16, 0, 30, false),
        new(PanelViewMode.List, "S_View_List", 32, 16, 240, 24, true),
        new(PanelViewMode.SmallIcons, "S_View_SmallIcons", 32, 16, 240, 24, false),
        new(PanelViewMode.MediumIcons, "S_View_MediumIcons", 48, 48, 108, 100, false),
        new(PanelViewMode.LargeIcons, "S_View_LargeIcons", 96, 96, 156, 148, false),
        new(PanelViewMode.ExtraLargeIcons, "S_View_ExtraLargeIcons", 256, 256, 280, 308, false),
    ];

    public static PanelViewMetrics Of(PanelViewMode mode) =>
        All.FirstOrDefault(m => m.Mode == mode) ?? All[0];

    /// <summary>The view's name in the language the app is speaking.</summary>
    public static string Label(PanelViewMode mode) => Loc.Text(Of(mode).LabelKey);

    /// <summary>
    /// The shortcut that chooses this view, as the menu writes it. Ctrl+Shift+1 is the
    /// largest view, as in File Explorer.
    /// </summary>
    public static string Gesture(PanelViewMode mode)
    {
        int index = Array.IndexOf(MenuOrder, mode);
        return index < 0 ? string.Empty : "Ctrl+Shift+" + (index + 1);
    }
}
