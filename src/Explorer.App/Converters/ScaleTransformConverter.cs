using System;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace Explorer.App.Converters;

/// <summary>
/// Turns a zoom factor into the transform that scales a panel.
/// </summary>
/// <remarks>
/// <para>
/// A converter rather than two bindings inside a <c>ScaleTransform</c> written in XAML: a
/// Transform is a Freezable, and binding its properties from inside a DataTemplate depends
/// on the inheritance context reaching it. Binding the element's own
/// <c>LayoutTransform</c> property instead is an ordinary dependency-property binding,
/// which has no such question about it.
/// </para>
/// <para>
/// <see cref="FrameworkElement.LayoutTransform"/> and not RenderTransform, so the scaled
/// panel is measured at its new size: rows get taller, the scrollbar knows how much there
/// is, and the mouse lands where it looks like it should. RenderTransform would stretch
/// the pixels of a 100% layout and leave hit-testing behind.
/// </para>
/// <para>
/// The result is frozen, so the same factor costs one shared, unchangeable object.
/// </para>
/// </remarks>
public sealed class ScaleTransformConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        double scale = value switch
        {
            double d => d,
            int i => i,
            _ => 1.0,
        };

        // Identity is returned as null: no transform at all is cheaper than one that
        // multiplies by one, and 100% is the case the app is almost always in.
        if (scale is <= 0 or 1.0) return null!;

        var transform = new ScaleTransform(scale, scale);
        transform.Freeze();
        return transform;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
