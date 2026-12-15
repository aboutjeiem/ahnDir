using System.Runtime.InteropServices;

namespace Explorer.Core.Util;

/// <summary>
/// Orders strings the way File Explorer does, so "file2" sorts before "file10".
/// </summary>
/// <remarks>
/// Delegates to <c>StrCmpLogicalW</c>, the same shell API Explorer itself uses. Matching it
/// exactly matters more than it sounds: if our ordering differs from Explorer, users think
/// files are missing. A managed digit-chunk fallback is kept for the (unlikely) case that
/// the shlwapi entry point is unavailable.
/// </remarks>
public sealed partial class NaturalComparer : IComparer<string>
{
    public static readonly NaturalComparer Instance = new();

    private static readonly bool UseNative = ProbeNative();

    private NaturalComparer() { }

    public int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y)) return 0;
        if (x is null) return -1;
        if (y is null) return 1;

        return UseNative ? StrCmpLogicalW(x, y) : CompareManaged(x, y);
    }

    [LibraryImport("shlwapi.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int StrCmpLogicalW(string psz1, string psz2);

    private static bool ProbeNative()
    {
        try
        {
            StrCmpLogicalW("a1", "a2");
            return true;
        }
        catch (DllNotFoundException) { return false; }
        catch (EntryPointNotFoundException) { return false; }
    }

    /// <summary>Managed fallback: compare run-by-run, treating digit runs as numbers.</summary>
    private static int CompareManaged(string a, string b)
    {
        int i = 0, j = 0;
        while (i < a.Length && j < b.Length)
        {
            if (char.IsDigit(a[i]) && char.IsDigit(b[j]))
            {
                int si = i, sj = j;
                while (i < a.Length && char.IsDigit(a[i])) i++;
                while (j < b.Length && char.IsDigit(b[j])) j++;

                var da = a.AsSpan(si, i - si).TrimStart('0');
                var db = b.AsSpan(sj, j - sj).TrimStart('0');

                if (da.Length != db.Length) return da.Length - db.Length;
                int num = da.SequenceCompareTo(db);
                if (num != 0) return num;
            }
            else
            {
                int ch = char.ToUpperInvariant(a[i]).CompareTo(char.ToUpperInvariant(b[j]));
                if (ch != 0) return ch;
                i++;
                j++;
            }
        }

        return (a.Length - i) - (b.Length - j);
    }
}
