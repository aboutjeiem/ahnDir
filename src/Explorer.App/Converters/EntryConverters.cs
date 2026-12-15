using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using Explorer.Core.Model;
using Explorer.Core.Util;

namespace Explorer.App.Converters;

/// <summary>
/// Display formatting for file rows.
/// </summary>
/// <remarks>
/// Formatting lives in converters rather than in precomputed view-model properties on
/// purpose. With list virtualization a converter only ever runs for rows that are
/// actually realized on screen, so a 100k-entry folder formats a few dozen strings
/// instead of 400k. Precomputing display text per row would be eager work we throw away.
/// </remarks>
public sealed class SizeConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not FsEntry entry) return string.Empty;
        return entry.IsDirectory ? string.Empty : SizeFormatter.Format(entry.Size);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>Maps a row to its Segoe Fluent Icons glyph.</summary>
public sealed class GlyphConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not FsEntry entry) return string.Empty;
        return FileTypeCatalog.GetGlyph(FileTypeCatalog.GetCategory(entry));
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class DateConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        // MinValue, or MinValue shifted by ToLocalTime: a date nobody recorded.
        if (value is not DateTime dt || dt.Year <= 1) return string.Empty;

        // Explorer-style: short date plus short time, in the user culture.
        return dt.ToString("d", culture) + "  " + dt.ToString("t", culture);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>Dims hidden and system entries, the same cue File Explorer gives.</summary>
public sealed class EntryOpacityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not FsEntry entry) return 1d;
        return entry.IsHidden || entry.IsSystem ? 0.55d : 1d;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>True when the string is non-empty. Used to show the error/empty banners.</summary>
public sealed class StringToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        bool hasText = value is string s && !string.IsNullOrEmpty(s);
        bool invert = parameter is string p && p.Equals("invert", StringComparison.OrdinalIgnoreCase);
        return hasText != invert ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>
/// Produces the sort arrow for a column header, or an empty string when that column is
/// not the active sort key.
/// </summary>
/// <remarks>
/// Inputs are (active sort key, active direction, this header Tag). Driving the indicator
/// from the view model means a header never holds state of its own, so panels cannot
/// disagree with each other about what is sorted.
/// </remarks>
public sealed class SortGlyphConverter : IMultiValueConverter
{
    private const string Up = "";
    private const string Down = "";

    public object Convert(object?[] values, Type targetType, object? parameter, CultureInfo culture)
    {
        if (values.Length < 3) return string.Empty;
        if (values[0] is not Explorer.Core.Sorting.SortKey activeKey) return string.Empty;
        if (values[2] is not string tag) return string.Empty;

        if (!Enum.TryParse<Explorer.Core.Sorting.SortKey>(tag, out var columnKey)) return string.Empty;
        if (columnKey != activeKey) return string.Empty;

        bool ascending = values[1] is Explorer.Core.Sorting.SortDirection.Ascending;
        return ascending ? Up : Down;
    }

    public object[] ConvertBack(object? value, Type[] targetTypes, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        // A count works too: visible when non-zero, which saves a converter per list.
        bool flag = value is bool b ? b : value is int n && n > 0;
        bool invert = parameter is string p && p.Equals("invert", StringComparison.OrdinalIgnoreCase);
        return flag != invert ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
