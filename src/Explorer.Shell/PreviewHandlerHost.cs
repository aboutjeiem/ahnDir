using System;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using Explorer.Shell.Interop;

namespace Explorer.Shell;

/// <summary>
/// Hosts a Windows preview handler -- the same component File Explorer's preview pane
/// uses -- inside a window of ours.
/// </summary>
/// <remarks>
/// <para>
/// Which file types can be previewed is whatever the machine has registered: Office
/// registers Excel, Word and PowerPoint handlers, Edge or Acrobat a PDF one, Windows a
/// plain-text one, PowerToys adds code and Markdown. Nothing is bundled.
/// </para>
/// <para>
/// The handler is created out of process first (<c>CLSCTX_LOCAL_SERVER</c>, which runs it
/// in <c>prevhost.exe</c> the way Explorer does), so a crashing handler takes down the
/// surrogate, not this app. In-process creation is the fallback for handlers that only
/// register an in-process server.
/// </para>
/// <para>
/// Not thread-safe. Create, use and dispose an instance on one STA thread that runs a
/// message loop; the caller arranges that.
/// </para>
/// </remarks>
public sealed class PreviewHandlerHost : IDisposable
{
    private const string PreviewHandlerShellEx = "{8895b1c6-b41f-4c1c-a562-0d564250836f}";

    private IPreviewHandler? _handler;
    private IStream? _stream;

    /// <summary>Optional trace of what each preview did, for diagnosing a handler.</summary>
    public static Action<string>? Trace { get; set; }

    /// <summary>Which initialisation interfaces to try, in order. Overridable for diagnosis.</summary>
    public static string[] InitOrder { get; set; } = ["stream", "file", "item"];

    /// <summary>
    /// The CLSID of the preview handler registered for <paramref name="path"/>'s type,
    /// or null when there is none.
    /// </summary>
    /// <remarks>
    /// <c>AssocQueryString</c> follows the same chain Explorer does: the extension, its
    /// ProgID, <c>SystemFileAssociations</c> and the perceived type (so a .csv is shown by
    /// the text previewer even though only "text" registers one).
    /// </remarks>
    public static Guid? FindHandler(string path)
    {
        string extension = System.IO.Path.GetExtension(path);
        if (string.IsNullOrEmpty(extension)) return null;

        uint size = 64;
        var buffer = new StringBuilder((int)size);
        int hr = AssocQueryString(AssocFInitDefaultToStar, AssocStrShellExtension,
            extension, PreviewHandlerShellEx, buffer, ref size);

        return hr == 0 && Guid.TryParse(buffer.ToString(), out Guid clsid) ? clsid : null;
    }

    /// <summary>
    /// Loads <paramref name="path"/> into a new handler drawn as a child of
    /// <paramref name="parent"/>. Returns false when no handler could show it; the host is
    /// then empty and the caller should fall back to its own preview.
    /// </summary>
    public bool Open(string path, IntPtr parent, int width, int height, out string? error)
    {
        Close();
        error = null;

        if (FindHandler(path) is not { } clsid)
        {
            error = "No preview handler registered.";
            return false;
        }

        ShellItemFactory.EnsureComInitializedSta();
        Trace?.Invoke($"open {path} with {clsid}");

        var clock = System.Diagnostics.Stopwatch.StartNew();
        object? instance = Create(clsid);
        Trace?.Invoke($"create {clsid}: {(instance is null ? "failed" : "ok")} {clock.ElapsedMilliseconds} ms");
        if (instance is not IPreviewHandler handler)
        {
            Release(instance);
            error = "The preview handler could not be created.";
            return false;
        }

        try
        {
            if (!Initialize(instance, path))
            {
                Release(instance);
                error = "The preview handler would not take this file.";
                return false;
            }

            _handler = handler;

            var rect = new Rect { Right = Math.Max(1, width), Bottom = Math.Max(1, height) };
            handler.SetWindow(parent, ref rect);
            handler.SetRect(ref rect);
            Trace?.Invoke($"setwindow {width}x{height}: {clock.ElapsedMilliseconds} ms");
            handler.DoPreview();
            Trace?.Invoke($"dopreview: {clock.ElapsedMilliseconds} ms");
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            Trace?.Invoke($"failed after {clock.ElapsedMilliseconds} ms: 0x{ex.HResult:X8} {ex.Message}");
            Close();
            Release(instance);
            return false;
        }
    }

    /// <summary>Resizes the preview to fill the parent's new client size.</summary>
    public void Resize(int width, int height)
    {
        if (_handler is null) return;

        try
        {
            var rect = new Rect { Right = Math.Max(1, width), Bottom = Math.Max(1, height) };
            _handler.SetRect(ref rect);
        }
        catch (Exception)
        {
            // A handler that died out of process: the next Open replaces it.
        }
    }

