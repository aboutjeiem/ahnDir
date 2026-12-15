using System.Globalization;

namespace Explorer.Core.Util;

/// <summary>Formats byte counts the way the Windows shell does (KB = 1024).</summary>
public static class SizeFormatter
{
    private static readonly string[] Units = ["B", "KB", "MB", "GB", "TB", "PB"];

    /// <summary>
    /// Explorer-style short form: whole KB for small files, one decimal from MB up.
    /// </summary>
    public static string Format(long bytes)
    {
        if (bytes < 0) return string.Empty;
        if (bytes == 0) return "0 KB";

        // Explorer reports anything under 1 KB as "1 KB".
        if (bytes < 1024) return "1 KB";

        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < Units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        string number = unit <= 1
            ? Math.Ceiling(value).ToString("N0", CultureInfo.CurrentCulture)
            : value.ToString(value >= 100 ? "N0" : "N1", CultureInfo.CurrentCulture);

        return $"{number} {Units[unit]}";
    }

    /// <summary>Exact byte count with thousands separators, for tooltips and status text.</summary>
    public static string FormatExact(long bytes) =>
        string.Create(CultureInfo.CurrentCulture, $"{bytes:N0} bytes");
}
