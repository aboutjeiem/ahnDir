using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Explorer.Shell;

namespace Explorer.App.Views;

/// <summary>How a preview handler load ended.</summary>
public enum PreviewLoadResult
{
    Loaded,
    Failed,

    /// <summary>The handler did not answer in time. It may still be busy, or hung.</summary>
    TimedOut,

    /// <summary>A newer load replaced this one before it finished.</summary>
    Superseded,
}

/// <summary>
/// A plain child HWND inside the WPF tree that a Windows preview handler draws into.
/// </summary>
/// <remarks>
/// <para>
/// Every call into the handler runs on a dedicated STA thread with its own dispatcher
/// (<see cref="PreviewThread"/>), never on the UI thread, and the UI thread never waits
/// on that thread without pumping messages. Both rules come from how handlers work: the
/// handler's window is a child of ours, which is owned by the UI thread, so while the
/// handler creates, resizes or destroys that window it sends messages to the UI thread.
/// A UI thread blocked waiting for the handler would deadlock with it -- and the Office
/// previewers run inside the user's own running Excel or Word, so that deadlock froze
/// the user's Excel too.
/// </para>
/// <para>
/// A handler that does not answer within <see cref="LoadTimeout"/> is abandoned along with
/// its thread: the next preview starts on a fresh thread, so one hung handler cannot stall
/// every preview after it.
/// </para>
/// </remarks>
public sealed class PreviewHwndHost : HwndHost
{
    /// <summary>
    /// Long enough for Office to start a previewing EXCEL.EXE from cold, which can take
    /// several seconds on its own.
    /// </summary>
    public static readonly TimeSpan LoadTimeout = TimeSpan.FromSeconds(15);

    private IntPtr _hwnd;
    private bool _sizePending;
    private volatile PreviewHandlerHost? _handler;
    private volatile int _generation;

    public PreviewHwndHost()
    {
        SizeChanged += (_, _) => QueuePushSize();
    }

    /// <summary>
    /// Loads <paramref name="path"/>. A newer call supersedes an older one still in flight.
    /// </summary>
    public async Task<PreviewLoadResult> LoadAsync(string path)
    {
        int generation = ++_generation;
        IntPtr hwnd = _hwnd;
        if (hwnd == IntPtr.Zero) return PreviewLoadResult.Failed;

        (int width, int height) = ClientSize(hwnd);
        var thread = PreviewThread.Current;

        var load = thread.RunAsync(() =>
        {
            // A newer request already queued behind this one: skip the expensive load.
            if (generation != _generation) return false;

            _handler ??= new PreviewHandlerHost();
            bool opened = _handler.Open(path, hwnd, width, height, out _);
            if (opened && generation != _generation)
            {
                _handler.Close();
                return false;
            }

            return opened;
        });

        var finished = await Task.WhenAny(load, Task.Delay(LoadTimeout));
        if (finished != load)
        {
            // Hung or very slow. Give up on this handler and its thread; if it ever comes
            // back, unload it there so nothing lingers in our window.
            var stuck = _handler;
            _handler = null;
            PreviewThread.Abandon(thread);
            _ = load.ContinueWith(_ => { try { stuck?.Close(); } catch (Exception) { } },
                TaskScheduler.Default);
            return PreviewLoadResult.TimedOut;
        }

        if (generation != _generation) return PreviewLoadResult.Superseded;
        if (!load.Result) return PreviewLoadResult.Failed;

        PushSize();   // the host may have been resized while it loaded
        return PreviewLoadResult.Loaded;
    }

    /// <summary>Unloads whatever is shown, without waiting.</summary>
    public void Unload()
    {
        ++_generation;
        var handler = _handler;
        if (handler is not null) _ = PreviewThread.Current.RunAsync(() => { handler.Close(); return true; });
    }

    /// <summary>
    /// Unloads and waits for it, at most <paramref name="timeout"/>, while still pumping
    /// UI messages -- the handler needs them to take its window down. Call before the
    /// window closes, so no handler is left attached to a destroyed window.
    /// </summary>
    public void UnloadAndWait(TimeSpan timeout)
    {
        ++_generation;
        var handler = _handler;
        _handler = null;
        if (handler is null) return;

        var done = PreviewThread.Current.RunAsync(() => { handler.Dispose(); return true; });
        PumpUntil(done, timeout);
    }

