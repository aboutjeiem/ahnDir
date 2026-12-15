using Explorer.Core.Model;

namespace Explorer.App.Imaging;

public enum ImageMode
{
    /// <summary>Registry association icon, keyed and cached by extension.</summary>
    GenericIcon,

    /// <summary>The file's own embedded icon. Per file, so never shared.</summary>
    PerFileIcon,

    /// <summary>A rendered preview of the content. Per file, and the most expensive.</summary>
    Thumbnail,
}

/// <summary>Decides how much work a row's image is worth.</summary>
/// <remarks>
/// The distinction that matters is per-extension versus per-file. A per-extension image is
/// fetched once and then serves every other row with that extension for free, so a folder
/// of 10,000 <c>.dll</c> files costs exactly one shell call. A per-file image costs one
/// call per row, so it is only granted where the content genuinely differs and the user
/// would notice: previews for media and documents, embedded icons for executables.
/// </remarks>
public static class ShellImagePolicy
{
    /// <param name="thumbnailsEnabled">
    /// The panel's own <em>Show previews</em>: every kind of file that has a preview gets
    /// one. Off by default, because it is the one per-row I/O cost in the app.
    /// </param>
    /// <param name="mediaAlways">
    /// What an icon view adds on top: pictures and video preview themselves whatever the
    /// setting says. A 48, 96 or 256 px tile exists to be looked at, and a folder of
    /// photographs drawn as twenty identical PNG icons is not a view of anything --
    /// File Explorer previews them in these views too. It stops at pictures and video on
    /// purpose: those are the files whose content <em>is</em> the thumbnail, and they are
    /// also the cheapest, since Windows has usually cached their thumbnails already.
    /// Documents, spreadsheets and PDFs still wait for the setting, which is what keeps
    /// an icon view of a document folder as cheap as the Details list.
    /// </param>
    public static ImageMode GetMode(FsEntry entry, bool thumbnailsEnabled, bool mediaAlways = false)
    {
        if (entry.IsDirectory) return ImageMode.GenericIcon;

        var category = FileTypeCatalog.GetCategory(entry);

        // Executables and shortcuts carry their own icon; a generic one would make every
        // app in a folder look identical. Worth a per-file call even without thumbnails.
        if (category == FileCategory.Executable) return ImageMode.PerFileIcon;

        string extension = entry.Extension;
        if (extension is ".lnk" or ".url" or ".ico" or ".cur") return ImageMode.PerFileIcon;

        if (!thumbnailsEnabled)
        {
            return mediaAlways && category is FileCategory.Image or FileCategory.Video
                ? ImageMode.Thumbnail
                : ImageMode.GenericIcon;
        }

        return category switch
        {
            FileCategory.Image => ImageMode.Thumbnail,
            FileCategory.Video => ImageMode.Thumbnail,
            FileCategory.Pdf => ImageMode.Thumbnail,
            FileCategory.Document => ImageMode.Thumbnail,
            FileCategory.Spreadsheet => ImageMode.Thumbnail,
            FileCategory.Presentation => ImageMode.Thumbnail,
            _ => ImageMode.GenericIcon,
        };
    }

    /// <summary>
    /// Cache key. Per-extension modes share one entry; per-file modes include the write
    /// time and size so an edited file does not keep showing its old preview.
    /// </summary>
    public static string GetCacheKey(FsEntry entry, ImageMode mode, int pixelSize)
    {
        string key = mode switch
        {
            ImageMode.GenericIcon => entry.IsDirectory ? "dir:" : "ext:" + entry.Extension,
            _ => "file:" + entry.FullPath.ToLowerInvariant()
                 + ":" + entry.LastWriteUtc.Ticks
                 + ":" + entry.Size,
        };

        // The size is part of the key, or the 16 px icon a Details row asked for would be
        // handed to an extra-large tile and stretched to sixteen times its area. One entry
        // per bucket rather than per request, so the five views share four images and not
        // one for every pixel size anybody happens to ask for.
        return key + "@" + Bucket(pixelSize);
    }

    /// <summary>
    /// The nearest size Windows actually keeps, which is also the set the views ask for:
    /// 16, 32, 48, 96 and 256.
    /// </summary>
    public static int Bucket(int pixelSize) => pixelSize switch
    {
        <= 16 => 16,
        <= 32 => 32,
        <= 48 => 48,
        <= 96 => 96,
        _ => 256,
    };

    public static bool IsPerFile(ImageMode mode) => mode != ImageMode.GenericIcon;
}
