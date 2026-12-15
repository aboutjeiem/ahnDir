using System.Runtime.InteropServices;

namespace Explorer.Shell.Interop;

/// <summary>SIGDN values for <c>IShellItem.GetDisplayName</c>.</summary>
public enum Sigdn : uint
{
    NormalDisplay = 0x00000000,
    ParentRelativeParsing = 0x80018001,
    DesktopAbsoluteParsing = 0x80028000,
    ParentRelativeEditing = 0x80031001,
    DesktopAbsoluteEditing = 0x8004c000,
    FileSysPath = 0x80058000,
    Url = 0x80068000,
}

/// <summary>
/// Minimal <c>IShellItem</c>, the currency every modern shell API trades in.
/// </summary>
/// <remarks>
/// Declared in full vtable order even though we only call <c>GetDisplayName</c>. A
/// <c>ComImport</c> interface *is* the vtable layout: omitting or reordering a method does
/// not fail to compile, it silently calls the wrong function pointer at runtime. Keeping
/// the unused slots present and in order is what makes that impossible.
/// </remarks>
[ComImport]
[Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IShellItem
{
    [PreserveSig]
    int BindToHandler(IntPtr pbc, in Guid bhid, in Guid riid, out IntPtr ppv);

    [PreserveSig]
    int GetParent(out IShellItem ppsi);

    [PreserveSig]
    int GetDisplayName(Sigdn sigdnName, out IntPtr ppszName);

    [PreserveSig]
    int GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);

    [PreserveSig]
    int Compare(IShellItem psi, uint hint, out int piOrder);
}

/// <summary>Creates <see cref="IShellItem"/> instances from paths.</summary>
public static class ShellItemFactory
{
    private static readonly Guid IidShellItem = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");

    private const uint CoinitApartmentThreaded = 0x2;
    private const int SFalse = 1;
    private const int RpcEChangedMode = unchecked((int)0x80010106);

    /// <summary>
    /// Initializes COM as single-threaded apartment for the calling thread.
    /// </summary>
    /// <remarks>
    /// <c>IFileOperation</c> presents UI -- progress, conflict and elevation dialogs -- so
    /// it must live on an STA thread. This is the counterpart to
    /// <c>ShellImageInterop.EnsureComInitialized</c>, which asks for MTA because the image
    /// workers want parallelism and never show UI.
    /// </remarks>
    public static bool EnsureComInitializedSta()
    {
        try
        {
            int hr = CoInitializeEx(IntPtr.Zero, CoinitApartmentThreaded);
            return hr == 0 || hr == SFalse || hr == RpcEChangedMode;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Wraps an existing filesystem path. Returns null when the path cannot be bound.</summary>
    public static IShellItem? TryCreate(string path)
    {
        try
        {
            int hr = SHCreateItemFromParsingName(path, IntPtr.Zero, in IidShellItem, out object? item);
            return hr == 0 ? item as IShellItem : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Full filesystem path of a shell item, for diagnostics and result reporting.</summary>
    public static string? TryGetPath(IShellItem item)
    {
        IntPtr buffer = IntPtr.Zero;
        try
        {
            if (item.GetDisplayName(Sigdn.FileSysPath, out buffer) != 0) return null;
            return buffer == IntPtr.Zero ? null : Marshal.PtrToStringUni(buffer);
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            // GetDisplayName allocates with CoTaskMemAlloc; the caller frees it.
            if (buffer != IntPtr.Zero) Marshal.FreeCoTaskMem(buffer);
        }
    }

    public static void Release(object? comObject)
    {
        if (comObject is not null && Marshal.IsComObject(comObject))
            Marshal.FinalReleaseComObject(comObject);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(
        string pszPath, IntPtr pbc, in Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out object? ppv);

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);
}
