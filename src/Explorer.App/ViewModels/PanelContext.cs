using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Explorer.Core.Model;

namespace Explorer.App.ViewModels;

/// <summary>
/// What a panel needs from the window around it.
/// </summary>
/// <remarks>
/// Passed in as delegates rather than a reference back to <see cref="MainViewModel"/> so a
/// panel stays usable on its own -- in a tab host, a third panel, or a test -- without
/// dragging the whole window's state along. It also keeps the dependency pointing one way:
/// the window knows about panels, panels only know about these capabilities.
/// </remarks>
public sealed class PanelContext
{
    /// <summary>Tells the window this panel now has focus.</summary>
    public required Action<FilePanelViewModel> Activated { get; init; }

    /// <summary>
    /// Window handle the shell parents its progress and conflict dialogs to. A delegate
    /// because the HWND does not exist until the window is sourced.
    /// </summary>
    public required Func<IntPtr> OwnerWindow { get; init; }

    /// <summary>The other panel, for copy-to and move-to.</summary>
    public required Func<FilePanelViewModel?> OtherPanel { get; init; }

    /// <summary>
    /// Reloads every panel. A move changes two folders at once, and until the directory
    /// watcher arrives in phase 6 this is how the other side finds out.
    /// </summary>
    public required Func<Task> RefreshAll { get; init; }

    /// <summary>
    /// Reloads only visible panels whose current path is in the affected folder set,
    /// avoiding unnecessary regeneration of unrelated panels after a file operation.
    /// </summary>
    public Func<IReadOnlyCollection<string>, Task>? RefreshFolders { get; init; }

    /// <summary>
    /// Temporarily defers directory-watcher refreshes on visible panels viewing any of
    /// the affected folders while a file operation is running, preventing mid-operation
    /// partial refreshes on destination or sibling panels. Disposing ends the deferral.
    /// </summary>
    public Func<IReadOnlyCollection<string>, IDisposable>? SuspendWatchersFor { get; init; }

    /// <summary>
    /// Supplies the current multi-selection, pulled only when an operation runs.
    /// </summary>
    /// <remarks>
    /// A delegate rather than a pushed list on purpose: Ctrl+A in a 50,000-entry folder
    /// would otherwise rebuild a 50,000-item list on every selection change, including
    /// each arrow-key press that extends it.
    /// </remarks>
    public Func<IReadOnlyList<FsEntry>>? Selection { get; set; }

    /// <summary>
    /// Opens a folder in a new tab next to this one; the flag says whether to switch to it.
    /// Null when the host has no tabs.
    /// </summary>
    public Action<string, bool>? OpenInNewTab { get; init; }

    /// <summary>
    /// Space in the list: opens the Quick Look preview of this panel's selected file, or
    /// closes it if it is already open. Null when the host has no preview window.
    /// </summary>
    public Action<FilePanelViewModel>? ToggleQuickLook { get; init; }

    /// <summary>
    /// Opens the batch rename window for these items of this panel. Null when the host has
    /// no such window.
    /// </summary>
    public Action<FilePanelViewModel, IReadOnlyList<FsEntry>>? BatchRename { get; init; }

    /// <summary>The function-key convention currently in force.</summary>
    public Func<Settings.KeyScheme> KeyScheme { get; init; } = () => Settings.KeyScheme.Windows;

    /// <summary>
    /// Ctrl +, Ctrl - and Ctrl 0 in this panel: one step bigger, one step smaller, or back
    /// to 100. Null when the host does not scale its panels.
    /// </summary>
    public Action<int>? AdjustZoom { get; init; }

    /// <summary>
    /// How this folder was last grouped. Null when nothing remembers, which is a panel
    /// that simply opens every folder ungrouped.
    /// </summary>
    public Func<string, Core.Sorting.GroupKey>? GroupForFolder { get; init; }

    /// <summary>
    /// Records the grouping the user just chose for a folder. Called only when they
    /// choose, never while navigating.
    /// </summary>
    public Action<string, Core.Sorting.GroupKey>? RememberGroupForFolder { get; init; }

    /// <summary>
    /// Which of the View / Sort by / Group by submenus should appear in the folder
    /// background right-click menu. Null defaults to all three enabled.
    /// </summary>
    public Func<(bool View, bool Sort, bool Group)>? ContextMenuOptions { get; init; }
}
