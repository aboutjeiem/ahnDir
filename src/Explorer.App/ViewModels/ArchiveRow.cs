using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Windows;
using Explorer.App.Mvvm;
using Explorer.Core.Util;
using Explorer.Shell;

namespace Explorer.App.ViewModels;

/// <summary>Where an extract puts what it unpacks.</summary>
public enum ArchiveExtractTo
{
    /// <summary>A new folder beside the archive, named after it.</summary>
    NewFolder,

    /// <summary>Straight into the folder the archive is in.</summary>
    CurrentFolder,
}

/// <summary>
/// One line of an archive preview: an item, how deep inside the archive it sits, and
/// whether it is open.
/// </summary>
/// <remarks>
/// The listing itself is a tree (<see cref="ArchiveEntry.Children"/>); these mirror it one
/// for one, and <see cref="ArchiveOutline"/> keeps the subset that is currently on show.
/// A flat, spliced list rather than a TreeView on purpose: it virtualizes, which a large
/// archive needs, and it reuses the row chrome the rest of the app already has instead of
/// restyling a TreeView's expanders.
/// </remarks>
public sealed class ArchiveRow : ObservableObject
{
    private const double IndentPerLevel = 16;

    private bool _expanded;

    public ArchiveRow(ArchiveEntry entry, int depth, IReadOnlyList<ArchiveRow> children)
    {
        Entry = entry;
        Depth = depth;
        Children = children;
    }

    public ArchiveEntry Entry { get; }

    public int Depth { get; }

    /// <summary>The rows directly under this one. Empty for a file or an empty folder.</summary>
    public IReadOnlyList<ArchiveRow> Children { get; }

    public bool HasChildren => Children.Count > 0;

    /// <summary>Whether this folder's children are on show. Set through <see cref="ArchiveOutline"/>.</summary>
    public bool IsExpanded
    {
        get => _expanded;
        internal set
        {
            if (SetProperty(ref _expanded, value)) OnPropertyChanged(nameof(Chevron));
        }
    }

    public string Name => Entry.Name;

    public bool IsDirectory => Entry.IsDirectory;

    /// <summary>Indents the row; everything on the line follows it.</summary>
    public Thickness Indent => new(Depth * IndentPerLevel, 0, 0, 0);

    /// <summary>The open/closed arrow, or nothing at all for a row with no children.</summary>
    public string Chevron => !HasChildren ? string.Empty : IsExpanded ? "" : "";

    /// <summary>A folder or a page. Not the shell's icon: that is a call per file.</summary>
    public string Glyph => IsDirectory ? "" : "";

    public string SizeText => IsDirectory ? string.Empty : SizeFormatter.Format(Entry.Size);

    public string DateText => Entry.Modified?.ToString("yyyy-MM-dd HH:mm") ?? string.Empty;
}

/// <summary>
/// An archive's contents as rows, and which of them are on show.
/// </summary>
/// <remarks>
/// <para>
/// Opening and closing a folder splices <see cref="Visible"/> rather than rebuilding it,
/// so the list keeps its scroll position and the control is handed one insert or one
/// remove instead of a reset of two thousand rows.
/// </para>
/// <para>
/// What is open to begin with: the top level, and then any folder that is the only thing
/// at its level. Nearly every archive wraps its contents in one folder named after
/// itself, and making the reader click through that to see anything would be a poor
/// greeting; past that first chain, folders stay closed, which is the point of this.
/// </para>
/// </remarks>
public sealed class ArchiveOutline
{
    public ArchiveOutline(ArchiveListing listing)
    {
        Roots = Build(listing.Roots, 0);

        // The single-folder chain at the top, opened so the archive shows something.
        var level = Roots;
        while (level.Count == 1 && level[0].HasChildren)
        {
            level[0].IsExpanded = true;
            level = level[0].Children;
        }

        foreach (var row in Roots) AddVisible(row, Visible);
    }

    /// <summary>The whole tree, in reading order at each level.</summary>
    public IReadOnlyList<ArchiveRow> Roots { get; }

    /// <summary>The rows on show, in order. Bound to the list.</summary>
    public ObservableCollection<ArchiveRow> Visible { get; } = [];

    /// <summary>Opens a closed folder, or closes an open one. Anything else is ignored.</summary>
    public void Toggle(ArchiveRow row)
    {
        if (!row.HasChildren) return;

        int index = Visible.IndexOf(row);
        if (index < 0) return;

        if (row.IsExpanded)
        {
            // Everything deeper than this row, up to the next row at its own level or
            // shallower, is this row's subtree.
            int end = index + 1;
            while (end < Visible.Count && Visible[end].Depth > row.Depth) end++;
            for (int i = end - 1; i > index; i--) Visible.RemoveAt(i);

            row.IsExpanded = false;
            return;
        }

        row.IsExpanded = true;

        var opened = new List<ArchiveRow>();
        foreach (var child in row.Children) AddVisible(child, opened);
        for (int i = 0; i < opened.Count; i++) Visible.Insert(index + 1 + i, opened[i]);
    }

    private static IReadOnlyList<ArchiveRow> Build(IReadOnlyList<ArchiveEntry> entries, int depth)
    {
        var rows = new List<ArchiveRow>(entries.Count);
        foreach (var entry in entries)
            rows.Add(new ArchiveRow(entry, depth, Build(entry.Children, depth + 1)));

        return rows;
    }

    /// <summary>Adds a row and, when it is open, everything showing under it.</summary>
    private static void AddVisible(ArchiveRow row, IList<ArchiveRow> into)
    {
        into.Add(row);
        if (!row.IsExpanded) return;

        foreach (var child in row.Children) AddVisible(child, into);
    }
}
