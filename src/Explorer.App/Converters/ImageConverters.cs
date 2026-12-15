using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using Explorer.App.Imaging;
using Explorer.Core.Model;

namespace Explorer.App.Converters;

/// <summary>
/// Visible while the bound value is null.
/// </summary>
/// <remarks>
/// Drives the placeholder glyph behind a <see cref="FileIcon"/>: the glyph shows until the
/// control's Source is filled in, so a row renders something meaningful on the very first
/// frame and never flashes an empty square.
/// </remarks>
public sealed class NullToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        bool invert = parameter is string p && p.Equals("invert", StringComparison.OrdinalIgnoreCase);
        bool isNull = value is null;
        return isNull != invert ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>
/// Visible only for the row that is currently being renamed in place.
/// </summary>
/// <remarks>
/// Inputs are (row entry, the panel's RenamingEntry). Every realized row carries both a
/// label and a hidden edit box; this is what decides which one shows. Comparison is by
/// identity first and then by path, because a refresh replaces every
/// <c>FsEntry</c> instance and the rename box must not reopen on the new object.
/// Pass "invert" for the label.
/// </remarks>
public sealed class RenameVisibilityConverter : IMultiValueConverter
{
    public object Convert(object?[] values, Type targetType, object? parameter, CultureInfo culture)
    {
        bool invert = parameter is string p && p.Equals("invert", StringComparison.OrdinalIgnoreCase);

        bool isRenaming = values.Length >= 2
                          && values[0] is FsEntry row
                          && values[1] is FsEntry renaming
                          && (ReferenceEquals(row, renaming)
                              || string.Equals(row.FullPath, renaming.FullPath, StringComparison.OrdinalIgnoreCase));

        return isRenaming != invert ? Visibility.Visible : Visibility.Collapsed;
    }

    public object[] ConvertBack(object? value, Type[] targetTypes, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>
/// Real shell type description for a row, falling back to the derived name.
/// </summary>
/// <remarks>
/// Inputs are (entry, type-name revision). The revision is the whole point: shell type
/// names are warmed in bulk on a background thread after a scan, and bumping the revision
/// is what tells the already-bound Type cells to read the cache again. Without it the
/// column would keep showing the fallback until the row happened to be re-realized.
/// </remarks>
public sealed class ShellTypeNameConverter : IMultiValueConverter
{
    public object Convert(object?[] values, Type targetType, object? parameter, CultureInfo culture)
    {
        if (values.Length == 0 || values[0] is not FsEntry entry) return string.Empty;

        return ShellImageService.Instance.TryGetTypeName(entry)
               ?? FileTypeCatalog.GetTypeName(entry);
    }

    public object[] ConvertBack(object? value, Type[] targetTypes, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
