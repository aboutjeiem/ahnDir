using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Explorer.App.Settings;
using Explorer.App.ViewModels;
using Explorer.Core.Model;
using Explorer.Core.Office;
using Explorer.Core.Util;
using Explorer.Shell;

namespace Explorer.App.Views;

/// <summary>
/// Quick Look: Space on a file shows it here without opening an app.
/// </summary>
/// <remarks>
/// <para>
/// Four ways to show a file, tried in order: pictures are decoded by WPF; anything with a
/// Windows preview handler (Office documents, PDF, text and code, whatever the machine has
/// registered) is drawn by that handler; other small text files are shown as text; the
/// rest get a large icon and their size and date.
/// </para>
/// <para>
/// The window never takes the keyboard -- not when it opens, and not when it is clicked
/// (see <see cref="MouseActivateHook"/>). That is what lets the arrow keys keep moving
/// through the file list with the preview following along, and it is why Space and Esc
/// close it: those keys are still the file list's. Closing destroys the window for real
/// (while the owner remembers its bounds) so no hidden owned HWND lingers in DWM or
/// Windows taskbar hover previews.
/// </para>
/// </remarks>
public partial class QuickLookWindow : Window
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".jpe", ".jfif", ".gif", ".bmp", ".dib", ".tif", ".tiff",
        ".ico", ".webp", ".heic", ".heif", ".avif", ".jxr", ".wdp",
    };

    /// <summary>Video, played by <c>MediaElement</c> with whatever codecs Windows has.</summary>
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4v", ".mov", ".wmv", ".avi", ".mkv", ".webm", ".3gp", ".3g2", ".mpg", ".mpeg",
        ".ts", ".m2ts", ".mts", ".asf",
    };

    /// <summary>Audio, the same way.</summary>
    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".wav", ".m4a", ".aac", ".wma", ".flac", ".ogg", ".oga", ".opus", ".aiff", ".aif", ".mid", ".midi",
    };

    /// <summary>
    /// Extensions always shown with the built-in text view instead of a shell preview
    /// handler. Log files are often large or actively written to, which causes WebView2
    /// handlers (such as PowerToys Monaco) to render blank or lock up.
    /// </summary>
    private static readonly HashSet<string> DirectTextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".log",
    };

    /// <summary>
    /// shell32's own plain-text previewer, which we decline in favour of the built-in
    /// text view.
    /// </summary>
    /// <remarks>
    /// It paints its page white whatever the system theme is, and being another process's
    /// window there is nothing this end can do about that: a .bat in the dark theme was a
    /// sheet of white in a dark window. It also refuses the wheel until it has the
    /// keyboard focus, which Quick Look deliberately never gives it. The built-in view
    /// shows the same thing -- plain text, no highlighting -- in the right colours, scrolls
    /// on the wheel, and reads the encoding the same way.
    /// <para>
    /// Which extensions land here is per machine: with PowerToys installed, .txt, .cs and
    /// .json go to its Monaco handler (which does follow the theme) and only .bat and .cmd
    /// fall back to this one, because Monaco does not register for them. Without
    /// PowerToys, every plain-text extension comes here. Matching on the handler rather
    /// than on a list of extensions is what makes both machines behave the same.
    /// </para>
    /// </remarks>
    internal static readonly Guid WindowsTextPreviewer = new("1531d583-8375-4d3f-b5fb-d23bbd169f22");

    /// <summary>
    /// Markdown, drawn by the app (<see cref="MarkdownRenderer"/>) rather than a preview
    /// handler, so the outline beside it can scroll the document.
    /// </summary>
    private static readonly HashSet<string> MarkdownExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".md", ".markdown", ".mdown", ".mkd", ".mkdn",
    };

    /// <summary>Whether the outline is shown beside Markdown; kept for the session.</summary>
    private static bool _outlineShown = true;

    private IReadOnlyList<MarkdownHeading> _headings = [];
    private System.Windows.Controls.ScrollViewer? _markdownScroll;

    /// <summary>
    /// Set while the outline itself scrolls the document, so the scroll does not move the
    /// outline's marker back to whatever heading happens to sit at the top.
    /// </summary>
    private MarkdownHeading? _jumpTarget;

    /// <summary>Files read as text when no handler is registered, up to this many bytes.</summary>
    private const int TextPreviewBytes = 256 * 1024;

    /// <summary>
    /// Pictures are first decoded no wider than this, which fills any window. Zooming in past
    /// it decodes the picture again at full size, up to <see cref="MaxFullWidth"/>.
    /// </summary>
    private const int MaxDecodeWidth = 2560;

    /// <summary>The widest a picture is ever decoded: 16k pixels, about 1 GB for a square one.</summary>
    private const int MaxFullWidth = 16384;

    /// <summary>One wheel notch multiplies the zoom by this.</summary>
    private const double ZoomStep = 1.2;

    /// <summary>The most a picture is shown at, in screen pixels per picture pixel.</summary>
    private const double MaxPixelZoom = 32;

    /// <summary>Zoom relative to the fitted size: 1 is fitted, 2 twice that.</summary>
    private double _zoom = 1;

    /// <summary>The picture's own width in pixels, whatever it was decoded at.</summary>
    private int _pixelWidth;

    /// <summary>True once the picture on show is decoded at its full width (or as wide as allowed).</summary>
    private bool _fullDecode;

    private bool _decodingFull;

    // ---- media
    /// <summary>The volume chosen, kept for the next file (and the session).</summary>
    private static double _volume = 0.8;
    private static bool _muted;

    /// <summary>Moves the seek bar while playing, and only then: stopped while paused.</summary>
    private readonly DispatcherTimer _mediaClock = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private bool _mediaReady;
    private bool _playing;
    private bool _isVideo;
    private bool _updatingSeekBar;
    private int _mediaGeneration;

    /// <summary>
    /// The player for both video and audio. A MediaElement in manual mode opens a video when
    /// paused but never an audio-only file, so a song never learned its length; MediaPlayer
    /// opens anything on Open, and a video's frames are drawn from it into an Image.
    /// </summary>
    private readonly MediaPlayer _player = new();
    private VideoDrawing? _frames;
    private DateTime _openStarted;

    /// <summary>How long to keep asking for frames while a file opens before giving up on it.</summary>
    private static readonly TimeSpan OpenTimeout = TimeSpan.FromSeconds(20);
    private bool _hasMedia;
    private Point? _dragFrom;
    private Vector _shiftAtDrag;

    private ArchiveOutline? _outline;
    private XlsxWorkbook? _workbook;
    private FsEntry? _entry;
    private int _generation;
    private HwndSource? _hwndSource;

    static QuickLookWindow()
    {
        // Diagnosis aids: EXPLORER_PREVIEW_LOG=<file> traces every handler call,
        // EXPLORER_PREVIEW_INIT=stream,file,item changes the initialisation order.
        string? log = Environment.GetEnvironmentVariable("EXPLORER_PREVIEW_LOG");
        if (!string.IsNullOrWhiteSpace(log))
        {
            PreviewHandlerHost.Trace = line =>
            {
                try { File.AppendAllText(log, $"{DateTime.Now:HH:mm:ss.fff} {line}{Environment.NewLine}"); }
                catch (Exception) { }
            };
        }

        string? order = Environment.GetEnvironmentVariable("EXPLORER_PREVIEW_INIT");
        if (!string.IsNullOrWhiteSpace(order))
            PreviewHandlerHost.InitOrder = order.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    public QuickLookWindow()
    {
        InitializeComponent();
        _mediaClock.Tick += (_, _) => MediaClockTick();
        _player.MediaOpened += Player_MediaOpened;
        _player.MediaFailed += Player_MediaFailed;
        _player.MediaEnded += Player_MediaEnded;
        VolumeBar.Value = _volume;
        SyncMuteButton();
        SourceInitialized += (_, _) =>
        {
            IntPtr handle = new WindowInteropHelper(this).Handle;
            WindowBackdrop.TrySetDarkTitleBar(handle, App.IsDark);
            _hwndSource = HwndSource.FromHwnd(handle);
            _hwndSource?.AddHook(MouseActivateHook);
        };
    }

    /// <summary>Raised when the user closes the preview from inside it (Space, Esc, ×).</summary>
    public event Action? Dismissed;

    private const int WmMouseActivate = 0x0021;

    /// <summary>MA_NOACTIVATE: handle the click, but do not activate this window.</summary>
    private const int MaNoActivate = 3;

    /// <summary>
    /// Refuses the activation a click would otherwise bring, so the keyboard stays with
    /// the file list.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Opening without activation is only half of it: the first click inside the preview
    /// used to make this the active window, and from that moment the arrow keys stopped
    /// paging through files and Space stopped closing the preview -- the two things this
    /// window is built around. Worse for a document: keyboard input follows the active
    /// top-level window, and inside an active preview it lands in the handler's own child
    /// window (a PDF viewer, Word, Excel), which never passes it to WPF. So the preview
    /// sat there with no way to close it but the mouse.
    /// </para>
    /// <para>
    /// Refusing the activation fixes all of that at the source and costs nothing a
    /// preview needs: the click still reaches whatever was clicked, the wheel still
    /// zooms and scrolls, the window still drags and resizes. What it gives up is typing
    /// into the preview -- selecting text in a document, scrolling a PDF with the arrow
    /// keys -- which was never this window's job.
    /// </para>
    /// <para>
    /// A click arriving while another application is in front still brings this one
    /// forward, by activating the owner rather than this window. Deferred, because
    /// activating anything while Windows is asking what to do about a click is a good way
    /// to re-enter this handler. Only when the window in front belongs to another
    /// application, though: a preview handler can take the focus for itself -- a click
    /// inside an Excel preview does -- and that leaves the owner inactive just the same.
    /// Acting on an inactive owner alone made every second click inside the preview throw
    /// the focus back to the file list and the one after it hand it over again, on and on.
    /// </para>
    /// </remarks>
    private IntPtr MouseActivateHook(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message != WmMouseActivate) return IntPtr.Zero;

        if (Owner is not null && ShouldRaiseOwner(Owner.IsActive, ForegroundProcessId()))
            Dispatcher.BeginInvoke(() => { if (IsVisible) Owner?.Activate(); });

        handled = true;
        return MaNoActivate;
    }

    /// <summary>
    /// Whether a click on this window should bring the owner forward: only when the
    /// window in front of everything belongs to another application. An inactive owner on
    /// its own is not enough, because the preview handler takes the focus itself.
    /// </summary>
    internal static bool ShouldRaiseOwner(bool ownerActive, uint foregroundProcessId) =>
        !ownerActive && foregroundProcessId != 0 &&
        foregroundProcessId != (uint)Environment.ProcessId;

    /// <summary>The process behind the window in front, or 0 when there is none.</summary>
    private static uint ForegroundProcessId()
    {
        IntPtr front = GetForegroundWindow();
        if (front == IntPtr.Zero) return 0;

        _ = GetWindowThreadProcessId(front, out uint processId);
        return processId;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    /// <summary>The file on show, or null.</summary>
    public FsEntry? Entry => _entry;

    /// <summary>Which view is showing: handler, image, archive, sheet, text, info, loading or none. For tests.</summary>
    public string CurrentView =>
        HandlerHost.Visibility == Visibility.Visible ? "handler" :
        ImageHost.Visibility == Visibility.Visible ? "image" :
        MediaHost.Visibility == Visibility.Visible ? "media" :
        ArchiveHost.Visibility == Visibility.Visible ? "archive" :
        SheetHost.Visibility == Visibility.Visible ? "sheet" :
        TextView.Visibility == Visibility.Visible ? "text" :
        MarkdownHost.Visibility == Visibility.Visible ? "markdown" :
        InfoView.Visibility == Visibility.Visible ? "info" :
        LoadingText.Visibility == Visibility.Visible ? "loading" : "none";

    /// <summary>True once a preview handler reported it is drawing. For tests.</summary>
    public bool HandlerLoaded { get; private set; }

    /// <summary>What is inside the archive on show, or null when the file is not one.</summary>
    public ArchiveListing? Archive { get; private set; }

    /// <summary>The archive's rows and which of them are open, or null. For tests.</summary>
    public ArchiveOutline? ArchiveRows => _outline;

    /// <summary>The workbook on show, read by the app itself, or null. For tests.</summary>
    public XlsxWorkbook? Workbook => _workbook;

    /// <summary>Which of its sheets is on show, or -1. For tests.</summary>
    public int SheetIndex => _workbook is null ? -1 : SheetTabList.SelectedIndex;

    /// <summary>
    /// Whether to hand a spreadsheet to the Office preview handler rather than reading it
    /// here. The setting lives in the main window; a window made without it (a test) reads
    /// the workbook itself, which is the default.
    /// </summary>
    public Func<bool> PreferExcelHandler { get; set; } = () => false;

    /// <summary>
    /// Raised by the extract button, with where the user chose to put the contents. The
    /// window does not run the operation itself: a copy belongs to the panel, which owns
    /// the progress toast, the history entry and the refresh that shows the result.
    /// </summary>
    public event Action<FsEntry, ArchiveExtractTo>? ExtractRequested;

    /// <summary>Shows <paramref name="entry"/>, replacing whatever was shown.</summary>
    public void ShowEntry(FsEntry? entry)
    {
        if (entry is not null && _entry is not null &&
            string.Equals(entry.FullPath, _entry.FullPath, StringComparison.OrdinalIgnoreCase) &&
            entry.LastWriteUtc == _entry.LastWriteUtc)
        {
            return;   // same file, same version: nothing to redo
        }

        _entry = entry;
        int generation = ++_generation;

        // For the crash log: a stack from the preview thread never says which file
        // provoked it, and a preview that kills the app is the hardest kind to repeat.
        Diagnostics.CrashLog.Context = entry is null ? null : "preview " + entry.FullPath;

        HideAllViews();

        if (entry is null)
        {
            Title = Loc.Text("S_QuickLook_Title");
            NameText.Text = "Nothing selected";
            InfoText.Text = string.Empty;
            OpenButton.IsEnabled = false;
            return;
        }

        Title = entry.Name;
        NameText.Text = entry.Name;
        InfoText.Text = Describe(entry);
        OpenButton.IsEnabled = true;

        if (entry.IsDirectory)
        {
            ShowInfo(entry, "Folder");
            return;
        }

        string extension = Path.GetExtension(entry.Name);

        // Asked once: the lookup is a registry query, and two branches below need it.
        var handler = PreviewHandlerHost.FindHandler(entry.FullPath);

        if (ImageExtensions.Contains(extension))
            _ = ShowImageAsync(entry, generation);
        else if (VideoExtensions.Contains(extension) || AudioExtensions.Contains(extension))
            ShowMedia(entry, generation, VideoExtensions.Contains(extension));
        else if (DirectTextExtensions.Contains(extension))
            _ = ShowTextOrInfoAsync(entry, generation);
        else if (MarkdownExtensions.Contains(extension))
            _ = ShowMarkdownAsync(entry, generation);
        else if (XlsxReader.CanRead(entry.FullPath) && (!PreferExcelHandler() || handler is null))
            _ = ShowSheetAsync(entry, generation);
        else if (handler is { } clsid && clsid != WindowsTextPreviewer)
            _ = ShowHandlerAsync(entry, generation);
        else if (ArchiveBrowser.IsArchive(entry.FullPath))
            _ = ShowArchiveAsync(entry, generation);
        else
            _ = ShowTextOrInfoAsync(entry, generation);
    }

    /// <summary>Unloads the preview, so no file stays open while the window is hidden.</summary>
    public void Clear()
    {
        _entry = null;
        ++_generation;
        Diagnostics.CrashLog.Context = null;
        HideAllViews();
    }

    /// <summary>Closes the preview window and destroys its HWND.</summary>
    public void CloseForGood() => Close();

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel) return;

        // Unload any active preview handler while the UI thread can still pump messages
        // and release media/file handles before WPF destroys the child HWND.
        Clear();
        ShutdownPreview();
    }

    protected override void OnClosed(EventArgs e)
    {
        _hwndSource?.RemoveHook(MouseActivateHook);
        _hwndSource = null;

        _mediaClock.Stop();
        _player.MediaOpened -= Player_MediaOpened;
        _player.MediaFailed -= Player_MediaFailed;
        _player.MediaEnded -= Player_MediaEnded;

        base.OnClosed(e);
    }

    // ---------------------------------------------------------------- the four views

    private async Task ShowImageAsync(FsEntry entry, int generation)
    {
        LoadingText.Visibility = Visibility.Visible;

        var (bitmap, pixelWidth) = await Task.Run(() => DecodeImage(entry.FullPath, MaxDecodeWidth));
        if (generation != _generation) return;

        LoadingText.Visibility = Visibility.Collapsed;

        if (bitmap is null)
        {
            // A format WPF has no codec for (HEIC without the extension, say): the shell
            // may still have a handler or a thumbnail.
            if (PreviewHandlerHost.FindHandler(entry.FullPath) is not null) await ShowHandlerAsync(entry, generation);
            else ShowInfo(entry, "No preview for this picture format");
            return;
        }

        _pixelWidth = pixelWidth;
        _fullDecode = bitmap.PixelWidth >= Math.Min(pixelWidth, MaxFullWidth);
        _decodingFull = false;
        ImageView.Source = bitmap;
        ImageHost.Visibility = Visibility.Visible;
        ResetZoom();
    }

    /// <summary>
    /// Decodes a picture no wider than <paramref name="maxWidth"/>; returns it and the
    /// picture's own width, or null when WPF has no codec for it.
    /// </summary>
    private static (BitmapSource? Bitmap, int PixelWidth) DecodeImage(string path, int maxWidth)
    {
        try
        {
            // Read the size first, so a large picture is decoded straight to screen size
            // instead of to its full resolution.
            int width;
            using (var probe = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                var frame = BitmapFrame.Create(probe, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
                width = frame.PixelWidth;
            }

            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;   // read now, then let go of the file
            bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bitmap.UriSource = new Uri(path);
            if (width > maxWidth) bitmap.DecodePixelWidth = maxWidth;
            bitmap.EndInit();
            bitmap.Freeze();
            return (bitmap, width);
        }
        catch (Exception)
        {
            return (null, 0);
        }
    }

    // ---------------------------------------------------------------- video and audio

    /// <summary>
    /// Whether a video or song starts playing once it opens (the setting). Off by default,
    /// so a window made without it -- a test -- stays quiet; the main window passes the setting.
    /// </summary>
    public Func<bool> AutoPlay { get; set; } = () => false;

    /// <summary>True while a video or song is playing. For tests.</summary>
    public bool IsPlaying => _playing;

    /// <summary>True once the file opened and its length is known. For tests.</summary>
    public bool MediaReady => _mediaReady;

    public TimeSpan MediaPosition => _mediaReady ? _player.Position : TimeSpan.Zero;

    public TimeSpan MediaDuration =>
        _mediaReady && _player.NaturalDuration.HasTimeSpan ? _player.NaturalDuration.TimeSpan : TimeSpan.Zero;

    /// <summary>The volume, 0..1, remembered for the session. The self-test sets 0 to stay silent.</summary>
    public double MediaVolume
    {
        get => _volume;
        set => VolumeBar.Value = Math.Clamp(value, 0, 1);
    }

    /// <summary>
    /// Opens the file without playing it. A video comes to rest on its first frame (that is
    /// what scrubbing is for); a song shows its cover from the shell and its name.
    /// </summary>
    private void ShowMedia(FsEntry entry, int generation, bool video)
    {
        _isVideo = video;
        _mediaGeneration = generation;
        _mediaReady = false;
        _playing = false;

        MediaHost.Visibility = Visibility.Visible;
        LoadingText.Visibility = video ? Visibility.Visible : Visibility.Collapsed;
        AudioArt.Visibility = video ? Visibility.Collapsed : Visibility.Visible;
        AudioIcon.Entry = video ? null : entry;
        AudioTitle.Text = Path.GetFileNameWithoutExtension(entry.Name);
        PositionText.Text = DurationText.Text = "0:00";
        SetSeekBar(0, 1);
        SyncPlayButton();

        // A video's frames are drawn from the player; the drawing takes the frames' size once
        // it is known. A song has none, and gets no drawing.
        if (video)
        {
            _frames = new VideoDrawing { Player = _player, Rect = new Rect(0, 0, 1, 1) };
            VideoView.Source = new DrawingImage(_frames);
        }

        // Scrubbing (a frame drawn when a paused video is moved) only for video: with it on,
        // an audio-only file waits for a frame that never comes, and a song never reported
        // opening -- a wav took 5 s, an mp3 never did.
        _player.ScrubbingEnabled = video;
        _player.Volume = _muted ? 0 : _volume;
        _player.Open(new Uri(entry.FullPath));
        _hasMedia = true;

        // The clock watches for a file that never reports back: see MediaClockTick.
        _openStarted = DateTime.UtcNow;
        _mediaClock.Start();
        PreviewHandlerHost.Trace?.Invoke($"media: open {entry.Name} (generation {generation}, video={video})");
    }

    private void Player_MediaOpened(object? sender, EventArgs e)
    {
        PreviewHandlerHost.Trace?.Invoke($"media: opened (generation {_mediaGeneration}/{_generation}, has={_hasMedia}, " +
            $"duration={(_player.NaturalDuration.HasTimeSpan ? _player.NaturalDuration.TimeSpan.ToString() : "none")}, " +
            $"video={_player.NaturalVideoWidth}x{_player.NaturalVideoHeight}, audio={_player.HasAudio})");
        if (_mediaGeneration != _generation || !_hasMedia) return;

        _mediaReady = true;
        LoadingText.Visibility = Visibility.Collapsed;

        if (_isVideo && _player.NaturalVideoWidth > 0 && _frames is not null)
            _frames.Rect = new Rect(0, 0, _player.NaturalVideoWidth, _player.NaturalVideoHeight);

        // Seeking while paused draws that frame: the first one, so a video is not a black box.
        _player.Pause();
        _player.Position = TimeSpan.Zero;

        var length = MediaDuration;
        DurationText.Text = Clock(length);
        SetSeekBar(0, Math.Max(length.TotalSeconds, 0.001));
        SeekBar.IsEnabled = length > TimeSpan.Zero;

        if (AutoPlay()) Play();
        else SyncPlayButton();
    }

    private void Player_MediaFailed(object? sender, ExceptionEventArgs e)
    {
        PreviewHandlerHost.Trace?.Invoke($"media: failed {e.ErrorException?.Message}");
        if (_mediaGeneration != _generation || _entry is null) return;

        // No codec for it (or a broken file): back to the icon and the basics.
        var entry = _entry;
        StopMedia();
        ShowInfo(entry, Loc.Format("S_QuickLook_NoPlayback", e.ErrorException?.Message ?? string.Empty));
    }

    private void Player_MediaEnded(object? sender, EventArgs e)
    {
        Pause();
        _player.Position = TimeSpan.Zero;
        SyncMediaPosition();
    }

    /// <summary>Plays, or pauses what is playing. Click, Enter or the button.</summary>
    public void TogglePlayback()
    {
        if (!_mediaReady) return;
        if (_playing) Pause();
        else Play();
    }

    private void Play()
    {
        _player.Play();
        _playing = true;
        _mediaClock.Start();
        SyncPlayButton();
    }

    private void Pause()
    {
        _player.Pause();
        _playing = false;
        _mediaClock.Stop();
        SyncPlayButton();
    }

    /// <summary>Moves the position by <paramref name="seconds"/>, within the file.</summary>
    public void SeekBy(double seconds)
    {
        if (!_mediaReady) return;
        double target = Math.Clamp(_player.Position.TotalSeconds + seconds, 0, MediaDuration.TotalSeconds);
        _player.Position = TimeSpan.FromSeconds(target);
        SyncMediaPosition();
    }

    /// <summary>
    /// Stops and closes the player, so the file is free to be moved, renamed or deleted the
    /// moment the preview moves on or hides.
    /// </summary>
    private void StopMedia()
    {
        if (_hasMedia) PreviewHandlerHost.Trace?.Invoke("media: stop");
        _mediaClock.Stop();
        _playing = false;
        _mediaReady = false;
        if (_hasMedia)
        {
            _player.Stop();
            _player.Close();
            _hasMedia = false;
        }

        _frames = null;
        VideoView.Source = null;

        AudioIcon.Entry = null;
        MediaHost.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// The quarter-second clock, running only while a file opens or plays. While it plays it
    /// moves the seek bar; while it opens it watches for a file that never reports back, and
    /// gives up on it after <see cref="OpenTimeout"/>. It stops on pause, at the end, and when
    /// the preview moves on, so a paused or idle preview costs nothing.
    /// </summary>
    private void MediaClockTick()
    {
        if (!_mediaReady)
        {
            if (!_hasMedia || DateTime.UtcNow - _openStarted > OpenTimeout)
            {
                _mediaClock.Stop();
                if (_hasMedia && _entry is { } entry)
                {
                    StopMedia();
                    ShowInfo(entry, Loc.Format("S_QuickLook_NoPlayback", "timed out"));
                }

                return;
            }

            return;
        }

        if (!_playing)
        {
            _mediaClock.Stop();
            return;
        }

        SyncMediaPosition();
    }

    private void SyncMediaPosition()
    {
        if (!_mediaReady) return;
        var position = _player.Position;
        PositionText.Text = Clock(position);
        SetSeekBar(position.TotalSeconds, SeekBar.Maximum);
    }

    private void SetSeekBar(double value, double maximum)
    {
        _updatingSeekBar = true;
        SeekBar.Maximum = maximum;
        SeekBar.Value = Math.Min(value, maximum);
        _updatingSeekBar = false;
    }

    private void SyncPlayButton()
    {
        PlayButton.IsEnabled = _mediaReady;
        PlayButton.Content = _playing ? "" : "";
        PlayButton.ToolTip = Loc.Text(_playing ? "S_QuickLook_Pause" : "S_QuickLook_Play");
        PlayOverlay.Visibility = _isVideo && _mediaReady && !_playing ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SyncMuteButton()
    {
        MuteButton.Content = _muted || _volume == 0 ? "" : "";
        MuteButton.ToolTip = Loc.Text(_muted ? "S_QuickLook_Unmute" : "S_QuickLook_Mute");
    }

    /// <summary>m:ss, or h:mm:ss past an hour.</summary>
    private static string Clock(TimeSpan time) =>
        time.TotalHours >= 1 ? time.ToString(@"h\:mm\:ss") : time.ToString(@"m\:ss");

    private void MediaStage_MouseLeftButtonUp(object sender, MouseButtonEventArgs e) => TogglePlayback();

    private void PlayButton_Click(object sender, RoutedEventArgs e) => TogglePlayback();

    private void SeekBar_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updatingSeekBar || !_mediaReady) return;
        _player.Position = TimeSpan.FromSeconds(e.NewValue);
        PositionText.Text = Clock(TimeSpan.FromSeconds(e.NewValue));
    }

    private void VolumeBar_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        _volume = e.NewValue;
        if (_volume > 0) _muted = false;
        _player.Volume = _muted ? 0 : _volume;
        if (MuteButton is not null) SyncMuteButton();
    }

    private void MuteButton_Click(object sender, RoutedEventArgs e)
    {
        _muted = !_muted;
        _player.Volume = _muted ? 0 : _volume;
        SyncMuteButton();
    }

    // ---------------------------------------------------------------- image zoom

    /// <summary>The zoom relative to the fitted size, 1 when fitted. For tests.</summary>
    public double ImageZoom => _zoom;

    /// <summary>Screen pixels per picture pixel at the current zoom: 1 is actual size.</summary>
    public double PixelZoom
    {
        get
        {
            if (_pixelWidth <= 0 || ImageView.ActualWidth <= 0) return 1;
            double dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
            return ImageView.ActualWidth * _zoom * dpi / _pixelWidth;
        }
    }

    /// <summary>True when the picture is decoded at full width. For tests.</summary>
    public bool ImageAtFullResolution => _fullDecode;

    /// <summary>Back to fitted, centred.</summary>
    public void ResetZoom()
    {
        _zoom = 1;
        ImageShift.X = ImageShift.Y = 0;
        ApplyZoom();
    }

    /// <summary>
    /// Zooms by <paramref name="factor"/> keeping the picture point under
    /// <paramref name="anchor"/> (in the host's coordinates) where it is.
    /// </summary>
    public void ZoomAt(double factor, Point anchor)
    {
        if (ImageView.Source is null || ImageView.ActualWidth <= 0) return;

        double perFit = PixelZoom / _zoom;   // screen pixels per picture pixel at zoom 1
        double maxZoom = Math.Max(1, perFit > 0 ? MaxPixelZoom / perFit : 1);
        double zoom = Math.Clamp(_zoom * factor, 1, maxZoom);
        if (Math.Abs(zoom - _zoom) < 1e-9) return;

        var origin = FittedOrigin();
        double x = (anchor.X - origin.X - ImageShift.X) / _zoom;
        double y = (anchor.Y - origin.Y - ImageShift.Y) / _zoom;

        _zoom = zoom;
        ImageShift.X = anchor.X - origin.X - x * zoom;
        ImageShift.Y = anchor.Y - origin.Y - y * zoom;
        ApplyZoom();
    }

    /// <summary>Zooms about the middle of the view (the + and - keys).</summary>
    private void ZoomAtCentre(double factor) =>
        ZoomAt(factor, new Point(ImageHost.ActualWidth / 2, ImageHost.ActualHeight / 2));

    /// <summary>Where the fitted picture's top-left corner sits in the host, before any zoom.</summary>
    private Point FittedOrigin() => new(
        (ImageHost.ActualWidth - ImageView.ActualWidth) / 2,
        (ImageHost.ActualHeight - ImageView.ActualHeight) / 2);

    /// <summary>
    /// Keeps the picture where it can be seen -- centred on an axis it does not fill,
    /// edge to edge on one it does -- and shows the zoom, then fetches more pixels if the
    /// zoom has outgrown the first decode.
    /// </summary>
    private void ApplyZoom()
    {
        var origin = FittedOrigin();
        ImageShift.X = Clamp(ImageShift.X, ImageView.ActualWidth * _zoom, ImageHost.ActualWidth, origin.X);
        ImageShift.Y = Clamp(ImageShift.Y, ImageView.ActualHeight * _zoom, ImageHost.ActualHeight, origin.Y);
        ImageScale.ScaleX = ImageScale.ScaleY = _zoom;

        bool zoomed = _zoom > 1.0001;
        ZoomBadge.Visibility = zoomed ? Visibility.Visible : Visibility.Collapsed;
        ZoomText.Text = (PixelZoom * 100).ToString("0") + "%";
        ImageHost.Cursor = zoomed ? Cursors.SizeAll : null;

        if (zoomed && !_fullDecode && !_decodingFull && ImageView.Source is BitmapSource shown
            && PixelZoom * _pixelWidth > shown.PixelWidth * 1.05)
        {
            _ = DecodeFullAsync(_generation);
        }
    }

    private static double Clamp(double shift, double size, double room, double origin)
    {
        if (size <= room) return (room - size) / 2 - origin;
        return Math.Clamp(shift, room - origin - size, -origin);
    }

    /// <summary>Decodes the picture on show again at full width, keeping the zoom as it looks.</summary>
    private async Task DecodeFullAsync(int generation)
    {
        if (_entry is null) return;

        _decodingFull = true;
        string path = _entry.FullPath;
        var (bitmap, _) = await Task.Run(() => DecodeImage(path, MaxFullWidth));
        _decodingFull = false;
        if (generation != _generation || bitmap is null) return;

        // The fitted size can change when the decoded size does (a small window over a big
        // picture keeps it; a picture smaller than the window grows): keep what is seen.
        double before = ImageView.ActualWidth;
        ImageView.Source = bitmap;
        _fullDecode = true;
        ImageView.UpdateLayout();
        if (ImageView.ActualWidth > 0 && before > 0) _zoom *= before / ImageView.ActualWidth;
        ApplyZoom();
    }

    private void ImageHost_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        ZoomAt(Math.Pow(ZoomStep, e.Delta / 120.0), e.GetPosition(ImageHost));
        e.Handled = true;
    }

    private void ImageHost_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            // Fitted -> actual size (or twice the size, for a picture already shown whole),
            // anything else -> fitted.
            if (_zoom > 1.0001) ResetZoom();
            else
            {
                double actual = PixelZoom > 0 ? 1 / PixelZoom : 2;
                ZoomAt(actual > 1.0001 ? actual : 2, e.GetPosition(ImageHost));
            }

            e.Handled = true;
            return;
        }

        if (_zoom <= 1.0001) return;
        _dragFrom = e.GetPosition(ImageHost);
        _shiftAtDrag = new Vector(ImageShift.X, ImageShift.Y);
        ImageHost.CaptureMouse();
        e.Handled = true;
    }

    private void ImageHost_MouseMove(object sender, MouseEventArgs e)
    {
        if (_dragFrom is not { } from || e.LeftButton != MouseButtonState.Pressed) return;

        var moved = e.GetPosition(ImageHost) - from;
        ImageShift.X = _shiftAtDrag.X + moved.X;
        ImageShift.Y = _shiftAtDrag.Y + moved.Y;
        ApplyZoom();
    }

    private void ImageHost_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragFrom is null) return;
        _dragFrom = null;
        ImageHost.ReleaseMouseCapture();
    }

    private void ImageHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (ImageView.Source is not null) ApplyZoom();
    }

    private async Task ShowHandlerAsync(FsEntry entry, int generation)
    {
        HandlerHost.Visibility = Visibility.Visible;

        // Let the host get its size before the handler is told how big to draw.
        await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Loaded);
        if (generation != _generation) return;

        // The handler's window covers anything WPF draws in that area, so the progress
        // note goes in the header.
        InfoText.Text = Describe(entry) + "  ·  loading preview...";

        var result = await HandlerHost.LoadAsync(entry.FullPath);
        if (generation != _generation) return;

        InfoText.Text = Describe(entry);
        HandlerLoaded = result == PreviewLoadResult.Loaded;

        switch (result)
        {
            case PreviewLoadResult.Loaded:
            case PreviewLoadResult.Superseded:
                break;

            case PreviewLoadResult.TimedOut:
                HandlerHost.Visibility = Visibility.Collapsed;

                // A workbook can be read here instead, and a handler that did not answer
                // is exactly when that is worth doing: Excel is busy or showing a dialog.
                if (XlsxReader.CanRead(entry.FullPath))
                {
                    await ShowSheetAsync(entry, generation);
                    break;
                }

                ShowInfo(entry,
                    "The preview handler did not respond." + Environment.NewLine +
                    "Office previews run inside Excel / Word: if one of them is busy or" + Environment.NewLine +
                    "showing a dialog, close it or finish editing, then try again.");
                break;

            default:
                HandlerHost.Visibility = Visibility.Collapsed;
                HandlerHost.Unload();

                if (XlsxReader.CanRead(entry.FullPath))
                {
                    await ShowSheetAsync(entry, generation);
                    break;
                }

                await ShowTextOrInfoAsync(entry, generation);
                break;
        }
    }

    /// <summary>
    /// Unloads the preview handler and waits for it while pumping messages. The main window
    /// calls this before closing, so no handler is left drawing into a destroyed window.
    /// </summary>
    public void ShutdownPreview()
    {
        ++_generation;
        HandlerHost.UnloadAndWait(TimeSpan.FromSeconds(3));
    }

    // ---------------------------------------------------------------- archives

    /// <summary>
    /// Shows what is inside an archive: every item, indented by depth, with the sizes it
    /// would unpack to.
    /// </summary>
    /// <remarks>
    /// Reading the table of contents unpacks nothing, so this is fast even for a large
    /// archive -- but it is still a listing of unknown length, so it happens off the UI
    /// thread and is capped (<see cref="ArchiveBrowser.DefaultLimit"/>). A file the shell
    /// turns out not to be able to walk into falls back to the ordinary text-or-icon view,
    /// the same as before this existed.
    /// </remarks>
    private async Task ShowArchiveAsync(FsEntry entry, int generation)
    {
        LoadingText.Visibility = Visibility.Visible;

        var listing = await ArchiveBrowser.ReadAsync(entry.FullPath);
        if (generation != _generation) return;

        LoadingText.Visibility = Visibility.Collapsed;

        if (listing is null)
        {
            await ShowTextOrInfoAsync(entry, generation);
            return;
        }

        Archive = listing;
        _outline = new ArchiveOutline(listing);
        ArchiveList.ItemsSource = _outline.Visible;
        ArchiveSummary.Text = Summarize(listing);
        ArchiveHost.Visibility = Visibility.Visible;

        // Nothing to extract from an empty archive.
        ExtractButton.Visibility = listing.IsEmpty ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>
    /// "12 files, 3 folders · 4.2 MB unpacked", and whether that is all of it.
    /// </summary>
    /// <remarks>
    /// Composed here rather than in the XAML because it is three numbers in one sentence,
    /// and the sentence differs by language. It is built again whenever a file is shown, so
    /// a language change lands on the next preview rather than on this one.
    /// </remarks>
    private static string Summarize(ArchiveListing listing)
    {
        if (listing.IsEmpty) return Loc.Text("S_Archive_Empty");

        string text = Loc.Format("S_Archive_Summary",
            listing.Files, listing.Folders, SizeFormatter.Format(listing.TotalSize));

        if (listing.Truncated)
            text += "  ·  " + Loc.Format("S_Archive_Truncated", listing.Files + listing.Folders);

        return text;
    }

    /// <summary>A click anywhere on a folder's row opens or closes it.</summary>
    private void ArchiveRow_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        // A double-click would otherwise open the folder and close it again.
        if (e.ClickCount > 1) return;
        if ((sender as FrameworkElement)?.DataContext is ArchiveRow row) _outline?.Toggle(row);
    }

    /// <summary>
    /// The extract button offers the two places the contents can go: a folder of their
    /// own named after the archive, or the folder the archive is already in.
    /// </summary>
    /// <remarks>
    /// A menu rather than one button, because which of the two is wanted depends entirely
    /// on the archive: one that holds a single root folder is better unpacked here, one
    /// with fifty loose files is not. Naming the folder in the entry ("Extract into the
    /// report folder") means the choice can be read instead of guessed at.
    /// </remarks>
    private void ExtractButton_Click(object sender, RoutedEventArgs e)
    {
        if (_entry is null) return;

        var entry = _entry;
        var menu = new System.Windows.Controls.ContextMenu();

        var newFolder = new System.Windows.Controls.MenuItem
        {
            Header = Loc.Format("S_Archive_ExtractInto", entry.BaseName),
        };
        newFolder.Click += (_, _) => ExtractRequested?.Invoke(entry, ArchiveExtractTo.NewFolder);
        menu.Items.Add(newFolder);

        var here = new System.Windows.Controls.MenuItem { Header = Loc.Text("S_Archive_ExtractHere") };
        here.Click += (_, _) => ExtractRequested?.Invoke(entry, ArchiveExtractTo.CurrentFolder);
        menu.Items.Add(here);

        // The font has to be pinned: the anchor is a ToolButtonStyle button, whose font is
        // the icon font, and a menu inherits that from its placement target -- which would
        // draw every label as empty boxes. Same reason as MainWindow.OpenBelow.
        menu.PlacementTarget = (FrameworkElement)sender;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.FontFamily = (System.Windows.Media.FontFamily)FindResource("AppFontFamily");
        menu.FontSize = 12.5;
        menu.IsOpen = true;

        ExtractMenu = menu;
    }

    /// <summary>The extract menu while it is open. For tests.</summary>
    public System.Windows.Controls.ContextMenu? ExtractMenu { get; private set; }

    // ---------------------------------------------------------------- spreadsheets

    /// <summary>
    /// Shows a workbook the app read itself, so a PC with no Excel still gets a preview.
    /// </summary>
    /// <remarks>
    /// Values only -- see <see cref="XlsxReader"/> for what that leaves out. A file that
    /// turns out not to be a workbook (an .xlsx that is really something else) falls back
    /// to the ordinary text-or-icon view, as it did before this existed.
    /// </remarks>
    private async Task ShowSheetAsync(FsEntry entry, int generation)
    {
        LoadingText.Visibility = Visibility.Visible;

        XlsxWorkbook? workbook = await XlsxReader.ReadAsync(entry.FullPath);
        if (generation != _generation) return;

        LoadingText.Visibility = Visibility.Collapsed;

        if (workbook is null)
        {
            await ShowTextOrInfoAsync(entry, generation);
            return;
        }

        _workbook = workbook;

        SheetTabList.ItemsSource = workbook.Sheets.Select(sheet => sheet.Name).ToArray();
        SheetTabList.Visibility = workbook.Sheets.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        SheetHost.Visibility = Visibility.Visible;

        // Setting the selection draws the sheet, through SelectionChanged. The tab Excel
        // was last on is the one the file would open at.
        SheetTabList.SelectedIndex = workbook.ActiveSheet;
        if (workbook.Sheets.Count == 1) ShowSheet(0);
    }

    private void SheetTab_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SheetTabList.SelectedIndex >= 0) ShowSheet(SheetTabList.SelectedIndex);
    }

    /// <summary>Draws one sheet: a column per column it used, and a row header beside them.</summary>
    /// <remarks>
    /// The columns have to be built here rather than in the XAML because which columns
    /// exist is a property of the file. Each cell binds to <c>Cells[i].Text</c>, so the
    /// row object the list is given is the one the reader produced, with nothing copied
    /// per cell.
    /// </remarks>
    private void ShowSheet(int index)
    {
        if (_workbook is null || index < 0 || index >= _workbook.Sheets.Count) return;

        XlsxSheet sheet = _workbook.Sheets[index];
        var view = new GridView { AllowsColumnReorder = false };

        view.Columns.Add(new GridViewColumn
        {
            Header = string.Empty,
            Width = 46,
            HeaderContainerStyle = (Style)FindResource("ColumnHeaderRightStyle"),
            CellTemplate = CellTemplate("Number", TextAlignment.Right, dim: true),
        });

        for (int column = 0; column < sheet.ColumnCount; column++)
        {
            bool numeric = IsNumericColumn(sheet, column);
            view.Columns.Add(new GridViewColumn
            {
                Header = sheet.ColumnName(column),
                Width = ColumnWidth(sheet, column),
                HeaderContainerStyle = (Style)FindResource(
                    numeric ? "ColumnHeaderRightStyle" : "ColumnHeaderStyle"),
                CellTemplate = CellTemplate($"Cells[{column}].Text",
                    numeric ? TextAlignment.Right : TextAlignment.Left, dim: false),
            });
        }

        SheetGrid.View = view;
        SheetGrid.ItemsSource = sheet.Rows;
        SheetSummary.Text = SummarizeSheet(_workbook, sheet);
    }

    /// <summary>
    /// A cell: one TextBlock bound to <paramref name="path"/>. Built in code because the
    /// binding path carries the column number.
    /// </summary>
    private static DataTemplate CellTemplate(string path, TextAlignment alignment, bool dim)
    {
        var cell = new FrameworkElementFactory(typeof(TextBlock));
        cell.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(path));
        cell.SetValue(TextBlock.TextAlignmentProperty, alignment);
        cell.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        cell.SetValue(TextBlock.MarginProperty, new Thickness(6, 0, 6, 0));
        cell.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Stretch);
        if (dim) cell.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiaryBrush");

        return new DataTemplate { VisualTree = cell };
    }

    /// <summary>
    /// True when the column holds numbers rather than words, so the whole column can be
    /// aligned at once -- which is what makes a column of figures readable, and what a
    /// cell-by-cell decision would not achieve.
    /// </summary>
    private static bool IsNumericColumn(XlsxSheet sheet, int column)
    {
        int numbers = 0, words = 0;
        foreach (XlsxRow row in sheet.Rows)
        {
            XlsxCell cell = row.Cells[column];
            if (cell.IsEmpty) continue;
            if (cell.IsNumber) numbers++;
            else words++;
        }

        return numbers > words;
    }

    /// <summary>
    /// A width from the longest value in the column. Measuring every cell properly would
    /// mean laying out the whole sheet; the widest string is close enough to look right
    /// and costs one pass.
    /// </summary>
    private static double ColumnWidth(XlsxSheet sheet, int column)
    {
        int longest = sheet.ColumnName(column).Length;
        foreach (XlsxRow row in sheet.Rows)
        {
            int length = row.Cells[column].Text.Length;
            if (length > longest) longest = length;
        }

        return Math.Clamp(longest * 7.6 + 16, 56, 360);
    }

    /// <summary>"Range A1:D4", and whether that is all of it.</summary>
    /// <remarks>
    /// The span rather than two counts: it says the same thing, shows where the sheet
    /// starts when that is not A1, and has no plural to get wrong in either language.
    /// </remarks>
    private static string SummarizeSheet(XlsxWorkbook workbook, XlsxSheet sheet)
    {
        if (sheet.IsEmpty) return Loc.Text("S_Sheet_Empty");

        string text = Loc.Format("S_Sheet_Summary", sheet.Range);

        // Only the limit that actually bit: a 20,000-row sheet four columns wide was not
        // cut sideways, and saying so would be wrong.
        if (sheet.RowsTruncated) text += "  ·  " + Loc.Format("S_Sheet_TruncatedRows", XlsxReader.MaxRows);
        if (sheet.ColumnsTruncated) text += "  ·  " + Loc.Format("S_Sheet_TruncatedColumns", XlsxReader.MaxColumns);
        if (workbook.Truncated) text += "  ·  " + Loc.Format("S_Sheet_MoreSheets", XlsxReader.MaxSheets);

        return text;
    }

    private async Task ShowTextOrInfoAsync(FsEntry entry, int generation)
    {
        string? text = await Task.Run(() => TryReadText(entry.FullPath));
        if (generation != _generation) return;

        if (text is null)
        {
            ShowInfo(entry, "No preview available");
            return;
        }

        TextView.Text = text;
        TextView.ScrollToHome();
        TextView.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// The start of the file as text, or null when it looks binary. Encoding comes from the
    /// byte order mark, else UTF-8 when the bytes are valid UTF-8, else the system ANSI
    /// code page (CP949 on a Korean system), which is what old text files use.
    /// </summary>
    private static string? TryReadText(string path)
    {
        try
        {
            byte[] buffer;
            long length;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                length = stream.Length;
                buffer = new byte[(int)Math.Min(length, TextPreviewBytes)];
                int read = 0;
                while (read < buffer.Length)
                {
                    int n = stream.Read(buffer, read, buffer.Length - read);
                    if (n == 0) break;
                    read += n;
                }

                if (read < buffer.Length) Array.Resize(ref buffer, read);
            }

            if (buffer.Length == 0) return string.Empty;

            Encoding? bom = DetectBom(buffer);
            if (bom is null && LooksBinary(buffer)) return null;

            string text;
            if (bom is not null)
            {
                text = bom.GetString(buffer);
            }
            else
            {
                try
                {
                    text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(buffer);
                }
                catch (DecoderFallbackException)
                {
                    text = AnsiEncoding().GetString(buffer);
                }
            }

            if (length > buffer.Length)
                text += $"{Environment.NewLine}{Environment.NewLine}... (first {SizeFormatter.Format(buffer.Length)} of {SizeFormatter.Format(length)})";

            return text;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static Encoding? DetectBom(byte[] b)
    {
        if (b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF) return new UTF8Encoding(true);
        if (b.Length >= 2 && b[0] == 0xFF && b[1] == 0xFE) return Encoding.Unicode;
        if (b.Length >= 2 && b[0] == 0xFE && b[1] == 0xFF) return Encoding.BigEndianUnicode;
        return null;
    }

    /// <summary>A NUL byte in the first 8 KB is the usual sign of a binary file.</summary>
    private static bool LooksBinary(byte[] buffer)
    {
        int end = Math.Min(buffer.Length, 8192);
        for (int i = 0; i < end; i++)
        {
            if (buffer[i] == 0) return true;
        }

        return false;
    }

    private static Encoding AnsiEncoding()
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(System.Globalization.CultureInfo.CurrentCulture.TextInfo.ANSICodePage);
        }
        catch (Exception)
        {
            return Encoding.Latin1;
        }
    }

    // ---------------------------------------------------------------- markdown

    /// <summary>The headings of the Markdown on show, in order. For tests.</summary>
    public IReadOnlyList<MarkdownHeading> MarkdownHeadings => _headings;

    /// <summary>The heading marked in the outline, or null. For tests.</summary>
    public MarkdownHeading? CurrentHeading => OutlineList.SelectedItem as MarkdownHeading;

    /// <summary>How far the Markdown is scrolled, in pixels. For tests.</summary>
    public double MarkdownOffset => _markdownScroll?.VerticalOffset ?? 0;

    /// <summary>Scrolls the Markdown as the wheel would. For tests.</summary>
    public void ScrollMarkdown(double offset) => _markdownScroll?.ScrollToVerticalOffset(offset);

    private async Task ShowMarkdownAsync(FsEntry entry, int generation)
    {
        string? text = await Task.Run(() => TryReadText(entry.FullPath));
        if (generation != _generation) return;

        if (text is null)
        {
            ShowInfo(entry, "No preview available");
            return;
        }

        MarkdownResult result;
        try
        {
            result = MarkdownRenderer.Render(text, Path.GetDirectoryName(entry.FullPath));
        }
        catch (Exception)
        {
            // A construct the renderer trips on must not cost the preview: show the source.
            TextView.Text = text;
            TextView.Visibility = Visibility.Visible;
            return;
        }

        _headings = result.Headings;
        MarkdownView.Document = result.Document;
        OutlineList.ItemsSource = _headings;

        // An outline of one heading is not worth the room.
        bool hasOutline = _headings.Count >= 2;
        OutlineButton.Visibility = hasOutline ? Visibility.Visible : Visibility.Collapsed;
        OutlinePane.Visibility = hasOutline && _outlineShown ? Visibility.Visible : Visibility.Collapsed;
        MarkdownHost.Visibility = Visibility.Visible;

        // The scroll viewer exists once the viewer has its template, after this layout pass.
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
        if (generation != _generation) return;

        HookMarkdownScroll();
        _markdownScroll?.ScrollToHome();
        if (_headings.Count > 0) OutlineList.SelectedItem = _headings[0];
    }

    private void HookMarkdownScroll()
    {
        var scroll = FindDescendant<System.Windows.Controls.ScrollViewer>(MarkdownView);
        if (ReferenceEquals(scroll, _markdownScroll)) return;

        if (_markdownScroll is not null) _markdownScroll.ScrollChanged -= MarkdownScroll_ScrollChanged;
        _markdownScroll = scroll;
        if (scroll is not null) scroll.ScrollChanged += MarkdownScroll_ScrollChanged;

        // Links: an anchor scrolls to its heading here, anything else opens with the shell.
        MarkdownView.RemoveHandler(System.Windows.Documents.Hyperlink.ClickEvent, (RoutedEventHandler)MarkdownLink_Click);
        MarkdownView.AddHandler(System.Windows.Documents.Hyperlink.ClickEvent, (RoutedEventHandler)MarkdownLink_Click);
    }

    /// <summary>Scrolls the Markdown so <paramref name="heading"/> sits at the top.</summary>
    public void JumpToHeading(MarkdownHeading heading)
    {
        if (_markdownScroll is null || MarkdownView.Document is null) return;

        double? top = HeadingTop(heading);
        if (top is null)
        {
            heading.Block.BringIntoView();
            return;
        }

        _jumpTarget = heading;
        OutlineList.SelectedItem = heading;
        _markdownScroll.ScrollToVerticalOffset(Math.Max(0, _markdownScroll.VerticalOffset + top.Value - 8));
    }

    /// <summary>Where a heading's top is, relative to the top of the visible area.</summary>
    private double? HeadingTop(MarkdownHeading heading)
    {
        if (_markdownScroll is null) return null;

        var rect = heading.Block.ContentStart.GetCharacterRect(System.Windows.Documents.LogicalDirection.Forward);
        if (rect.IsEmpty) return null;

        // The character rect is in the coordinates of the document's own visual, which
        // sits inside the scroll viewer; map it to the viewer's visible area.
        var host = FindDocumentHost();
        if (host is null) return null;

        var point = host.TransformToVisual(_markdownScroll).Transform(new Point(0, rect.Top));
        // Headings carry a top margin; measure from the paragraph, not its first glyph.
        return point.Y - heading.Block.Margin.Top - heading.Block.Padding.Top;
    }

    /// <summary>The visual the document's lines are laid out in.</summary>
    private Visual? FindDocumentHost()
    {
        if (_markdownScroll?.Content is Visual content) return content;
        return null;
    }

    private void MarkdownScroll_ScrollChanged(object sender, System.Windows.Controls.ScrollChangedEventArgs e)
    {
        if (_headings.Count == 0 || e.VerticalChange == 0 && e.ViewportHeightChange == 0) return;

        if (_jumpTarget is not null)
        {
            // The scroll the outline asked for: keep its heading marked even if it could
            // not reach the top (the end of the document).
            OutlineList.SelectedItem = _jumpTarget;
            _jumpTarget = null;
            OutlineList.ScrollIntoView(OutlineList.SelectedItem);
            return;
        }

        // The heading being read is the last one whose top has passed the top of the view,
        // or the first one while the reader is above it.
        MarkdownHeading current = _headings[0];
        foreach (var heading in _headings)
        {
            double? top = HeadingTop(heading);
            if (top is null) continue;
            if (top.Value > 24) break;
            current = heading;
        }

        // At the very end, the last heading is the one in view even if it never reaches the top.
        if (_markdownScroll is { } s && s.ScrollableHeight > 0 && s.VerticalOffset >= s.ScrollableHeight - 1)
        {
            for (int k = _headings.Count - 1; k >= 0; k--)
            {
                if (HeadingTop(_headings[k]) is { } t && t < s.ViewportHeight)
                {
                    current = _headings[k];
                    break;
                }
            }
        }

        if (!ReferenceEquals(OutlineList.SelectedItem, current))
        {
            OutlineList.SelectedItem = current;
            OutlineList.ScrollIntoView(current);
        }
    }

    private void OutlineList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source) return;

        var item = System.Windows.Controls.ItemsControl.ContainerFromElement(OutlineList, source) as System.Windows.Controls.ListViewItem;
        if (item?.DataContext is not MarkdownHeading heading) return;

        JumpToHeading(heading);
        e.Handled = true;
    }

    private void OutlineButton_Click(object sender, RoutedEventArgs e)
    {
        _outlineShown = !_outlineShown;
        OutlinePane.Visibility = _outlineShown && _headings.Count >= 2 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void MarkdownLink_Click(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not System.Windows.Documents.Hyperlink { Tag: string href }) return;
        e.Handled = true;

        if (href.StartsWith('#'))
        {
            string slug = href[1..];
            foreach (var heading in _headings)
            {
                if (string.Equals(heading.Slug, slug, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(heading.Slug, MarkdownRenderer.Slugify(Uri.UnescapeDataString(slug)), StringComparison.Ordinal))
                {
                    JumpToHeading(heading);
                    return;
                }
            }

            return;
        }

        string target = MarkdownRenderer.ResolveTarget(href, _entry is null ? null : Path.GetDirectoryName(_entry.FullPath));
        if (target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) ||
            File.Exists(target) || Directory.Exists(target))
        {
            _ = ShellActions.OpenAsync(target);
        }
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T self) return self;

        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            if (FindDescendant<T>(VisualTreeHelper.GetChild(root, i)) is { } match) return match;
        }

        return null;
    }

    private void ShowInfo(FsEntry entry, string message)
    {
        BigIcon.Entry = entry;
        InfoMessage.Text = message;
        InfoView.Visibility = Visibility.Visible;
    }

    private void HideAllViews()
    {
        StopMedia();
        HandlerLoaded = false;
        if (HandlerHost.Visibility == Visibility.Visible) HandlerHost.Unload();
        HandlerHost.Visibility = Visibility.Collapsed;

        ImageView.Source = null;
        ImageHost.Visibility = Visibility.Collapsed;
        ZoomBadge.Visibility = Visibility.Collapsed;
        _zoom = 1;

        Archive = null;
        _outline = null;
        ArchiveList.ItemsSource = null;
        ArchiveSummary.Text = string.Empty;
        ArchiveHost.Visibility = Visibility.Collapsed;
        ExtractButton.Visibility = Visibility.Collapsed;

        _workbook = null;
        SheetGrid.ItemsSource = null;
        SheetGrid.View = null;
        SheetTabList.ItemsSource = null;
        SheetTabList.Visibility = Visibility.Collapsed;
        SheetSummary.Text = string.Empty;
        SheetHost.Visibility = Visibility.Collapsed;

        TextView.Text = string.Empty;
        TextView.Visibility = Visibility.Collapsed;

        MarkdownView.Document = null;
        OutlineList.ItemsSource = null;
        _headings = [];
        _jumpTarget = null;
        MarkdownHost.Visibility = Visibility.Collapsed;
        OutlineButton.Visibility = Visibility.Collapsed;

        BigIcon.Entry = null;
        InfoView.Visibility = Visibility.Collapsed;

        LoadingText.Visibility = Visibility.Collapsed;
    }

    private static string Describe(FsEntry entry)
    {
        string date = entry.LastWriteLocal.ToString("yyyy-MM-dd HH:mm");
        return entry.IsDirectory ? date : $"{SizeFormatter.Format(entry.Size)}  ·  {date}";
    }

    // ---------------------------------------------------------------- input

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Space would scroll the text view; in a preview window it means "close", as in
        // the list. Keys inside a preview handler's own window never reach WPF.
        if (e.Key is Key.Escape or Key.Space)
        {
            Dismissed?.Invoke();
            e.Handled = true;
            return;
        }

        // A video or song: Enter plays and pauses, the arrows step 5 s. Space stays "close".
        if (MediaHost.Visibility == Visibility.Visible)
        {
            switch (e.Key)
            {
                case Key.Enter:
                    TogglePlayback();
                    e.Handled = true;
                    break;
                case Key.Left:
                    SeekBy(-5);
                    e.Handled = true;
                    break;
                case Key.Right:
                    SeekBy(5);
                    e.Handled = true;
                    break;
            }

            return;
        }

        // A picture zooms with + and -, and 0 fits it again, as in the panels.
        if (ImageHost.Visibility != Visibility.Visible) return;
        switch (e.Key)
        {
            case Key.OemPlus or Key.Add:
                ZoomAtCentre(ZoomStep);
                e.Handled = true;
                break;
            case Key.OemMinus or Key.Subtract:
                ZoomAtCentre(1 / ZoomStep);
                e.Handled = true;
                break;
            case Key.D0 or Key.NumPad0:
                ResetZoom();
                e.Handled = true;
                break;
        }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Dismissed?.Invoke();

    private void OpenButton_Click(object sender, RoutedEventArgs e)
    {
        if (_entry is not null) _ = ShellActions.OpenAsync(_entry.FullPath);
    }
}
