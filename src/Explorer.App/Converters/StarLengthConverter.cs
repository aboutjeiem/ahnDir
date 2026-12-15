using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace Explorer.App.Converters;

/// <summary>
/// Turns a 0..1 fraction into a star <see cref="GridLength"/>, so a two-column Grid can
/// draw a proportional bar with nothing but layout.
/// </summary>
/// <remarks>
/// Used instead of a <c>ProgressBar</c> for the sidebar capacity bars. A ProgressBar
/// would need its whole template restyled to match the palette at a 3px height, whereas
/// two star columns pick up <c>AccentBrush</c> and <c>SubtleHoverBrush</c> directly and
/// cost one layout pass when the value changes, then nothing.
/// <para>
/// Pass <c>"free"</c> as the converter parameter for the remainder column.
/// </para>
/// </remarks>
public sealed class StarLengthConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        double fraction = value is double d && !double.IsNaN(d) ? Math.Clamp(d, 0d, 1d) : 0d;

        bool wantFree = parameter is string s && s.Equals("free", StringComparison.OrdinalIgnoreCase);
        double weight = wantFree ? 1d - fraction : fraction;

        // A zero-star column collapses to nothing, which is exactly what we want for an
        // empty or completely full drive.
        return new GridLength(weight, GridUnitType.Star);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
