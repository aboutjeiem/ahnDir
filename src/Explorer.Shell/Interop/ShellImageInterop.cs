using System.Runtime.InteropServices;

namespace Explorer.Shell.Interop;

/// <summary>Raw pixels lifted out of a GDI bitmap, ready to become a BitmapSource.</summary>
/// <remarks>
/// The buffer is top-down BGRA, 4 bytes per pixel, <c>Width * 4</c> stride. Returned as a
/// plain array so this assembly stays free of any WPF reference: converting to an
/// <c>ImageSource</c> is the UI layer's job.
/// </remarks>
public sealed class PixelBuffer(int width, int height, byte[] bgra, bool hasAlpha)
{
    public int Width { get; } = width;
    public int Height { get; } = height;
    public byte[] Bgra { get; } = bgra;

    /// <summary>
    /// False when every alpha byte came back zero and we forced the image opaque.
    /// </summary>
    public bool HasAlpha { get; } = hasAlpha;

    public int Stride => Width * 4;
}

/// <summary>
/// Shell icon and thumbnail extraction.
/// </summary>
/// <remarks>
/// <para>
/// Two very different code paths live here, and keeping them apart is the whole point:
/// </para>
/// <list type="bullet">
/// <item><see cref="TryGetGenericIcon"/> and <see cref="TryGetTypeName"/> use
/// <c>SHGetFileInfo</c> with <c>SHGFI_USEFILEATTRIBUTES</c>, which makes the shell answer
/// from the registry association for a *hypothetical* file of that name. No disk access at
/// all, so the result is per-extension and can be cached once and reused for every row.</item>
/// <item><see cref="TryGetThumbnail"/> uses <c>IShellItemImageFactory</c>, which does real
/// I/O and can invoke a third-party thumbnail provider. That one is per-file, slow,
/// occasionally hangs, and must only ever run on a worker thread.</item>
/// </list>
/// <para>
/// Built-in COM interop (<c>ComImport</c>) is used rather than the source-generated
/// <c>GeneratedComInterface</c>. WPF is not AOT-compatible anyway, so the only thing the
/// generator would buy here is trimming support we cannot use; classic interop keeps the
/// declaration readable. Switching is mechanical if that ever changes.
/// </para>
/// <para>
/// Callers own every handle this class hands back and must release it:
/// <see cref="DestroyIcon"/> for an HICON, <see cref="DeleteObject"/> for an HBITMAP.
/// </para>
/// </remarks>
public static class ShellImageInterop
{
    // ---------------------------------------------------------------- apartment setup

    private const uint CoinitMultithreaded = 0x0;
    private const int SFalse = 1;
    private const int RpcEChangedMode = unchecked((int)0x80010106);

