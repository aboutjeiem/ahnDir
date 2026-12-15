namespace Explorer.Core.Model;

public enum FileCategory
{
    Folder,
    Generic,
    Text,
    Code,
    Document,
    Spreadsheet,
    Presentation,
    Pdf,
    Image,
    Audio,
    Video,
    Archive,
    Executable,
    Font,
    Disk,
    Config,
}

/// <summary>
/// Extension-to-category map plus a human-readable type name, resolved purely in memory.
/// </summary>
/// <remarks>
/// Phase 1 deliberately does not ask the shell or the registry for type names or icons.
/// <c>SHGetFileInfo</c> per row is exactly the kind of per-item I/O that makes a listing
/// crawl. A category lookup is a dictionary hit, which lets us render a correct-looking
/// Segoe Fluent glyph immediately with zero disk access. Phase 2 layers real shell
/// thumbnails on top of this, asynchronously and only for rows actually on screen.
/// </remarks>
public static class FileTypeCatalog
{
    private static readonly Dictionary<string, FileCategory> Map = new(StringComparer.OrdinalIgnoreCase)
    {
        [".txt"] = FileCategory.Text,
        [".log"] = FileCategory.Text,
        [".md"] = FileCategory.Text,
        [".rtf"] = FileCategory.Text,
        [".csv"] = FileCategory.Spreadsheet,

        [".cs"] = FileCategory.Code,
        [".csproj"] = FileCategory.Code,
        [".sln"] = FileCategory.Code,
        [".xaml"] = FileCategory.Code,
        [".c"] = FileCategory.Code,
        [".h"] = FileCategory.Code,
        [".cpp"] = FileCategory.Code,
        [".hpp"] = FileCategory.Code,
        [".rs"] = FileCategory.Code,
        [".go"] = FileCategory.Code,
        [".py"] = FileCategory.Code,
        [".js"] = FileCategory.Code,
        [".mjs"] = FileCategory.Code,
        [".ts"] = FileCategory.Code,
        [".tsx"] = FileCategory.Code,
        [".jsx"] = FileCategory.Code,
        [".java"] = FileCategory.Code,
        [".kt"] = FileCategory.Code,
        [".rb"] = FileCategory.Code,
        [".php"] = FileCategory.Code,
        [".swift"] = FileCategory.Code,
        [".sh"] = FileCategory.Code,
        [".ps1"] = FileCategory.Code,
        [".bat"] = FileCategory.Code,
        [".cmd"] = FileCategory.Code,
        [".html"] = FileCategory.Code,
        [".htm"] = FileCategory.Code,
        [".css"] = FileCategory.Code,
        [".sql"] = FileCategory.Code,

        [".json"] = FileCategory.Config,
        [".xml"] = FileCategory.Config,
        [".yml"] = FileCategory.Config,
        [".yaml"] = FileCategory.Config,
        [".toml"] = FileCategory.Config,
        [".ini"] = FileCategory.Config,
        [".cfg"] = FileCategory.Config,
        [".conf"] = FileCategory.Config,
        [".props"] = FileCategory.Config,
        [".targets"] = FileCategory.Config,

        [".doc"] = FileCategory.Document,
        [".docx"] = FileCategory.Document,
        [".odt"] = FileCategory.Document,
        [".hwp"] = FileCategory.Document,
        [".hwpx"] = FileCategory.Document,

        [".xls"] = FileCategory.Spreadsheet,
        [".xlsx"] = FileCategory.Spreadsheet,
        [".xlsm"] = FileCategory.Spreadsheet,
        [".ods"] = FileCategory.Spreadsheet,

        [".ppt"] = FileCategory.Presentation,
        [".pptx"] = FileCategory.Presentation,
        [".odp"] = FileCategory.Presentation,

        [".pdf"] = FileCategory.Pdf,

        [".png"] = FileCategory.Image,
        [".jpg"] = FileCategory.Image,
        [".jpeg"] = FileCategory.Image,
        [".gif"] = FileCategory.Image,
        [".bmp"] = FileCategory.Image,
        [".webp"] = FileCategory.Image,
        [".tif"] = FileCategory.Image,
        [".tiff"] = FileCategory.Image,
        [".svg"] = FileCategory.Image,
        [".ico"] = FileCategory.Image,
        [".heic"] = FileCategory.Image,
        [".avif"] = FileCategory.Image,
        [".psd"] = FileCategory.Image,
        [".raw"] = FileCategory.Image,
        [".cr2"] = FileCategory.Image,
        [".nef"] = FileCategory.Image,

        [".mp3"] = FileCategory.Audio,
        [".flac"] = FileCategory.Audio,
        [".wav"] = FileCategory.Audio,
        [".m4a"] = FileCategory.Audio,
        [".aac"] = FileCategory.Audio,
        [".ogg"] = FileCategory.Audio,
        [".opus"] = FileCategory.Audio,
        [".wma"] = FileCategory.Audio,

        [".mp4"] = FileCategory.Video,
        [".mkv"] = FileCategory.Video,
        [".avi"] = FileCategory.Video,
        [".mov"] = FileCategory.Video,
        [".wmv"] = FileCategory.Video,
        [".webm"] = FileCategory.Video,
        [".flv"] = FileCategory.Video,
        [".m2ts"] = FileCategory.Video,
        // NOTE: ".ts" is intentionally mapped to Code above (TypeScript), not to the
        // MPEG transport stream. A duplicate key here would throw at static init.

        [".zip"] = FileCategory.Archive,
        [".7z"] = FileCategory.Archive,
        [".rar"] = FileCategory.Archive,
        [".tar"] = FileCategory.Archive,
        [".gz"] = FileCategory.Archive,
        [".bz2"] = FileCategory.Archive,
        [".xz"] = FileCategory.Archive,
        [".zst"] = FileCategory.Archive,
        [".cab"] = FileCategory.Archive,
        [".egg"] = FileCategory.Archive,
        [".alz"] = FileCategory.Archive,

        [".exe"] = FileCategory.Executable,
        [".msi"] = FileCategory.Executable,
        [".dll"] = FileCategory.Executable,
        [".sys"] = FileCategory.Executable,
        [".com"] = FileCategory.Executable,
        [".appx"] = FileCategory.Executable,
        [".msix"] = FileCategory.Executable,

        [".ttf"] = FileCategory.Font,
        [".otf"] = FileCategory.Font,
        [".woff"] = FileCategory.Font,
        [".woff2"] = FileCategory.Font,

        [".iso"] = FileCategory.Disk,
        [".img"] = FileCategory.Disk,
        [".vhd"] = FileCategory.Disk,
        [".vhdx"] = FileCategory.Disk,
        [".dmg"] = FileCategory.Disk,
    };

