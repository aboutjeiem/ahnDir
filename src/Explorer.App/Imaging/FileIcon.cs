using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Explorer.Core.Model;

namespace Explorer.App.Imaging;

/// <summary>
/// An <see cref="Image"/> that resolves its own shell icon or thumbnail for a row.
/// </summary>
/// <remarks>
/// <para>
/// This is where virtualization and async image loading have to agree. With
/// <c>VirtualizationMode.Recycling</c> the list reuses a fixed set of row containers, so
/// this control is told about a new file every time its row scrolls away and another takes
/// its place. The generation counter is what makes that safe: it is bumped on every
/// change, and a pending fetch that comes back against an old generation is dropped
/// instead of painting the wrong file's icon.
/// </para>
/// <para>
/// <see cref="Source"/> stays null until a real image arrives, which is what lets the
/// placeholder glyph behind it show through. Rows therefore never flash empty.
/// </para>
/// </remarks>
public sealed class FileIcon : Image
{
    public static readonly DependencyProperty EntryProperty = DependencyProperty.Register(
        nameof(Entry), typeof(FsEntry), typeof(FileIcon),
        new PropertyMetadata(null, OnRequestInputChanged));

    public static readonly DependencyProperty ShowThumbnailsProperty = DependencyProperty.Register(
        nameof(ShowThumbnails), typeof(bool), typeof(FileIcon),
        new PropertyMetadata(true, OnRequestInputChanged));

    /// <summary>
    /// Preview pictures and video even with <see cref="ShowThumbnails"/> off. Set by the
    /// icon views, where the image is the point of the tile.
    /// </summary>
    public static readonly DependencyProperty MediaThumbnailsProperty = DependencyProperty.Register(
        nameof(MediaThumbnails), typeof(bool), typeof(FileIcon),
        new PropertyMetadata(false, OnRequestInputChanged));

    public static readonly DependencyProperty PixelSizeProperty = DependencyProperty.Register(
        nameof(PixelSize), typeof(int), typeof(FileIcon),
        new PropertyMetadata(32, OnRequestInputChanged));

    private int _generation;

    public FileIcon()
    {
        // Icons arrive at 32px and render into a 16px box, so quality scaling matters.
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);
        Stretch = Stretch.Uniform;
        SnapsToDevicePixels = true;

        // A row removed from the tree entirely should also abandon its fetch.
        Unloaded += (_, _) => Interlocked.Increment(ref _generation);
    }

    public FsEntry? Entry
    {
        get => (FsEntry?)GetValue(EntryProperty);
        set => SetValue(EntryProperty, value);
    }

    public bool ShowThumbnails
    {
        get => (bool)GetValue(ShowThumbnailsProperty);
        set => SetValue(ShowThumbnailsProperty, value);
    }

    public bool MediaThumbnails
    {
        get => (bool)GetValue(MediaThumbnailsProperty);
        set => SetValue(MediaThumbnailsProperty, value);
    }

    /// <summary>Requested image size in pixels. 32 suits a list row; a preview panel wants more.</summary>
    public int PixelSize
    {
        get => (int)GetValue(PixelSizeProperty);
        set => SetValue(PixelSizeProperty, value);
    }

    private static void OnRequestInputChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => ((FileIcon)d).Refresh();

    private void Refresh()
    {
        // Invalidates any fetch already in flight for the previous file.
        int generation = Interlocked.Increment(ref _generation);

        Source = null;

        var entry = Entry;
        if (entry is null) return;

        var mode = ShellImagePolicy.GetMode(entry, ShowThumbnails, MediaThumbnails);
        var service = ShellImageService.Instance;

        // Cache hit is the common case once a folder has settled: no queueing, no
        // dispatcher hop, the icon is simply there on first render.
        if (service.TryGetCached(entry, mode, PixelSize, out var cached) && cached is not null)
        {
            Source = cached;
            return;
        }

        service.Enqueue(new ImageRequest
        {
            Entry = entry,
            Mode = mode,
            PixelSize = PixelSize,
            IsStillWanted = () => Volatile.Read(ref _generation) == generation,
            OnReady = image =>
            {
                if (Volatile.Read(ref _generation) == generation) Source = image;
            },
        });
    }
}