    /// <summary>
    /// Initializes COM for the calling thread as multithreaded.
    /// </summary>
    /// <remarks>
    /// Needed because <c>SHGetFileInfo</c> with <c>SHGFI_ICON</c> is a plain export, not a
    /// COM call, so the CLR never initializes the apartment on our behalf. On a worker
    /// thread that has not yet touched COM the icon extraction can simply fail and return
    /// a null handle, with no error to inspect.
    /// <para>
    /// Safe to call repeatedly: S_FALSE means already initialized, and
    /// RPC_E_CHANGED_MODE means the thread is an STA, which is fine for our purposes.
    /// </para>
    /// </remarks>
    public static bool EnsureComInitialized()
    {
        try
        {
            int hr = CoInitializeEx(IntPtr.Zero, CoinitMultithreaded);
            return hr == 0 || hr == SFalse || hr == RpcEChangedMode;
        }
        catch (Exception)
        {
            return false;
        }
    }

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);

    // ---------------------------------------------------------------- generic icons

    private const uint ShgfiIcon = 0x000000100;
    private const uint ShgfiLargeIcon = 0x000000000;
    private const uint ShgfiSmallIcon = 0x000000001;
    private const uint ShgfiUseFileAttributes = 0x000000010;
    private const uint ShgfiTypeName = 0x000000400;

    private const uint FileAttributeNormal = 0x00000080;
    private const uint FileAttributeDirectory = 0x00000010;

    /// <summary>
    /// Registry-association icon for a hypothetical file with this extension. Touches no
    /// disk, so the result is safe to cache per extension forever.
    /// </summary>
    /// <param name="extension">Extension including the dot, or empty for an unknown file.</param>
    /// <param name="isDirectory">True to get the folder icon instead.</param>
    /// <param name="pixelSize">
    /// Wanted size. Windows keeps association icons in four system image lists -- 16, 32,
    /// 48 and 256 -- and this picks the smallest that is big enough; anything above 48
    /// comes from the jumbo list.
    /// </param>
    /// <remarks>
    /// <para>
    /// Up to 32 px this is one <c>SHGetFileInfo</c> call, which is the cheapest icon
    /// Windows offers and the only one the Details list ever needs. Above that the call
    /// only answers with a 32 px icon, which is exactly what made an extra-large tile look
    /// like a blurred thumbnail of a folder: the way to a real 48 or 256 px icon is to ask
    /// for the system icon index and then pull that index out of the matching system image
    /// list, which is what File Explorer itself draws from.
    /// </para>
    /// <para>
    /// The image list handle belongs to the shell and is shared by every process on the
    /// desktop. It is never released here -- freeing it would take the icons away from
    /// everything else -- and the HICON that comes out of it is a copy, which the caller
    /// destroys as usual.
    /// </para>
    /// </remarks>
    public static bool TryGetGenericIcon(string extension, bool isDirectory, int pixelSize, out IntPtr hIcon)
    {
        hIcon = IntPtr.Zero;

        string pseudoPath = isDirectory ? "folder" : "file" + extension;
        uint attributes = isDirectory ? FileAttributeDirectory : FileAttributeNormal;

        try
        {
            var info = default(ShFileInfo);
            uint structSize;
            unsafe { structSize = (uint)sizeof(ShFileInfo); }

            if (pixelSize <= 32)
            {
                uint flags = ShgfiIcon | ShgfiUseFileAttributes
                             | (pixelSize <= 16 ? ShgfiSmallIcon : ShgfiLargeIcon);

                IntPtr result = SHGetFileInfoW(pseudoPath, attributes, ref info, structSize, flags);
                if (result == IntPtr.Zero || info.hIcon == IntPtr.Zero) return false;

                hIcon = info.hIcon;
                return true;
            }

            IntPtr indexed = SHGetFileInfoW(
                pseudoPath, attributes, ref info, structSize,
                ShgfiSysIconIndex | ShgfiUseFileAttributes);

            if (indexed == IntPtr.Zero) return false;

            int list = pixelSize <= 48 ? ShilExtraLarge : ShilJumbo;
            var iid = IidImageList;

            // The image list is asked for as IImageList, but an HIMAGELIST and an
            // IImageList* are the same pointer to the shell, so it can go straight to the
            // comctl32 export without declaring the interface at all.
            if (SHGetImageList(list, in iid, out IntPtr images) != 0 || images == IntPtr.Zero)
                return false;

            IntPtr icon = ImageList_GetIcon(images, info.iIcon, IldTransparent);
            if (icon == IntPtr.Zero) return false;

            hIcon = icon;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private const uint ShgfiSysIconIndex = 0x000004000;
    private const int ShilExtraLarge = 0x2;
    private const int ShilJumbo = 0x4;
    private const uint IldTransparent = 0x00000001;

    private static readonly Guid IidImageList = new("46EB5926-582E-4017-9FDF-E8998DAA0950");

    [DllImport("shell32.dll")]
    private static extern int SHGetImageList(int imageList, in Guid riid, out IntPtr handle);

    [DllImport("comctl32.dll")]
    private static extern IntPtr ImageList_GetIcon(IntPtr imageList, int index, uint flags);

    /// <summary>
    /// The shell type description ("PNG image", "Text Document") for an extension, from
    /// the registry association. No disk access; cache it per extension.
    /// </summary>
    public static bool TryGetTypeName(string extension, bool isDirectory, out string typeName)
    {
        typeName = string.Empty;

        string pseudoPath = isDirectory ? "folder" : "file" + extension;
        uint attributes = isDirectory ? FileAttributeDirectory : FileAttributeNormal;

        try
        {
            var info = default(ShFileInfo);
            uint structSize;
            unsafe { structSize = (uint)sizeof(ShFileInfo); }

            IntPtr result = SHGetFileInfoW(
                pseudoPath, attributes, ref info, structSize,
                ShgfiTypeName | ShgfiUseFileAttributes);

            if (result == IntPtr.Zero) return false;

            unsafe
            {
                // A fixed-size buffer in a local struct is already pinned, so it converts
                // to char* directly; a `fixed` statement here would be an error.
                var span = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(info.szTypeName);
                if (span.IsEmpty) return false;
                typeName = new string(span);
            }

            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    // ---------------------------------------------------------------- thumbnails

    /// <summary>Flags for <see cref="TryGetThumbnail"/>.</summary>
    [Flags]
    public enum ThumbnailFlags
    {
        ResizeToFit = 0x00,
        BiggerSizeOk = 0x01,
        MemoryOnly = 0x02,
        IconOnly = 0x04,
        ThumbnailOnly = 0x08,
        InCacheOnly = 0x10,
        ScaleUp = 0x100,
    }

    private static readonly Guid IidShellItemImageFactory =
        new("bcc18b79-ba16-442f-80c4-8a59c30c463b");

    /// <summary>
    /// Per-file image from the shell: a real thumbnail for media and documents, or the
    /// file's own embedded icon for an executable or shortcut.
    /// </summary>
    /// <remarks>
    /// Does real I/O and may run third-party provider code in-process. Never call this
    /// from the UI thread, and never without a cancellation story around it: an offline
    /// cloud file or a wedged provider can block for seconds.
    /// </remarks>
    public static bool TryGetThumbnail(string path, int pixelSize, ThumbnailFlags flags, out IntPtr hBitmap)
    {
        hBitmap = IntPtr.Zero;
        object? factoryObject = null;

        try
        {
            int hr = SHCreateItemFromParsingName(path, IntPtr.Zero, in IidShellItemImageFactory, out factoryObject);
            if (hr != 0 || factoryObject is not IShellItemImageFactory factory) return false;

            var size = new Size { cx = pixelSize, cy = pixelSize };
            hr = factory.GetImage(size, (int)flags, out IntPtr bitmap);

            if (hr != 0 || bitmap == IntPtr.Zero) return false;

            hBitmap = bitmap;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            if (factoryObject is not null && Marshal.IsComObject(factoryObject))
                Marshal.FinalReleaseComObject(factoryObject);
        }
    }

    // ---------------------------------------------------------------- bitmap reading

    private const int BiRgb = 0;
    private const uint DibRgbColors = 0;

    /// <summary>
    /// Copies an HBITMAP into a managed top-down BGRA buffer.
    /// </summary>
    /// <remarks>
    /// We read the DIB bits by hand instead of using
    /// <c>Imaging.CreateBitmapSourceFromHBitmap</c> because that helper interprets a
    /// 32bpp bitmap as Bgr32 and throws the alpha channel away, which leaves black boxes
    /// around every rounded or transparent thumbnail.
    /// <para>
    /// Some thumbnail providers also return a fully opaque image with every alpha byte set
    /// to zero. Taken literally that renders as nothing at all, so a buffer with no alpha
    /// information is forced opaque rather than trusted.
    /// </para>
    /// </remarks>
    public static PixelBuffer? TryReadBitmap(IntPtr hBitmap)
    {
        if (hBitmap == IntPtr.Zero) return null;

        IntPtr screenDc = IntPtr.Zero;
        try
        {
            var bitmap = default(BitmapStruct);
            if (GetObject(hBitmap, Marshal.SizeOf<BitmapStruct>(), ref bitmap) == 0) return null;

            int width = bitmap.bmWidth;
            int height = bitmap.bmHeight;
            if (width <= 0 || height <= 0 || width > 4096 || height > 4096) return null;

            screenDc = GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero) return null;

            var info = new BitmapInfo
            {
                biSize = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                biWidth = width,
                // Negative height asks GDI for a top-down buffer, matching WPF's layout.
                biHeight = -height,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = BiRgb,
            };

            byte[] buffer = new byte[width * height * 4];
            int scanLines = GetDIBits(screenDc, hBitmap, 0, (uint)height, buffer, ref info, DibRgbColors);
            if (scanLines == 0) return null;

            bool hasAlpha = false;
            for (int i = 3; i < buffer.Length; i += 4)
            {
                if (buffer[i] == 0) continue;
                hasAlpha = true;
                break;
            }

            if (!hasAlpha)
            {
                for (int i = 3; i < buffer.Length; i += 4)
                    buffer[i] = 0xFF;
            }

            return new PixelBuffer(width, height, buffer, hasAlpha);
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            if (screenDc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    // ---------------------------------------------------------------- declarations

    /// <summary>
    /// SHFILEINFOW. CharSet.Unicode is required: without it the marshaller sizes the
    /// inline char buffers at one byte per character, and every consumer that asks
    /// Marshal.SizeOf for cbFileInfo then passes half the real size. The shell accepts
    /// the call and writes a truncated, misaligned type name. Use sizeof() instead,
    /// which reports the true 696-byte blittable layout.
    /// </summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private unsafe struct ShFileInfo
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        public fixed char szDisplayName[260];
        public fixed char szTypeName[80];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Size
    {
        public int cx;
        public int cy;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapStruct
    {
        public int bmType;
        public int bmWidth;
        public int bmHeight;
        public int bmWidthBytes;
        public ushort bmPlanes;
        public ushort bmBitsPixel;
        public IntPtr bmBits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    /// <summary>
    /// BITMAPINFO: the header followed by a colour table. We always ask for 32bpp BI_RGB,
    /// which uses no palette, but GDI still reads the trailing entry so it stays declared.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
        public uint firstPaletteEntry;
    }

    [ComImport]
    [Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(Size size, int flags, out IntPtr phbm);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = false)]
    private static extern IntPtr SHGetFileInfoW(
        string pszPath, uint dwFileAttributes, ref ShFileInfo psfi, uint cbFileInfo, uint uFlags);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(
        string pszPath, IntPtr pbc, in Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out object? ppv);

    [DllImport("gdi32.dll", SetLastError = false)]
    private static extern int GetObject(IntPtr hgdiobj, int cbBuffer, ref BitmapStruct lpvObject);

    [DllImport("gdi32.dll", SetLastError = false)]
    private static extern int GetDIBits(
        IntPtr hdc, IntPtr hbm, uint start, uint cLines, byte[] lpvBits, ref BitmapInfo lpbmi, uint usage);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    public static extern bool DeleteObject(IntPtr hObject);

    [DllImport("user32.dll")]
    public static extern bool DestroyIcon(IntPtr hIcon);
}