    /// <summary>
    /// Tells the handler the new size once the layout has actually moved our window.
    /// </summary>
    /// <remarks>
    /// <para>
    /// SizeChanged is raised while the layout is still being applied, and HwndHost moves
    /// the hosted window during the render pass that follows. Reading the window's client
    /// rect in the event therefore measured the size it had a moment ago: during a drag
    /// the handler trailed one step behind the window, and a single jump -- maximising --
    /// left it at the old size for good, drawn in the top left corner of a window many
    /// times its size.
    /// </para>
    /// <para>
    /// Loaded priority runs after Render, so by then the window has been moved. One
    /// callback is queued at a time, which is what keeps a drag from queueing one per
    /// frame.
    /// </para>
    /// </remarks>
    private void QueuePushSize()
    {
        if (_sizePending) return;

        _sizePending = true;
        Dispatcher.BeginInvoke(() =>
        {
            _sizePending = false;
            PushSize();
        }, DispatcherPriority.Loaded);
    }

    /// <summary>The last size handed to the handler, in pixels. For tests.</summary>
    internal (int Width, int Height) LastPushedSize { get; private set; }

    private void PushSize()
    {
        if (_hwnd == IntPtr.Zero) return;

        (int width, int height) = ClientSize(_hwnd);

        // Recorded before the handler is consulted, so a test can check what the
        // host would have said without a preview handler installed to say it to.
        LastPushedSize = (width, height);

        var handler = _handler;
        if (handler is null) return;
        _ = PreviewThread.Current.RunAsync(() => { handler.Resize(width, height); return true; });
    }

    /// <summary>
    /// The window class the host is built from.
    /// </summary>
    /// <remarks>
    /// It used to be the stock "Static" class, which erases itself white. A preview
    /// handler repaints its own window a frame or two after ours is resized, so every
    /// resize flashed a white band around the preview -- invisible in the light theme,
    /// glaring in the dark one, and left on screen for good whenever the handler was slow
    /// to catch up. This class erases with the same surface colour the card behind it is
    /// painted in, and CS_HREDRAW | CS_VREDRAW makes it do that on every resize. The
    /// colour is read at erase time rather than stored in the class, so switching theme
    /// needs nothing: the erase runs on the UI thread, which owns this window.
    /// </remarks>
    private const string HostClassName = "ahnDirPreviewHost";

    private static bool _classReady;

    /// <summary>Held in a static field: the window class keeps a raw pointer to it.</summary>
    private static readonly WindowProc HostProcDelegate = HostProc;

    private static void EnsureClass()
    {
        if (_classReady) return;

        var description = new WndClassEx
        {
            cbSize = Marshal.SizeOf<WndClassEx>(),
            style = CsHredraw | CsVredraw,
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(HostProcDelegate),
            lpszClassName = HostClassName,
        };

        // Already registered means ready, not failed: the class outlives any one host.
        _classReady = RegisterClassEx(ref description) != 0
            || Marshal.GetLastWin32Error() == ErrorClassAlreadyExists;
    }

    private static IntPtr HostProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
    {
        if (message != WmEraseBkgnd) return DefWindowProc(hwnd, message, wParam, lParam);

        GetClientRect(hwnd, out var rect);
        IntPtr brush = CreateSolidBrush(SurfaceColour());
        FillRect(wParam, ref rect, brush);
        DeleteObject(brush);
        return new IntPtr(1);
    }

    /// <summary>The card's own background, as a COLORREF.</summary>
    private static int SurfaceColour()
    {
        var colour = Application.Current?.TryFindResource("SolidSurfaceBrush") is SolidColorBrush found
            ? found.Color
            : Colors.White;

        return colour.R | (colour.G << 8) | (colour.B << 16);
    }

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        EnsureClass();

        _hwnd = CreateWindowEx(0, _classReady ? HostClassName : "Static", string.Empty,
            WsChild | WsVisible | WsClipChildren | WsClipSiblings,
            0, 0, 1, 1, hwndParent.Handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);

