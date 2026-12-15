using System.Runtime.InteropServices;

namespace Explorer.Shell.Interop;

/// <summary>
/// A property's identity: the set it belongs to and its number within that set.
/// </summary>
/// <remarks>
/// The shell's answer to "what is this item's size" goes through the property system, not
/// through a method per value, so reading one needs its key. Laid out exactly as
/// <c>PROPERTYKEY</c>: a GUID then a 32-bit id, passed by value.
/// </remarks>
[StructLayout(LayoutKind.Sequential)]
public struct PropertyKey
{
    public Guid FormatId;
    public uint PropertyId;

    public PropertyKey(Guid formatId, uint propertyId)
    {
        FormatId = formatId;
        PropertyId = propertyId;
    }
}

/// <summary>
/// <c>IShellItem2</c>: an item that can also be asked for its properties.
/// </summary>
/// <remarks>
/// Every item the shell hands out implements this; it is how a file inside a zip reports a
/// size and a date, which <see cref="IShellItem"/> alone cannot be asked for. Declared in
/// full vtable order, <see cref="IShellItem"/>'s five methods repeated first, for the
/// reason given on that interface: a <c>ComImport</c> interface *is* the vtable, so a
/// missing or reordered slot calls the wrong function at runtime rather than failing to
/// compile.
/// </remarks>
[ComImport]
[Guid("7e9fb0d3-919f-4307-ab2e-9b1860310c93")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IShellItem2
{
    // ---- IShellItem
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

    // ---- IShellItem2
    [PreserveSig]
    int GetPropertyStore(uint flags, in Guid riid, out IntPtr ppv);

    [PreserveSig]
    int GetPropertyStoreWithCreateObject(uint flags, IntPtr punkCreateObject, in Guid riid, out IntPtr ppv);

    [PreserveSig]
    int GetPropertyStoreForKeys(IntPtr rgKeys, uint cKeys, uint flags, in Guid riid, out IntPtr ppv);

    [PreserveSig]
    int GetPropertyDescriptionList(in PropertyKey keyType, in Guid riid, out IntPtr ppv);

    [PreserveSig]
    int Update(IntPtr pbc);

    [PreserveSig]
    int GetProperty(in PropertyKey key, IntPtr ppropvar);

    [PreserveSig]
    int GetCLSID(in PropertyKey key, out Guid pclsid);

    [PreserveSig]
    int GetFileTime(in PropertyKey key, out long pft);

    [PreserveSig]
    int GetInt32(in PropertyKey key, out int pi);

    [PreserveSig]
    int GetString(in PropertyKey key, out IntPtr ppsz);

    [PreserveSig]
    int GetUInt32(in PropertyKey key, out uint pui);

    [PreserveSig]
    int GetUInt64(in PropertyKey key, out ulong pull);

    [PreserveSig]
    int GetBool(in PropertyKey key, out int pf);
}

/// <summary>Walks the children of a shell container, one item at a time.</summary>
/// <remarks>
/// <c>Next</c> is declared for a single item per call rather than for an array: asking for
/// one keeps the marshalling to a single interface pointer, and the callers here read a
/// listing once and are not in a hurry.
/// </remarks>
[ComImport]
[Guid("70629033-e363-4a28-a567-0db78006e6d7")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IEnumShellItems
{
    [PreserveSig]
    int Next(uint celt, out IntPtr rgelt, out uint pceltFetched);

    [PreserveSig]
    int Skip(uint celt);

    [PreserveSig]
    int Reset();

    [PreserveSig]
    int Clone(out IEnumShellItems ppenum);
}

/// <summary>Attribute bits and property keys the archive listing asks the shell for.</summary>
public static class ShellAttributes
{
    /// <summary>SFGAO_FOLDER: the item has children and can be browsed into.</summary>
    public const uint Folder = 0x20000000;

    /// <summary>SFGAO_STREAM: the item is a file, byte for byte, on disk.</summary>
    /// <remarks>
    /// Folder *and* Stream together is what makes an archive an archive: a file that the
    /// shell can also walk into. A directory is Folder without Stream, an ordinary file
    /// Stream without Folder. This is the test File Explorer itself uses, which is why it
    /// needs no list of extensions and neither do we -- whatever this Windows can open
    /// (zip and cab always, 7z, rar and tar since Windows 11 23H2, anything a third-party
    /// namespace extension adds) answers yes, and nothing else does.
    /// </remarks>
    public const uint Stream = 0x00400000;

    /// <summary>BHID_EnumItems: bind an item to an enumerator over its children.</summary>
    public static readonly Guid BhidEnumItems = new("94f60519-2850-4924-aa5a-d15e84868039");

    public static readonly Guid IidEnumShellItems = new("70629033-e363-4a28-a567-0db78006e6d7");

    /// <summary>System.Size, in bytes. For an item in an archive, its size unpacked.</summary>
    public static readonly PropertyKey Size = new(new Guid("b725f130-47ef-101a-a5f1-02608c9eebac"), 12);

    /// <summary>System.DateModified, as a FILETIME.</summary>
    public static readonly PropertyKey DateModified = new(new Guid("b725f130-47ef-101a-a5f1-02608c9eebac"), 14);
}
