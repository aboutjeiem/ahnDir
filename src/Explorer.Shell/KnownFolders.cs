using System.Runtime.InteropServices;

namespace Explorer.Shell;

/// <summary>
/// Known folders that <see cref="Environment.SpecialFolder"/> does not cover.
/// </summary>
/// <remarks>
/// Downloads is the notable gap. Building it as <c>%USERPROFILE%\Downloads</c> is wrong
/// whenever the user has moved it (Properties > Location), which is common on machines
/// with a small system drive. <c>SHGetKnownFolderPath</c> returns the redirected location.
/// </remarks>
public static class KnownFolders
{
    private static readonly Guid FolderIdDownloads = new("374DE290-123F-4565-9164-39C4925E467B");

    /// <summary>The user's Downloads folder, honouring redirection. Null if it cannot be resolved.</summary>
    public static string? TryGetDownloads() => TryGet(FolderIdDownloads);

    private static string? TryGet(Guid id)
    {
        IntPtr buffer = IntPtr.Zero;
        try
        {
            int hr = SHGetKnownFolderPath(in id, 0, IntPtr.Zero, out buffer);
            return hr == 0 && buffer != IntPtr.Zero ? Marshal.PtrToStringUni(buffer) : null;
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            // Freed even on failure: the API documents that the buffer must always be released.
            if (buffer != IntPtr.Zero) Marshal.FreeCoTaskMem(buffer);
        }
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(in Guid rfid, uint dwFlags, IntPtr hToken, out IntPtr ppszPath);
}
