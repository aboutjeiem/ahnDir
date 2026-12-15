using System.Runtime.InteropServices;

namespace Explorer.Shell.Interop;

/// <summary>
/// <c>IShellFolder</c>, declared in full vtable order.
/// </summary>
/// <remarks>
/// As with <see cref="IShellItem"/>, a <c>ComImport</c> interface is the vtable: every
/// slot must be present and in order even though only <c>CreateViewObject</c> and
/// <c>GetUIObjectOf</c> are called.
/// </remarks>
[ComImport]
[Guid("000214E6-0000-0000-C000-000000000046")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IShellFolder
{
    [PreserveSig]
    int ParseDisplayName(IntPtr hwnd, IntPtr pbc, [MarshalAs(UnmanagedType.LPWStr)] string pszDisplayName,
        IntPtr pchEaten, out IntPtr ppidl, IntPtr pdwAttributes);

    [PreserveSig]
    int EnumObjects(IntPtr hwnd, uint grfFlags, out IntPtr ppenumIdList);

    [PreserveSig]
    int BindToObject(IntPtr pidl, IntPtr pbc, in Guid riid, out IntPtr ppv);

    [PreserveSig]
    int BindToStorage(IntPtr pidl, IntPtr pbc, in Guid riid, out IntPtr ppv);

    [PreserveSig]
    int CompareIDs(IntPtr lParam, IntPtr pidl1, IntPtr pidl2);

    [PreserveSig]
    int CreateViewObject(IntPtr hwndOwner, in Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out object? ppv);

    [PreserveSig]
    int GetAttributesOf(uint cidl, [MarshalAs(UnmanagedType.LPArray)] IntPtr[] apidl, ref uint rgfInOut);

    [PreserveSig]
    int GetUIObjectOf(IntPtr hwndOwner, uint cidl, [MarshalAs(UnmanagedType.LPArray)] IntPtr[] apidl,
        in Guid riid, IntPtr rgfReserved, [MarshalAs(UnmanagedType.Interface)] out object? ppv);

    [PreserveSig]
    int GetDisplayNameOf(IntPtr pidl, uint uFlags, IntPtr pName);

    [PreserveSig]
    int SetNameOf(IntPtr hwnd, IntPtr pidl, [MarshalAs(UnmanagedType.LPWStr)] string pszName,
        uint uFlags, out IntPtr ppidlOut);
}

/// <summary>
/// <c>IContextMenu</c>. Every handler implements this one.
/// </summary>
[ComImport]
[Guid("000214E4-0000-0000-C000-000000000046")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IContextMenu
{
    [PreserveSig]
    int QueryContextMenu(IntPtr hmenu, uint indexMenu, uint idCmdFirst, uint idCmdLast, uint uFlags);

    [PreserveSig]
    int InvokeCommand(ref CmInvokeCommandInfoEx pici);

    [PreserveSig]
    int GetCommandString(UIntPtr idCmd, uint uType, IntPtr pReserved, IntPtr pszName, uint cchMax);
}

/// <summary>
/// <c>IContextMenu2</c>: adds owner-draw and lazy submenu support.
/// </summary>
/// <remarks>
/// Classic COM interop does not flatten inherited interfaces into the vtable, so the
/// <c>IContextMenu</c> methods are redeclared first, in order.
/// </remarks>
[ComImport]
[Guid("000214F4-0000-0000-C000-000000000046")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IContextMenu2
{
    [PreserveSig]
    int QueryContextMenu(IntPtr hmenu, uint indexMenu, uint idCmdFirst, uint idCmdLast, uint uFlags);

    [PreserveSig]
    int InvokeCommand(ref CmInvokeCommandInfoEx pici);

    [PreserveSig]
    int GetCommandString(UIntPtr idCmd, uint uType, IntPtr pReserved, IntPtr pszName, uint cchMax);

    [PreserveSig]
    int HandleMenuMsg(uint uMsg, IntPtr wParam, IntPtr lParam);
}

/// <summary><c>IContextMenu3</c>: adds <c>WM_MENUCHAR</c> and a result value.</summary>
[ComImport]
[Guid("BCFCE0A0-EC17-11D0-8D10-00A0C90F2719")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IContextMenu3
{
    [PreserveSig]
    int QueryContextMenu(IntPtr hmenu, uint indexMenu, uint idCmdFirst, uint idCmdLast, uint uFlags);

    [PreserveSig]
    int InvokeCommand(ref CmInvokeCommandInfoEx pici);

    [PreserveSig]
    int GetCommandString(UIntPtr idCmd, uint uType, IntPtr pReserved, IntPtr pszName, uint cchMax);

    [PreserveSig]
    int HandleMenuMsg(uint uMsg, IntPtr wParam, IntPtr lParam);

    [PreserveSig]
    int HandleMenuMsg2(uint uMsg, IntPtr wParam, IntPtr lParam, out IntPtr plResult);
}

/// <summary><c>CMINVOKECOMMANDINFOEX</c>. Strings are raw pointers the caller owns.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct CmInvokeCommandInfoEx
{
    public int cbSize;
    public uint fMask;
    public IntPtr hwnd;
    public IntPtr lpVerb;
    public IntPtr lpParameters;
    public IntPtr lpDirectory;
    public int nShow;
    public uint dwHotKey;
    public IntPtr hIcon;
    public IntPtr lpTitle;
    public IntPtr lpVerbW;
    public IntPtr lpParametersW;
    public IntPtr lpDirectoryW;
    public IntPtr lpTitleW;
    public int ptInvokeX;
    public int ptInvokeY;
}

[StructLayout(LayoutKind.Sequential)]
internal struct MenuItemInfo
{
    public int cbSize;
    public uint fMask;
    public uint fType;
    public uint fState;
    public uint wID;
    public IntPtr hSubMenu;
    public IntPtr hbmpChecked;
    public IntPtr hbmpUnchecked;
    public IntPtr dwItemData;
    public IntPtr dwTypeData;
    public uint cch;
    public IntPtr hbmpItem;
}

[StructLayout(LayoutKind.Sequential)]
internal struct OpenAsInfo
{
    [MarshalAs(UnmanagedType.LPWStr)] public string pcszFile;
    [MarshalAs(UnmanagedType.LPWStr)] public string? pcszClass;
    public uint oaifInFlags;
}

internal static class ContextMenuNative
{
    public static readonly Guid IidShellFolder = new("000214E6-0000-0000-C000-000000000046");
    public static readonly Guid IidContextMenu = new("000214E4-0000-0000-C000-000000000046");

    // QueryContextMenu flags.
    public const uint CmfNormal = 0x00000000;
    public const uint CmfExplore = 0x00000004;
    public const uint CmfCanRename = 0x00000010;
    public const uint CmfExtendedVerbs = 0x00000100;

    // CMINVOKECOMMANDINFOEX.fMask.
    public const uint CmicMaskUnicode = 0x00004000;
    public const uint CmicMaskShiftDown = 0x10000000;
    public const uint CmicMaskControlDown = 0x40000000;
    public const uint CmicMaskPtInvoke = 0x20000000;

    // GetCommandString.
    public const uint GcsVerbW = 0x00000004;

    // Menus.
    public const uint MfString = 0x00000000;
    public const uint MfGrayed = 0x00000001;
    public const uint MfChecked = 0x00000008;
    public const uint MfPopup = 0x00000010;
    public const uint MfSeparator = 0x00000800;
    public const uint MfByPosition = 0x00000400;
    public const uint MiimFType = 0x00000100;
    public const uint MiimId = 0x00000002;
    public const uint MftSeparator = 0x00000800;

    public const uint TpmReturnCmd = 0x0100;
    public const uint TpmRightButton = 0x0002;

    public const int SwShowNormal = 1;

    // SHOpenWithDialog.
    public const uint OaifAllowRegistration = 0x00000001;
    public const uint OaifRegisterExt = 0x00000002;
    public const uint OaifExec = 0x00000004;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    public static extern int SHParseDisplayName(string pszName, IntPtr pbc, out IntPtr ppidl,
        uint sfgaoIn, out uint psfgaoOut);

    [DllImport("shell32.dll")]
    public static extern int SHBindToParent(IntPtr pidl, in Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out object? ppv, out IntPtr ppidlLast);

    [DllImport("shell32.dll")]
    public static extern int SHBindToObject(IntPtr psf, IntPtr pidl, IntPtr pbc, in Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out object? ppv);

    [DllImport("shell32.dll")]
    public static extern IntPtr ILFindLastID(IntPtr pidl);

    [DllImport("shell32.dll")]
    public static extern int SHOpenWithDialog(IntPtr hwndParent, ref OpenAsInfo poainfo);

    [DllImport("user32.dll")]
    public static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool DestroyMenu(IntPtr hmenu);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool InsertMenuW(IntPtr hmenu, uint uPosition, uint uFlags, UIntPtr uIdNewItem,
        string? lpNewItem);

    [DllImport("user32.dll")]
    public static extern int GetMenuItemCount(IntPtr hmenu);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetMenuItemInfoW(IntPtr hmenu, uint item, [MarshalAs(UnmanagedType.Bool)] bool fByPosition,
        ref MenuItemInfo lpmii);

    [DllImport("user32.dll")]
    public static extern uint TrackPopupMenuEx(IntPtr hmenu, uint uFlags, int x, int y, IntPtr hwnd, IntPtr lptpm);
}
