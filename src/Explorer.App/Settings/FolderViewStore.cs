using System;
using System.Collections.Generic;
using Explorer.Core.Sorting;

namespace Explorer.App.Settings;

/// <summary>One folder the user chose a view for.</summary>
public sealed class FolderView
{
    public string Path { get; set; } = string.Empty;
    public GroupKey Group { get; set; }
}

/// <summary>
/// Remembers how the user chose to see a particular folder, as File Explorer does.
/// </summary>
/// <remarks>
/// <para>
/// Three rules keep this from becoming the thing File Explorer is complained about. Only
/// a folder the user made a <em>choice</em> about is recorded, so browsing a drive leaves
/// nothing behind and the list grows with deliberate acts rather than with footsteps.
/// Choosing "None" again removes the folder instead of recording a default, so turning
/// grouping off actually shrinks the file. And the list is capped at
/// <see cref="MaxFolders"/>, dropping the least recently chosen, so it cannot grow without
/// bound however long the app is used.
/// </para>
/// <para>
/// Reading never writes. A lookup does not touch the order, which means navigating -- the
/// common case by far -- never dirties the settings file and never allocates; only the
/// user picking a grouping does. The cost of that reading is a scan of at most
/// <see cref="MaxFolders"/> string comparisons per navigation, against a directory scan
/// that is already milliseconds, so there is no index to keep in step and no second
/// structure to get wrong.
/// </para>
/// </remarks>
public sealed class FolderViewStore
{
    /// <summary>
    /// How many folders are kept. At roughly a hundred bytes a folder this is tens of
    /// kilobytes at worst, and it is far more folders than anyone groups by hand.
    /// </summary>
    public const int MaxFolders = 200;

    private readonly List<FolderView> _entries;

    /// <summary>Wraps the list from the settings file; changes are written through to it.</summary>
    public FolderViewStore(List<FolderView> entries)
    {
        _entries = entries;
        Trim();
    }

    public int Count => _entries.Count;

    /// <summary>How this folder was last grouped, or <see cref="GroupKey.None"/>.</summary>
    public GroupKey GroupFor(string path)
    {
        if (string.IsNullOrEmpty(path)) return GroupKey.None;

        for (int i = _entries.Count - 1; i >= 0; i--)
        {
            if (string.Equals(_entries[i].Path, path, StringComparison.OrdinalIgnoreCase))
                return _entries[i].Group;
        }

        return GroupKey.None;
    }

    /// <summary>
    /// Records what the user chose for a folder. Returns whether anything changed, so the
    /// caller only writes the settings file when there is something to write.
    /// </summary>
    public bool Remember(string path, GroupKey group)
    {
        if (string.IsNullOrEmpty(path)) return false;

        int existing = IndexOf(path);

        if (group == GroupKey.None)
        {
            // Back to the default: forget the folder rather than storing "no grouping".
            if (existing < 0) return false;

            _entries.RemoveAt(existing);
            return true;
        }

        if (existing >= 0)
        {
            bool same = _entries[existing].Group == group;

            // Moved to the end even when the answer is the same, because the end is the
            // most recently chosen and that is what survives the cap.
            var entry = _entries[existing];
            _entries.RemoveAt(existing);
            _entries.Add(entry);
            entry.Group = group;

            return !same || existing != _entries.Count - 1;
        }

        _entries.Add(new FolderView { Path = path, Group = group });
        Trim();
        return true;
    }

    private int IndexOf(string path)
    {
        for (int i = 0; i < _entries.Count; i++)
        {
            if (string.Equals(_entries[i].Path, path, StringComparison.OrdinalIgnoreCase)) return i;
        }

        return -1;
    }

    /// <summary>Drops the least recently chosen folders, oldest first.</summary>
    private void Trim()
    {
        int excess = _entries.Count - MaxFolders;
        if (excess > 0) _entries.RemoveRange(0, excess);
    }
}
