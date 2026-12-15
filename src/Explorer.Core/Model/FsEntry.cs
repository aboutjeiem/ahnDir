namespace Explorer.Core.Model;

/// <summary>
/// One row in a directory listing.
/// </summary>
/// <remarks>
/// Deliberately a sealed class with eagerly-populated fields: every value here comes
/// straight out of the single WIN32_FIND_DATA that the enumeration already produced,
/// so building it costs no extra syscall. Nothing on this type is allowed to touch the
/// disk -- the moment a property does I/O, scrolling a 100k-item folder starts to stutter.
/// <para>
/// <see cref="Directory"/> is shared with every sibling entry (one string per listing,
/// not one per row), which is why the full path is composed on demand instead of stored.
/// </para>
/// </remarks>
public sealed class FsEntry
{
    public FsEntry(
        string name,
        string directory,
        bool isDirectory,
        long size,
        DateTime lastWriteUtc,
        DateTime creationUtc,
        FileAttributes attributes)
    {
        Name = name;
        Directory = directory;
        IsDirectory = isDirectory;
        Size = size;
        LastWriteUtc = lastWriteUtc;
        CreationUtc = creationUtc;
        Attributes = attributes;
    }

    public string Name { get; }

    /// <summary>Parent directory, shared by reference across the whole listing.</summary>
    public string Directory { get; }

    public bool IsDirectory { get; }

    /// <summary>Size in bytes; always 0 for directories (we never walk them to total it up).</summary>
    public long Size { get; }

    public DateTime LastWriteUtc { get; }
    public DateTime CreationUtc { get; }
    public FileAttributes Attributes { get; }

    public bool IsHidden => (Attributes & FileAttributes.Hidden) != 0;
    public bool IsSystem => (Attributes & FileAttributes.System) != 0;
    public bool IsReparsePoint => (Attributes & FileAttributes.ReparsePoint) != 0;
    public bool IsReadOnly => (Attributes & FileAttributes.ReadOnly) != 0;

    public string FullPath => Path.Combine(Directory, Name);

    /// <summary>Lowercase extension including the dot, or empty for directories.</summary>
    public string Extension
    {
        get
        {
            if (IsDirectory) return string.Empty;
            int dot = Name.LastIndexOf('.');
            return dot <= 0 ? string.Empty : Name[dot..].ToLowerInvariant();
        }
    }

    /// <summary>File name without extension (directories keep their full name).</summary>
    public string BaseName
    {
        get
        {
            if (IsDirectory) return Name;
            int dot = Name.LastIndexOf('.');
            return dot <= 0 ? Name : Name[..dot];
        }
    }

    public DateTime LastWriteLocal => LastWriteUtc.ToLocalTime();
    public DateTime CreationLocal => CreationUtc.ToLocalTime();

    public override string ToString() => FullPath;
}