    private static readonly Dictionary<FileCategory, string> CategoryNames = new()
    {
        [FileCategory.Folder] = "File folder",
        [FileCategory.Generic] = "File",
        [FileCategory.Text] = "Text",
        [FileCategory.Code] = "Source file",
        [FileCategory.Document] = "Document",
        [FileCategory.Spreadsheet] = "Spreadsheet",
        [FileCategory.Presentation] = "Presentation",
        [FileCategory.Pdf] = "PDF document",
        [FileCategory.Image] = "Image",
        [FileCategory.Audio] = "Audio",
        [FileCategory.Video] = "Video",
        [FileCategory.Archive] = "Archive",
        [FileCategory.Executable] = "Application",
        [FileCategory.Font] = "Font",
        [FileCategory.Disk] = "Disc image",
        [FileCategory.Config] = "Configuration",
    };

    /// <summary>Segoe Fluent Icons / Segoe MDL2 glyph per category.</summary>
    private static readonly Dictionary<FileCategory, string> Glyphs = new()
    {
        [FileCategory.Folder] = "",
        [FileCategory.Generic] = "",
        [FileCategory.Text] = "",
        [FileCategory.Code] = "",
        [FileCategory.Document] = "",
        [FileCategory.Spreadsheet] = "",
        [FileCategory.Presentation] = "",
        [FileCategory.Pdf] = "",
        [FileCategory.Image] = "",
        [FileCategory.Audio] = "",
        [FileCategory.Video] = "",
        [FileCategory.Archive] = "",
        [FileCategory.Executable] = "",
        [FileCategory.Font] = "",
        [FileCategory.Disk] = "",
        [FileCategory.Config] = "",
    };

    public static FileCategory GetCategory(FsEntry entry)
    {
        if (entry.IsDirectory) return FileCategory.Folder;
        string ext = entry.Extension;
        if (ext.Length == 0) return FileCategory.Generic;
        return Map.TryGetValue(ext, out var category) ? category : FileCategory.Generic;
    }

    public static string GetGlyph(FileCategory category) =>
        Glyphs.TryGetValue(category, out var glyph) ? glyph : Glyphs[FileCategory.Generic];

    /// <summary>
    /// "PNG image", "File folder", "TXT file". Good enough for the Type column without
    /// touching the registry; phase 2 can swap in the real shell type description.
    /// </summary>
    public static string GetTypeName(FsEntry entry)
    {
        if (entry.IsDirectory) return CategoryNames[FileCategory.Folder];

        string ext = entry.Extension;
        if (ext.Length == 0) return CategoryNames[FileCategory.Generic];

        string upper = ext.TrimStart('.').ToUpperInvariant();
        var category = GetCategory(entry);

        if (category == FileCategory.Generic) return upper + " file";

        // A few category names already begin with the extension -- "PDF document" -- and
        // prefixing those again produced "PDF pdf document".
        string name = CategoryNames[category];
        return name.StartsWith(upper + " ", StringComparison.OrdinalIgnoreCase)
            ? name
            : upper + " " + name.ToLowerInvariant();
    }
}
