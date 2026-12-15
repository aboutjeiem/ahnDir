using System.Windows;
using System.Windows.Controls;
using Explorer.App.Settings;

namespace Explorer.App.Views;

/// <summary>
/// Draws a panel layout as the little diagram of itself.
/// </summary>
/// <remarks>
/// <para>
/// "Three panels, large left" is a sentence to decode; the same thing as a picture is
/// read at a glance. Both places that offer the layouts -- the toolbar menu and the
/// settings page -- build their entries in code, so both call this and cannot end up
/// drawing the arrangement differently.
/// </para>
/// <para>
/// Built from Borders in a Grid rather than from a glyph font or a Path: the shapes are
/// rectangles in a grid, which is exactly what a Grid lays out, and the cells then follow
/// the theme through <c>DynamicResource</c> like everything else. A font would need a
/// glyph that does not exist in Segoe Fluent, and a Path would hard-code the geometry of
/// seven layouts twice over.
/// </para>
/// </remarks>
internal static class LayoutGlyph
{
    /// <summary>Where each panel of a layout sits, in that layout's own small grid.</summary>
    private static (int Columns, int Rows, (int Column, int Row, int ColumnSpan, int RowSpan)[] Panels)
        Shape(PanelLayout layout) => layout switch
    {
        PanelLayout.Single => (1, 1, [(0, 0, 1, 1)]),
        PanelLayout.Columns2 => (2, 1, [(0, 0, 1, 1), (1, 0, 1, 1)]),
        PanelLayout.Rows2 => (1, 2, [(0, 0, 1, 1), (0, 1, 1, 1)]),
        PanelLayout.Columns3 => (3, 1, [(0, 0, 1, 1), (1, 0, 1, 1), (2, 0, 1, 1)]),
        PanelLayout.MainLeft3 => (2, 2, [(0, 0, 1, 2), (1, 0, 1, 1), (1, 1, 1, 1)]),
        PanelLayout.MainRight3 => (2, 2, [(0, 0, 1, 1), (0, 1, 1, 1), (1, 0, 1, 2)]),
        PanelLayout.Grid4 => (2, 2, [(0, 0, 1, 1), (1, 0, 1, 1), (0, 1, 1, 1), (1, 1, 1, 1)]),
        _ => (1, 1, [(0, 0, 1, 1)]),
    };

    /// <summary>
    /// A diagram of one layout, sized for a menu icon unless told otherwise.
    /// </summary>
    public static FrameworkElement Create(PanelLayout layout, double width = 18, double height = 13)
    {
        var (columns, rows, panels) = Shape(layout);

        var grid = new Grid
        {
            Width = width,
            Height = height,
            SnapsToDevicePixels = true,
            UseLayoutRounding = true,
        };

        for (int i = 0; i < columns; i++) grid.ColumnDefinitions.Add(new ColumnDefinition());
        for (int i = 0; i < rows; i++) grid.RowDefinitions.Add(new RowDefinition());

        foreach (var (column, row, columnSpan, rowSpan) in panels)
        {
            var cell = new Border
            {
                // The gap between panels is the margin, so the cells stay rectangles and
                // the diagram keeps its proportions at any size.
                Margin = new Thickness(0.5),
                CornerRadius = new CornerRadius(1),
                SnapsToDevicePixels = true,
            };

            cell.SetResourceReference(Border.BackgroundProperty, "TextTertiaryBrush");

            Grid.SetColumn(cell, column);
            Grid.SetRow(cell, row);
            Grid.SetColumnSpan(cell, columnSpan);
            Grid.SetRowSpan(cell, rowSpan);
            grid.Children.Add(cell);
        }

        return grid;
    }
}