        return new HandleRef(this, _hwnd);
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        // Normally already unloaded by UnloadAndWait. If not, ask without waiting: a
        // blocking wait here is exactly the deadlock described above.
        Unload();
        _handler = null;

        DestroyWindow(hwnd.Handle);
        _hwnd = IntPtr.Zero;
    }

    /// <summary>Runs a nested message loop until the task ends or the time is up.</summary>
    private static void PumpUntil(Task task, TimeSpan timeout)
    {
        if (task.IsCompleted) return;

        try
        {
            var frame = new DispatcherFrame();
            var dispatcher = Dispatcher.CurrentDispatcher;
            var timer = new DispatcherTimer(timeout, DispatcherPriority.Send, (_, _) => frame.Continue = false, dispatcher);
            task.ContinueWith(_ => dispatcher.BeginInvoke(() => frame.Continue = false), TaskScheduler.Default);
            Dispatcher.PushFrame(frame);
            timer.Stop();
        }
        catch (InvalidOperationException)
        {
            // Dispatcher processing is suspended (mid-layout): do not wait at all.
        }
    }

    private static (int Width, int Height) ClientSize(IntPtr hwnd)
    {
        GetClientRect(hwnd, out var rect);
        return (rect.Right - rect.Left, rect.Bottom - rect.Top);
    }

    private const int WsChild = 0x40000000;
    private const int CsVredraw = 0x0001;
    private const int CsHredraw = 0x0002;
    private const uint WmEraseBkgnd = 0x0014;
    private const int ErrorClassAlreadyExists = 1410;
    private const int WsVisible = 0x10000000;
    private const int WsClipChildren = 0x02000000;
    private const int WsClipSiblings = 0x04000000;

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate IntPtr WindowProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClassEx
    {
        public int cbSize;
        public int style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpszMenuName;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpszClassName;
        public IntPtr hIconSm;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassEx(ref WndClassEx description);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DefWindowProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern int FillRect(IntPtr hdc, ref Rect rect, IntPtr brush);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateSolidBrush(int colour);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr handle);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(
        int exStyle, string className, string windowName, int style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hwnd, out Rect rect);
}

/// <summary>
/// The background STA thread, with a WPF dispatcher -- a real message loop -- that the
/// preview handlers live on. Replaced by a fresh one when a handler hangs it.
/// </summary>
internal static class PreviewThread
{
    private static readonly object Gate = new();
    private static Dispatcher? _current;

    public static Dispatcher Current
    {
        get
        {
            lock (Gate) return _current ??= Start();
        }
    }

    /// <summary>
    /// Stops using <paramref name="dispatcher"/>: it is stuck inside a handler call. It is
    /// a background thread, so it does not keep the app alive; the next preview starts a
    /// new one.
    /// </summary>
    public static void Abandon(Dispatcher dispatcher)
    {
        lock (Gate)
        {
            if (ReferenceEquals(_current, dispatcher)) _current = null;
        }
    }

    public static Task<T> RunAsync<T>(this Dispatcher dispatcher, Func<T> work) =>
        dispatcher.InvokeAsync(work).Task;

    private static Dispatcher Start()
    {
        Dispatcher? dispatcher = null;
        using var ready = new System.Threading.ManualResetEventSlim();

        var thread = new System.Threading.Thread(() =>
        {
            dispatcher = Dispatcher.CurrentDispatcher;

            // An exception loose on this thread reaches Dispatcher.Run and ends the
            // process. Here it only ever means one preview failed, so it is recorded
            // and the thread carries on.
            dispatcher.UnhandledException += (_, e) =>
            {
                Diagnostics.CrashLog.Record("preview thread", e.Exception);
                e.Handled = true;
            };

            ready.Set();
            Dispatcher.Run();
        })
        {
            Name = "PreviewHandler",
            IsBackground = true,
        };

        thread.SetApartmentState(System.Threading.ApartmentState.STA);
        thread.Start();
        ready.Wait();
        return dispatcher!;
    }
}
