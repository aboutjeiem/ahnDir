using System;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace Explorer.App.Converters;

/// <summary>
/// Turns a tab's stored colour string into a brush.
/// </summary>
/// <remarks>
/// The colour is kept on the view model as text so it serialises straight into
/// settings.json and the view model needs no WPF types. Anything unparseable, including
/// a value hand-edited into the settings file, falls back to transparent rather than
/// throwing while a tab is being drawn.
/// </remarks>
public sealed class TabColorBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not string text || string.IsNullOrWhiteSpace(text)) return Brushes.Transparent;

        try
        {
            if (ColorConverter.ConvertFromString(text) is not Color color) return Brushes.Transparent;

            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }
        catch (Exception)
        {
            return Brushes.Transparent;
        }
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();

    internal static Brush ToBrush(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return Brushes.Transparent;

        try
        {
            if (ColorConverter.ConvertFromString(text) is not Color color) return Brushes.Transparent;

            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }
        catch (Exception)
        {
            return Brushes.Transparent;
        }
    }
}

/// <summary>
/// A tab's colour, faded to the opacity given as the parameter ("0.22"): the wash behind
/// the visible tab's label, so a coloured tab still says which one is showing.
/// </summary>
public sealed class TabColorTintConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (TabColorBrushConverter.ToBrush(value as string) is not SolidColorBrush solid || solid.Color.A == 0)
            return Brushes.Transparent;

        double opacity = double.TryParse(parameter as string, NumberStyles.Float, CultureInfo.InvariantCulture, out double o) ? o : 0.22;
        var color = solid.Color;
        color.A = (byte)Math.Round(255 * Math.Clamp(opacity, 0, 1));
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>
/// Builds the little colour chip shown beside each entry of the tab colour menu.
/// </summary>
/// <remarks>
/// A MenuItem's Icon takes a visual rather than a brush, so the swatch is made here. The
/// "no colour" entry gets an outlined empty chip instead of nothing, so every row in the
/// menu lines up.
/// </remarks>
public sealed class TabColorSwatchConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        string? text = value as string;
        bool none = string.IsNullOrWhiteSpace(text);

        return new System.Windows.Shapes.Rectangle
        {
            Width = 12,
            Height = 12,
            RadiusX = 3,
            RadiusY = 3,
            Fill = none ? Brushes.Transparent : TabColorBrushConverter.ToBrush(text),
            Stroke = none ? Brushes.Gray : Brushes.Transparent,
            StrokeThickness = 1,
            SnapsToDevicePixels = true,
        };
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