    /// <summary>Unloads the current file and releases the handler.</summary>
    public void Close()
    {
        var handler = _handler;
        _handler = null;

        if (handler is not null)
        {
            try
            {
                handler.Unload();
            }
            catch (Exception)
            {
                // Best effort: the surrogate may already be gone.
            }

            Release(handler);
        }

        Release(_stream);
        _stream = null;
    }

    public void Dispose() => Close();

    private static object? Create(Guid clsid)
    {
        Guid unknown = IidIUnknown;

        // Out of process first, as Explorer does; then in process.
        foreach (uint context in new[] { ClsctxLocalServer, ClsctxInprocServer })
        {
            if (CoCreateInstance(ref clsid, IntPtr.Zero, context, ref unknown, out object? instance) == 0 &&
                instance is not null)
            {
                return instance;
            }
        }

        return null;
    }

    /// <summary>
    /// Hands the file to the handler through whichever initialisation interface it has.
    /// The path form is tried first: it needs nothing marshalled across the process
    /// boundary and leaves the handler to open the file with the sharing it wants.
    /// </summary>
    private bool Initialize(object instance, string path)
    {
        foreach (string kind in InitOrder)
        {
            int hr = kind switch
            {
                "stream" => InitializeWithStream(instance, path),
                "file" => instance is IInitializeWithFile withFile ? withFile.Initialize(path, StgmRead) : NotSupported,
                "item" => InitializeWithItem(instance, path),
                _ => NotSupported,
            };

            Trace?.Invoke($"init {kind}: {(hr == NotSupported ? "not supported" : $"0x{hr:X8}")}");
            if (hr == 0) return true;
        }

        return false;
    }

    private const int NotSupported = unchecked((int)0x80004002);   // E_NOINTERFACE

    private int InitializeWithStream(object instance, string path)
    {
        if (instance is not IInitializeWithStream withStream) return NotSupported;

        int hr = SHCreateStreamOnFileEx(path, StgmRead | StgmShareDenyNone, 0, false, IntPtr.Zero, out IStream? stream);
        if (hr != 0 || stream is null) return hr != 0 ? hr : -1;

        hr = withStream.Initialize(stream, StgmRead);
        if (hr == 0) _stream = stream;   // must outlive the preview
        else Release(stream);
        return hr;
    }

    private static int InitializeWithItem(object instance, string path)
    {
        if (instance is not IInitializeWithItem withItem) return NotSupported;
        if (ShellItemFactory.TryCreate(path) is not { } item) return -1;

        int hr = withItem.Initialize(item, StgmRead);
        ShellItemFactory.Release(item);
        return hr;
    }

    private static void Release(object? com)
    {
        if (com is not null && Marshal.IsComObject(com))
        {
            try
            {
                Marshal.FinalReleaseComObject(com);
            }
            catch (Exception)
            {
                // Already detached.
            }
        }
    }

    // ---------------------------------------------------------------- interop

    private static readonly Guid IidIUnknown = new("00000000-0000-0000-C000-000000000046");

    private const uint ClsctxInprocServer = 0x1;
    private const uint ClsctxLocalServer = 0x4;
    private const uint StgmRead = 0x0;
    private const uint StgmShareDenyNone = 0x40;
    private const int AssocFInitDefaultToStar = 0x4;
    private const int AssocStrShellExtension = 16;

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [ComImport, Guid("8895b1c6-b41f-4c1c-a562-0d564250836f"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPreviewHandler
    {
        void SetWindow(IntPtr hwnd, ref Rect rect);
        void SetRect(ref Rect rect);
        void DoPreview();
        void Unload();
        void SetFocus();
        void QueryFocus(out IntPtr hwnd);
        [PreserveSig] int TranslateAccelerator(IntPtr msg);
    }

    [ComImport, Guid("b7d14566-0509-4cce-a71f-0a554233bd9b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IInitializeWithFile
    {
        [PreserveSig] int Initialize([MarshalAs(UnmanagedType.LPWStr)] string path, uint mode);
    }

    [ComImport, Guid("b824b49d-22ac-4161-ac8a-9916e8fa3f7f"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IInitializeWithStream
    {
        [PreserveSig] int Initialize(IStream stream, uint mode);
    }

    [ComImport, Guid("7f73be3f-fb79-493c-a6c7-7ee14e245841"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IInitializeWithItem
    {
        [PreserveSig] int Initialize(IShellItem item, uint mode);
    }

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(
        ref Guid clsid, IntPtr outer, uint context, ref Guid iid,
        [MarshalAs(UnmanagedType.IUnknown)] out object? instance);

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int AssocQueryString(
        int flags, int str, string assoc, string? extra, StringBuilder? output, ref uint size);

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateStreamOnFileEx(
        string file, uint mode, uint attributes, [MarshalAs(UnmanagedType.Bool)] bool create,
        IntPtr template, out IStream? stream);
}
