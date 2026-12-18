#if DEBUG
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Explorer.App.Operations;
using Explorer.App.ViewModels;
using Explorer.Core.FileSystem;
using Explorer.Core.Util;
using Explorer.Shell;

namespace Explorer.App.Diagnostics;

/// <summary>
/// End-to-end check of the file operation commands, driven through the real view models
/// on the real UI thread.
/// </summary>
/// <remarks>
/// <para>
/// The bench harness can verify <c>IFileOperation</c> on its own, but it cannot reach the
/// parts that only exist inside a running WPF app: the STA clipboard with its real
/// <c>CFSTR_PREFERREDDROPEFFECT</c> round trip, the panel refresh after an operation, and
/// the selection and rename state that the commands leave behind. Those are exercised
/// here instead.
/// </para>
/// <para>
/// DEBUG-only and opt-in via <c>--selftest &lt;folder&gt;</c>, because it writes to the
/// system clipboard. Clobbering whatever the user had copied is acceptable when they asked
/// for it explicitly and unacceptable as a startup side effect, which is why this never
/// runs on its own.
/// </para>
/// </remarks>
internal static class SelfTest
{
    private static int _passed;
    private static int _failed;

    public static bool ShouldRun(string[] args, out string sandbox)
    {
        sandbox = string.Empty;

        for (int i = 0; i < args.Length; i++)
        {
            if (!string.Equals(args[i], "--selftest", StringComparison.OrdinalIgnoreCase)) continue;

            sandbox = i + 1 < args.Length ? args[i + 1] : Path.GetTempPath();
            return true;
        }

        return false;
    }

    public static async Task<int> RunAsync(MainViewModel viewModel, string sandboxRoot)
    {
        string root = Path.Combine(sandboxRoot, "selftest-" + DateTime.Now.ToString("HHmmss"));
        try { File.Delete(ResultsPath); } catch (Exception) { }
        Log("sandbox: " + root);

        try
        {
            Directory.CreateDirectory(root);
            string inbox = Path.Combine(root, "inbox");
            Directory.CreateDirectory(inbox);

            var panel = viewModel.Panels[0];
            var other = viewModel.Panels[1];

            // Search must never index the real drives from a test: point the shared index
            // at the sandbox before anything can open the search window.
            Search.FileIndexService.Shared = new Search.FileIndexService([root], Path.Combine(root, "index.bin"));

            await panel.NavigateAsync(root, recordHistory: false);
            await other.NavigateAsync(inbox, recordHistory: false);

            // Use the paths as the panels resolved them. %TEMP% is often an 8.3 short path
            // (C:\Users\ABCDEF~1\...), while listed rows may carry another spelling, so
            // comparing against the raw argument would miss every row.
            if (!string.IsNullOrEmpty(panel.CurrentPath)) root = panel.CurrentPath;
            if (!string.IsNullOrEmpty(other.CurrentPath)) inbox = other.CurrentPath;
            Log("resolved: " + root + " | first row: " + (panel.Entries.Count > 0 ? panel.Entries[0].FullPath : "-"));

            await TestNewFolder(panel, root);
            await TestClipboardCopyPaste(panel, other, root, inbox);
            await TestClipboardCutPaste(panel, other, root, inbox);
            await TestCopyAsPath(panel, root);
            TestBatchRenameEngine();
            await TestBatchRenameWindow(panel, root);
            await TestRename(panel, root);
            await TestDeleteAndRenameUx(viewModel, panel, other, root);
            await TestDuplicate(panel, root);
            await TestBreadcrumbClick(panel, root);
            await TestQuickLook(viewModel, panel, root);
            await TestQuickLookZoom(root);
            await TestQuickLookMarkdown(root);
            await TestBatchFilePreview(root);
            await TestQuickLookMedia(viewModel, root);
            await TestQuickLookKeepsKeyboardOut(root);
            await TestPreviewHostFollowsTheWindow();
            TestCrashLog(root);
            await TestArchivePreview(root);
            await TestArchiveExtract(panel, root);
            await TestSpreadsheetPreview(root);
            await TestSpreadsheetScrolls(root);
            await TestTransferToOtherPanel(panel, other, root, inbox);
            await TestOperationToasts(panel, root, inbox);
            await TestChosenTransferKeys(viewModel, panel, other, root, inbox);
            TestEverythingProtocol();
            TestFileIndex(root);
            TestShortlistAndWalk(root);
            TestBackupEngine(root);
            TestBackupExclusions(root);
            await TestBackupWindow(viewModel, root);
            TestSearchSyntax(root);
            await TestFileIndexService(root);
            await TestSearchWindow(viewModel, panel, root);
            await TestEverythingLive(root);
            await TestRecycleDelete(panel, root);
            await TestShellMenuVerbs(viewModel, panel, root);
            await TestShellCopyVerbAndClipboardListener(viewModel, panel, other, root, inbox);
            TestDownloadsShortcut(viewModel);
            await TestLiveRefresh(panel, root);
            await TestTabs(viewModel, root);
            await TestTabPlacement(viewModel, root);
            TestLayoutGlyphs();
            await TestTabContextMenu(viewModel, root);
            await TestActiveTabBorder(viewModel);
            await TestTabOverflow(viewModel, root);
            await TestNewTabFromEmptyStrip(viewModel);
            await TestNewTabTakesFocus(viewModel);
            await TestColouredTabStates(viewModel);
            await TestLayoutsAndOtherPanel(viewModel, root);
            await TestSyncBrowsing(viewModel, root);
            await TestGlobalFilter(viewModel, root);
            TestBookmarks(viewModel, root);
            TestKeyMap();
            await TestScrollPositionOnSelect(viewModel, root);
            await TestDragKeepsMultiSelection(viewModel, root);
            TestGroupingBuckets();
            await TestGrouping(viewModel, root);
            await TestViewModes(viewModel, root);
            await TestPanelZoom(viewModel);
            await TestDeviceChangeCoalescing(viewModel);
            await TestShellDriveNotifications(viewModel);
            await TestRecycleBinEntry(viewModel);
            TestNetworkPathShapes();
            await TestUnreachableShareDoesNotFreeze(viewModel);
            await TestServerShares(viewModel, root);
            TestShellMenuLabels();
            TestFolderViewStore();
            await TestGroupingIsRemembered(viewModel, root);
            TestStringDictionaries();
            await TestSettingsWindow(viewModel);
            TestViewDefaults();
            await TestSortSurvivesRestart(viewModel, root);
            TestSettingsRoundTrip(root);
            await TestProfiles(root);
            TestOperationHistory();
            await TestSameFolderCopyAndMove(panel, root);
            await TestScrollAndRefreshStability(viewModel, root);
            await TestExternalTempDropLifetime(viewModel, root);
            TestNativeMenuDarkMode(viewModel);
            await TestBackgroundMenuPaste(viewModel, root);
            await TestSortToolbarAndContextSubmenus(viewModel, root);
        }
        catch (Exception ex)
        {
            Report("self-test completed without throwing", false, ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            Search.FileIndexService.SharedIfCreated?.Dispose();
            TryCleanup(root);
        }

        Log($"passed {_passed}, failed {_failed}");
        return _failed == 0 ? 0 : 1;
    }

    // ---------------------------------------------------------------- cases

    private static async Task TestNewFolder(FilePanelViewModel panel, string root)
    {
        panel.NewFolderCommand.Execute(null);
        await Settle(panel);

        bool created = Directory.Exists(Path.Combine(root, "New folder"));

        // Explorer opens the new folder for renaming immediately; so do we.
        bool renaming = panel.RenamingEntry is not null;

        panel.CancelRenameCommand.Execute(null);

        Report("new folder created", created, created ? "New folder exists" : "missing");
        Report("new folder opens for rename", renaming,
            renaming ? "RenamingEntry set" : "RenamingEntry was null");

        // A second one must not collide with the first.
        panel.NewFolderCommand.Execute(null);
        await Settle(panel);
        panel.CancelRenameCommand.Execute(null);

        bool numbered = Directory.Exists(Path.Combine(root, "New folder (2)"));
        Report("second new folder is numbered", numbered,
            numbered ? "New folder (2) exists" : "collision not handled");
    }

    private static async Task TestClipboardCopyPaste(
        FilePanelViewModel panel, FilePanelViewModel other, string root, string inbox)
    {
        string file = Path.Combine(root, "copy-me.txt");
        File.WriteAllText(file, "payload");

        await panel.RefreshAsync();
        SelectOnly(panel, file);

        panel.CopyCommand.Execute(null);
        other.PasteCommand.Execute(null);
        await Settle(other);

        bool copied = File.Exists(Path.Combine(inbox, "copy-me.txt"));
        bool sourceIntact = File.Exists(file);

        Report("Ctrl+C then Ctrl+V copies", copied && sourceIntact,
            copied ? (sourceIntact ? "copy landed, source intact" : "source disappeared on a copy")
                   : "nothing arrived at the destination");
    }

    private static async Task TestClipboardCutPaste(
        FilePanelViewModel panel, FilePanelViewModel other, string root, string inbox)
    {
        string file = Path.Combine(root, "cut-me.txt");
        File.WriteAllText(file, "payload");

        await panel.RefreshAsync();
        SelectOnly(panel, file);

        panel.CutCommand.Execute(null);
        other.PasteCommand.Execute(null);
        await Settle(other);

        bool arrived = File.Exists(Path.Combine(inbox, "cut-me.txt"));
        bool gone = !File.Exists(file);

        // This is the case that silently breaks when CFSTR_PREFERREDDROPEFFECT is not
        // written: the paste still works, but as a copy, and the source stays put.
        Report("Ctrl+X then Ctrl+V moves, not copies", arrived && gone,
            arrived ? (gone ? "moved" : "copied instead of moved: drop effect not honoured")
                    : "nothing arrived at the destination");
    }

    /// <summary>
    /// Ctrl+Shift+C, as in Windows 11: the selected paths as text, each in double quotes,
    /// one per line; with nothing selected, the folder the panel shows.
    /// </summary>
    private static async Task TestCopyAsPath(FilePanelViewModel panel, string root)
    {
        string one = Path.Combine(root, "copy path one.txt");
        string two = Path.Combine(root, "copy-path-two.txt");
        File.WriteAllText(one, "1");
        File.WriteAllText(two, "2");
        await panel.RefreshAsync();

        // The clipboard is one lock shared with every program running, and this reads
        // it back directly rather than through FileClipboard, which retries. Without
        // the same retry here the case fails for something another program did.
        static string Read()
        {
            for (int attempt = 0; ; attempt++)
            {
                try { return System.Windows.Clipboard.GetText(); }
                catch (System.Runtime.InteropServices.COMException)
                {
                    if (attempt == 9) return "<clipboard busy>";
                    System.Threading.Thread.Sleep(40);
                }
            }
        }

        SelectOnly(panel, one);
        panel.CopyPathCommand.Execute(null);
        string single = Read();

        var rows = panel.Entries.Where(e => e.FullPath == one || e.FullPath == two).OrderBy(e => e.Name).ToList();
        panel.Context.Selection = () => rows;
        panel.CopyPathCommand.Execute(null);
        string several = Read();

        panel.Context.Selection = () => [];
        panel.SelectedEntry = null;
        panel.CopyPathCommand.Execute(null);
        string folder = Read();

        bool ok = single == "\"" + one + "\"" &&
                  several == "\"" + one + "\"\r\n\"" + two + "\"" &&
                  folder == "\"" + panel.CurrentPath + "\"";

        Report("Ctrl+Shift+C copies paths as text, quoted, one per line", ok,
            $"single=[{single}], several=[{several.Replace("\r\n", " | ")}], folder=[{folder}]");
    }

    /// <summary>
    /// The batch rename rules with no disk: plain and case-sensitive text, regex groups,
    /// numbering, the extension kept or included, invalid names, duplicates, names taken,
    /// a case-only change, a bad pattern, and the two-pass plan for traded names.
    /// </summary>
    private static void TestBatchRenameEngine()
    {
        const string dir = @"C:\rename-test";
        var items = new List<Core.Rename.RenameItem>
        {
            new(dir + @"\IMG_001.jpg", false),
            new(dir + @"\IMG_002.jpg", false),
            new(dir + @"\notes.TXT", false),
            new(dir + @"\2025 photos", true),
        };
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            dir + @"\IMG_001.jpg", dir + @"\IMG_002.jpg", dir + @"\notes.TXT", dir + @"\2025 photos", dir + @"\taken.jpg",
        };
        bool Exists(string path) => taken.Contains(path);

        IReadOnlyList<Core.Rename.RenamePreview> Run(Core.Rename.RenameOptions options, IReadOnlyList<Core.Rename.RenameItem>? over = null) =>
            Core.Rename.BatchRename.Preview(over ?? items, options, out _, Exists);
        string Names(IReadOnlyList<Core.Rename.RenamePreview> rows) => string.Join("|", rows.Select(r => r.NewName));
        string States(IReadOnlyList<Core.Rename.RenamePreview> rows) => string.Join("|", rows.Select(r => r.Status));

        var wrong = new List<string>();
        void Expect(string label, string got, string want)
        {
            if (got != want) wrong.Add($"{label}: [{got}] not [{want}]");
        }

        Expect("plain", Names(Run(new("img", "photo"))), "photo_001.jpg|photo_002.jpg|notes.TXT|2025 photos");
        Expect("match case", Names(Run(new("img", "photo", MatchCase: true))), "IMG_001.jpg|IMG_002.jpg|notes.TXT|2025 photos");
        Expect("regex", Names(Run(new(@"IMG_(\d+)", "pic-$1", UseRegex: true))), "pic-001.jpg|pic-002.jpg|notes.TXT|2025 photos");
        Expect("number", Names(Run(new("", "p_{n:000}"))), "p_001.jpg|p_002.jpg|p_003.TXT|p_004");
        Expect("number from", Names(Run(new("", "{n}", StartNumber: 7))), "7.jpg|8.jpg|9.TXT|10");
        Expect("number matched only", Names(Run(new(@"(photos|IMG_\d+)", "x{n}", UseRegex: true))), "x1.jpg|x2.jpg|notes.TXT|2025 x3");
        Expect("ext kept", Names(Run(new(".jpg", ".jpeg"))), "IMG_001.jpg|IMG_002.jpg|notes.TXT|2025 photos");
        Expect("ext included", Names(Run(new(".jpg", ".jpeg", IncludeExtension: true))), "IMG_001.jpeg|IMG_002.jpeg|notes.TXT|2025 photos");
        Expect("invalid", States(Run(new("notes", "a:b"))), "Unchanged|Unchanged|Invalid|Unchanged");
        Expect("reserved", States(Run(new("notes", "CON"))), "Unchanged|Unchanged|Invalid|Unchanged");
        Expect("duplicate", States(Run(new(@"IMG_\d+", "same", UseRegex: true))), "Duplicate|Duplicate|Unchanged|Unchanged");
        Expect("taken", States(Run(new("IMG_001", "taken"))), "Exists|Unchanged|Unchanged|Unchanged");
        Expect("case only", States(Run(new(".TXT", ".txt", MatchCase: true, IncludeExtension: true))), "Unchanged|Unchanged|Ready|Unchanged");

        // A pattern that does not compile: an error, nothing changes, nothing can run.
        var broken = Core.Rename.BatchRename.Preview(items, new("(", "x", UseRegex: true), out string? error, Exists);
        if (error is null || Core.Rename.BatchRename.CanRun(broken) || broken.Any(r => r.Status != Core.Rename.RenameStatus.Unchanged))
            wrong.Add("broken pattern was not refused");

        // 1 -> 2 while 2 -> 3: ready (2 is being renamed away), and planned in two passes.
        var chain = new List<Core.Rename.RenameItem> { new(dir + @"\1.txt", false), new(dir + @"\2.txt", false) };
        taken.Add(dir + @"\1.txt");
        taken.Add(dir + @"\2.txt");
        var chained = Run(new("", "{n}", StartNumber: 2), chain);
        var plan = Core.Rename.BatchRename.Plan(chained);
        Expect("chain", States(chained), "Ready|Ready");
        if (plan.Count != 2 || plan[1].Select(step => step.NewName).FirstOrDefault() != "2.txt")
            wrong.Add($"chain plan has {plan.Count} pass(es)");
        if (Core.Rename.BatchRename.Plan(Run(new("img", "photo"))).Count != 1)
            wrong.Add("a plain rename should be one pass");

        Report("batch rename rules: text, regex, numbering, extension, checks, two-pass plan",
            wrong.Count == 0, wrong.Count == 0 ? "16 cases" : string.Join("; ", wrong));
    }

    /// <summary>
    /// The batch rename window on real files through a panel: the preview, the rename as
    /// one shell operation in the history, and a chain of names traded through temporary
    /// ones with every file's content arriving where it should.
    /// </summary>
    private static async Task TestBatchRenameWindow(FilePanelViewModel panel, string root)
    {
        if (System.Windows.Application.Current?.MainWindow is not MainWindow main)
        {
            Report("batch rename window", false, "no main window");
            return;
        }

        string folder = Path.Combine(root, "rename-src");
        Directory.CreateDirectory(folder);
        foreach (string name in new[] { "a1.txt", "a2.txt", "a3.txt" }) File.WriteAllText(Path.Combine(folder, name), name);
        File.WriteAllText(Path.Combine(folder, "1.log"), "one");
        File.WriteAllText(Path.Combine(folder, "2.log"), "two");

        try
        {
            await panel.NavigateAsync(folder, recordHistory: false);
            var texts = panel.Entries.Where(e => e.Name.EndsWith(".txt")).OrderBy(e => e.Name).ToList();

            var window = main.OpenBatchRename(panel, texts, modal: false);
            await Pump();
            window.FindBox.Text = "a";
            window.ReplaceBox.Text = "b";
            await Pump();
            bool previewed = window.Preview.Count == 3
                             && window.Preview.All(r => r.Status == Core.Rename.RenameStatus.Ready)
                             && window.PreviewList.Items.Count == 3 && window.RunButton.IsEnabled;

            bool ran = await window.RunAsync();
            await Pump();
            bool renamed = ran && !window.IsVisible
                           && File.Exists(Path.Combine(folder, "b1.txt")) && File.Exists(Path.Combine(folder, "b3.txt"))
                           && !File.Exists(Path.Combine(folder, "a1.txt"))
                           && File.ReadAllText(Path.Combine(folder, "b2.txt")) == "a2.txt";
            var entry = Operations.OperationHistory.Instance.Entries.FirstOrDefault();
            bool recorded = entry is { Kind: Shell.Interop.FileOperationKind.Rename, NewNames.Count: 3 }
                            && entry.DetailText.Contains("a1.txt") && entry.DetailText.Contains("b1.txt");

            // 1.log -> 2.log while 2.log -> 3.log: two passes through temporary names.
            await panel.RefreshAsync();
            var logs = panel.Entries.Where(e => e.Name.EndsWith(".log")).OrderBy(e => e.Name).ToList();
            var chain = main.OpenBatchRename(panel, logs, modal: false);
            await Pump();
            chain.ReplaceBox.Text = "{n}";
            chain.StartBox.Text = "2";
            await Pump();
            bool chainReady = Core.Rename.BatchRename.CanRun(chain.Preview);
            bool chainRan = await chain.RunAsync();
            await Pump();
            bool chained = chainReady && chainRan
                           && File.ReadAllText(Path.Combine(folder, "2.log")) == "one"
                           && File.ReadAllText(Path.Combine(folder, "3.log")) == "two"
                           && !File.Exists(Path.Combine(folder, "1.log"))
                           && !Directory.EnumerateFiles(folder, "~ahnDir-rename-*").Any();

            Report("batch rename window: preview, rename, history, traded names",
                previewed && renamed && recorded && chained,
                $"previewed={previewed} (rows {window.Preview.Count}: " +
                string.Join(", ", window.Preview.Select(r => r.NewName + " " + r.Status)) +
                $"; list {window.PreviewList.Items.Count}, run {window.RunButton.IsEnabled}), " +
                $"renamed={renamed}, recorded={recorded}, chained={chained} (ready={chainReady}, ran={chainRan})");
        }
        finally
        {
            await panel.NavigateAsync(root, recordHistory: false);
        }
    }

    /// <summary>
    /// Inline rename (F2), including the extension.
    /// </summary>
    /// <remarks>
    /// The extension half is checked through the shell layer with the UI silenced, not
    /// through the panel: the fault it guards against -- FOFX_PRESERVEFILEEXTENSIONS, which
    /// puts the old extension back over the typed one -- turns "note.txt" -> "note.md" into
    /// a rename of the file onto itself, and an interactive operation answers that with a
    /// modal shell dialog. A regression here has to fail the run, not stop it.
    /// </remarks>
    private static async Task TestRename(FilePanelViewModel panel, string root)
    {
        string file = Path.Combine(root, "rename-me.txt");
        File.WriteAllText(file, "x");

        await panel.RefreshAsync();
        SelectOnly(panel, file);

        panel.BeginRenameCommand.Execute(null);
        panel.RenameText = "renamed.txt";
        panel.CommitRenameCommand.Execute(null);
        await Settle(panel);

        bool renamed = File.Exists(Path.Combine(root, "renamed.txt")) && !File.Exists(file);
        Report("inline rename", renamed, renamed ? "renamed.txt exists" : "rename did not take");

        async Task<string> Rename(string from, string to)
        {
            string source = Path.Combine(root, from);
            File.WriteAllText(source, "x");

            var result = await Shell.Interop.FileOperations.ExecuteAsync(new Shell.Interop.FileOperationRequest
            {
                Kind = Shell.Interop.FileOperationKind.Rename,
                Sources = [source],
                NewName = to,
                Silent = true,
            });

            if (!result.Succeeded) return $"failed 0x{result.HResult:X8}";
            return File.Exists(Path.Combine(root, to)) && !File.Exists(source) ? to : "(not " + to + ")";
        }

        // The extension alone, and both halves at once -- the second used to succeed while
        // quietly keeping the old extension, which is worse than the refusal.
        string extensionOnly = await Rename("ext-me.txt", "ext-me.md");
        string both = await Rename("ext-both.txt", "ext-other.md");
        await panel.RefreshAsync();

        Report("a rename may change the extension",
            extensionOnly == "ext-me.md" && both == "ext-other.md",
            $"extension only -> {extensionOnly}, name and extension -> {both}");

        // Single on-demand inline rename TextBox: zero TextBoxes in the list while idle,
        // exactly one while editing, zero RenameText PropertyChanged fan-out while typing,
        // and back to zero once editing ends.
        var view = FindPanelView(panel);
        var list = view?.FindName("FileList") as System.Windows.Controls.ListView;
        if (list is not null && panel.Entries.Count > 0)
        {
            await Pump();
            int idleBoxes = CountVisual<System.Windows.Controls.TextBox>(list);

            panel.SelectedEntry = panel.Entries[0];
            panel.BeginRenameCommand.Execute(null);
            await Pump();
            await Task.Delay(40);
            await Pump();

            int editingBoxes = CountVisual<System.Windows.Controls.TextBox>(list);
            var editor = FindVisual<System.Windows.Controls.TextBox>(list);
            bool editorVisible = editor is { IsVisible: true };

            int renameTextEvents = 0;
            void CountRenameText(object? s, System.ComponentModel.PropertyChangedEventArgs e)
            {
                if (e.PropertyName == nameof(FilePanelViewModel.RenameText)) renameTextEvents++;
            }

            panel.PropertyChanged += CountRenameText;
            try
            {
                if (editor is not null)
                {
                    editor.Text = "typing-a";
                    editor.Text = "typing-ab";
                    editor.Text = "typing-abc";
                }
            }
            finally
            {
                panel.PropertyChanged -= CountRenameText;
            }

            panel.CancelRenameCommand.Execute(null);
            await Pump();
            int afterBoxes = CountVisual<System.Windows.Controls.TextBox>(list);

            bool singleEditor = idleBoxes == 0 && editingBoxes == 1 && editorVisible
                                && renameTextEvents == 0 && afterBoxes == 0;
            Report("inline rename mounts one box on demand with no keystroke fan-out", singleEditor,
                $"idle={idleBoxes}, editing={editingBoxes}, visible={editorVisible}, renameTextEvents={renameTextEvents}, after={afterBoxes}");
        }

        // WarmTypeNames skips spawning/callback when all extensions are already cached.
        if (panel.Entries.Count > 0)
        {
            var entries = panel.Entries;
            var firstWarm = new TaskCompletionSource<bool>();
            Imaging.ShellImageService.Instance.WarmTypeNames(entries, () => firstWarm.TrySetResult(true));
            await Task.WhenAny(firstWarm.Task, Task.Delay(500));

            int secondCalls = 0;
            Imaging.ShellImageService.Instance.WarmTypeNames(entries, () => Interlocked.Increment(ref secondCalls));
            await Task.Delay(250);
            await Pump();

            Report("type-name warm-up skips callback when already cached", secondCalls == 0,
                $"secondCallbacks={secondCalls}");
        }
    }

    /// <summary>
    /// Verifies post-delete next-item selection, selective panel refresh (unrelated panels
    /// stay untouched), outside-click rename commit, and double-click inside the rename box
    /// not opening the item.
    /// </summary>
    private static async Task TestDeleteAndRenameUx(
        MainViewModel viewModel, FilePanelViewModel panel, FilePanelViewModel other, string root)
    {
        string dir = Path.Combine(root, "ux-focus-test");
        Directory.CreateDirectory(dir);
        foreach (string name in new[] { "a.txt", "b.txt", "c.txt", "d.txt", "e.txt" })
            File.WriteAllText(Path.Combine(dir, name), "x");

        int otherReplacements = 0;
        void CountOther(object? s, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(FilePanelViewModel.Entries)) otherReplacements++;
        }

        other.PropertyChanged += CountOther;
        try
        {
            await panel.NavigateAsync(dir, recordHistory: false);
            await Pump();

            // 1. Deleting a middle row advances selection to the next surviving row ("c.txt").
            SelectOnly(panel, Path.Combine(dir, "b.txt"));
            File.Delete(Path.Combine(dir, "b.txt"));
            await viewModel.RefreshPanelsForAsync([dir]);
            await Pump();
            string? afterSingle = panel.SelectedEntry?.Name;

            // 2. Deleting a contiguous block ("c.txt", "d.txt") advances to "e.txt".
            File.Delete(Path.Combine(dir, "c.txt"));
            File.Delete(Path.Combine(dir, "d.txt"));
            await viewModel.RefreshPanelsForAsync([dir]);
            await Pump();
            string? afterBlock = panel.SelectedEntry?.Name;

            // 3. Deleting the last row ("e.txt") falls back to the preceding surviving row ("a.txt").
            File.Delete(Path.Combine(dir, "e.txt"));
            await viewModel.RefreshPanelsForAsync([dir]);
            await Pump();
            string? afterLast = panel.SelectedEntry?.Name;

            bool unrelatedUntouched = otherReplacements == 0;
            Report("delete advances selection to next item without refreshing unrelated panels",
                afterSingle == "c.txt" && afterBlock == "e.txt" && afterLast == "a.txt" && unrelatedUntouched,
                $"afterSingle={afterSingle}, afterBlock={afterBlock}, afterLast={afterLast}, otherRefreshes={otherReplacements}");

            // 4. Double-click inside the rename box must NOT open a folder; clicking outside
            //    the box must commit the rename and keep selection on the renamed folder.
            string folder = Path.Combine(dir, "word_one word_two");
            Directory.CreateDirectory(folder);
            await panel.RefreshAsync();
            await Pump();

            var view = FindPanelView(panel);
            var list = view?.FindName("FileList") as System.Windows.Controls.ListView;
            var card = view?.FindName("PanelCard") as System.Windows.UIElement;
            if (list is null || card is null)
            {
                Report("inline rename double-click guard and outside-click commit", false, "view controls not found");
                return;
            }

            SelectOnly(panel, folder);
            await Pump();
            panel.BeginRenameCommand.Execute(null);
            await Pump();
            await Task.Delay(40);
            await Pump();

            var editor = FindVisual<System.Windows.Controls.TextBox>(list);
            bool stillSameFolder = false;
            bool stillRenamingAfterDblClick = false;
            bool committedOnOutsideClick = false;
            bool selectedAfterOutsideClick = false;
            bool detachedAfterOutsideClick = false;

            if (editor is not null)
            {
                // Simulate MouseDoubleClick bubbling from inside the rename TextBox.
                editor.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(
                    System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left)
                {
                    RoutedEvent = System.Windows.Controls.Control.MouseDoubleClickEvent,
                    Source = editor,
                });
                await Pump();

                stillSameFolder = string.Equals(panel.CurrentPath, dir, StringComparison.OrdinalIgnoreCase);
                stillRenamingAfterDblClick = panel.RenamingEntry is not null;

                // Edit text and click outside the box (on PanelCard) to commit.
                editor.Text = "renamed_outside";
                card.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(
                    System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left)
                {
                    RoutedEvent = System.Windows.Input.Mouse.PreviewMouseDownEvent,
                    Source = card,
                });
                await Settle(panel);
                await Pump();

                committedOnOutsideClick = Directory.Exists(Path.Combine(dir, "renamed_outside"))
                                          && !Directory.Exists(folder);
                selectedAfterOutsideClick = panel.SelectedEntry?.Name == "renamed_outside";
                detachedAfterOutsideClick = CountVisual<System.Windows.Controls.TextBox>(list) == 0;
            }

            Report("inline rename double-click guard and outside-click commit",
                stillSameFolder && stillRenamingAfterDblClick && committedOnOutsideClick
                && selectedAfterOutsideClick && detachedAfterOutsideClick,
                $"sameFolder={stillSameFolder}, stillRenaming={stillRenamingAfterDblClick}, " +
                $"committed={committedOnOutsideClick}, selected={panel.SelectedEntry?.Name ?? "-"}, detached={detachedAfterOutsideClick}");

            // 5. Enter commit on inline rename selects the renamed item even when it sorts elsewhere.
            panel.BeginRenameCommand.Execute(null);
            await Pump();
            await Task.Delay(40);
            await Pump();

            var editor2 = FindVisual<System.Windows.Controls.TextBox>(list);
            if (editor2 is not null && System.Windows.PresentationSource.FromVisual(editor2) is { } keySource)
            {
                editor2.Text = "zzz_renamed";
                editor2.RaiseEvent(new System.Windows.Input.KeyEventArgs(
                    System.Windows.Input.Keyboard.PrimaryDevice, keySource, 0, System.Windows.Input.Key.Enter)
                {
                    RoutedEvent = System.Windows.Input.Keyboard.KeyDownEvent,
                });
                await Settle(panel);
                await Pump();
            }

            bool enterCommitted = Directory.Exists(Path.Combine(dir, "zzz_renamed"));
            bool enterSelected = panel.SelectedEntry?.Name == "zzz_renamed";
            Report("inline rename Enter keeps selection on renamed item",
                enterCommitted && enterSelected,
                $"committed={enterCommitted}, selected={panel.SelectedEntry?.Name ?? "-"}");
        }
        finally
        {
            other.PropertyChanged -= CountOther;
            await panel.NavigateAsync(root, recordHistory: false);
        }
    }

    private static async Task TestDuplicate(FilePanelViewModel panel, string root)
    {
        string file = Path.Combine(root, "dup-me.txt");
        File.WriteAllText(file, "original");

        await panel.RefreshAsync();
        SelectOnly(panel, file);

        // Ctrl+D proposes a free "- Copy" name in the inline box...
        panel.BeginDuplicateCommand.Execute(null);
        bool proposed = panel.IsDuplicating && panel.RenameText == "dup-me - Copy.txt";

        // ...and Enter copies under whatever name is in the box.
        panel.RenameText = "dup-me 2.txt";
        panel.CommitRenameCommand.Execute(null);
        bool copied = await WaitFor(() => File.Exists(Path.Combine(root, "dup-me 2.txt")), 5000);
        await Settle(panel);

        bool original = File.Exists(file) && File.ReadAllText(file) == "original";
        bool content = copied && File.ReadAllText(Path.Combine(root, "dup-me 2.txt")) == "original";
        bool selected = panel.SelectedEntry?.Name == "dup-me 2.txt";

        // Esc (cancel) makes nothing.
        panel.BeginDuplicateCommand.Execute(null);
        panel.CancelRenameCommand.Execute(null);
        await Task.Delay(300);
        bool noStray = !File.Exists(Path.Combine(root, "dup-me 2 - Copy.txt")) && !panel.IsDuplicating;

        Report("Ctrl+D duplicate as", proposed && copied && original && content && selected && noStray,
            $"proposed={proposed}, copied={copied}, original={original}, content={content}, selected={selected}, noStray={noStray}");
    }

    /// <summary>
    /// A click on a breadcrumb must land on that crumb's button (and go to that folder),
    /// while a click in the empty part of the bar must reach the edit-mode target behind
    /// the crumbs. Checked by hit-testing the live view, which is exactly what failed when
    /// the edit target sat on top and swallowed every click.
    /// </summary>
    private static async Task TestBreadcrumbClick(FilePanelViewModel panel, string root)
    {
        string deep = Path.Combine(root, "crumb-a", "crumb-b");
        Directory.CreateDirectory(deep);
        await panel.NavigateAsync(deep, recordHistory: false);
        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);

        var view = FindPanelView(panel);
        if (view?.FindName("BreadcrumbScroll") is not System.Windows.Controls.ScrollViewer scroll)
        {
            Report("breadcrumb click", false, "panel view or breadcrumb bar not found");
            return;
        }

        view.UpdateLayout();

        var crumbs = new List<System.Windows.Controls.Button>();
        CollectButtons(scroll, crumbs);

        // The crumb for crumb-a: the second-to-last one, a parent of where we are.
        var parent = crumbs.Count >= 2 ? crumbs[^2] : null;
        bool hitsCrumb = false;
        if (parent is not null)
        {
            // In a narrow panel the bar is scrolled to its end and most crumbs are out of
            // view; hit-test the right-most crumb whose middle is actually on screen.
            System.Windows.Controls.Button? probe = null;
            System.Windows.Point center = default;
            for (int i = crumbs.Count - 1; i >= 0 && probe is null; i--)
            {
                var c = crumbs[i];
                var inScroll = c.TranslatePoint(new System.Windows.Point(c.ActualWidth / 2, c.ActualHeight / 2), scroll);
                if (inScroll.X > 0 && inScroll.X < scroll.ActualWidth)
                {
                    probe = c;
                    center = c.TranslatePoint(new System.Windows.Point(c.ActualWidth / 2, c.ActualHeight / 2), view);
                }
            }

            var hit = probe is null ? null : view.InputHitTest(center) as System.Windows.DependencyObject;
            hitsCrumb = hit is not null && IsWithin(hit, probe!);
            var chain = new List<string>();
            for (var n = hit; n is not null && chain.Count < 12; n = System.Windows.Media.VisualTreeHelper.GetParent(n))
                chain.Add(n.GetType().Name + (n is System.Windows.FrameworkElement { Name.Length: > 0 } fe ? "#" + fe.Name : ""));
            Log($"probe '{probe?.Content}' at {center}; editing={panel.IsEditingAddress}; chain: {string.Join(" < ", chain)}");

            // What the click then does.
            parent.Command?.Execute(parent.CommandParameter);
        }

        bool navigated = await WaitFor(() =>
            string.Equals(panel.CurrentPath, Path.Combine(root, "crumb-a"), StringComparison.OrdinalIgnoreCase), 3000);

        // The empty end of the bar still opens the path for editing. A drive root leaves
        // most of the bar empty, whatever the panel width.
        await panel.NavigateAsync(Path.GetPathRoot(root)!, recordHistory: false);
        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
        view.UpdateLayout();
        var end = scroll.TranslatePoint(new System.Windows.Point(scroll.ActualWidth - 3, scroll.ActualHeight / 2), view);
        var endHit = view.InputHitTest(end) as System.Windows.DependencyObject;
        // A press there reaches the bar's edit handler and is not inside any crumb button.
        bool endIsEditTarget = endHit is not null &&
                               view.FindName("AddressArea") is System.Windows.DependencyObject area &&
                               IsWithin(endHit, area) &&
                               !crumbs.Exists(c => IsWithin(endHit, c));
        CollectButtons(scroll, crumbs);   // the drive-root crumbs, for the check above
        endIsEditTarget &= !crumbs.Exists(c => IsWithin(endHit!, c));

        Report("breadcrumb click goes to that folder; empty bar edits", hitsCrumb && navigated && endIsEditTarget,
            $"crumbs={crumbs.Count}, hitsCrumb={hitsCrumb}, navigated={navigated}, endIsEditTarget={endIsEditTarget} ({endHit?.GetType().Name})");

        await panel.NavigateAsync(root, recordHistory: false);
    }

    private static void CollectButtons(System.Windows.DependencyObject node, List<System.Windows.Controls.Button> into)
    {
        if (node is System.Windows.Controls.Button button) into.Add(button);

        int count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(node);
        for (int i = 0; i < count; i++) CollectButtons(System.Windows.Media.VisualTreeHelper.GetChild(node, i), into);
    }

    private static bool IsWithin(System.Windows.DependencyObject node, System.Windows.DependencyObject ancestor)
    {
        for (var current = node; current is not null; current = System.Windows.Media.VisualTreeHelper.GetParent(current))
        {
            if (ReferenceEquals(current, ancestor)) return true;
        }

        return false;
    }

    private static async Task TestQuickLook(MainViewModel viewModel, FilePanelViewModel panel, string root)
    {
        string dir = Path.Combine(root, "quicklook");
        Directory.CreateDirectory(dir);

        string text = Path.Combine(dir, "readme.unknownext");
        File.WriteAllText(text, "hello quick look\r\n둘째 줄");
        string log = Path.Combine(dir, "app.log");
        File.WriteAllText(log, "2026-11-19 15:00:00 INFO log preview check\r\n");
        string blob = Path.Combine(dir, "blob.unknownbin");
        File.WriteAllBytes(blob, [0x4D, 0x5A, 0, 0, 1, 2, 3, 0]);
        string png = Path.Combine(dir, "pixel.png");
        WriteTestPng(png);
        string csv = Path.Combine(dir, "table.csv");
        File.WriteAllText(csv, "a,b\r\n1,2\r\n");

        await panel.NavigateAsync(dir, recordHistory: false);
        await Settle(panel);
        panel.Activate();

        Views.QuickLookWindow? Window()
        {
            foreach (System.Windows.Window w in System.Windows.Application.Current.Windows)
            {
                if (w is Views.QuickLookWindow q) return q;
            }

            return null;
        }

        async Task<string> Show(string path)
        {
            SelectOnly(panel, path);
            var window = Window();
            if (window is { IsVisible: true })
            {
                // Open already: it follows the selection after a short hold-back.
                await WaitFor(() => window.Entry?.FullPath == path, 2000);
            }
            else
            {
                panel.Context.ToggleQuickLook?.Invoke(panel);
                window = Window();
            }

            if (window is null) return "no window";
            await WaitFor(() => window.CurrentView is not ("loading" or "none"), 8000);
            if (window.CurrentView == "handler") await WaitFor(() => window.HandlerLoaded, 8000);
            return window.CurrentView + (window.CurrentView == "handler" ? (window.HandlerLoaded ? "+loaded" : "+notloaded") : "");
        }

        string textView = await Show(text);
        string logView = await Show(log);
        string imageView = await Show(png);
        string infoView = await Show(blob);
        string csvView = await Show(csv);

        // Office: only when a sample is supplied, because it starts Excel.
        // EXPLORER_TEST_XLSX=<path to an .xlsx> pages xlsx -> xlsx -> text -> xlsx.
        string? sample = Environment.GetEnvironmentVariable("EXPLORER_TEST_XLSX");
        if (!string.IsNullOrWhiteSpace(sample) && File.Exists(sample))
        {
            string x1 = Path.Combine(dir, "office-1.xlsx");
            string x2 = Path.Combine(dir, "office-2.xlsx");
            File.Copy(sample, x1, true);
            File.Copy(sample, x2, true);
            await panel.RefreshAsync();

            var clock = Stopwatch.StartNew();
            string a = await Show(x1);
            long first = clock.ElapsedMilliseconds;
            string b = await Show(x2);
            string c = await Show(text);
            string d = await Show(x1);
            bool officeOk = a == "handler+loaded" && b == "handler+loaded" && c == "text" && d == "handler+loaded";
            Report("quick look: Office xlsx paging", officeOk, $"x1={a} ({first} ms), x2={b}, text={c}, x1 again={d}");
        }

        var window = Window();
        bool open = window is { IsVisible: true };

        // Title-bar × (Window.Close -> OnClosing) must actually close and destroy the window
        // so no hidden owned HWND lingers in DWM / taskbar hover previews, while keeping bounds.
        bool closeButtonClosed = false;
        bool reopenedWithBounds = false;
        if (window is not null)
        {
            window.Left = 140;
            window.Top = 130;
            window.Width = 740;
            window.Height = 520;
            await Pump();

            window.Close();
            await WaitFor(() => Window() is null, 2000);
            closeButtonClosed = Window() is null;

            // Reopen with Space: fresh window appears with the remembered bounds.
            panel.Context.ToggleQuickLook?.Invoke(panel);
            await WaitFor(() => Window() is { IsVisible: true }, 2000);
            var reopened = Window();
            reopenedWithBounds = reopened is not null
                                 && !ReferenceEquals(reopened, window)
                                 && Math.Abs(reopened.Left - 140) < 2
                                 && Math.Abs(reopened.Top - 130) < 2
                                 && Math.Abs(reopened.Width - 740) < 2
                                 && Math.Abs(reopened.Height - 520) < 2;
        }

        // Space again in the same panel closes and destroys the window (no lingering HWND).
        panel.Context.ToggleQuickLook?.Invoke(panel);
        await WaitFor(() => Window() is null, 2000);
        bool closed = Window() is null;

        bool ok = open && closeButtonClosed && reopenedWithBounds && closed && textView == "text" && logView == "text" &&
                  imageView == "image" && infoView == "info" &&
                  csvView is "handler+loaded" or "text";
        Report("quick look: text, log, image, binary, handler; Close and Space destroy window and keep bounds", ok,
            $"text={textView}, log={logView}, image={imageView}, binary={infoView}, csv={csvView}, open={open}, closeX={closeButtonClosed}, bounds={reopenedWithBounds}, closed={closed}");

        await panel.NavigateAsync(root, recordHistory: false);
    }

    /// <summary>
    /// Wheel zoom in the picture preview: fitted at first, zooming about the pointer keeps
    /// that point still, the picture never drifts out of view, zooming past the first decode
    /// fetches the full picture, the zoom stops at 3200 %, and 0 fits again.
    /// </summary>
    private static async Task TestQuickLookZoom(string root)
    {
        string dir = Path.Combine(root, "quicklook-zoom");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "wide.png");

        // 4000 pixels wide: more than the first decode (2560), so zooming in must fetch the rest.
        const int width = 4000, height = 2400;
        var pixels = new byte[width * height];
        for (int i = 0; i < pixels.Length; i++) pixels[i] = (byte)(i % width * 255 / width);
        var source = System.Windows.Media.Imaging.BitmapSource.Create(
            width, height, 96, 96, System.Windows.Media.PixelFormats.Gray8, null, pixels, width);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(source));
        using (var stream = File.Create(path)) encoder.Save(stream);

        var window = new Views.QuickLookWindow { Width = 900, Height = 640, ShowActivated = false, Left = 40, Top = 40 };
        window.Show();
        try
        {
            var info = new FileInfo(path);
            window.ShowEntry(new Core.Model.FsEntry(info.Name, dir, false, info.Length,
                info.LastWriteTimeUtc, info.CreationTimeUtc, info.Attributes));
            await WaitFor(() => window.CurrentView == "image" && window.ImageView.ActualWidth > 0, 8000);
            await Pump();

            bool fitted = window.ImageZoom == 1 && !window.ImageAtFullResolution
                          && window.ImageView.ActualWidth <= window.ImageHost.ActualWidth + 0.5;

            // The point under the pointer stays where it is.
            var anchor = new System.Windows.Point(window.ImageHost.ActualWidth * 0.3, window.ImageHost.ActualHeight * 0.4);
            var before = window.ImageView.TransformToAncestor(window.ImageHost).Inverse.Transform(anchor);
            window.ZoomAt(2.5, anchor);
            await Pump();
            var after = window.ImageView.TransformToAncestor(window.ImageHost).Transform(before);
            bool anchored = window.ImageZoom > 2.4 && Math.Abs(after.X - anchor.X) < 1 && Math.Abs(after.Y - anchor.Y) < 1
                            && window.ZoomBadge.Visibility == System.Windows.Visibility.Visible;

            // Zoomed, the picture still covers the view: no empty band on either side.
            var box = window.ImageView.TransformToAncestor(window.ImageHost)
                .TransformBounds(new System.Windows.Rect(0, 0, window.ImageView.ActualWidth, window.ImageView.ActualHeight));
            bool covers = box.Left <= 0.5 && box.Right >= window.ImageHost.ActualWidth - 0.5;

            // Past the first decode: the full picture is fetched, and the zoom looks the same.
            window.ZoomAt(6, anchor);
            double pixelZoom = window.PixelZoom;
            await WaitFor(() => window.ImageAtFullResolution, 8000);
            await Pump();
            bool full = window.ImageAtFullResolution
                        && ((System.Windows.Media.Imaging.BitmapSource)window.ImageView.Source).PixelWidth == width
                        && Math.Abs(window.PixelZoom - pixelZoom) < 0.02;

            // It stops at 3200 %.
            for (int i = 0; i < 40; i++) window.ZoomAt(2, anchor);
            bool capped = window.PixelZoom <= 32.01 && window.PixelZoom > 31;

            window.ResetZoom();
            await Pump();
            bool reset = window.ImageZoom == 1 && window.ZoomBadge.Visibility != System.Windows.Visibility.Visible;

            Report("picture preview zooms with the wheel, about the pointer, up to 3200 %",
                fitted && anchored && covers && full && capped && reset,
                $"fitted={fitted}, anchored={anchored}, covers={covers}, full decode={full}, capped={capped} " +
                $"({window.PixelZoom:0.0}), reset={reset}");
        }
        finally
        {
            window.CloseForGood();
            await Pump();
        }
    }

    /// <summary>
    /// Markdown in Quick Look: drawn by the app with an outline of its headings. A heading
    /// inside a code fence or a quote is not one; a click on the outline brings its heading
    /// to the top; scrolling by hand moves the outline's marker; an anchor link jumps.
    /// </summary>
    /// <summary>
    /// A file whose only preview handler is shell32's own text previewer is drawn by the
    /// built-in text view instead.
    /// </summary>
    /// <remarks>
    /// That handler paints its page white whatever the system theme is, and it is another
    /// process's window, so nothing at this end can colour it: a .bat in the dark theme
    /// was a sheet of white inside a dark window. Which extensions land on it is per
    /// machine -- with PowerToys installed only .bat and .cmd do, because its Monaco
    /// handler does not register for them -- so the case says SKIP rather than fail where
    /// something else has claimed the extension.
    /// </remarks>
    private static async Task TestBatchFilePreview(string root)
    {
        string dir = Path.Combine(root, "quicklook-bat");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "build.bat");
        File.WriteAllText(path, "@echo off\r\nrem a batch file\r\nsetlocal\r\necho hello\r\n");

        var handler = Shell.PreviewHandlerHost.FindHandler(path);
        if (handler != Views.QuickLookWindow.WindowsTextPreviewer)
        {
            Log($"SKIP  a .bat is previewed by the built-in text view (handler is {handler?.ToString() ?? "none"})");
            return;
        }

        var window = new Views.QuickLookWindow { Width = 820, Height = 560, ShowActivated = false, Left = 40, Top = 40 };
        window.Show();
        try
        {
            var info = new FileInfo(path);
            window.ShowEntry(new Core.Model.FsEntry(info.Name, dir, false, info.Length,
                info.LastWriteTimeUtc, info.CreationTimeUtc, info.Attributes));

            bool shown = await WaitFor(() => window.CurrentView == "text", 5000);
            await Pump();

            bool content = window.TextView.Text.Contains("echo hello");

            // Transparent over the card, so the preview is whatever colour the theme is
            // painting behind it -- which is the whole point of declining the handler.
            bool themed = window.TextView.Background is null
                          or System.Windows.Media.SolidColorBrush { Color.A: 0 };

            Report("a .bat is previewed by the built-in text view, not the white one",
                shown && content && themed,
                $"view={window.CurrentView}, text={content}, transparent={themed}, "
                + $"declined handler {handler}");
        }
        finally
        {
            window.CloseForGood();
            await Pump();
        }
    }

    private static async Task TestQuickLookMarkdown(string root)
    {
        string dir = Path.Combine(root, "quicklook-md");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "notes.md");

        var md = new System.Text.StringBuilder();
        md.AppendLine("# Title").AppendLine().AppendLine("Intro with a [jump](#part-c) link.").AppendLine();
        md.AppendLine("```").AppendLine("# not a heading").AppendLine("```").AppendLine();
        md.AppendLine("> # quoted, not in the outline").AppendLine();
        foreach (string part in new[] { "A", "B", "C", "D" })
        {
            md.AppendLine("## Part " + part).AppendLine();
            for (int i = 0; i < 40; i++) md.AppendLine($"Line {i} of part {part}.").AppendLine();
        }

        md.AppendLine("Setext heading").AppendLine("--------------").AppendLine().AppendLine("| a | b |").AppendLine("|---|---|").AppendLine("| 1 | 2 |");
        File.WriteAllText(path, md.ToString());

        var window = new Views.QuickLookWindow { Width = 900, Height = 640, ShowActivated = false, Left = 40, Top = 40 };
        window.Show();
        try
        {
            var info = new FileInfo(path);
            window.ShowEntry(new Core.Model.FsEntry(info.Name, dir, false, info.Length,
                info.LastWriteTimeUtc, info.CreationTimeUtc, info.Attributes));
            await WaitFor(() => window.CurrentView == "markdown" && window.MarkdownHeadings.Count > 0, 5000);
            await Pump();

            var headings = window.MarkdownHeadings;
            string names = string.Join("|", headings.Select(h => h.Text));
            bool outline = names == "Title|Part A|Part B|Part C|Part D|Setext heading" &&
                           headings[0].Level == 1 && headings[1].Level == 2 && headings[5].Level == 2;

            // The outline click: Part C comes to the top and is the one marked.
            var partC = headings[3];
            window.JumpToHeading(partC);
            await Pump();
            double offsetC = window.MarkdownOffset;
            bool jumped = offsetC > 100 && ReferenceEquals(window.CurrentHeading, partC);

            // Scrolled by hand, the marker follows: top -> Title, just past Part B -> Part B,
            // the very end -> the last heading.
            window.ScrollMarkdown(0);
            await Pump();
            bool top = ReferenceEquals(window.CurrentHeading, headings[0]);

            window.JumpToHeading(headings[2]);
            await Pump();
            double offsetB = window.MarkdownOffset;
            window.ScrollMarkdown(offsetB + 60);
            await Pump();
            bool middle = ReferenceEquals(window.CurrentHeading, headings[2]);

            window.ScrollMarkdown(1e9);
            await Pump();
            bool end = ReferenceEquals(window.CurrentHeading, headings[^1]);
            bool followed = top && middle && end;

            Report("quick look: markdown with a heading outline that scrolls and follows", outline && jumped && followed,
                $"headings={names}, jumped={jumped} ({offsetC:0}), follows top={top} middle={middle} end={end} (now {window.CurrentHeading?.Text})");
        }
        finally
        {
            window.CloseForGood();
            await Pump();
        }
    }

    /// <summary>
    /// Video and audio in Quick Look, silently (volume 0): a generated WAV opens without
    /// playing, knows its length, plays and pauses, seeks, and leaves the file free the moment
    /// the preview moves on. <c>EXPLORER_TEST_MEDIA</c> (paths separated by ';') adds real
    /// files, each timed from open to ready.
    /// </summary>
    private static async Task TestQuickLookMedia(MainViewModel viewModel, string root)
    {
        string dir = Path.Combine(root, "quicklook-media");
        Directory.CreateDirectory(dir);
        string wav = Path.Combine(dir, "tone.wav");
        WriteTestWav(wav, seconds: 2);
        string second = Path.Combine(dir, "tone2.wav");
        WriteTestWav(second, seconds: 1);
        string other = Path.Combine(dir, "other.txt");
        File.WriteAllText(other, "next");

        Core.Model.FsEntry Entry(string path)
        {
            var info = new FileInfo(path);
            return new Core.Model.FsEntry(info.Name, info.DirectoryName!, false, info.Length,
                info.LastWriteTimeUtc, info.CreationTimeUtc, info.Attributes);
        }

        var window = new Views.QuickLookWindow { Width = 800, Height = 560, ShowActivated = false, Left = 60, Top = 60 };
        double volume = window.MediaVolume;
        window.MediaVolume = 0;
        window.Show();
        try
        {
            var clock = Stopwatch.StartNew();
            window.ShowEntry(Entry(wav));
            await WaitFor(() => window.MediaReady, 15000);
            long openMs = clock.ElapsedMilliseconds;
            await Pump();

            bool opened = window.CurrentView == "media" && window.MediaReady && !window.IsPlaying
                          && Math.Abs(window.MediaDuration.TotalSeconds - 2) < 0.2;

            window.TogglePlayback();
            await Task.Delay(700);
            await Pump();
            bool played = window.IsPlaying && window.MediaPosition.TotalSeconds > 0.2;
            window.TogglePlayback();
            bool paused = !window.IsPlaying;

            window.SeekBy(-10);
            bool seeked = window.MediaPosition == TimeSpan.Zero;

            // Moving on closes the player: the file can be opened exclusively at once.
            window.ShowEntry(Entry(other));
            await Pump();
            bool released;
            try
            {
                using (new FileStream(wav, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                released = true;
            }
            catch (IOException)
            {
                released = false;
            }

            // Autoplay (the setting, on by default): the next file starts by itself -- at volume 0.
            bool autoplayDefault = viewModel.QuickLookAutoplay;
            window.AutoPlay = () => true;
            window.ShowEntry(Entry(second));
            await WaitFor(() => window.IsPlaying, 8000);
            bool autoplayed = autoplayDefault && window.IsPlaying;
            window.AutoPlay = () => false;

            // Real files, opt-in: how long each takes from open to ready.
            var timings = new List<string>();
            string? extra = Environment.GetEnvironmentVariable("EXPLORER_TEST_MEDIA");
            foreach (string path in (extra ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!File.Exists(path)) continue;
                var timer = Stopwatch.StartNew();
                window.ShowEntry(Entry(path));
                await WaitFor(() => window.MediaReady || window.CurrentView == "info", 20000);
                timings.Add($"{Path.GetFileName(path)}={(window.MediaReady ? $"{timer.ElapsedMilliseconds} ms, {window.MediaDuration:mm\\:ss}" : window.CurrentView)}");
            }

            Report("video and audio preview: opens, plays, pauses, seeks, lets the file go; autoplays by default",
                opened && played && paused && seeked && released && autoplayed,
                $"opened={opened} in {openMs} ms ({window.MediaDuration.TotalSeconds:0.0} s), played={played}, paused={paused}, " +
                $"seeked={seeked}, released={released}, autoplayed={autoplayed} (default {autoplayDefault})" + (timings.Count > 0 ? "; " + string.Join(", ", timings) : string.Empty));
        }
        finally
        {
            window.MediaVolume = volume;
            window.CloseForGood();
            await Pump();
        }
    }

    /// <summary>A mono 16-bit PCM WAV of a quiet tone (never heard: the test plays it at volume 0).</summary>
    private static void WriteTestWav(string path, int seconds)
    {
        const int rate = 22050;
        int samples = rate * seconds;
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write("RIFF"u8);
        writer.Write(36 + samples * 2);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(rate);
        writer.Write(rate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(samples * 2);
        for (int i = 0; i < samples; i++) writer.Write((short)(Math.Sin(i * 2 * Math.PI * 440 / rate) * 2000));
    }

    private static void WriteTestPng(string path)
    {
        var bitmap = System.Windows.Media.Imaging.BitmapSource.Create(
            2, 2, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null,
            new byte[] { 0, 0, 255, 255, 0, 255, 0, 255, 255, 0, 0, 255, 255, 255, 255, 255 }, 8);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    /// <summary>
    /// The preview window never takes the keyboard, so Space keeps closing it and the
    /// arrow keys keep paging through the file list -- clicked in or not.
    /// </summary>
    /// <remarks>
    /// The click itself cannot be tested from here (no input is sent to this PC), so the
    /// two halves are checked separately: the window answers Windows' own "should this
    /// click activate you?" question with no, and Space reaching the window still closes
    /// it. Asking the window that question is an ordinary message to our own test window,
    /// not input put into the system.
    /// </remarks>
    private static async Task TestQuickLookKeepsKeyboardOut(string root)
    {
        string dir = Path.Combine(root, "quicklook-keys");
        Directory.CreateDirectory(dir);
        string png = Path.Combine(dir, "pixel.png");
        WriteTestPng(png);

        var window = new Views.QuickLookWindow { Width = 700, Height = 500, ShowActivated = false, Left = 80, Top = 80 };
        bool dismissed = false;
        window.Dismissed += () => dismissed = true;
        window.Show();
        try
        {
            var info = new FileInfo(png);
            window.ShowEntry(new Core.Model.FsEntry(info.Name, dir, false, info.Length,
                info.LastWriteTimeUtc, info.CreationTimeUtc, info.Attributes));
            await WaitFor(() => window.CurrentView == "image", 8000);
            await Pump();

            // WM_MOUSEACTIVATE: 3 is MA_NOACTIVATE, "take the click, leave the keyboard".
            IntPtr handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
            IntPtr answer = SendMessage(handle, 0x0021, handle, IntPtr.Zero);
            bool refusesActivation = answer == new IntPtr(3);

            // And it pulls the main window forward only when another application is in
            // front. Reading an inactive owner alone threw the focus back and forth on
            // every click, because a preview handler takes the focus for itself.
            uint us = (uint)Environment.ProcessId;
            bool raising = Views.QuickLookWindow.ShouldRaiseOwner(false, us + 1)
                           && !Views.QuickLookWindow.ShouldRaiseOwner(false, us)
                           && !Views.QuickLookWindow.ShouldRaiseOwner(true, us + 1);

            // And if it does end up with the keyboard anyway -- activated in code, as the
            // line below does -- Space still closes it rather than doing nothing.
            window.Activate();
            await Task.Delay(150);
            await Pump();
            var focused = System.Windows.Input.Keyboard.FocusedElement;
            bool keyboardLands = focused is System.Windows.DependencyObject inside
                && (ReferenceEquals(inside, window)
                    || (inside is System.Windows.Media.Visual visual && window.IsAncestorOf(visual)));

            if (focused is System.Windows.UIElement target)
            {
                target.RaiseEvent(new System.Windows.Input.KeyEventArgs(
                    System.Windows.Input.Keyboard.PrimaryDevice,
                    System.Windows.PresentationSource.FromVisual(window),
                    0, System.Windows.Input.Key.Space)
                { RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent });
            }

            await Pump();

            Report("preview window refuses the keyboard; Space still closes it",
                refusesActivation && raising && keyboardLands && dismissed,
                $"WM_MOUSEACTIVATE answered {answer} (3 = no), raises owner only for others={raising}, focus={focused?.GetType().Name ?? "none"} " +
                $"in window={keyboardLands}, Space closed={dismissed}");
        }
        finally
        {
            window.CloseForGood();
            await Pump();
        }
    }

    /// <summary>
    /// The crash log: a record that names the exception and the file on screen, and a
    /// log that stays short enough to open.
    /// </summary>
    /// <remarks>
    /// Written against the sandbox directly rather than through <c>Record</c>, which
    /// deliberately writes nothing while the self-test holds <c>SettingsStore.ReadOnly</c>
    /// -- a test must not leave crash records in a real data folder.
    /// </remarks>
    private static void TestCrashLog(string root)
    {
        string dir = Path.Combine(root, "crash-log");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, CrashLog.FileName);

        string first = CrashLog.Format("preview thread", new InvalidOperationException("boom"),
            new DateTime(2026, 11, 24, 9, 17, 0), @"preview C:\books\sheet.xlsx");
        CrashLog.Write(dir, first);
        CrashLog.Write(dir, CrashLog.Format("UI thread", new NotSupportedException("second"),
            new DateTime(2026, 11, 24, 9, 18, 0), null));

        string both = File.ReadAllText(path);
        bool records = both.Contains("InvalidOperationException") && both.Contains("boom")
            && both.Contains("sheet.xlsx") && both.Contains("preview thread")
            && both.Contains("NotSupportedException") && both.Contains("2026-11-24 09:18:00");

        // A log too long to open is the same as no log. The oldest records go, a whole
        // record at a time, so the file never starts in the middle of a stack.
        File.WriteAllText(path, string.Concat(Enumerable.Repeat(first, 2000)));
        CrashLog.Write(dir, CrashLog.Format("UI thread", new Exception("newest"),
            new DateTime(2026, 11, 24, 9, 19, 0), null));

        string capped = File.ReadAllText(path);
        bool trimmed = capped.Length < 80 * 1024 && capped.Contains("newest")
            && capped.StartsWith("---- ", StringComparison.Ordinal);

        Report("a crash writes a record, and the log stays readable",
            records && trimmed,
            $"records={records}, {capped.Length / 1024} KB after 2,000 old ones, " +
            $"starts on a record boundary and keeps the newest={trimmed}");
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    /// <summary>
    /// An archive in Quick Look: the structure inside it, read without unpacking
    /// anything, folders that open and close, and the two places the extract menu offers.
    /// </summary>
    /// <remarks>
    /// Only a .zip is built here, because that is the one format the test can make with
    /// nothing installed. The reader knows nothing about formats either -- it asks the
    /// shell -- so whatever this Windows can walk into (7z, rar and tar from Windows 11
    /// 23H2) takes the very same path. A file the shell cannot walk into must still
    /// preview the way it did before any of this existed, which the renamed copy checks.
    /// </remarks>
    private static async Task TestArchivePreview(string root)
    {
        string dir = Path.Combine(root, "archive");
        string source = Path.Combine(dir, "source");
        Directory.CreateDirectory(Path.Combine(source, "docs", "deep"));
        File.WriteAllText(Path.Combine(source, "top.txt"), "top level");
        File.WriteAllText(Path.Combine(source, "docs", "inner.txt"), "inner");
        File.WriteAllText(Path.Combine(source, "docs", "deep", "deeper.txt"), "deeper!");
        const long unpacked = 9 + 5 + 7;

        string zip = Path.Combine(dir, "pack.zip");
        if (File.Exists(zip)) File.Delete(zip);
        System.IO.Compression.ZipFile.CreateFromDirectory(source, zip);

        // A second archive wrapped in one root folder, as nearly every download is.
        string wrapped = Path.Combine(dir, "wrapped.zip");
        if (File.Exists(wrapped)) File.Delete(wrapped);
        System.IO.Compression.ZipFile.CreateFromDirectory(Path.Combine(dir, "source", "docs"), wrapped,
            System.IO.Compression.CompressionLevel.Fastest, includeBaseDirectory: true);

        // The same bytes under an extension no shell folder claims: still a plain file.
        string plain = Path.Combine(dir, "pack.notanarchive");
        File.Copy(zip, plain, overwrite: true);

        Core.Model.FsEntry Entry(string path)
        {
            var info = new FileInfo(path);
            return new Core.Model.FsEntry(info.Name, info.DirectoryName!, false, info.Length,
                info.LastWriteTimeUtc, info.CreationTimeUtc, info.Attributes);
        }

        string Shape(Views.QuickLookWindow w) => w.ArchiveRows is null
            ? "none"
            : string.Join(", ", w.ArchiveRows.Visible.Select(row => new string('.', row.Depth) + row.Name));

        var window = new Views.QuickLookWindow { Width = 820, Height = 560, ShowActivated = false, Left = 70, Top = 70 };
        window.Show();
        try
        {
            var clock = Stopwatch.StartNew();
            window.ShowEntry(Entry(zip));
            bool shown = await WaitFor(() => window.CurrentView == "archive", 8000);
            long readMs = clock.ElapsedMilliseconds;
            await Pump();

            // Captured here: the view changes again below, and a detail line that reported
            // the value at the end would describe a different moment than the check.
            string archiveView = window.CurrentView;

            var listing = window.Archive;
            bool counted = listing is { Files: 3, Folders: 2, Truncated: false }
                           && listing.TotalSize == unpacked;

            // Closed to begin with: the top level and nothing else, folders first.
            var outline = window.ArchiveRows!;
            bool closed = Shape(window) == "docs, top.txt";

            // A folder opens where it sits, and only one level of it.
            outline.Toggle(outline.Roots[0]);
            await Pump();
            bool opened = Shape(window) == "docs, .deep, .inner.txt, top.txt"
                          && outline.Roots[0].IsExpanded && outline.Roots[0].Chevron.Length > 0;

            outline.Toggle(outline.Roots[0].Children[0]);
            await Pump();
            bool deepOpened = Shape(window) == "docs, .deep, ..deeper.txt, .inner.txt, top.txt";

            // Closing takes the whole subtree with it, open grandchildren included.
            outline.Toggle(outline.Roots[0]);
            await Pump();
            bool reclosed = Shape(window) == "docs, top.txt" && !outline.Roots[0].IsExpanded;

            // A file shows what it would unpack to; a folder shows no size and no chevron
            // is drawn for a row with nothing under it.
            outline.Toggle(outline.Roots[0]);
            var rows = outline.Visible;
            var inner = rows.FirstOrDefault(row => row.Name == "inner.txt");
            var docs = rows.FirstOrDefault(row => row.Name == "docs");
            bool sized = inner is not null && inner.Entry.Size == 5 && inner.SizeText.Length > 0
                         && inner.Chevron.Length == 0
                         && docs is not null && docs.SizeText.Length == 0 && docs.Entry.IsDirectory;

            // Nothing was unpacked to show any of that: the listing came from the
            // archive's own table of contents, so no temporary copy exists.
            bool noSpill = Directory.GetDirectories(dir).Length == 1;   // just "source"

            // The extract menu names the folder it would make, after this archive.
            window.ExtractButton.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            await Pump();
            var menu = window.ExtractMenu;
            string entries = menu is null
                ? "no menu"
                : string.Join(" | ", menu.Items.OfType<System.Windows.Controls.MenuItem>().Select(item => item.Header?.ToString()));
            bool offers = entries == Settings.Loc.Format("S_Archive_ExtractInto", "pack")
                          + " | " + Settings.Loc.Text("S_Archive_ExtractHere")
                          && menu is { IsOpen: true };   // a menu in a window that refuses
                                                         // activation must still stay up
            if (menu is not null) menu.IsOpen = false;

            // One root folder: that chain is opened, so the archive is never a single row.
            window.ShowEntry(Entry(wrapped));
            await WaitFor(() => window.CurrentView == "archive" && window.Archive?.Folders == 2, 8000);
            await Pump();
            bool unwrapped = Shape(window) == "docs, .deep, .inner.txt";

            window.ShowEntry(Entry(plain));
            await WaitFor(() => window.CurrentView is not ("loading" or "none"), 8000);
            string plainView = window.CurrentView;
            bool notAnArchive = plainView != "archive" && window.Archive is null
                                && window.ExtractButton.Visibility != System.Windows.Visibility.Visible;

            Report("archive preview: structure, open and close, extract menu",
                shown && counted && closed && opened && deepOpened && reclosed && sized && noSpill
                && offers && unwrapped && notAnArchive,
                $"view={archiveView}, read in {readMs} ms, files={listing?.Files}, folders={listing?.Folders}, " +
                $"unpacked={listing?.TotalSize}, closed={closed}, opened={opened}, deep={deepOpened}, " +
                $"reclosed={reclosed}, sized={sized}, no spill={noSpill}, menu=[{entries}], " +
                $"single root chain={unwrapped}, renamed copy={plainView}");
        }
        finally
        {
            window.CloseForGood();
            await Pump();
        }
    }

    /// <summary>
    /// The extract menu's two choices: a new folder beside the archive, named after it
    /// (and "pack (2)" the second time), or the folder the archive is already in.
    /// </summary>
    private static async Task TestArchiveExtract(FilePanelViewModel panel, string root)
    {
        string dir = Path.Combine(root, "archive");
        string zip = Path.Combine(dir, "pack.zip");

        await panel.NavigateAsync(dir, recordHistory: false);
        await Settle(panel);

        Core.Model.FsEntry? archive = null;
        foreach (var entry in panel.Entries)
        {
            if (string.Equals(entry.Name, "pack.zip", StringComparison.OrdinalIgnoreCase)) archive = entry;
        }

        if (archive is null)
        {
            Report("archive extract", false, "pack.zip is not in the listing");
            return;
        }

        var clock = Stopwatch.StartNew();
        var first = await panel.ExtractArchiveAsync(archive, ViewModels.ArchiveExtractTo.NewFolder);
        long ms = clock.ElapsedMilliseconds;

        string folder = Path.Combine(dir, "pack");
        string top = Path.Combine(folder, "top.txt");
        string deep = Path.Combine(folder, "docs", "deep", "deeper.txt");
        bool unpacked = first is { Succeeded: true } && File.Exists(top) && File.Exists(deep)
                        && File.ReadAllText(top) == "top level" && File.ReadAllText(deep) == "deeper!";

        // Again: beside the first folder, never into it.
        var second = await panel.ExtractArchiveAsync(archive, ViewModels.ArchiveExtractTo.NewFolder);
        string again = Path.Combine(dir, "pack (2)");
        bool separate = second is { Succeeded: true } && File.Exists(Path.Combine(again, "top.txt"))
                        && Directory.GetFileSystemEntries(folder).Length == 2;   // top.txt and docs

        // Into the folder the archive is in: the contents land beside the archive itself,
        // with no folder of their own.
        string here = Path.Combine(root, "archive-here");
        Directory.CreateDirectory(here);
        string copy = Path.Combine(here, "pack.zip");
        File.Copy(zip, copy, overwrite: true);
        await panel.NavigateAsync(here, recordHistory: false);
        await Settle(panel);

        Core.Model.FsEntry? beside = null;
        foreach (var entry in panel.Entries)
        {
            if (string.Equals(entry.Name, "pack.zip", StringComparison.OrdinalIgnoreCase)) beside = entry;
        }

        var third = beside is null
            ? null
            : await panel.ExtractArchiveAsync(beside, ViewModels.ArchiveExtractTo.CurrentFolder);

        bool inPlace = third is { Succeeded: true }
                       && File.Exists(Path.Combine(here, "top.txt"))
                       && File.Exists(Path.Combine(here, "docs", "deep", "deeper.txt"))
                       && !Directory.Exists(Path.Combine(here, "pack"));

        // The archive itself is untouched by any of it.
        bool intact = File.Exists(zip) && new FileInfo(zip).Length > 0;

        Report("archive extract: named folder, then \"(2)\", or in place",
            unpacked && separate && inPlace && intact,
            $"first={first?.Succeeded} in {ms} ms, files in {Path.GetFileName(folder)}=" +
            $"{(Directory.Exists(folder) ? Directory.GetFileSystemEntries(folder).Length : -1)}, " +
            $"second={second?.Succeeded} ({Path.GetFileName(again)} exists={Directory.Exists(again)}), " +
            $"in place={third?.Succeeded} (no pack folder={!Directory.Exists(Path.Combine(here, "pack"))}), " +
            $"archive intact={intact}, error={panel.ErrorText ?? "-"}");

        await panel.NavigateAsync(root, recordHistory: false);
        await Settle(panel);
    }

    /// <summary>
    /// Writes a workbook the way Excel lays one out, exercising the parts that are easy
    /// to get wrong, so the case needs no Excel installed and no sample file in the repo.
    /// </summary>
    /// <remarks>
    /// Deliberately awkward: the first tab lives in sheet2.xml (tab order, relationship id
    /// and part number are three different things), a sheet is hidden, a shared string
    /// carries the phonetic hint a Korean Excel writes, column C and row 3 are missing, and
    /// the values cover a built-in date format, a built-in percentage, a custom thousands
    /// format, a boolean, an error, an inline string and a formula's cached result.
    /// </remarks>
    private static void WriteWorkbook(string path)
    {
        if (File.Exists(path)) File.Delete(path);

        const string main = "xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" " +
            "xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"";

        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        using var zip = new System.IO.Compression.ZipArchive(
            file, System.IO.Compression.ZipArchiveMode.Create);

        void Part(string name, string xml)
        {
            using var writer = new StreamWriter(zip.CreateEntry(name).Open(),
                new System.Text.UTF8Encoding(false));
            writer.Write("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" + xml);
        }

        Part("[Content_Types].xml",
            "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">" +
            "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>" +
            "<Default Extension=\"xml\" ContentType=\"application/xml\"/></Types>");

        Part("_rels/.rels",
            "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
            "<Relationship Id=\"rId1\" Target=\"xl/workbook.xml\" " +
            "Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\"/>" +
            "</Relationships>");

        // activeTab counts the hidden sheet too: 1 is "Notes".
        Part("xl/workbook.xml",
            $"<workbook {main}><bookViews><workbookView activeTab=\"1\"/></bookViews><sheets>" +
            "<sheet name=\"Data\" sheetId=\"2\" r:id=\"rId1\"/>" +
            "<sheet name=\"Notes\" sheetId=\"1\" r:id=\"rId2\"/>" +
            "<sheet name=\"Secret\" sheetId=\"3\" state=\"hidden\" r:id=\"rId3\"/>" +
            "</sheets></workbook>");

        const string rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/";
        Part("xl/_rels/workbook.xml.rels",
            "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
            $"<Relationship Id=\"rId1\" Target=\"worksheets/sheet2.xml\" Type=\"{rel}worksheet\"/>" +
            $"<Relationship Id=\"rId2\" Target=\"worksheets/sheet1.xml\" Type=\"{rel}worksheet\"/>" +
            $"<Relationship Id=\"rId3\" Target=\"worksheets/sheet3.xml\" Type=\"{rel}worksheet\"/>" +
            $"<Relationship Id=\"rId4\" Target=\"styles.xml\" Type=\"{rel}styles\"/>" +
            $"<Relationship Id=\"rId5\" Target=\"sharedStrings.xml\" Type=\"{rel}sharedStrings\"/>" +
            "</Relationships>");

        Part("xl/sharedStrings.xml",
            $"<sst {main} count=\"7\" uniqueCount=\"7\">" +
            "<si><t>Region</t></si>" +
            "<si><t>Units</t></si>" +
            "<si><t>Share</t></si>" +
            "<si><t>서울</t><rPh sb=\"0\" eb=\"2\"><t>SEOUL</t></rPh></si>" +
            "<si><t>Notes only</t></si>" +
            "<si><t>Secret</t></si>" +
            "<si><t>Gap</t></si></sst>");

        // xf 0 general, 1 built-in date (14), 2 built-in 0.00% (10), 3 custom thousands.
        Part("xl/styles.xml",
            $"<styleSheet {main}><numFmts count=\"1\">" +
            "<numFmt numFmtId=\"164\" formatCode=\"#,##0.00\"/></numFmts>" +
            "<cellStyleXfs count=\"1\"><xf numFmtId=\"0\"/></cellStyleXfs>" +
            "<cellXfs count=\"4\"><xf numFmtId=\"0\"/><xf numFmtId=\"14\" applyNumberFormat=\"1\"/>" +
            "<xf numFmtId=\"10\" applyNumberFormat=\"1\"/><xf numFmtId=\"164\" applyNumberFormat=\"1\"/>" +
            "</cellXfs></styleSheet>");

        Part("xl/worksheets/sheet2.xml",
            $"<worksheet {main}><dimension ref=\"A1:D4\"/><sheetData>" +
            "<row r=\"1\"><c r=\"A1\" t=\"s\"><v>0</v></c><c r=\"B1\" t=\"s\"><v>1</v></c>" +
            "<c r=\"D1\" t=\"s\"><v>6</v></c></row>" +
            "<row r=\"2\"><c r=\"A2\" t=\"s\"><v>3</v></c><c r=\"B2\" s=\"3\"><v>1200</v></c>" +
            "<c r=\"C2\" s=\"1\"><f>DATE(2026,3,14)</f><v>46095</v></c>" +
            "<c r=\"D2\" t=\"b\"><v>1</v></c></row>" +
            "<row r=\"4\"><c r=\"A4\" t=\"inlineStr\"><is><t>inline</t></is></c>" +
            "<c r=\"B4\" t=\"e\"><f>#REF!</f><v>#REF!</v></c>" +
            "<c r=\"C4\"><f>SUM(1,6.5)</f><v>7.5</v></c>" +
            "<c r=\"D4\" s=\"2\"><v>0.1536</v></c></row>" +
            "</sheetData></worksheet>");

        Part("xl/worksheets/sheet1.xml",
            $"<worksheet {main}><sheetData><row r=\"1\">" +
            "<c r=\"A1\" t=\"s\"><v>4</v></c></row></sheetData></worksheet>");

        Part("xl/worksheets/sheet3.xml",
            $"<worksheet {main}><sheetData><row r=\"1\">" +
            "<c r=\"A1\" t=\"s\"><v>5</v></c></row></sheetData></worksheet>");
    }

    /// <summary>A workbook of one tall column, for the scrolling case.</summary>
    private static void WriteTallWorkbook(string path, int rows)
    {
        if (File.Exists(path)) File.Delete(path);

        const string main = "xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" " +
            "xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"";

        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        using var zip = new System.IO.Compression.ZipArchive(
            file, System.IO.Compression.ZipArchiveMode.Create);

        void Part(string name, string xml)
        {
            using var writer = new StreamWriter(zip.CreateEntry(name).Open(),
                new System.Text.UTF8Encoding(false));
            writer.Write("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" + xml);
        }

        Part("_rels/.rels",
            "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
            "<Relationship Id=\"rId1\" Target=\"xl/workbook.xml\" " +
            "Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\"/>" +
            "</Relationships>");

        Part("xl/workbook.xml",
            $"<workbook {main}><sheets><sheet name=\"Tall\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>");

        Part("xl/_rels/workbook.xml.rels",
            "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
            "<Relationship Id=\"rId1\" Target=\"worksheets/sheet1.xml\" " +
            "Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\"/>" +
            "</Relationships>");

        var sheet = new System.Text.StringBuilder($"<worksheet {main}><sheetData>");
        for (int row = 1; row <= rows; row++)
        {
            sheet.Append($"<row r=\"{row}\"><c r=\"A{row}\" t=\"str\"><v>line {row}</v></c>" +
                $"<c r=\"B{row}\"><v>{row * 3}</v></c></row>");
        }

        sheet.Append("</sheetData></worksheet>");
        Part("xl/worksheets/sheet1.xml", sheet.ToString());
    }

    /// <summary>
    /// The sheet scrolls. A preview window that refuses the keyboard still has to take
    /// the wheel, and the grid is built in code, so nothing about this is given.
    /// </summary>
    private static async Task TestSpreadsheetScrolls(string root)
    {
        string dir = Path.Combine(root, "sheets");
        Directory.CreateDirectory(dir);
        string tall = Path.Combine(dir, "tall.xlsx");
        WriteTallWorkbook(tall, 300);

        var info = new FileInfo(tall);
        var entry = new Core.Model.FsEntry(info.Name, info.DirectoryName!, false, info.Length,
            info.LastWriteTimeUtc, info.CreationTimeUtc, info.Attributes);

        var window = new Views.QuickLookWindow
        {
            Width = 700,
            Height = 420,
            ShowActivated = false,
            Left = 70,
            Top = 70,
            PreferExcelHandler = () => false,
        };
        window.Show();
        try
        {
            window.ShowEntry(entry);
            await WaitFor(() => window.CurrentView == "sheet", 8000);
            window.SheetGrid.UpdateLayout();
            await Pump();

            var scroller = FindVisual<System.Windows.Controls.ScrollViewer>(window.SheetGrid);
            double extent = scroller?.ExtentHeight ?? 0;
            double viewport = scroller?.ViewportHeight ?? 0;
            double scrollable = scroller?.ScrollableHeight ?? 0;

            // More rows than fit: there is something to scroll in the first place.
            bool overflows = scroller is not null && scrollable > 0;

            // One wheel notch on a row, as the mouse would deliver it. Raised on a
            // container rather than on the list, because the ScrollViewer that does the
            // scrolling is inside the list's own template: an event raised on the list
            // bubbles away from it and would never arrive.
            double before = scroller?.VerticalOffset ?? -1;
            var container = window.SheetGrid.ItemContainerGenerator.ContainerFromIndex(0) as System.Windows.UIElement;
            container?.RaiseEvent(new System.Windows.Input.MouseWheelEventArgs(
                System.Windows.Input.Mouse.PrimaryDevice, Environment.TickCount, -120)
            {
                RoutedEvent = System.Windows.UIElement.MouseWheelEvent,
            });
            await Pump();
            double after = scroller?.VerticalOffset ?? -1;
            bool wheeled = after > before;

            // And the scrollbar itself moves it, for a drag of the thumb.
            scroller?.ScrollToVerticalOffset(20);
            await Pump();
            bool dragged = scroller is not null && scroller.VerticalOffset > after;

            Report("spreadsheet preview scrolls: wheel and scrollbar",
                overflows && wheeled && dragged,
                $"extent={extent:N0}, viewport={viewport:N0}, scrollable={scrollable:N0}, " +
                $"wheel {before:N0} -> {after:N0}, scrollbar -> {scroller?.VerticalOffset:N0}, " +
                $"container={(container is null ? "none" : container.GetType().Name)}");
        }
        finally
        {
            window.CloseForGood();
            await Pump();
        }
    }

    /// <summary>
    /// Quick Look reads a workbook without Excel: the values, the sheet tabs, and the
    /// shape of the grid that is built for them.
    /// </summary>
    /// <remarks>
    /// The window is given <c>PreferExcelHandler</c> explicitly, although false is the
    /// default as well. A test that leaned on the default would start the user's
    /// own EXCEL.EXE the day that default moved back to the Office handler, which is
    /// exactly what a test must never do.
    /// </remarks>
    private static async Task TestSpreadsheetPreview(string root)
    {
        string dir = Path.Combine(root, "sheets");
        Directory.CreateDirectory(dir);

        string book = Path.Combine(dir, "book.xlsx");
        WriteWorkbook(book);

        // The same extension over something that is not a workbook at all.
        string fake = Path.Combine(dir, "fake.xlsx");
        File.WriteAllText(fake, "this is not a workbook, it is a line of text");

        var culture = System.Globalization.CultureInfo.CurrentCulture;
        string thousands = 1200.0.ToString("#,##0.00", culture);
        string percent = 0.1536.ToString("0.00%", culture);
        string seven = 7.5.ToString(culture);

        Core.Model.FsEntry Entry(string path)
        {
            var info = new FileInfo(path);
            return new Core.Model.FsEntry(info.Name, info.DirectoryName!, false, info.Length,
                info.LastWriteTimeUtc, info.CreationTimeUtc, info.Attributes);
        }

        string Row(Views.QuickLookWindow w, int index)
        {
            var rows = w.Workbook?.Sheets[w.SheetIndex].Rows;
            return rows is null || index >= rows.Count
                ? "-"
                : rows[index].Number + ": " + string.Join(" | ", rows[index].Cells.Select(c => c.Text));
        }

        var window = new Views.QuickLookWindow
        {
            Width = 820,
            Height = 560,
            ShowActivated = false,
            Left = 70,
            Top = 70,
            PreferExcelHandler = () => false,
        };
        window.Show();
        try
        {
            var clock = Stopwatch.StartNew();
            window.ShowEntry(Entry(book));
            bool shown = await WaitFor(() => window.CurrentView == "sheet", 8000);
            long readMs = clock.ElapsedMilliseconds;
            await Pump();

            string sheetView = window.CurrentView;
            var workbook = window.Workbook;

            // The hidden sheet is left out, and the tabs are in tab order -- which is not
            // the order of the parts they live in.
            string tabs = workbook is null
                ? "none"
                : string.Join(", ", workbook.Sheets.Select(sheet => sheet.Name));
            bool listed = tabs == "Data, Notes";

            // It opens on the tab Excel was last on, not simply on the first one.
            bool opensActive = window.SheetIndex == 1 && Row(window, 0) == "1: Notes only";

            window.SheetTabList.SelectedIndex = 0;
            await Pump();
            var data = workbook?.Sheets[0];
            bool spanned = data is { FirstColumn: 0, ColumnCount: 4 } && data.Rows.Count == 3
                           && data.ColumnName(3) == "D";

            // Row 3 was never written, so the numbers jump: the gap is visible rather
            // than quietly closed up.
            string first = Row(window, 0), second = Row(window, 1), third = Row(window, 2);
            bool values = first == "1: Region | Units |  | Gap"
                          && second == $"2: 서울 | {thousands} | {DateText(data, 1, 2)} | TRUE"
                          && third == $"4: inline | #REF! | {seven} | {percent}";

            // The date came out of the serial, and it is the right day.
            bool dated = DateText(data, 1, 2).Contains("2026");

            // The phonetic hint beside the shared string is not part of the value.
            bool noFurigana = data?.Rows[1].Cells[0].Text == "서울";

            // Numbers and dates right-align, words do not; a boolean counts as a word.
            bool aligned = data is not null
                           && data.Rows[1].Cells[1].IsNumber && data.Rows[1].Cells[2].IsNumber
                           && !data.Rows[1].Cells[3].IsNumber && !data.Rows[0].Cells[0].IsNumber;

            // One column per column the sheet used, plus the row-number column, with the
            // spreadsheet letters as headers.
            var columns = (window.SheetGrid.View as System.Windows.Controls.GridView)?.Columns;
            string headers = columns is null
                ? "none"
                : string.Join(",", columns.Select(c => c.Header?.ToString()));
            bool built = headers == ",A,B,C,D" && window.SheetGrid.ItemsSource == data?.Rows;

            // The tab strip shows only with more than one sheet, and picking one redraws.
            bool strip = window.SheetTabList.Visibility == System.Windows.Visibility.Visible;
            window.SheetTabList.SelectedIndex = 1;
            await Pump();
            bool switched = window.SheetIndex == 1
                            && window.SheetGrid.ItemsSource == workbook?.Sheets[1].Rows
                            && Row(window, 0) == "1: Notes only"
                            && (window.SheetGrid.View as System.Windows.Controls.GridView)
                                ?.Columns.Count == 2;   // rebuilt for the narrower sheet

            // Not a workbook: falls back the way it did before any of this existed.
            window.ShowEntry(Entry(fake));
            await WaitFor(() => window.CurrentView is not ("loading" or "none"), 8000);
            string fakeView = window.CurrentView;
            bool fellBack = fakeView != "sheet" && window.Workbook is null;

            // A plain window -- nothing asked of it -- reads the workbook itself whether
            // or not Excel is installed. This PC has a handler registered, so this is
            // also the check that the default no longer starts the user's Excel.
            var plain = new Views.QuickLookWindow { Width = 400, Height = 300, ShowActivated = false };
            plain.Show();
            plain.ShowEntry(Entry(book));
            bool routed = await WaitFor(() => plain.CurrentView == "sheet", 8000);
            string routing = $"default view={plain.CurrentView}, handler " +
                (Shell.PreviewHandlerHost.FindHandler(book) is null ? "absent" : "registered");
            plain.CloseForGood();
            await Pump();

            Report("spreadsheet preview: values, sheets and grid without Excel",
                shown && listed && opensActive && spanned && values && dated && noFurigana
                && aligned && built && strip && switched && fellBack && routed,
                $"view={sheetView}, read in {readMs} ms, tabs=[{tabs}], " +
                $"opens on active tab={opensActive}, range={data?.Range}, span={spanned}, " +
                $"rows=[{first}] [{second}] [{third}], furigana dropped={noFurigana}, " +
                $"aligned={aligned}, headers=[{headers}], tab strip={strip}, switched={switched}, " +
                $"not a workbook={fakeView}, {routing}");
        }
        finally
        {
            window.CloseForGood();
            await Pump();
        }
    }

    private static string DateText(Core.Office.XlsxSheet? sheet, int row, int column) =>
        sheet is null || row >= sheet.Rows.Count ? "-" : sheet.Rows[row].Cells[column].Text;

    private static async Task TestTransferToOtherPanel(
        FilePanelViewModel panel, FilePanelViewModel other, string root, string inbox)
    {
        string file = Path.Combine(root, "transfer-me.txt");
        File.WriteAllText(file, "x");

        await panel.RefreshAsync();
        SelectOnly(panel, file);

        panel.MoveToOtherPanelCommand.Execute(null);
        await Settle(panel);

        bool moved = File.Exists(Path.Combine(inbox, "transfer-me.txt")) && !File.Exists(file);
        Report("move to other panel", moved, moved ? "landed in the other panel folder" : "did not move");
    }

    /// <summary>
    /// Operation toast at bottom-right: a real copy through a panel shows one, it gets
    /// progress from the shell's sink, ends at 100% with a result and goes away; rename gets
    /// none; a failure stays up; and the card stays anchored at the bottom-right clear of tabs.
    /// </summary>
    private static async Task TestOperationToasts(FilePanelViewModel panel, string root, string inbox)
    {
        var toasts = Operations.OperationToasts.Instance;
        var linger = Operations.OperationToasts.SuccessLinger;
        var problem = Operations.OperationToasts.ProblemLinger;
        Operations.OperationToasts.SuccessLinger = TimeSpan.FromMilliseconds(600);
        Operations.OperationToasts.ProblemLinger = TimeSpan.FromMilliseconds(600);

        Operations.OperationToast? seen = null;
        int reports = 0;
        void OnAdded(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            if (e.NewItems?[0] is not Operations.OperationToast toast) return;
            seen = toast;
            toast.PropertyChanged += (_, args) => { if (args.PropertyName == "Detail") reports++; };
        }

        try
        {
            string folder = Path.Combine(root, "toast-src");
            Directory.CreateDirectory(folder);
            for (int i = 0; i < 40; i++) File.WriteAllBytes(Path.Combine(folder, $"part{i:00}.bin"), new byte[64 * 1024]);
            File.WriteAllBytes(Path.Combine(folder, "large.bin"), new byte[16 * 1024 * 1024]);
            await panel.RefreshAsync();
            SelectOnly(panel, folder);

            toasts.Items.CollectionChanged += OnAdded;
            panel.CopyToOtherPanelCommand.Execute(null);
            await Pump();
            bool shownWhileRunning = seen is { } running && toasts.Items.Contains(running);
            await Settle(panel);
            await Pump();

            var main = System.Windows.Application.Current?.MainWindow as MainWindow;
            bool onScreen = main is not null && main.ToastHost.Items.Count >= 1;

            // Anchored at bottom-right above the status bar, never covering panel tabs at the top.
            bool anchoredBottomRight = false;
            if (main is not null && main.ToastHost.Parent is System.Windows.FrameworkElement host)
            {
                var topLeft = main.ToastHost.TranslatePoint(new System.Windows.Point(0, 0), host);
                var bottomRight = main.ToastHost.TranslatePoint(
                    new System.Windows.Point(main.ToastHost.ActualWidth, main.ToastHost.ActualHeight), host);
                double rightGap = host.ActualWidth - bottomRight.X;
                double bottomGap = host.ActualHeight - bottomRight.Y;
                anchoredBottomRight = Math.Abs(rightGap - 20) <= 4
                                      && Math.Abs(bottomGap - 38) <= 4
                                      && topLeft.Y > host.ActualHeight / 2;
            }

            // The toast is finished by the shell's own completion callback, which can
            // arrive after the copy itself has settled, so wait for the state rather
            // than sampling it once. How many items it reports along the way is the
            // shell's business -- it coalesces progress under load, and 24 of 41 is a
            // report, not a fault -- so only that it counted at all is asserted here.
            await WaitFor(() => seen is { State: not Operations.ToastState.Running }, 8000);
            bool finished = seen is { State: Operations.ToastState.Succeeded, Fraction: 1 } done
                            && done.ItemsDone >= 1 && done.Title.StartsWith("Copied", StringComparison.Ordinal)
                            && File.Exists(Path.Combine(inbox, "toast-src", "large.bin"));

            await Task.Delay(1000);
            await Pump();
            bool gone = seen is not null && !toasts.Items.Contains(seen);
            toasts.Items.CollectionChanged -= OnAdded;

            // Rename and new folder get none.
            var (_, renameToast) = toasts.Begin(new Shell.Interop.FileOperationRequest
            {
                Kind = Shell.Interop.FileOperationKind.Rename, Sources = [folder], NewName = "x",
            });
            bool noRenameToast = renameToast is null;

            // A failure shows its error.
            var (_, failing) = toasts.Begin(new Shell.Interop.FileOperationRequest
            {
                Kind = Shell.Interop.FileOperationKind.Delete, Sources = [Path.Combine(root, "missing.txt")],
            });
            toasts.Finish(failing, Shell.Interop.FileOperationResult.Fail(-1, "Item not found"));
            bool failed = failing is { State: Operations.ToastState.Failed, Detail: "Item not found" };

            Report("operation toast: shows, gets progress, finishes, leaves; anchored bottom-right",
                shownWhileRunning && reports >= 1 && finished && onScreen && anchoredBottomRight && gone && noRenameToast && failed,
                $"shown={shownWhileRunning}, reports={reports}, finished={finished} ({seen?.State}, items {seen?.ItemsDone}, " +
                $"fraction {seen?.Fraction:0.00}, '{seen?.Title}'), on screen={onScreen}, bottomRight={anchoredBottomRight}, gone={gone}, " +
                $"no rename toast={noRenameToast}, failed={failed}");

            if (failing is not null) toasts.Dismiss(failing);
        }
        finally
        {
            toasts.Items.CollectionChanged -= OnAdded;
            Operations.OperationToasts.SuccessLinger = linger;
            Operations.OperationToasts.ProblemLinger = problem;
            await panel.NavigateAsync(root, recordHistory: false);
        }
    }

    /// <summary>
    /// Recycle Bin delete, which is the path an unattended test can complete.
    /// </summary>
    /// <remarks>
    /// Permanent delete (Shift+Delete) is deliberately excluded. Measured twice: the
    /// Recycle Bin delete finishes in 0.3 s, while the permanent delete never finishes at
    /// all and the file is still on disk when the 20 s wait expires. That is the shell
    /// raising its "are you sure" dialog, which is the behaviour we want and which nothing
    /// here can answer. The permanent flag is verified at the interop layer instead, where
    /// <c>Explorer.Bench --fileops</c> passes Silent to suppress the prompt.
    /// </remarks>
    private static async Task TestRecycleDelete(FilePanelViewModel panel, string root)
    {
        // A name no other item in the bin can have, so the one taken back out below is
        // certainly this test's and never something of the user's.
        string stem = "delete-me-" + Guid.NewGuid().ToString("N")[..12];
        string file = Path.Combine(root, stem + ".txt");
        File.WriteAllText(file, "x");

        await panel.RefreshAsync();
        SelectOnly(panel, file);

        var sw = Stopwatch.StartNew();
        panel.DeleteCommand.Execute(false);
        await Settle(panel);
        sw.Stop();

        bool deleted = !File.Exists(file);
        int removed = deleted ? TakeOutOfRecycleBin(stem) : 0;

        Report("delete to Recycle Bin, then taken back out of it", deleted && removed == 1,
            deleted
                ? $"gone after {sw.Elapsed.TotalSeconds:F1}s, removed from the bin: {removed}"
                : $"still on disk after {sw.Elapsed.TotalSeconds:F1}s");
    }

    /// <summary>
    /// Removes from the user's Recycle Bin every item whose name starts with
    /// <paramref name="stem"/>, and returns how many there were.
    /// </summary>
    /// <remarks>
    /// The delete above goes to the user's real bin -- that is the path being tested -- and
    /// left a file there on every run until the sidebar's bin count made it visible. A bin
    /// item is two files in <c>$Recycle.Bin\&lt;SID&gt;</c>: <c>$R…</c> holds the content
    /// (the path the shell reports for the item) and <c>$I…</c>, the same name after the
    /// prefix, holds the original location. Removing both is what emptying that one item
    /// does. The name may be shown without its extension, so it is matched by its start.
    /// </remarks>
    private static int TakeOutOfRecycleBin(string stem)
    {
        int removed = 0;
        try
        {
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application")!)!;
            dynamic bin = shell.NameSpace(10); // ssfBITBUCKET
            dynamic items = bin.Items();
            int count = items.Count;
            for (int i = 0; i < count; i++)
            {
                dynamic item = items.Item(i);
                string name = item.Name;
                if (!name.StartsWith(stem, StringComparison.OrdinalIgnoreCase)) continue;

                string content = item.Path;
                string leaf = Path.GetFileName(content);
                if (!leaf.StartsWith("$R", StringComparison.OrdinalIgnoreCase)) continue;

                string info = Path.Combine(Path.GetDirectoryName(content)!, "$I" + leaf[2..]);
                File.Delete(content);
                File.Delete(info);
                removed++;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException
                                       or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
            Log($"recycle bin clean-up: {ex.GetType().Name}: {ex.Message}");
        }

        return removed;
    }

    /// <summary>
    /// Builds the native item, multi-item and background menus without showing them. A
    /// wrong vtable slot or a failed bind shows up here as an empty verb list.
    /// </summary>
    private static async Task TestShellMenuVerbs(MainViewModel viewModel, FilePanelViewModel panel, string root)
    {
        string a = Path.Combine(root, "menu-a.txt");
        string b = Path.Combine(root, "menu-b.txt");
        File.WriteAllText(a, "a");
        File.WriteAllText(b, "b");
        await panel.RefreshAsync();

        IntPtr owner = viewModel.OwnerWindow;

        var single = ShellContextMenu.ListVerbs(owner, root, [a]);
        bool singleOk = ContainsAll(single, "copy", "delete", "rename", "properties");
        Report("native item menu verbs", singleOk, string.Join(",", single));

        var multi = ShellContextMenu.ListVerbs(owner, root, [a, b]);
        bool multiOk = ContainsAll(multi, "copy", "delete", "properties");
        Report("native multi-item menu verbs", multiOk, string.Join(",", multi));

        var background = ShellContextMenu.ListVerbs(owner, root, []);
        bool backgroundOk = ContainsAll(background, "properties");
        Report("native background menu verbs", backgroundOk, string.Join(",", background));

        string? driveRoot = Path.GetPathRoot(root);
        if (!string.IsNullOrEmpty(driveRoot))
        {
            var driveVerbs = ShellContextMenu.ListVerbs(owner, driveRoot, [driveRoot]);
            bool driveOk = ContainsAll(driveVerbs, "properties");
            Report("native drive menu verbs", driveOk, string.Join(",", driveVerbs));
        }
    }

    /// <summary>
    /// Invokes the shell's own "copy" verb, then checks that WM_CLIPBOARDUPDATE reached us
    /// and enabled Paste, and that our paste reads what the shell wrote.
    /// </summary>
    private static async Task TestShellCopyVerbAndClipboardListener(
        MainViewModel viewModel, FilePanelViewModel panel, FilePanelViewModel other, string root, string inbox)
    {
        string file = Path.Combine(root, "shell-copy.txt");
        File.WriteAllText(file, "payload");
        await panel.RefreshAsync();

        FileClipboard.Clear();
        await Task.Delay(200);
        bool disabledWhenEmpty = !other.PasteCommand.CanExecute(null);

        bool invoked = ShellContextMenu.InvokeVerb(viewModel.OwnerWindow, [file], "copy");
        await Task.Delay(300);

        bool enabled = ClipboardState.HasFiles && other.PasteCommand.CanExecute(null);
        Report("Paste disabled on empty clipboard", disabledWhenEmpty,
            disabledWhenEmpty ? "CanExecute false" : "still enabled");
        Report("shell 'copy' verb invoked", invoked, invoked ? "S_OK" : "InvokeCommand failed");
        Report("WM_CLIPBOARDUPDATE enables Paste", enabled,
            enabled ? "listener fired" : "HasFiles=" + ClipboardState.HasFiles);

        other.PasteCommand.Execute(null);
        await Settle(other);

        bool arrived = File.Exists(Path.Combine(inbox, "shell-copy.txt"));
        Report("paste of a shell-written clipboard", arrived, arrived ? "copied" : "nothing arrived");
    }

    private static void TestDownloadsShortcut(MainViewModel viewModel)
    {
        string? known = KnownFolders.TryGetDownloads();
        string? shortcut = null;
        foreach (var item in viewModel.Shortcuts)
        {
            // By the label the app would actually show, so the case survives a language
            // change rather than quietly looking for a word that is no longer there.
            if (item.Label == Settings.Loc.Text("S_Place_Downloads")) shortcut = item.Path;
        }

        bool ok = known is not null && string.Equals(known, shortcut, StringComparison.OrdinalIgnoreCase)
                  && Directory.Exists(known);
        Report("Downloads shortcut uses known folder", ok, shortcut ?? "missing");
    }

    /// <summary>
    /// Changes made behind the app's back -- the way another program would -- must show up
    /// on their own, coalesced, without disturbing an open rename.
    /// </summary>
    private static async Task TestLiveRefresh(FilePanelViewModel panel, string root)
    {
        string live = Path.Combine(root, "live");
        Directory.CreateDirectory(live);
        await panel.NavigateAsync(live, recordHistory: false);

        int replacements = 0;
        void Count(object? s, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(FilePanelViewModel.Entries)) replacements++;
        }

        panel.PropertyChanged += Count;
        try
        {
            // 1. A single external create appears without F5.
            var sw = Stopwatch.StartNew();
            File.WriteAllText(Path.Combine(live, "external.txt"), "x");
            bool appeared = await WaitFor(() => HasRow(panel, "external.txt"), 3000);
            Report("external create appears by itself", appeared,
                appeared ? $"after {sw.ElapsedMilliseconds} ms" : "not listed after 3 s");

            // 2. A burst of 300 creates is coalesced into a handful of rescans.
            replacements = 0;
            for (int i = 0; i < 300; i++)
                File.WriteAllText(Path.Combine(live, $"burst-{i:D3}.txt"), "x");

            bool all = await WaitFor(() => panel.Entries.Count >= 301, 5000);
            await Task.Delay(400);
            Report("burst of 300 creates coalesced", all && replacements <= 6,
                $"{panel.Entries.Count} rows, {replacements} rescans");

            // 3. The focused row survives a background refresh.
            var focused = FindRow(panel, "burst-150.txt");
            panel.SelectedEntry = focused;
            File.WriteAllText(Path.Combine(live, "another.txt"), "x");
            await WaitFor(() => HasRow(panel, "another.txt"), 3000);
            bool kept = panel.SelectedEntry?.Name == "burst-150.txt";
            Report("selection kept across live refresh", kept, panel.SelectedEntry?.Name ?? "lost");

            // 4. A change during an inline rename waits until the rename ends.
            //
            // BeginRename only does anything when a row is selected, and the preceding
            // burst step can leave the selection briefly null while the rescan settles.
            // Wait for a selection first, and report the two failure modes separately:
            // "the edit never opened" is this test being racy, while "the row appeared"
            // is the product actually interrupting the user's rename.
            bool selected = await WaitFor(() => panel.SelectedEntry is not null, 3000);
            panel.BeginRenameCommand.Execute(null);

            bool editing = panel.RenamingEntry is not null;

            File.WriteAllText(Path.Combine(live, "during-rename.txt"), "x");
            await Task.Delay(1200);

            bool stillEditing = panel.RenamingEntry is not null;
            bool rowAppeared = HasRow(panel, "during-rename.txt");
            bool held = stillEditing && !rowAppeared;

            panel.CancelRenameCommand.Execute(null);
            bool applied = await WaitFor(() => HasRow(panel, "during-rename.txt"), 3000);

            string detail = held
                ? (applied ? "held, then applied" : "never applied after the rename ended")
                : !selected || !editing
                    ? $"edit never opened (selection={selected}, editing={editing}) -- test race, not the product"
                    : rowAppeared
                        ? "the new row appeared mid-rename -- refresh interrupted the user"
                        : "the edit closed by itself mid-rename";

            Report("live refresh waits for inline rename", held && applied, detail);

            // 5. Deleting the open folder moves the panel to its parent.
            string doomed = Path.Combine(live, "doomed");
            Directory.CreateDirectory(doomed);
            await panel.NavigateAsync(doomed, recordHistory: false);
            Directory.Delete(doomed);
            bool movedUp = await WaitFor(
                () => string.Equals(panel.CurrentPath, live, StringComparison.OrdinalIgnoreCase), 3000);
            Report("deleted folder falls back to parent", movedUp, panel.CurrentPath);
        }
        finally
        {
            panel.PropertyChanged -= Count;
            await panel.NavigateAsync(root, recordHistory: false);
        }
    }

    // ---------------------------------------------------------------- phase 5

    /// <summary>
    /// Where a new tab lands: beside the one you are on, except from the "+".
    /// </summary>
    /// <remarks>
    /// Ctrl+T and duplicate are about the tab you are on, so their tab appears next to
    /// it. The "+" sits after the last tab and its tab belongs there; one appearing in
    /// the middle of the strip was a surprise every time.
    /// </remarks>
    private static async Task TestTabPlacement(MainViewModel viewModel, string root)
    {
        var slot = viewModel.Slots[0];

        // Back to one tab, so the positions below mean something.
        while (slot.Tabs.Count > 1)
        {
            var last = slot.Tabs[^1];
            last.IsPinned = false;
            slot.CloseTab(last);
        }

        var first = slot.SelectedTab;
        await first.NavigateAsync(root, recordHistory: false);

        var second = slot.AddTab(root, activate: false);
        var third = slot.AddTab(root, activate: false);

        // Both went in after the selected (first) tab, so the newest is at index 1.
        bool besideActive = slot.Tabs.IndexOf(third) == 1 && slot.Tabs.IndexOf(second) == 2;

        slot.SelectTabAt(0);
        await Pump();
        slot.AppendTabCommand.Execute(null);
        await Pump();

        var appended = slot.Tabs[^1];
        bool atEnd = slot.Tabs.Count == 4
                     && !ReferenceEquals(appended, first)
                     && ReferenceEquals(slot.SelectedTab, appended);

        Report("the + adds a tab at the end, Ctrl+T beside the active one",
            besideActive && atEnd,
            $"after the active one: {besideActive}; the + landed at index "
            + $"{slot.Tabs.IndexOf(appended)} of {slot.Tabs.Count - 1} and is selected: {ReferenceEquals(slot.SelectedTab, appended)}");

        while (slot.Tabs.Count > 1)
        {
            var last = slot.Tabs[^1];
            last.IsPinned = false;
            slot.CloseTab(last);
        }

        await Pump();
    }

    /// <summary>
    /// Every layout is offered as a diagram of itself, and no two look the same.
    /// </summary>
    /// <remarks>
    /// The menu and the settings page both draw these from one factory. A layout that
    /// drew the wrong number of panels, or two that drew identically, would be wrong in
    /// exactly the way a picture is meant to prevent.
    /// </remarks>
    private static void TestLayoutGlyphs()
    {
        var shapes = new Dictionary<string, Settings.PanelLayout>();
        var wrong = new List<string>();

        foreach (var (layout, _) in MainViewModel.LayoutChoices)
        {
            if (Views.LayoutGlyph.Create(layout) is not System.Windows.Controls.Grid glyph)
            {
                wrong.Add(layout + "=not a grid");
                continue;
            }

            // One cell per panel the layout actually has.
            int expected = MainViewModel.SlotCount(layout);
            if (glyph.Children.Count != expected)
            {
                wrong.Add($"{layout}={glyph.Children.Count} cells, expected {expected}");
                continue;
            }

            // And the arrangement itself tells them apart: columns, rows, and where each
            // cell sits and how far it spans.
            var cells = new List<string>();
            foreach (object? child in glyph.Children)
            {
                if (child is not System.Windows.UIElement cell) continue;
                cells.Add($"{System.Windows.Controls.Grid.GetColumn(cell)},{System.Windows.Controls.Grid.GetRow(cell)}"
                          + $"+{System.Windows.Controls.Grid.GetColumnSpan(cell)}x{System.Windows.Controls.Grid.GetRowSpan(cell)}");
            }

            string shape = $"{glyph.ColumnDefinitions.Count}x{glyph.RowDefinitions.Count}:" + string.Join(" ", cells);
            if (shapes.TryGetValue(shape, out var twin)) wrong.Add($"{layout} draws the same as {twin}");
            else shapes[shape] = layout;
        }

        Report("every layout is drawn, and each one differently",
            wrong.Count == 0 && shapes.Count == MainViewModel.LayoutChoices.Length,
            wrong.Count == 0
                ? $"{shapes.Count} layouts, {shapes.Count} distinct diagrams"
                : string.Join("; ", wrong));
    }

    /// <summary>
    /// UNC paths read the way File Explorer reads them: the server is a level of its own
    /// above its shares, and a share root's name is its share. Pure string work.
    /// </summary>
    private static void TestNetworkPathShapes()
    {
        const string deep = @"\\nas\media\films";
        bool shapes =
            NetworkPaths.IsUnc(deep) && NetworkPaths.IsUnc(@"\\nas") &&
            !NetworkPaths.IsUnc(@"\\?\C:\x") && !NetworkPaths.IsUnc(@"\\.\pipe\x") && !NetworkPaths.IsUnc(@"C:\x") &&
            NetworkPaths.IsServerRoot(@"\\nas") && NetworkPaths.IsServerRoot(@"\\nas\") && !NetworkPaths.IsServerRoot(deep) &&
            NetworkPaths.ServerOf(deep) == @"\\nas" && NetworkPaths.ShareOf(deep) == @"\\nas\media" &&
            NetworkPaths.ShareOf(@"\\nas") is null &&
            NetworkPaths.IsNetwork(deep) && !NetworkPaths.IsNetwork(Path.GetTempPath());
        Report("UNC path shapes", shapes, "server, share and \\\\?\\ told apart");

        string?[] parents =
        [
            PathUtil.GetParent(deep), PathUtil.GetParent(@"\\nas\media"),
            PathUtil.GetParent(@"\\nas\media\"), PathUtil.GetParent(@"\\nas"),
        ];
        bool up = parents[0] == @"\\nas\media" && parents[1] == @"\\nas" &&
                  parents[2] == @"\\nas" && parents[3] is null;
        Report("a share's parent is its server", up, string.Join(" | ", parents.Select(p => p ?? "null")));

        var crumbs = PathUtil.Breadcrumbs(deep);
        string read = string.Join(" > ", crumbs.Select(c => c.Label + "=" + c.Path));
        bool crumbsOk = crumbs.Count == 3 &&
                        crumbs[0] == (@"\\nas", @"\\nas") &&
                        crumbs[1] == ("media", @"\\nas\media") &&
                        crumbs[2] == ("films", deep);
        Report("UNC breadcrumbs start at the server", crumbsOk, read);

        bool normal = PathUtil.Normalize(@"\\nas\") == @"\\nas" && PathUtil.Normalize("//nas/media") == @"\\nas\media";
        Report("server spelled one way", normal, PathUtil.Normalize(@"\\nas\") + " | " + PathUtil.Normalize("//nas/media"));

        bool resources =
            NetworkConnections.ResourceFor(deep) == @"\\nas\media" &&
            NetworkConnections.ResourceFor(@"\\nas") == @"\\nas\IPC$";
        bool credentialCodes =
            NetworkPaths.IsCredentialError(1326) && NetworkPaths.IsCredentialError(5) &&
            NetworkPaths.IsCredentialError(86) && !NetworkPaths.IsCredentialError(67) &&
            !NetworkPaths.IsCredentialError(53) && !NetworkPaths.IsCredentialError(0);
        Report("connect targets the share, or IPC$", resources && credentialCodes,
            $"resources={resources}, codes={credentialCodes}");
    }

    /// <summary>
    /// A share on a server nobody answers must never be asked about on the UI thread.
    /// Directory.Exists on such a path took 21 s here; the probe has to give up on time,
    /// and the address bar has to hand the question to it rather than ask it itself.
    /// </summary>
    private static async Task TestUnreachableShareDoesNotFreeze(MainViewModel viewModel)
    {
        // An address in a private range that nothing should answer: the SMB connect then
        // waits for its own timeout, which is what a NAS that is switched off looks like.
        const string dead = @"\\10.255.255.1\share\folder";

        var saved = NetworkPaths.ProbeTimeout;
        NetworkPaths.ProbeTimeout = TimeSpan.FromMilliseconds(1500);
        try
        {
            var sw = Stopwatch.StartNew();
            var probe = NetworkPaths.ProbeAsync(dead);
            long handedOff = sw.ElapsedMilliseconds;
            var kind = await probe;
            long answered = sw.ElapsedMilliseconds;

            // Missing is fine too, on a network that refuses the address at once.
            bool onTime = handedOff < 50 && answered < 3000 && kind is PathKind.Unreachable or PathKind.Missing;
            Report("unreachable share: probe gives up", onTime,
                $"{kind}, returned in {handedOff} ms, answered in {answered} ms");

            // The address bar: the command returns at once and the panel takes the path,
            // listing it on a worker. A tab of its own, closed afterwards, so the scan
            // still waiting on the server touches nothing the later cases use.
            var slot = viewModel.Slots[0];
            var home = slot.SelectedTab;
            var tab = slot.AddTab(home.CurrentPath, activate: true);
            await WaitFor(() => !tab.IsLoading, 3000);

            tab.AddressText = dead;
            sw.Restart();
            tab.CommitAddressCommand.Execute(null);
            long commandReturned = sw.ElapsedMilliseconds;

            // The UI thread stays free throughout: a dispatcher yield comes back promptly
            // while the probe and then the listing wait on the server.
            long worstYield = 0;
            bool loading = await WaitFor(() => tab.IsLoading, 4000);
            for (int i = 0; i < 10; i++)
            {
                var y = Stopwatch.StartNew();
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Input);
                worstYield = Math.Max(worstYield, y.ElapsedMilliseconds);
                await Task.Delay(50);
            }

            bool free = commandReturned < 100 && worstYield < 200 && loading;
            Report("unreachable share: window stays free", free,
                $"command {commandReturned} ms, worst yield {worstYield} ms, listing started={loading}");

            slot.CloseTab(tab);
            slot.SelectedTab = home;
        }
        finally
        {
            NetworkPaths.ProbeTimeout = saved;
        }
    }

    /// <summary>
    /// \\server lists its shares. This PC's own administrative shares are what a test can
    /// count on: hidden ($), so they appear with hidden files shown and not otherwise.
    /// </summary>
    private static async Task TestServerShares(MainViewModel viewModel, string root)
    {
        const string server = @"\\localhost";

        var shown = DirectoryScanner.Scan(server, new ScanOptions { ShowHidden = true });
        var plain = DirectoryScanner.Scan(server, new ScanOptions { ShowHidden = false });
        var admin = shown.Entries.FirstOrDefault(e => string.Equals(e.Name, "C$", StringComparison.OrdinalIgnoreCase));

        if (shown.HasError)
        {
            Log($"SKIP  server shares                         {shown.Error} ({shown.ErrorCode})");
            return;
        }

        bool listed = admin is { IsDirectory: true, IsHidden: true } &&
                      string.Equals(admin.FullPath, @"\\localhost\C$", StringComparison.OrdinalIgnoreCase) &&
                      plain.Entries.All(e => !e.Name.EndsWith('$')) &&
                      shown.Entries.All(e => !string.Equals(e.Name, "IPC$", StringComparison.OrdinalIgnoreCase));
        Report("\\\\server lists its shares", listed,
            $"{shown.Count} with hidden ({string.Join(", ", shown.Entries.Select(e => e.Name))}), {plain.Count} without");

        // The panel: a server is a folder you can open, with nothing above it, and a share
        // opened from it has the server above it.
        var panel = viewModel.Panels[0];
        bool hidden = panel.ShowHidden;
        panel.ShowHidden = true;
        try
        {
            await panel.NavigateAsync(server);
            bool serverOk = panel.ErrorText is null && HasRow(panel, "C$") && !panel.CanGoUp &&
                            panel.Breadcrumbs.Count == 1 && panel.Breadcrumbs[0].Label == server;
            Report("panel opens a server", serverOk,
                $"error={panel.ErrorText ?? "-"}, rows={panel.Entries.Count}, crumbs={panel.Breadcrumbs.Count}, up={panel.CanGoUp}");

            if (await NetworkPaths.ProbeAsync(@"\\localhost\C$") == PathKind.Directory)
            {
                await panel.NavigateAsync(@"\\localhost\C$");
                bool inShare = panel.ErrorText is null && panel.Entries.Count > 0 && panel.CanGoUp &&
                               panel.Breadcrumbs.Select(b => b.Label).SequenceEqual([server, "C$"]);
                await panel.GoUpAsync();
                bool backUp = string.Equals(panel.CurrentPath, server, StringComparison.OrdinalIgnoreCase) &&
                              panel.SelectedEntry?.Name == "C$";
                Report("share root goes up to its server", inShare && backUp,
                    $"inShare={inShare}, up={panel.CurrentPath}, selected={panel.SelectedEntry?.Name ?? "-"}");
            }
            else
            {
                Log(@"SKIP  share root goes up to its server      \\localhost\C$ not readable here");
            }

            // A share that does not exist is an error, but not one a password would fix.
            await panel.NavigateAsync(@"\\localhost\no-such-share-ahn");
            bool refused = panel.ErrorText is not null && !panel.CanConnect;
            Report("missing share: error, no connect offer", refused,
                $"error={panel.ErrorText ?? "-"}, canConnect={panel.CanConnect}");
        }
        finally
        {
            panel.ShowHidden = hidden;
            await panel.NavigateAsync(root, recordHistory: false);
        }
    }

    private static async Task TestTabs(MainViewModel viewModel, string root)
    {
        var slot = viewModel.Slots[0];
        var first = slot.SelectedTab;
        await first.NavigateAsync(root, recordHistory: false);

        string tabDir = Path.Combine(root, "tabs");
        Directory.CreateDirectory(tabDir);

        var second = slot.AddTab(tabDir, activate: true);
        bool switched = await WaitFor(() => string.Equals(second.CurrentPath, tabDir, StringComparison.OrdinalIgnoreCase), 3000);
        bool visibility = second.IsTabVisible && !first.IsTabVisible && ReferenceEquals(viewModel.ActivePanel, second);
        Report("new tab opens and becomes active", switched && visibility,
            $"tabs={slot.Tabs.Count}, active={(ReferenceEquals(viewModel.ActivePanel, second) ? "new" : "old")}");

        // A hidden tab does not watch; it catches up when shown.
        File.WriteAllText(Path.Combine(root, "while-hidden.txt"), "x");
        await Task.Delay(1200);
        bool stayedStale = !HasRow(first, "while-hidden.txt");
        slot.SelectedTab = first;
        bool caughtUp = await WaitFor(() => HasRow(first, "while-hidden.txt"), 3000);
        Report("hidden tab idles, catches up on show", stayedStale && caughtUp,
            stayedStale ? (caughtUp ? "stale while hidden, current when shown" : "not refreshed on show")
                        : "hidden tab refreshed in the background");

        // Dragging a tab header reorders through MoveTab. The moved tab must keep its view
        // (and with it the scroll position and selection), and the visible tab must not change.
        var viewBefore = FindPanelView(second);
        bool moved = slot.MoveTab(second, 0);
        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
        var viewAfter = FindPanelView(second);
        bool order = slot.Tabs.IndexOf(second) == 0 && slot.Tabs.IndexOf(first) == 1;
        bool sameView = viewBefore is not null && ReferenceEquals(viewBefore, viewAfter);
        bool stillSelected = ReferenceEquals(slot.SelectedTab, first) && first.IsTabVisible && !second.IsTabVisible;
        bool noOp = !slot.MoveTab(second, 0) && !slot.MoveTab(second, -5);
        Report("move tab keeps its view and the visible tab", moved && order && sameView && stillSelected && noOp,
            $"order={order}, sameView={sameView}, selected={stillSelected}, noOp={noOp}");

        slot.CloseTab(second);
        bool closed = slot.Tabs.Count == 1 && ReferenceEquals(slot.SelectedTab, first);
        slot.CloseTab(first);
        bool lastKept = slot.Tabs.Count == 1;
        Report("close tab; last tab cannot close", closed && lastKept, $"tabs={slot.Tabs.Count}");
    }

    private static async Task TestGlobalFilter(MainViewModel viewModel, string root)
    {
        if (viewModel.Slots.Count < 2) viewModel.SetLayout(Settings.PanelLayout.Columns2);

        string dir = Path.Combine(root, "global-filter");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "alpha-report.txt"), "x");
        File.WriteAllText(Path.Combine(dir, "beta.txt"), "x");

        var left = viewModel.Slots[0];
        var right = viewModel.Slots[1];
        await left.SelectedTab.NavigateAsync(dir, recordHistory: false);
        await right.SelectedTab.NavigateAsync(dir, recordHistory: false);

        // One text filters the visible tab of every panel.
        viewModel.GlobalFilterText = "alpha";
        bool both = left.SelectedTab.FilterText == "alpha" && right.SelectedTab.FilterText == "alpha" &&
                    left.SelectedTab.Entries.Count == 1 && right.SelectedTab.Entries.Count == 1;

        // A tab brought to the front while it is on joins in.
        var extra = right.AddTab(dir, activate: true);
        bool newTab = extra.FilterText == "alpha";

        // A filter typed by hand into one panel afterwards survives clearing the global one.
        left.SelectedTab.FilterText = "beta";
        viewModel.GlobalFilterText = string.Empty;
        bool cleared = extra.FilterText.Length == 0 && left.SelectedTab.FilterText == "beta";

        left.SelectedTab.FilterText = string.Empty;
        right.CloseTab(extra);
        Report("global filter: all panels, new tabs, hand-typed kept", both && newTab && cleared,
            $"both={both}, newTab={newTab}, cleared={cleared}");
    }

    /// <summary>The live view showing <paramref name="tab"/> in the main window, if any.</summary>
    /// <summary>
    /// The tab strip actions: duplicate, pin, close unpinned, colour and copy path.
    /// </summary>
    /// <remarks>
    /// The context menu is opened for real at the end. Its command bindings reach the
    /// slot through PlacementTarget.Tag, which only resolves once WPF has placed the
    /// menu; leaving it closed would exercise none of that and a broken binding would
    /// show up as a dead menu entry for the user instead of a failure here.
    /// </remarks>
    private static async Task TestTabContextMenu(MainViewModel viewModel, string root)
    {
        var slot = viewModel.Slots[0];

        string a = Path.Combine(root, "tabmenu-a");
        string b = Path.Combine(root, "tabmenu-b");
        Directory.CreateDirectory(a);
        Directory.CreateDirectory(b);

        while (slot.Tabs.Count > 1) slot.CloseTab(slot.Tabs[^1]);

        var first = slot.SelectedTab;
        await first.NavigateAsync(a, recordHistory: false);

        // Duplicate lands next to its source and carries the colour across.
        slot.SetTabColor(first, "#3C93E0");
        var copy = slot.DuplicateTab(first);
        bool duplicated = await WaitFor(
            () => string.Equals(copy.CurrentPath, a, StringComparison.OrdinalIgnoreCase), 3000);

        bool besideSource = slot.Tabs.IndexOf(copy) == slot.Tabs.IndexOf(first) + 1;
        Report("duplicate tab opens beside its source", duplicated && besideSource && copy.TabColor == first.TabColor,
            $"path={duplicated}, beside={besideSource}, colour={copy.TabColor ?? "none"}");

        // A pinned tab refuses to close, by command and by direct call.
        slot.TogglePin(first);
        int before = slot.Tabs.Count;
        slot.CloseTab(first);
        bool survived = slot.Tabs.Count == before && slot.Tabs.Contains(first);
        bool commandOff = !slot.CloseTabCommand.CanExecute(first);
        bool unpinnedStillCloses = slot.CloseTabCommand.CanExecute(copy);
        Report("pinned tab cannot be closed", survived && commandOff && unpinnedStillCloses,
            $"survived={survived}, canExecute(pinned)={!commandOff}, canExecute(other)={unpinnedStillCloses}");

        // Close unpinned keeps the pinned one and drops the rest.
        var third = slot.AddTab(b, activate: false);
        await WaitFor(() => !string.IsNullOrEmpty(third.CurrentPath), 3000);
        slot.CloseUnpinned(first);
        bool onlyPinned = slot.Tabs.Count == 1 && ReferenceEquals(slot.Tabs[0], first);
        Report("close unpinned keeps the pinned tab", onlyPinned,
            $"tabs={slot.Tabs.Count}, remaining={slot.Tabs[0].FolderName}");

        // With nothing pinned it still has to leave the panel with a tab.
        slot.TogglePin(first);
        var extra = slot.AddTab(b, activate: false);
        await WaitFor(() => !string.IsNullOrEmpty(extra.CurrentPath), 3000);
        slot.CloseUnpinned(extra);
        bool keptTarget = slot.Tabs.Count == 1 && ReferenceEquals(slot.Tabs[0], extra);
        Report("close unpinned keeps one tab when none are pinned", keptTarget,
            $"tabs={slot.Tabs.Count}");

        // Colour set and cleared.
        slot.SetTabColor(slot.Tabs[0], "#4FA85E");
        bool coloured = slot.Tabs[0].TabColor == "#4FA85E";
        slot.SetTabColor(slot.Tabs[0], null);
        bool cleared = slot.Tabs[0].TabColor is null;
        Report("tab colour sets and clears", coloured && cleared, $"set={coloured}, cleared={cleared}");

        bool copiedPath = slot.CopyTabPath(slot.Tabs[0]);
        bool onClipboard = copiedPath
                           && System.Windows.Clipboard.ContainsText()
                           && string.Equals(System.Windows.Clipboard.GetText(), slot.Tabs[0].CurrentPath,
                               StringComparison.OrdinalIgnoreCase);

        Report("copy path puts the folder on the clipboard", onClipboard,
            onClipboard ? "matches the tab folder" : "clipboard did not take the path");

        await TestTabMenuBindings(slot);
    }

    /// <summary>Opens the real tab context menu and checks every entry resolved.</summary>
    /// <summary>
    /// Pressing a row that is already part of a multi-selection must keep that selection,
    /// because that press is how a drag of all those files starts.
    /// </summary>
    /// <remarks>
    /// Replays the two events WPF delivers for a press -- the tunnelling preview and then
    /// the bubbling button-down the ListView acts on -- rather than sending real input,
    /// which this machine's user is sitting in front of. The preview is raised on the row
    /// container, so the panel's own handler on the list sees it first, exactly as it
    /// would from the mouse.
    /// </remarks>
    private static async Task TestDragKeepsMultiSelection(MainViewModel viewModel, string root)
    {
        string dir = Path.Combine(root, "dragsel");
        Directory.CreateDirectory(dir);
        for (int i = 0; i < 12; i++) File.WriteAllText(Path.Combine(dir, $"pick-{i:D2}.txt"), "x");

        var panel = viewModel.Slots[0].SelectedTab;
        await panel.NavigateAsync(dir, recordHistory: false);
        await WaitFor(() => panel.Entries.Count >= 12, 5000);

        var view = FindPanelView(panel);
        var list = view is null ? null : FindVisual<System.Windows.Controls.ListView>(view);
        if (list is null)
        {
            Report("a press keeps a multi-selection", false, "no list in the panel");
            return;
        }

        list.SelectedItems.Clear();
        for (int i = 0; i < 3; i++) list.SelectedItems.Add(panel.Entries[i]);
        await Pump();

        var target = panel.Entries[1];
        if (list.ItemContainerGenerator.ContainerFromItem(target) is not System.Windows.Controls.ListViewItem row)
        {
            Report("a press keeps a multi-selection", false, "no realized row container");
            return;
        }

        Press(row);
        await Pump();
        int afterPress = list.SelectedItems.Count;

        // What a drag would actually carry: the view model pulls this from the list.
        int payload = panel.Context.Selection?.Invoke().Count ?? -1;

        Report("a press keeps a multi-selection", afterPress == 3 && payload == 3,
            $"selected 3 -> {afterPress} after pressing an already-selected row, drag payload {payload}");

        // Releasing without a drag is an ordinary click, so now it collapses to one row.
        Release(row);
        await Pump();

        Report("releasing without a drag collapses to the pressed row",
            list.SelectedItems.Count == 1 && ReferenceEquals(list.SelectedItem, target),
            $"selected {list.SelectedItems.Count}, item={(list.SelectedItem as Core.Model.FsEntry)?.Name ?? "-"}");

        // The other side of the rule: a press on a row OUTSIDE the selection is an
        // ordinary click and must take effect at once, not wait for the button to come up.
        list.SelectedItems.Clear();
        for (int i = 0; i < 3; i++) list.SelectedItems.Add(panel.Entries[i]);
        await Pump();

        var outside = panel.Entries[7];
        if (list.ItemContainerGenerator.ContainerFromItem(outside) is not System.Windows.Controls.ListViewItem far)
        {
            Report("a press outside the selection replaces it", false, "no realized row container");
            return;
        }

        Press(far);
        await Pump();

        Report("a press outside the selection replaces it",
            list.SelectedItems.Count == 1 && ReferenceEquals(list.SelectedItem, outside),
            $"selected {list.SelectedItems.Count}, item={(list.SelectedItem as Core.Model.FsEntry)?.Name ?? "-"}");

        Release(far);
        await Pump();
    }

    private static void Press(System.Windows.Controls.ListViewItem row) =>
        Deliver(row, System.Windows.Input.Mouse.PreviewMouseDownEvent, System.Windows.Input.Mouse.MouseDownEvent);

    private static void Release(System.Windows.Controls.ListViewItem row) =>
        Deliver(row, System.Windows.Input.Mouse.PreviewMouseUpEvent, System.Windows.Input.Mouse.MouseUpEvent);

    /// <summary>
    /// Raises the preview then, unless it was handled, the bubbling event -- the same
    /// order and the same veto the input system gives them.
    /// </summary>
    /// <remarks>
    /// These are the Mouse.PreviewMouseDown / MouseDown pair, the ones that actually
    /// tunnel and bubble. PreviewMouseLeftButtonDown is a DIRECT event that UIElement
    /// promotes from them on each element along the route, so raising that one on a row
    /// container reaches handlers on the row and nothing above it -- the panel's own
    /// handler on the list never saw it.
    /// </remarks>
    private static void Deliver(
        System.Windows.Controls.ListViewItem row,
        System.Windows.RoutedEvent preview,
        System.Windows.RoutedEvent bubble)
    {
        var first = new System.Windows.Input.MouseButtonEventArgs(
            System.Windows.Input.Mouse.PrimaryDevice, Environment.TickCount, System.Windows.Input.MouseButton.Left)
        {
            RoutedEvent = preview,
            Source = row,
        };

        row.RaiseEvent(first);
        if (first.Handled) return;

        var second = new System.Windows.Input.MouseButtonEventArgs(
            System.Windows.Input.Mouse.PrimaryDevice, Environment.TickCount, System.Windows.Input.MouseButton.Left)
        {
            RoutedEvent = bubble,
            Source = row,
        };

        row.RaiseEvent(second);
    }

    /// <summary>
    /// Clicking a row must leave the scroll position alone.
    /// </summary>
    /// <remarks>
    /// The panel scrolls the selection into view so that Up navigation lands on the
    /// folder you came from even when it sits far down the list. That has to use the
    /// entry the view model just selected: a click arrives through the two-way binding
    /// while the ListView is still mid-change, so its own SelectedItem still names the
    /// previous row. Sorting is what made the old bug obvious -- it moves the selected
    /// row far from where the user then scrolls to, so every click threw the view
    /// hundreds of rows away.
    /// </remarks>
    private static async Task TestScrollPositionOnSelect(MainViewModel viewModel, string root)
    {
        string dir = Path.Combine(root, "scrollers");
        Directory.CreateDirectory(dir);
        for (int i = 0; i < 300; i++)
        {
            // Sizes deliberately disagree with the name order, so sorting by size is a
            // real reshuffle rather than a no-op.
            File.WriteAllText(Path.Combine(dir, $"row-{i:D3}.txt"), new string('x', 1 + (i * 7 % 500)));
        }

        var panel = viewModel.Slots[0].SelectedTab;
        await panel.NavigateAsync(dir, recordHistory: false);
        await WaitFor(() => panel.Entries.Count >= 300, 5000);

        var view = FindPanelView(panel);
        var list = view is null ? null : FindVisual<System.Windows.Controls.ListView>(view);
        var scroller = list is null ? null : FindVisual<System.Windows.Controls.ScrollViewer>(list);
        if (list is null || scroller is null)
        {
            Report("a click keeps the scroll position", false, "no list or scroll viewer in the panel");
            return;
        }

        // Select the smallest file while it is at the top, then sort by size descending
        // so that same row ends up at the very bottom.
        list.SelectedItem = FindRow(panel, "row-000.txt");
        panel.SortByCommand.Execute(Core.Sorting.SortKey.Size);
        await Pump();

        scroller.ScrollToVerticalOffset(120);
        await Pump();
        double before = scroller.VerticalOffset;

        // Stand in for a click on a row that is on screen right now.
        int target = (int)before + 2;
        if (before <= 0 || target >= panel.Entries.Count)
        {
            Report("a click keeps the scroll position", false, $"could not scroll: offset={before}, rows={panel.Entries.Count}");
            return;
        }

        list.SelectedItem = panel.Entries[target];
        await Pump();
        double after = scroller.VerticalOffset;

        Report("a click keeps the scroll position", Math.Abs(after - before) < 1.0,
            $"offset {before} -> {after} after clicking row {target}");

        await TestUpNavigationScrollsIntoView(panel, dir, list, scroller);
    }

    /// <summary>
    /// The other half of the same rule: going Up must scroll the folder you came from
    /// into view. This is why the panel scrolls on selection at all, so a fix for the
    /// click case that simply stopped scrolling would be caught here.
    /// </summary>
    private static async Task TestUpNavigationScrollsIntoView(
        FilePanelViewModel panel,
        string dir,
        System.Windows.Controls.ListView list,
        System.Windows.Controls.ScrollViewer scroller)
    {
        // Folders sort ahead of files, so enough of them are needed for the one we come
        // back from to sit well below the first screenful.
        for (int i = 0; i < 120; i++) Directory.CreateDirectory(Path.Combine(dir, $"sub-{i:D3}"));

        string deep = Path.Combine(dir, "sub-100");
        await panel.NavigateAsync(dir, recordHistory: false);
        await WaitFor(() => FindRow(panel, "sub-100") is not null, 5000);
        await panel.NavigateAsync(deep, recordHistory: true);
        await WaitFor(() => string.Equals(panel.CurrentPath, deep, StringComparison.OrdinalIgnoreCase), 5000);

        panel.GoUpCommand.Execute(null);
        bool back = await WaitFor(() => string.Equals(panel.CurrentPath, dir, StringComparison.OrdinalIgnoreCase)
                                        && panel.SelectedEntry?.Name == "sub-100", 5000);
        await Pump();

        int index = list.Items.IndexOf(panel.SelectedEntry);
        bool onScreen = index >= 0
                        && index >= scroller.VerticalOffset
                        && index < scroller.VerticalOffset + scroller.ViewportHeight;

        Report("Up navigation scrolls the folder it came from into view", back && onScreen,
            $"selected={panel.SelectedEntry?.Name ?? "-"} at row {index}, viewport {scroller.VerticalOffset}..{scroller.VerticalOffset + scroller.ViewportHeight}");
    }

    /// <summary>Lets the dispatcher run and the layout settle, as a real frame would.</summary>
    private static async Task Pump()
    {
        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
        System.Windows.Application.Current?.MainWindow?.UpdateLayout();
        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
    }

    private static T? FindVisual<T>(System.Windows.DependencyObject root) where T : System.Windows.DependencyObject
    {
        if (root is T self) return self;

        int count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            if (FindVisual<T>(System.Windows.Media.VisualTreeHelper.GetChild(root, i)) is { } match) return match;
        }

        return null;
    }

    private static async Task TestTabMenuBindings(PanelSlotViewModel slot)
    {
        var tab = slot.Tabs[0];
        var header = FindTabHeader(tab);

        if (header?.ContextMenu is not { } menu)
        {
            Report("tab context menu is reachable", false, "no header button or no context menu");
            return;
        }

        menu.PlacementTarget = header;
        menu.IsOpen = true;
        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);

        int wired = 0;
        int colours = 0;
        foreach (object entry in menu.Items)
        {
            if (entry is not System.Windows.Controls.MenuItem item) continue;
            if (item.Command is not null) wired++;
            if (item.HasItems) colours = item.Items.Count;
        }

        // Duplicate, pin, close unpinned and copy path are the four command entries.
        Report("tab context menu entries are wired", wired == 4 && colours == PanelSlotViewModel.TabColors.Count,
            $"commands={wired}/4, colours={colours}/{PanelSlotViewModel.TabColors.Count}");

        await TestTabColourFromMenu(tab, menu, header);

        menu.IsOpen = false;
    }

    /// <summary>
    /// Choosing a colour from the tab menu has to mark the tab and show on its header.
    /// </summary>
    /// <remarks>
    /// Driven through the generated submenu entry, not through the view model, because
    /// that is the part that was broken: the colour entries live in a popup of their own,
    /// so everything below the view model worked and nothing a user clicked did.
    /// </remarks>
    private static async Task TestTabColourFromMenu(
        FilePanelViewModel tab,
        System.Windows.Controls.ContextMenu menu,
        System.Windows.Controls.Button header)
    {
        System.Windows.Controls.MenuItem? colourRoot = null;
        foreach (object entry in menu.Items)
        {
            if (entry is System.Windows.Controls.MenuItem { HasItems: true } item) colourRoot = item;
        }

        if (colourRoot is null)
        {
            Report("a colour chosen from the tab menu marks the tab", false, "no colour submenu");
            return;
        }

        // The containers do not exist until the submenu is opened.
        colourRoot.IsSubmenuOpen = true;
        await Pump();

        var green = FindColourChoice("#4FA85E");
        var none = FindColourChoice(null);

        if (colourRoot.ItemContainerGenerator.ContainerFromItem(green) is not System.Windows.Controls.MenuItem greenItem
            || colourRoot.ItemContainerGenerator.ContainerFromItem(none) is not System.Windows.Controls.MenuItem noneItem)
        {
            Report("a colour chosen from the tab menu marks the tab", false, "colour entries not generated");
            colourRoot.IsSubmenuOpen = false;
            return;
        }

        tab.TabColor = null;
        await Pump();

        greenItem.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent));
        await Pump();
        string? set = tab.TabColor;

        // And the header really shows it: the bar is part of the button template, so a
        // view model that holds the colour while nothing is drawn would still be a bug.
        var bar = header.Template.FindName("ColorBar", header) as System.Windows.Controls.Border;
        bool drawn = bar is { Visibility: System.Windows.Visibility.Visible }
                     && bar.Background is System.Windows.Media.SolidColorBrush { Color.A: > 0 };

        noneItem.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent));
        await Pump();
        string? cleared = tab.TabColor;
        bool hidden = bar is null || bar.Visibility != System.Windows.Visibility.Visible;

        colourRoot.IsSubmenuOpen = false;

        Report("a colour chosen from the tab menu marks the tab",
            set == "#4FA85E" && cleared is null && drawn && hidden,
            $"green -> {set ?? "none"} (bar drawn={drawn}), none -> {cleared ?? "none"} (bar hidden={hidden})");
    }

    private static TabColorChoice? FindColourChoice(string? color)
    {
        foreach (var choice in PanelSlotViewModel.TabColors)
        {
            if (choice.Color == color) return choice;
        }

        return null;
    }

    /// <summary>
    /// The visible tab says so along its top, and only along its top.
    /// </summary>
    /// <remarks>
    /// The sides used to take the accent as well, which drew a bright bracket around the
    /// tab and read as a box rather than as a tab. Worth a case because it is a style
    /// detail: it would come back the next time someone tidied those triggers, and
    /// nothing would fail.
    /// </remarks>
    /// <summary>
    /// A coloured tab must still say whether it is the visible one: washed in its colour
    /// with a full bar when visible, a thin faded bar when not. And the light theme's
    /// secondary text is darker than the Fluent defaults that read washed out.
    /// </summary>
    private static async Task TestColouredTabStates(MainViewModel viewModel)
    {
        var slot = viewModel.Slots[0];
        var first = slot.SelectedTab;
        string? before = first.TabColor;

        first.TabColor = "#3C93E0";
        slot.AddTab(first.CurrentPath, activate: false);
        var background = slot.Tabs[^1];
        background.TabColor = "#3C93E0";
        await Pump();

        System.Windows.Controls.Border? Part(Core.Model.FsEntry? _, FilePanelViewModel tab, string name)
        {
            var main = System.Windows.Application.Current?.MainWindow;
            if (main is null) return null;
            foreach (var button in FindVisuals<System.Windows.Controls.Button>(main))
            {
                if (!ReferenceEquals(button.DataContext, tab) || button.Template?.FindName(name, button) is not System.Windows.Controls.Border part)
                    continue;
                return part;
            }

            return null;
        }

        var shownWash = Part(null, first, "ColorWash");
        var shownBar = Part(null, first, "ColorBar");
        var hiddenWash = Part(null, background, "ColorWash");
        var hiddenBar = Part(null, background, "ColorBar");

        bool distinct =
            first.HasTabColor && background.HasTabColor &&
            shownWash is { Visibility: System.Windows.Visibility.Visible } &&
            hiddenWash is { Visibility: System.Windows.Visibility.Collapsed } &&
            shownBar is not null && hiddenBar is not null &&
            shownBar.Height > hiddenBar.Height && shownBar.Opacity > hiddenBar.Opacity;

        var tint = (System.Windows.Media.SolidColorBrush)new Converters.TabColorTintConverter()
            .Convert("#3C93E0", typeof(System.Windows.Media.Brush), "0.24", System.Globalization.CultureInfo.InvariantCulture);
        bool tinted = tint.Color.A == 61 && tint.Color.R == 0x3C && tint.Color.B == 0xE0;

        first.TabColor = null;
        bool cleared = !first.HasTabColor;

        // The light palette, read from its own file: tertiary text no fainter than 0x99.
        var light = (System.Windows.ResourceDictionary)System.Windows.Application.LoadComponent(
            new Uri("/ahnDir;component/Themes/Palette.Light.xaml", UriKind.Relative));
        byte tertiary = ((System.Windows.Media.SolidColorBrush)light["TextTertiaryBrush"]).Color.A;
        byte secondary = ((System.Windows.Media.SolidColorBrush)light["TextSecondaryBrush"]).Color.A;
        bool darker = tertiary >= 0x99 && secondary >= 0xC0;

        slot.CloseTab(background);
        first.TabColor = before;
        await Pump();

        Report("a coloured tab shows whether it is visible; light text is darker",
            distinct && tinted && cleared && darker,
            $"distinct={distinct} (bars {shownBar?.Height}/{hiddenBar?.Height}), tinted={tinted}, cleared={cleared}, " +
            $"light alpha secondary=0x{secondary:X2} tertiary=0x{tertiary:X2}");
    }

    private static IEnumerable<T> FindVisuals<T>(System.Windows.DependencyObject root) where T : System.Windows.DependencyObject
    {
        int count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var deeper in FindVisuals<T>(child)) yield return deeper;
        }
    }

    private static async Task TestActiveTabBorder(MainViewModel viewModel)
    {
        var slot = viewModel.Slots[0];
        var tab = slot.SelectedTab;
        tab.TabColor = null;
        await Pump();

        var header = FindTabHeader(tab);
        if (header?.Template is not { } template)
        {
            Report("the visible tab is marked along its top only", false, "no tab header");
            return;
        }

        var root = template.FindName("Root", header) as System.Windows.Controls.Border;
        var bar = template.FindName("AccentBar", header) as System.Windows.Controls.Border;

        bool visibleAndActive = tab.IsTabVisible && slot.IsActive;
        bool topAccented = bar is { Visibility: System.Windows.Visibility.Visible }
                           && SameColour(bar.Background, "AccentBrush");
        bool sidesPlain = SameColour(root?.BorderBrush, "CardStrokeBrush");

        Report("the visible tab is marked along its top only",
            visibleAndActive && topAccented && sidesPlain,
            $"active={visibleAndActive}, top bar accented={topAccented}, sides on the card stroke={sidesPlain}");
    }

    /// <summary>Whether a brush is the colour a palette key resolves to.</summary>
    private static bool SameColour(System.Windows.Media.Brush? brush, string key) =>
        brush is System.Windows.Media.SolidColorBrush painted
        && System.Windows.Application.Current?.TryFindResource(key) is System.Windows.Media.SolidColorBrush expected
        && painted.Color == expected.Color;

    /// <summary>
    /// More tabs than the strip can show: the buttons at the right keep their place, the
    /// tab list offers every tab including the ones out of sight, and choosing one
    /// scrolls it back.
    /// </summary>
    /// <remarks>
    /// The strip is a scroller inside a DockPanel, and a DockPanel gives each child what
    /// is left of the row. Measured first, the scroller took the whole row the moment the
    /// tabs outgrew the panel, and "+" and the transfer marker were given nothing at all
    /// -- so the case asserts the width of "+", not just that it is visible: a control
    /// squeezed to nothing is still IsVisible.
    /// </remarks>
    /// <summary>
    /// A double-click on the empty part of the tab strip opens a tab; on a tab itself it
    /// does not.
    /// </summary>
    /// <remarks>
    /// The second half is the part that can silently break. A ContentControl raises
    /// MouseDoubleClick for clicks on its children as well as on itself, so without
    /// checking where the click landed, double-clicking a tab would open another one --
    /// and a double-click on a tab is an easy accident.
    /// </remarks>
    private static async Task TestNewTabFromEmptyStrip(MainViewModel viewModel)
    {
        var slot = viewModel.Slots[0];
        if (FindSlotView(slot) is not { } view)
        {
            Report("a double-click on the empty tab strip opens a tab", false, "no slot view");
            return;
        }

        void DoubleClick(object source) =>
            view.TabScroll.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(
                System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left)
            {
                RoutedEvent = System.Windows.Controls.Control.MouseDoubleClickEvent,
                Source = source,
            });

        int before = slot.Tabs.Count;

        DoubleClick(view.TabScroll);
        await Pump();
        int afterEmptySpace = slot.Tabs.Count;

        // And on a tab header, where it must do nothing at all.
        var header = FindVisual<System.Windows.Controls.Button>(view.TabStrip);
        DoubleClick(header ?? (object)view.TabScroll);
        await Pump();
        int afterTab = slot.Tabs.Count;

        while (slot.Tabs.Count > before) slot.CloseTab(slot.Tabs[^1]);
        await Pump();

        Report("a double-click on the empty tab strip opens a tab",
            afterEmptySpace == before + 1 && afterTab == afterEmptySpace && header is not null,
            $"{before} tabs, empty space -> {afterEmptySpace}, on a tab -> {afterTab} "
            + $"(header found={header is not null})");
    }

    /// <summary>
    /// A tab opened from a panel's own strip -- the "+", or Duplicate on a tab's menu --
    /// makes that panel the active one and puts the keyboard in the new tab's list, even
    /// when another panel was active.
    /// </summary>
    /// <remarks>
    /// The focus is read as the window's logical focus as well as the keyboard's: a
    /// self-test window need not be the foreground one, and then nothing in it holds the
    /// keyboard, while <c>Focus()</c> still moves the logical focus where it would land.
    /// </remarks>
    private static async Task TestNewTabTakesFocus(MainViewModel viewModel)
    {
        var layout = viewModel.Layout;
        if (viewModel.Slots.Count < 2) viewModel.SetLayout(Settings.PanelLayout.Columns2);
        await Pump();

        var left = viewModel.Slots[0];
        var right = viewModel.Slots[1];
        if (FindSlotView(left) is not { } leftView || FindSlotView(right) is not { } rightView)
        {
            Report("a tab opened from a panel's strip takes the focus", false, "no slot view");
            return;
        }

        bool FocusIn(System.Windows.UIElement view)
        {
            var window = System.Windows.Window.GetWindow(view);
            foreach (var element in new[]
                     {
                         System.Windows.Input.Keyboard.FocusedElement as System.Windows.DependencyObject,
                         window is null ? null : System.Windows.Input.FocusManager.GetFocusedElement(window) as System.Windows.DependencyObject,
                     })
            {
                if (element is System.Windows.Media.Visual visual && view.IsAncestorOf(visual)) return true;
            }

            return false;
        }

        async Task<(bool Active, bool Focused)> Open(System.Windows.Input.ICommand command, object? parameter)
        {
            int before = right.Tabs.Count;
            leftView.FocusActiveTab();
            await Pump();
            bool startedLeft = ReferenceEquals(viewModel.ActivePanel, left.SelectedTab) && FocusIn(leftView);

            command.Execute(parameter);
            await Pump();

            var opened = right.SelectedTab;
            bool active = startedLeft && right.Tabs.Count == before + 1
                          && ReferenceEquals(viewModel.ActivePanel, opened) && right.IsActive && !left.IsActive;
            return (active, FocusIn(rightView));
        }

        var plus = await Open(right.AppendTabCommand, null);
        var duplicate = await Open(right.DuplicateTabCommand, right.SelectedTab);

        while (right.Tabs.Count > 1)
        {
            var last = right.Tabs[^1];
            last.IsPinned = false;
            right.CloseTab(last);
        }

        leftView.FocusActiveTab();
        if (viewModel.Layout != layout) viewModel.SetLayout(layout);
        await Pump();

        Report("a tab opened from a panel's strip takes the focus",
            plus.Active && plus.Focused && duplicate.Active && duplicate.Focused,
            $"+: active={plus.Active}, focus={plus.Focused}; duplicate: active={duplicate.Active}, focus={duplicate.Focused}");
    }

    private static async Task TestTabOverflow(MainViewModel viewModel, string root)
    {
        var slot = viewModel.Slots[0];
        if (FindSlotView(slot) is not { } view)
        {
            Report("tabs that overflow the strip stay reachable", false, "no slot view");
            return;
        }

        string folder = Path.Combine(root, "many-tabs");
        Directory.CreateDirectory(folder);
        var opened = new List<FilePanelViewModel>();

        try
        {
            for (int i = 0; i < 20; i++)
            {
                string sub = Path.Combine(folder, $"tab{i:00}-wide-enough-to-crowd");
                Directory.CreateDirectory(sub);
                opened.Add(slot.AddTab(sub, activate: false, atEnd: true));
            }

            await Pump();
            await WaitFor(() => view.TabsOverflow, 4000);

            bool overflowed = view.TabsOverflow;
            bool plusKeptItsPlace = view.AppendTabButton.IsVisible && view.AppendTabButton.ActualWidth >= 20;

            view.OpenTabList();
            await Pump();
            var menu = view.TabListMenu;
            bool listsEveryTab = menu is not null && menu.Items.Count == slot.Tabs.Count;

            // In the panel's font, not the button's: the button is drawn in the icon
            // font, and a menu inherits from its PlacementTarget, which turned every
            // name into a row of empty boxes.
            bool readable = menu is not null
                && Equals(menu.FontFamily, System.Windows.Documents.TextElement.GetFontFamily(view))
                && !Equals(menu.FontFamily, view.TabListButton.FontFamily);

            // The last one is far off the right end of a strip scrolled to the start.
            double before = view.TabScrollOffset;
            var last = slot.Tabs[^1];
            if (menu?.Items[slot.Tabs.Count - 1] is System.Windows.Controls.MenuItem entry)
            {
                entry.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent));
            }

            if (menu is not null) menu.IsOpen = false;
            await Pump();
            await WaitFor(() => view.TabScrollOffset > before + 1, 4000);

            bool chose = ReferenceEquals(slot.SelectedTab, last);
            bool scrolledToIt = view.TabScrollOffset > before + 1;

            Report("tabs that overflow the strip stay reachable",
                overflowed && plusKeptItsPlace && listsEveryTab && readable && chose && scrolledToIt,
                $"overflowed={overflowed}, \"+\" {view.AppendTabButton.ActualWidth:0} px wide, " +
                $"list of {menu?.Items.Count} for {slot.Tabs.Count} tabs in {menu?.FontFamily}, " +
                $"readable={readable}, chose the last={chose}, " +
                $"scrolled {before:0} -> {view.TabScrollOffset:0}");
        }
        finally
        {
            for (int i = opened.Count - 1; i >= 0; i--) slot.CloseTab(opened[i]);
            await Pump();
        }
    }

    /// <summary>
    /// The window a preview handler draws into: it follows the window's size, and it
    /// erases itself in the card's colour rather than white.
    /// </summary>
    /// <remarks>
    /// Both are about one frame of lag that became permanent. The size was read from the
    /// hosted window inside SizeChanged, before HwndHost had moved it, so the handler was
    /// always told the size before last -- unnoticeable while dragging, and ruinous on a
    /// single jump: maximising left a PDF drawn at its old size in the corner of a window
    /// several times larger, with the rest of it white. No preview handler is needed to
    /// catch either one, which is what keeps this case honest on a machine with none
    /// installed: the size the host would hand over is recorded whether or not anything
    /// is listening, and the class name says which window class did the erasing.
    /// </remarks>
    private static async Task TestPreviewHostFollowsTheWindow()
    {
        var host = new Views.PreviewHwndHost();
        var window = new System.Windows.Window
        {
            Width = 400, Height = 300, Left = 60, Top = 60,
            ShowActivated = false, ShowInTaskbar = false,
            Content = host,
        };

        window.Show();
        try
        {
            await Pump();
            await WaitFor(() => host.LastPushedSize.Width > 0, 4000);

            // The jump that used to be fatal: one resize, no intervening frames.
            window.Width = 1100;
            window.Height = 820;
            await Pump();
            await WaitFor(() => host.LastPushedSize.Width > 900, 4000);

            double scale = System.Windows.Media.VisualTreeHelper.GetDpi(host).DpiScaleX;
            int expected = (int)Math.Round(host.ActualWidth * scale);
            bool follows = Math.Abs(host.LastPushedSize.Width - expected) <= 2;

            // And the class it is built from, which is what decides the erase colour.
            var name = new System.Text.StringBuilder(64);
            IntPtr hwnd = ((System.Windows.Interop.HwndHost)host).Handle;
            GetClassName(hwnd, name, name.Capacity);
            bool ownClass = name.ToString() == "ahnDirPreviewHost";

            Report("the preview host follows the window, and erases in the card's colour",
                follows && ownClass,
                $"pushed {host.LastPushedSize.Width}x{host.LastPushedSize.Height} px for " +
                $"{host.ActualWidth:0}x{host.ActualHeight:0} at {scale:0.##}x, class {name}");
        }
        finally
        {
            window.Close();
            await Pump();
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, System.Text.StringBuilder name, int count);

    private static Views.PanelSlotView? FindSlotView(PanelSlotViewModel slot)
    {
        static Views.PanelSlotView? Search(System.Windows.DependencyObject node, PanelSlotViewModel slot)
        {
            if (node is Views.PanelSlotView view && ReferenceEquals(view.DataContext, slot)) return view;

            int count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(node);
            for (int i = 0; i < count; i++)
            {
                if (Search(System.Windows.Media.VisualTreeHelper.GetChild(node, i), slot) is { } match) return match;
            }

            return null;
        }

        return System.Windows.Application.Current?.MainWindow is { } window ? Search(window, slot) : null;
    }

    private static System.Windows.Controls.Button? FindTabHeader(FilePanelViewModel tab)
    {
        static System.Windows.Controls.Button? Search(System.Windows.DependencyObject node, FilePanelViewModel tab)
        {
            if (node is System.Windows.Controls.Button button
                && ReferenceEquals(button.DataContext, tab)
                && button.ContextMenu is not null)
            {
                return button;
            }

            int count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(node);
            for (int i = 0; i < count; i++)
            {
                if (Search(System.Windows.Media.VisualTreeHelper.GetChild(node, i), tab) is { } match) return match;
            }

            return null;
        }

        return System.Windows.Application.Current?.MainWindow is { } window ? Search(window, tab) : null;
    }

    private static Views.FilePanelView? FindPanelView(FilePanelViewModel tab)
    {
        static Views.FilePanelView? Search(System.Windows.DependencyObject node, FilePanelViewModel tab)
        {
            if (node is Views.FilePanelView view && ReferenceEquals(view.DataContext, tab)) return view;

            int count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(node);
            for (int i = 0; i < count; i++)
            {
                if (Search(System.Windows.Media.VisualTreeHelper.GetChild(node, i), tab) is { } match) return match;
            }

            return null;
        }

        return System.Windows.Application.Current?.MainWindow is { } window ? Search(window, tab) : null;
    }

    private static async Task TestLayoutsAndOtherPanel(MainViewModel viewModel, string root)
    {
        var keepLeft = viewModel.Slots[0];
        var keepRight = viewModel.Slots[1];

        viewModel.SetLayout(Settings.PanelLayout.Grid4);
        bool four = viewModel.Slots.Count == 4 && viewModel.Panels.Count == 4;
        bool loaded = await WaitFor(() => !string.IsNullOrEmpty(viewModel.Slots[3].SelectedTab.CurrentPath), 3000);
        Report("four-panel layout", four && loaded, $"slots={viewModel.Slots.Count}");

        // "Other panel" is the most recently used one, not just the next in order.
        viewModel.Slots[2].SelectedTab.Activate();
        viewModel.Slots[0].SelectedTab.Activate();
        bool recency = ReferenceEquals(viewModel.OtherSlot(viewModel.Slots[0]), viewModel.Slots[2]);
        Report("other panel = most recently used", recency,
            "other of slot 0 is slot " + (viewModel.OtherSlot(viewModel.Slots[0])?.Index.ToString() ?? "-"));

        // ...and with this many panels, which one that is has to be visible without
        // moving a file to find out.
        int marked = 0;
        int markedIndex = -1;
        foreach (var slot in viewModel.Slots)
        {
            if (!slot.IsTransferTarget) continue;

            marked++;
            markedIndex = slot.Index;
        }

        Report("with three or more panels, the other one is marked",
            marked == 1 && markedIndex == viewModel.Slots[2].Index,
            $"{marked} slot(s) marked, slot {markedIndex}; other is slot "
            + (viewModel.OtherSlot(viewModel.Slots[0])?.Index.ToString() ?? "-"));

        viewModel.SetLayout(Settings.PanelLayout.MainLeft3);
        bool mainLeft = viewModel.Slots.Count == 3 && ReferenceEquals(viewModel.Slots[0], keepLeft);
        viewModel.SetLayout(Settings.PanelLayout.MainRight3);
        bool mainRight = viewModel.Slots.Count == 3 && ReferenceEquals(viewModel.Slots[1], keepRight);
        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
        Report("large-left / large-right three-panel layouts", mainLeft && mainRight, $"slots={viewModel.Slots.Count}");

        viewModel.SetLayout(Settings.PanelLayout.Columns2);
        bool back = viewModel.Slots.Count == 2 &&
                    ReferenceEquals(viewModel.Slots[0], keepLeft) && ReferenceEquals(viewModel.Slots[1], keepRight);
        Report("back to two panels keeps the originals", back, $"slots={viewModel.Slots.Count}");

        // With two, "the other panel" is the one you are not in; marking it would be
        // noise, so the mark goes away with the third panel.
        bool noneMarked = true;
        foreach (var slot in viewModel.Slots)
        {
            if (slot.IsTransferTarget) noneMarked = false;
        }

        Report("with two panels nothing is marked", noneMarked,
            noneMarked ? "no mark" : "a panel is still marked");
    }

    private static async Task TestSyncBrowsing(MainViewModel viewModel, string root)
    {
        string a = Path.Combine(root, "sync-a");
        string b = Path.Combine(root, "sync-b");
        Directory.CreateDirectory(Path.Combine(a, "sub"));
        Directory.CreateDirectory(Path.Combine(b, "sub"));

        var left = viewModel.Slots[0].SelectedTab;
        var right = viewModel.Slots[1].SelectedTab;
        await left.NavigateAsync(a, recordHistory: false);
        await right.NavigateAsync(b, recordHistory: false);

        left.Activate();
        viewModel.IsSyncBrowsing = true;
        try
        {
            await left.NavigateAsync(Path.Combine(a, "sub"));
            bool down = await WaitFor(() => string.Equals(right.CurrentPath, Path.Combine(b, "sub"), StringComparison.OrdinalIgnoreCase), 3000);

            await left.GoUpAsync();
            bool up = await WaitFor(() => string.Equals(right.CurrentPath, b, StringComparison.OrdinalIgnoreCase), 3000);

            // A sideways jump (sync-a to its sibling "tabs") has no equivalent; ignored.
            await left.NavigateAsync(Path.Combine(root, "tabs"));
            await Task.Delay(300);
            bool unrelatedIgnored = string.Equals(right.CurrentPath, b, StringComparison.OrdinalIgnoreCase);

            Report("sync browsing mirrors down and up", down && up && unrelatedIgnored,
                $"down={down}, up={up}, jump ignored={unrelatedIgnored}");
        }
        finally
        {
            viewModel.IsSyncBrowsing = false;
        }
    }

    private static void TestBookmarks(MainViewModel viewModel, string root)
    {
        var panel = viewModel.ActivePanel;
        int before = viewModel.Bookmarks.Count;

        viewModel.ToggleBookmarkForActive();
        bool added = viewModel.Bookmarks.Count == before + 1 && viewModel.IsActiveBookmarked;
        viewModel.ToggleBookmarkForActive();
        bool removed = viewModel.Bookmarks.Count == before && !viewModel.IsActiveBookmarked;

        Report("bookmark toggle", added && removed, panel.CurrentPath);
    }

    private static void TestKeyMap()
    {
        var none = System.Windows.Input.ModifierKeys.None;
        var shift = System.Windows.Input.ModifierKeys.Shift;
        var ctrl = System.Windows.Input.ModifierKeys.Control;
        var tc = Settings.KeyScheme.Commander;
        var win = Settings.KeyScheme.Windows;

        bool ok =
            Settings.KeyMap.Resolve(tc, System.Windows.Input.Key.F5, none) == Settings.PanelKeyAction.CopyToOtherPanel &&
            Settings.KeyMap.Resolve(tc, System.Windows.Input.Key.F6, none) == Settings.PanelKeyAction.MoveToOtherPanel &&
            Settings.KeyMap.Resolve(tc, System.Windows.Input.Key.F6, shift) == Settings.PanelKeyAction.Rename &&
            Settings.KeyMap.Resolve(tc, System.Windows.Input.Key.F7, none) == Settings.PanelKeyAction.NewFolder &&
            Settings.KeyMap.Resolve(tc, System.Windows.Input.Key.F8, none) == Settings.PanelKeyAction.Delete &&
            Settings.KeyMap.Resolve(tc, System.Windows.Input.Key.R, ctrl) == Settings.PanelKeyAction.Refresh &&
            Settings.KeyMap.Resolve(tc, System.Windows.Input.Key.Tab, none) == Settings.PanelKeyAction.SwitchPanel &&
            Settings.KeyMap.Resolve(win, System.Windows.Input.Key.F5, none) == Settings.PanelKeyAction.Refresh &&
            Settings.KeyMap.Resolve(win, System.Windows.Input.Key.F6, none) == Settings.PanelKeyAction.SwitchPanel &&
            Settings.KeyMap.Resolve(win, System.Windows.Input.Key.Tab, none) == Settings.PanelKeyAction.None;

        Report("key map: windows and commander", ok, ok ? "all bindings resolve" : "mismatch");

        // The settings window lists the function keys by asking Resolve about each of
        // them, so the list cannot drift from the handler. What it can get wrong is
        // listing the same action twice for a key that ignores Shift.
        var forCommander = Settings.KeyMap.Describe(tc);
        var forWindows = Settings.KeyMap.Describe(win);

        // Compared against the very strings the list is built from, so this says what it
        // means in any language.
        static bool Lists(IReadOnlyList<Settings.KeyMap.ShortcutInfo> lines, string gesture, string? action)
        {
            foreach (var line in lines)
            {
                if (line.Gesture != gesture) continue;
                if (action is null || line.Action == action) return true;
            }

            return false;
        }

        var gestures = new HashSet<string>(StringComparer.Ordinal);
        bool unique = true;
        foreach (var line in forCommander) unique &= gestures.Add(line.Gesture + " " + line.Action);

        bool described =
            Lists(forCommander, "F5", Settings.Loc.Text("S_Act_CopyOther")) &&
            Lists(forWindows, "F5", Settings.Loc.Text("S_Act_Refresh")) &&
            Lists(forCommander, "Shift+F8", Settings.Loc.Text("S_Act_DeletePermanently")) &&
            !Lists(forWindows, "F7", null) &&
            !Lists(forCommander, "Shift+F7", null) &&
            unique;

        Report("the shortcut list is derived from the key map", described,
            $"commander {forCommander.Count} lines, windows {forWindows.Count}, unique={unique}");

        bool gestureFormat =
            Settings.KeyMap.FormatGesture(System.Windows.Input.Key.T, ctrl | shift) == "Ctrl+Shift+T" &&
            Settings.KeyMap.FormatGesture(System.Windows.Input.Key.OemTilde, ctrl) == "Ctrl+`" &&
            Settings.KeyMap.FormatGesture(System.Windows.Input.Key.F12, none) == "F12" &&
            Settings.KeyMap.FormatGesture(System.Windows.Input.Key.T, none) is null &&
            Settings.KeyMap.MatchesGesture("Ctrl+Shift+T", System.Windows.Input.Key.T, ctrl | shift) &&
            Settings.KeyMap.MatchesGesture("Ctrl+`", System.Windows.Input.Key.OemTilde, ctrl) &&
            !Settings.KeyMap.MatchesGesture("Ctrl+Shift+T", System.Windows.Input.Key.T, ctrl);

        var withTerminal = Settings.KeyMap.Describe(win,
            new Dictionary<Settings.ChosenShortcut, string> { [Settings.ChosenShortcut.OpenTerminal] = "Ctrl+`" });
        bool terminalListed = Lists(withTerminal, "Ctrl+`", Settings.Loc.Text("S_Act_OpenTerminal"));

        // The zoom keys are shortcuts like any other and have to be in the list the
        // settings page calls "every shortcut".
        bool zoomListed =
            Lists(forWindows, "Ctrl+Plus", Settings.Loc.Text("S_Act_ZoomIn")) &&
            Lists(forWindows, "Ctrl+Minus", Settings.Loc.Text("S_Act_ZoomOut")) &&
            Lists(forWindows, "Ctrl+0", Settings.Loc.Text("S_Act_ZoomReset"));

        Report("terminal shortcut formatting, matching and description",
            gestureFormat && terminalListed && zoomListed,
            $"format/match={gestureFormat}, listed={terminalListed}, zoom listed={zoomListed}");

        // A configurable shortcut is tested before every other key in the window handler,
        // so one that is already taken does not share the key, it takes it. These are the
        // ways a key can already be spoken for.
        var alt = System.Windows.Input.ModifierKeys.Alt;
        bool conflicts =
            Settings.KeyMap.FindConflict(win, System.Windows.Input.Key.C, ctrl) == Settings.Loc.Text("S_Act_Copy") &&
            Settings.KeyMap.FindConflict(win, System.Windows.Input.Key.C, ctrl | shift) == Settings.Loc.Text("S_Act_CopyPath") &&
            Settings.KeyMap.FindConflict(win, System.Windows.Input.Key.M, ctrl) == Settings.Loc.Text("S_Act_BatchRename") &&
            Settings.KeyMap.FindConflict(win, System.Windows.Input.Key.Up, alt) == Settings.Loc.Text("S_Act_Up") &&
            Settings.KeyMap.FindConflict(win, System.Windows.Input.Key.D3, ctrl) == Settings.Loc.Text("S_Act_GoToTab") &&
            Settings.KeyMap.FindConflict(win, System.Windows.Input.Key.OemPlus, ctrl) == Settings.Loc.Text("S_Act_ZoomIn") &&
            Settings.KeyMap.FindConflict(win, System.Windows.Input.Key.NumPad0, ctrl) == Settings.Loc.Text("S_Act_ZoomReset");

        // And it follows the scheme in force, because F5 and F7 mean different things in
        // each: a key free under one is spoken for under the other.
        bool schemeAware =
            Settings.KeyMap.FindConflict(win, System.Windows.Input.Key.F5, none) == Settings.Loc.Text("S_Act_Refresh") &&
            Settings.KeyMap.FindConflict(tc, System.Windows.Input.Key.F5, none) == Settings.Loc.Text("S_Act_CopyOther") &&
            Settings.KeyMap.FindConflict(win, System.Windows.Input.Key.F7, none) is null &&
            Settings.KeyMap.FindConflict(tc, System.Windows.Input.Key.F7, none) == Settings.Loc.Text("S_Act_NewFolder");

        // The shipped default has to be free, or every new install starts broken.
        bool defaultFree =
            Settings.KeyMap.FindConflict(win, System.Windows.Input.Key.T, ctrl | shift) is null &&
            Settings.KeyMap.FindConflict(tc, System.Windows.Input.Key.T, ctrl | shift) is null &&
            Settings.KeyMap.MatchesGesture(new Settings.AppSettings().TerminalShortcut,
                System.Windows.Input.Key.T, ctrl | shift);

        Report("a shortcut already in use is found before it can be bound",
            conflicts && schemeAware && defaultFree,
            $"taken={conflicts}, scheme-aware={schemeAware}, the default Ctrl+Shift+T is free={defaultFree}");

        // Copy and move to the other panel ship on Alt+C and Alt+M. Both have to be free of
        // the fixed keys under either scheme, and listed under Files on the reference page.
        var defaults = new Settings.AppSettings();
        var chosen = new Dictionary<Settings.ChosenShortcut, string>
        {
            [Settings.ChosenShortcut.OpenTerminal] = defaults.TerminalShortcut,
            [Settings.ChosenShortcut.CopyToOtherPanel] = defaults.CopyToOtherShortcut,
            [Settings.ChosenShortcut.MoveToOtherPanel] = defaults.MoveToOtherShortcut,
            [Settings.ChosenShortcut.Search] = defaults.SearchShortcut,
            [Settings.ChosenShortcut.Backup] = defaults.BackupShortcut,
        };
        bool transferDefaults =
            defaults.CopyToOtherShortcut == "Alt+C" && defaults.MoveToOtherShortcut == "Alt+M" &&
            Settings.KeyMap.FindConflict(win, System.Windows.Input.Key.C, alt) is null &&
            Settings.KeyMap.FindConflict(tc, System.Windows.Input.Key.C, alt) is null &&
            Settings.KeyMap.FindConflict(win, System.Windows.Input.Key.M, alt) is null &&
            Settings.KeyMap.FindConflict(tc, System.Windows.Input.Key.M, alt) is null &&
            defaults.SearchShortcut == "Ctrl+E" &&
            defaults.BackupShortcut == "Ctrl+Shift+B" &&
            Settings.KeyMap.FindConflict(win, System.Windows.Input.Key.B, ctrl | shift) is null &&
            Settings.KeyMap.FindConflict(tc, System.Windows.Input.Key.B, ctrl | shift) is null &&
            Settings.KeyMap.FindConflict(win, System.Windows.Input.Key.E, ctrl) is null &&
            Settings.KeyMap.FindConflict(tc, System.Windows.Input.Key.E, ctrl) is null;

        var listed = Settings.KeyMap.Describe(win, chosen);
        bool transferListed =
            Lists(listed, "Alt+C", Settings.Loc.Text("S_Act_CopyOther")) &&
            Lists(listed, "Alt+M", Settings.Loc.Text("S_Act_MoveOther")) &&
            Lists(listed, "Ctrl+Shift+T", Settings.Loc.Text("S_Act_OpenTerminal")) &&
            Lists(listed, "Ctrl+E", Settings.Loc.Text("S_Act_Search"));

        // The chosen shortcuts also clash with each other, since the window tests them in
        // order and a second one on the same key could never fire -- except the one being
        // recorded, whose own key is no clash.
        bool chosenClash =
            Settings.KeyMap.FindConflict(win, System.Windows.Input.Key.C, alt, chosen, Settings.ChosenShortcut.MoveToOtherPanel)
                == Settings.Loc.Text("S_Act_CopyOther") &&
            Settings.KeyMap.FindConflict(win, System.Windows.Input.Key.C, alt, chosen, Settings.ChosenShortcut.CopyToOtherPanel) is null &&
            Settings.KeyMap.FindConflict(win, System.Windows.Input.Key.T, ctrl | shift, chosen, Settings.ChosenShortcut.CopyToOtherPanel)
                == Settings.Loc.Text("S_Act_OpenTerminal");

        Report("copy/move to the other panel and search default to Alt+C, Alt+M, Ctrl+E",
            transferDefaults && transferListed && chosenClash,
            $"free={transferDefaults}, listed={transferListed}, clash between chosen={chosenClash}");
    }

    /// <summary>
    /// The buckets themselves, with no UI in the way: one assertion per group key.
    /// </summary>
    /// <remarks>
    /// Worth having apart from the panel case because a wrong bucket is invisible in a
    /// screenshot -- a file in the next group along still looks like a grouped list.
    /// </remarks>
    private static void TestGroupingBuckets()
    {
        var now = new DateTime(2026, 11, 18, 12, 0, 0, DateTimeKind.Local);

        static Core.Model.FsEntry MakeFile(string name, long size, DateTime written) =>
            new(name, @"C:\x", false, size, written.ToUniversalTime(), written.ToUniversalTime(),
                FileAttributes.Normal);

        static Core.Model.FsEntry MakeDirectory(string name) =>
            new(name, @"C:\x", true, 0, DateTime.UtcNow, DateTime.UtcNow, FileAttributes.Directory);

        string Label(Core.Model.FsEntry entry, Core.Sorting.GroupKey key) =>
            Core.Sorting.EntryGrouping.GetGroup(entry, key, now).Label;

        var byName = Core.Sorting.GroupKey.Name;
        string initials = string.Join(" ",
            Label(MakeFile("Apple.txt", 1, now), byName),
            Label(MakeFile("banana.log", 1, now), byName),
            Label(MakeFile("3rd place.txt", 1, now), byName),
            Label(MakeFile("가나다.txt", 1, now), byName),
            Label(MakeFile("까치.txt", 1, now), byName),
            Label(MakeFile("나무.txt", 1, now), byName),
            Label(MakeFile("_scratch.txt", 1, now), byName));

        // Tense consonants fold onto their plain form, so 까치 lands under the same header
        // as 가나다 rather than starting one of its own.
        Report("grouping by name buckets letters, digits and initials",
            initials == "A B 0 - 9 \u3131 \u3131 \u3134 Other", initials);

        var bySize = Core.Sorting.GroupKey.Size;
        string sizes = string.Join(" | ",
            Label(MakeDirectory("sub"), bySize),
            Label(MakeFile("a", 0, now), bySize),
            Label(MakeFile("b", 5_000, now), bySize),
            Label(MakeFile("c", 50_000, now), bySize),
            Label(MakeFile("d", 500_000, now), bySize),
            Label(MakeFile("e", 5_000_000, now), bySize),
            Label(MakeFile("f", 50_000_000, now), bySize),
            Label(MakeFile("g", 500_000_000, now), bySize));

        Report("grouping by size uses the Explorer bands",
            sizes == "Folders | Empty | Tiny (up to 10 KB) | Small (10 - 100 KB) | "
                   + "Medium (100 KB - 1 MB) | Large (1 - 16 MB) | Huge (16 - 128 MB) | "
                   + "Gigantic (over 128 MB)", sizes);

        var byDate = Core.Sorting.GroupKey.DateModified;
        string dates = string.Join(" | ",
            Label(MakeFile("a", 1, now), byDate),
            Label(MakeFile("b", 1, now.AddDays(-1)), byDate),
            Label(MakeFile("c", 1, now.AddDays(-400)), byDate));

        Report("grouping by date buckets by how long ago", dates == "Today | Yesterday | A long time ago", dates);

        var byType = Core.Sorting.GroupKey.Type;
        var resolver = Core.Sorting.EntryGrouping.TypeNameResolver;
        string types;
        try
        {
            // Derived names only here, so the case does not depend on what the shell has
            // already cached or on the language Windows is in.
            Core.Sorting.EntryGrouping.TypeNameResolver = null;
            types = string.Join(" | ",
                Label(MakeFile("photo.png", 1, now), byType),
                Label(MakeFile("paper.pdf", 1, now), byType),
                Label(MakeDirectory("sub"), byType));
        }
        finally
        {
            Core.Sorting.EntryGrouping.TypeNameResolver = resolver;
        }

        Report("grouping by type names the type", types == "PNG image | PDF document | File folder", types);

        Report("the type header asks the shell for its words", resolver is not null,
            resolver is not null ? "resolver installed" : "no resolver: headers would disagree with the Type column");

        // Which way round the headers go. Ascending is the key's own direction, which for
        // a date means newest first, so Today sorts ahead of a file from last year.
        var today = Core.Sorting.EntryGrouping.GetGroup(MakeFile("a", 1, now), byDate, now);
        var old = Core.Sorting.EntryGrouping.GetGroup(MakeFile("b", 1, now.AddDays(-400)), byDate, now);
        bool ordered = Core.Sorting.EntryGrouping.GetComparer(false).Compare(today, old) < 0
                       && Core.Sorting.EntryGrouping.GetComparer(true).Compare(today, old) > 0;
        Report("group headers can be ordered either way", ordered,
            $"{today.Label} vs {old.Label}");
    }

    /// <summary>
    /// Grouping through the real panel: headers appear, follow the sort direction, go away
    /// again -- and the rows under them are still virtualized.
    /// </summary>
    /// <remarks>
    /// The virtualization half is the point of the case. A ListView silently abandons
    /// item-level virtualization as soon as it is grouped unless
    /// <c>IsVirtualizingWhenGrouping</c> is set, and nothing about the window looks
    /// different when it does -- a 100k folder simply stops being usable.
    /// </remarks>
    /// <summary>
    /// The six views: what each one hangs on the list, that the tiles are virtualized,
    /// that the arrows move by a tile and by a line, that F2 still finds a box to type in,
    /// and that the choice is written down per tab.
    /// </summary>
    /// <remarks>
    /// The structural half is the part worth testing. A view is four things that have to
    /// agree -- the item template, the container style, the items panel and which way the
    /// list scrolls -- and three of the four going right still draws something plausible:
    /// a tile template inside the stock stack panel gives one tile per row, which looks
    /// like a design decision rather than a bug. The virtualization half is the same story
    /// as the grouped list: nothing looks different when it stops, until the folder is
    /// large enough to matter.
    /// </remarks>
    private static async Task TestViewModes(MainViewModel viewModel, string root)
    {
        string dir = Path.Combine(root, "views");
        Directory.CreateDirectory(dir);
        for (int i = 0; i < 400; i++) File.WriteAllText(Path.Combine(dir, $"tile-{i:D3}.txt"), "x");
        File.WriteAllText(
            Path.Combine(dir, "a name long enough that it cannot fit in one column of the list view.txt"),
            "x");
        for (int i = 0; i < 120; i++)
            File.WriteAllText(Path.Combine(dir, $"trace-{i:D3}.log"), new string('x', 60_000));

        var slot = viewModel.Slots[0];
        var panel = slot.SelectedTab;
        await panel.NavigateAsync(dir, recordHistory: false);
        await WaitFor(() => panel.Entries.Count >= 521, 10000);

        var panelView = FindPanelView(panel);
        var list = panelView is null ? null : FindVisual<System.Windows.Controls.ListView>(panelView);
        if (list is null)
        {
            Report("every view puts its own template and panel on the list", false, "no list in the panel");
            return;
        }

        var shapes = new List<string>();
        bool allRight = true;

        foreach (var mode in Settings.PanelViews.MenuOrder)
        {
            panel.ViewMode = mode;
            await Pump();
            await Task.Delay(60);
            await Pump();

            var metrics = Settings.PanelViews.Of(mode);
            var tiles = FindVisual<Views.VirtualizingTilePanel>(list);

            bool ok = mode == Settings.PanelViewMode.Details
                ? list.View is System.Windows.Controls.GridView
                  && list.ItemTemplate is null
                  && tiles is null
                  && FindVisual<System.Windows.Controls.VirtualizingStackPanel>(list) is not null
                : list.View is null
                  && list.ItemTemplate is not null
                  && tiles is not null
                  && Math.Abs(tiles.ItemWidth - metrics.TileWidth) < 0.5
                  && Math.Abs(tiles.ItemHeight - metrics.TileHeight) < 0.5
                  && tiles.IsColumnar == metrics.Columns;

            allRight &= ok;
            shapes.Add($"{mode}={(ok ? "ok" : "wrong")}");
        }

        Report("every view puts its own template and panel on the list", allRight, string.Join(", ", shapes));

        // Medium icons on a 400-file folder: several tiles to a line, and most of them
        // never built.
        panel.ViewMode = Settings.PanelViewMode.MediumIcons;
        await Pump();
        await Task.Delay(120);
        await Pump();

        var tilePanel = FindVisual<Views.VirtualizingTilePanel>(list);
        int realized = CountVisual<System.Windows.Controls.ListViewItem>(list);
        int perLine = tilePanel?.ItemsPerLine ?? 0;

        Report("an icon view realizes only the lines on screen",
            tilePanel is not null && realized > 0 && realized < panel.Entries.Count / 2 && perLine >= 2,
            $"{realized} of {panel.Entries.Count} tiles realized, {perLine} per line");

        // The two views that put the name beside the icon: the tiles share the whole
        // width of the panel rather than leaving the remainder as a gap, and a name too
        // long for one is trimmed with an ellipsis instead of running off the end. The
        // second half is the one that can come back: a horizontal StackPanel measures its
        // children with unlimited width, which leaves TextTrimming nothing to trim
        // against, and the name is then clipped by the row with nothing to show for it.
        panel.ViewMode = Settings.PanelViewMode.SmallIcons;
        await Pump();
        await Task.Delay(80);
        await Pump();

        var rows = FindVisual<Views.VirtualizingTilePanel>(list);
        double laidOut = rows?.LaidOutItemWidth ?? 0;
        double minimum = Settings.PanelViews.Of(Settings.PanelViewMode.SmallIcons).TileWidth;

        bool fillsTheWidth = rows is not null
                             && laidOut >= minimum
                             && Math.Abs((rows.ItemsPerLine * laidOut) - rows.ViewportWidth) < 1.5;

        var longest = panel.Entries.First(e => e.Name.StartsWith("a name long enough", StringComparison.Ordinal));
        list.ScrollIntoView(longest);
        await Pump();
        list.UpdateLayout();

        static System.Windows.Controls.TextBlock? FindLabel(System.Windows.DependencyObject root, string text)
        {
            int count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
                if (child is System.Windows.Controls.TextBlock block && block.Text == text) return block;
                if (FindLabel(child, text) is { } found) return found;
            }

            return null;
        }

        var row = list.ItemContainerGenerator.ContainerFromItem(longest) as System.Windows.Controls.ListViewItem;
        var label = row is null ? null : FindLabel(row, longest.Name);

        // Bounded by the tile is the whole assertion: before the fix the label was as wide
        // as the text, several times the tile, and the ellipsis never appeared.
        bool bounded = label is { ActualWidth: > 0 } && label.ActualWidth <= laidOut;

        panel.ViewMode = Settings.PanelViewMode.MediumIcons;
        await Pump();

        Report("the list views fill the panel's width and trim the names that do not fit",
            fillsTheWidth && bounded,
            $"{rows?.ItemsPerLine} x {laidOut:0.#} px fills {rows?.ViewportWidth:0.#} (minimum {minimum}), "
            + $"label {label?.ActualWidth ?? -1:0.#} px for a {longest.Name.Length}-character name");

        // Grouping works in every view, and in an icon view the tile panel draws the
        // headers itself. The point of that is this assertion: a grouped icon view is
        // still virtualized. Handing the groups to WPF instead builds every tile in the
        // folder -- 5,000 files took 14 seconds and 800 MB that way, against 2.8 and 183
        // with the panel doing it, which is what the ungrouped view costs anyway.
        var clock = System.Diagnostics.Stopwatch.StartNew();
        panel.GroupByCommand.Execute(Core.Sorting.GroupKey.Size);
        await Pump();
        list.UpdateLayout();
        double groupedMs = clock.Elapsed.TotalMilliseconds;
        await Task.Delay(80);
        await Pump();

        var banded = FindVisual<Views.VirtualizingTilePanel>(list);
        int groupedTiles = CountVisual<System.Windows.Controls.ListViewItem>(list);

        int sectionCount = panel.Sections.Count;
        int headerCount = banded?.HeadersDrawn ?? -1;
        bool sections = sectionCount >= 2;
        bool headers = headerCount > 0;
        bool stillVirtual = groupedTiles > 0 && groupedTiles < panel.Entries.Count / 2;
        bool noGroupItems = FindVisual<System.Windows.Controls.GroupItem>(list) is null;

        panel.ViewMode = Settings.PanelViewMode.Details;
        await Pump();
        await Task.Delay(80);
        await Pump();

        // The grid keeps WPF's own grouping, which virtualizes a stack of rows perfectly
        // well, and the sections go away with it.
        bool headersInDetails = FindVisual<System.Windows.Controls.GroupItem>(list) is not null
                                && panel.Sections.Count == 0;

        panel.GroupByCommand.Execute(Core.Sorting.GroupKey.None);
        panel.ViewMode = Settings.PanelViewMode.MediumIcons;
        await Pump();
        await Task.Delay(80);
        await Pump();

        Report("a grouped icon view draws its own headers and stays virtualized",
            sections && headers && stillVirtual && noGroupItems && headersInDetails,
            $"{sectionCount} sections, {headerCount} headers, "
            + $"{groupedTiles} of {panel.Entries.Count} tiles realized in {groupedMs:N0} ms, "
            + $"no GroupItems={noGroupItems}, Details grouped={headersInDetails}");

        // The arrows. A ListBox moves a selection up and down a column of rows; across a
        // wrapped layout only the panel knows how far "down" is.
        list.SelectedIndex = 0;
        await Pump();

        RaiseKey(list, System.Windows.Input.Key.Right);
        await Pump();
        int afterRight = list.SelectedIndex;

        RaiseKey(list, System.Windows.Input.Key.Down);
        await Pump();
        int afterDown = list.SelectedIndex;

        Report("the arrows move by a tile across and by a line down",
            afterRight == 1 && afterDown == 1 + perLine,
            $"right -> {afterRight}, down -> {afterDown}, {perLine} per line");

        // F2 in a tile. The box is part of the tile template, and a template without one
        // would swallow the rename with nothing on screen to say so.
        list.SelectedIndex = 0;
        await Pump();
        panel.BeginRenameCommand.Execute(null);
        await Pump();
        await Task.Delay(60);
        await Pump();

        var container = list.ItemContainerGenerator.ContainerFromIndex(0) as System.Windows.Controls.ListViewItem;
        var box = container is null ? null : FindVisual<System.Windows.Controls.TextBox>(container);
        bool renameable = box is { IsVisible: true } && panel.RenamingEntry is not null;

        panel.CancelRenameCommand.Execute(null);
        await Pump();

        Report("a tile has a rename box of its own", renameable,
            renameable ? "box visible on the tile" : $"container={container is not null}, box={box is not null}");

        // The View menu itself: six entries, the tick on the view that is on, a click that
        // changes it, and -- the trap this app has fallen into twice -- labels in a font
        // that has letters in it. The anchor is a toolbar button whose style sets the icon
        // font, and a ContextMenu inherits through its placement target.
        panelView!.OpenViewMenu();
        await Pump();

        var menu = panelView.ViewMenu;
        var entries = menu is null
            ? []
            : menu.Items.OfType<System.Windows.Controls.MenuItem>().ToList();

        bool menuShape = entries.Count == Settings.PanelViews.MenuOrder.Length
                         && entries.Count(i => i.IsChecked) == 1
                         && entries[^1].Header as string == Settings.PanelViews.Label(Settings.PanelViewMode.Details)
                         && entries[^1].InputGestureText == "Ctrl+Shift+6";

        string menuFont = menu?.FontFamily?.Source ?? "-";
        bool readable = !menuFont.Contains("Icons", StringComparison.OrdinalIgnoreCase)
                        && !menuFont.Contains("MDL2", StringComparison.OrdinalIgnoreCase);

        // The last entry is Details, and the panel is in MediumIcons right now.
        entries[^1].RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent));
        await Pump();
        bool clicked = panel.ViewMode == Settings.PanelViewMode.Details;

        if (menu is not null) menu.IsOpen = false;
        await Pump();

        Report("the View menu lists the six views, ticked and readable, and a click takes",
            menuShape && readable && clicked,
            $"{entries.Count} entries, font {menuFont}, click -> {panel.ViewMode}");

        // And what closing the window would write down for this tab.
        panel.ViewMode = Settings.PanelViewMode.LargeIcons;
        await Pump();

        string? previousDir = Environment.GetEnvironmentVariable("EXPLORER_DATA_DIR");
        bool previousReadOnly = Settings.SettingsStore.ReadOnly;
        Settings.AppSettings saved;
        try
        {
            Environment.SetEnvironmentVariable("EXPLORER_DATA_DIR", Path.Combine(root, "view-session"));
            Settings.SettingsStore.ReadOnly = false;
            viewModel.SaveSession();
            saved = Settings.SettingsStore.Load();
        }
        finally
        {
            Environment.SetEnvironmentVariable("EXPLORER_DATA_DIR", previousDir);
            Settings.SettingsStore.ReadOnly = previousReadOnly;
        }

        int index = slot.Tabs.IndexOf(panel);
        var stored = saved.Session.Count > 0 && index >= 0 && index < saved.Session[0].TabStates.Count
            ? saved.Session[0].TabStates[index]
            : null;

        // A new tab reads the way the one it was opened from reads, which is the other
        // half of "per tab": inherited when it is made, saved when the window closes.
        var opened = slot.AddTab(dir, activate: false);
        bool inherited = opened.ViewMode == Settings.PanelViewMode.LargeIcons;
        slot.CloseTab(opened);

        Report("a tab remembers its view, and a new tab inherits it",
            stored is not null && stored.View == Settings.PanelViewMode.LargeIcons && inherited,
            stored is null ? "no tab state for the panel" : $"saved {stored.View}, inherited={inherited}");

        panel.ViewMode = Settings.PanelViewMode.Details;
        await Pump();
    }

    /// <summary>Sends one key to a control, as a tunnelling preview the way the real one arrives.</summary>
    private static void RaiseKey(System.Windows.UIElement target, System.Windows.Input.Key key)
    {
        var source = System.Windows.PresentationSource.FromVisual(target);
        if (source is null) return;

        target.RaiseEvent(new System.Windows.Input.KeyEventArgs(
            System.Windows.Input.Keyboard.PrimaryDevice, source, 0, key)
        {
            RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent,
        });
    }

    private static async Task TestGrouping(MainViewModel viewModel, string root)
    {
        string dir = Path.Combine(root, "grouped");
        Directory.CreateDirectory(dir);
        for (int i = 0; i < 3; i++) Directory.CreateDirectory(Path.Combine(dir, $"folder-{i}"));

        // Two extensions with sizes in different bands, so grouping by type and grouping
        // by size both produce a known set of headers.
        for (int i = 0; i < 150; i++) File.WriteAllText(Path.Combine(dir, $"note-{i:D3}.txt"), new string('x', 200));
        for (int i = 0; i < 150; i++) File.WriteAllText(Path.Combine(dir, $"trace-{i:D3}.log"), new string('x', 60_000));

        var panel = viewModel.Slots[0].SelectedTab;
        await panel.NavigateAsync(dir, recordHistory: false);
        await WaitFor(() => panel.Entries.Count >= 303, 10000);

        var view = FindPanelView(panel);
        var list = view is null ? null : FindVisual<System.Windows.Controls.ListView>(view);
        if (list is null)
        {
            Report("grouping by type builds a header per type", false, "no list in the panel");
            return;
        }

        // Without the shell resolver first, so the labels are the derived ones and this
        // reads the same on an English and a Korean Windows.
        var resolver = Core.Sorting.EntryGrouping.TypeNameResolver;
        Core.Sorting.EntryGrouping.TypeNameResolver = null;

        panel.GroupByCommand.Execute(Core.Sorting.GroupKey.Type);
        await Pump();

        string byType = DescribeGroups(list);
        Report("grouping by type builds a header per type",
            byType == "File folder 3, LOG text 150, TXT text 150", byType);

        int realized = CountVisual<System.Windows.Controls.ListViewItem>(list);
        Report("a grouped listing is still virtualized",
            realized > 0 && realized < panel.Entries.Count / 2,
            $"{realized} of {panel.Entries.Count} rows realized");

        bool headerDrawn = FindVisual<System.Windows.Controls.GroupItem>(list) is not null;
        Report("a group header is really drawn", headerDrawn, headerDrawn ? "GroupItem realized" : "no GroupItem");

        // And with it back, where it matters: the header has to read exactly like the Type
        // column under it, whatever Windows calls a .txt file.
        Core.Sorting.EntryGrouping.TypeNameResolver = resolver;
        panel.GroupByCommand.Execute(Core.Sorting.GroupKey.None);
        panel.GroupByCommand.Execute(Core.Sorting.GroupKey.Type);
        await Pump();

        var sample = FindRow(panel, "note-000.txt");
        string column = sample is null
            ? "-"
            : Imaging.ShellImageService.Instance.TryGetTypeName(sample) ?? Core.Model.FileTypeCatalog.GetTypeName(sample);
        string header = GroupLabelOf(list, sample);

        Report("a type header says what the Type column says", sample is not null && header == column,
            $"header '{header}', column '{column}'");

        // Sorting by the same key the panel is grouped by turns the headers round with the
        // rows: the biggest band leads when the sort is descending, the folders when it is
        // ascending. Sorted by Name first, so that the click on Size lands on descending
        // whatever an earlier case left this panel sorted by -- a panel keeps its sort
        // across navigations.
        panel.SortByCommand.Execute(Core.Sorting.SortKey.Name);
        panel.GroupByCommand.Execute(Core.Sorting.GroupKey.Size);
        panel.SortByCommand.Execute(Core.Sorting.SortKey.Size);
        await Pump();
        string descending = FirstGroup(list);
        bool wasDescending = !panel.SortAscending;

        panel.SortByCommand.Execute(Core.Sorting.SortKey.Size);
        await Pump();
        string ascending = FirstGroup(list);

        Report("group headers follow the sort direction",
            wasDescending && descending == "Small (10 - 100 KB)" && ascending == "Folders",
            $"descending={wasDescending} starts at {descending}, then ascending at {ascending}");

        panel.GroupByCommand.Execute(Core.Sorting.GroupKey.None);
        await Pump();

        Report("ungrouping gives back one flat list",
            list.Items.Groups is null or { Count: 0 } && panel.Entries.Count == 303,
            $"groups={list.Items.Groups?.Count.ToString() ?? "none"}, rows={panel.Entries.Count}");

        // Leave the panel sorted the way the rest of the run expects to find it.
        panel.SortByCommand.Execute(Core.Sorting.SortKey.Name);
        await Pump();
    }

    /// <summary>"label count, label count" for every header, in the order they appear.</summary>
    private static string DescribeGroups(System.Windows.Controls.ListView list)
    {
        if (list.Items.Groups is not { } groups) return "not grouped";

        var parts = new List<string>(groups.Count);
        foreach (object? group in groups)
        {
            if (group is System.Windows.Data.CollectionViewGroup { Name: Core.Sorting.EntryGroup name } item)
                parts.Add(name.Label + " " + item.ItemCount);
        }

        return string.Join(", ", parts);
    }

    /// <summary>The label of the header the row sits under.</summary>
    private static string GroupLabelOf(System.Windows.Controls.ListView list, Core.Model.FsEntry? entry)
    {
        if (entry is null || list.Items.Groups is not { } groups) return "-";

        foreach (object? group in groups)
        {
            if (group is System.Windows.Data.CollectionViewGroup { Name: Core.Sorting.EntryGroup name } item
                && item.Items.Contains(entry))
            {
                return name.Label;
            }
        }

        return "-";
    }

    private static string FirstGroup(System.Windows.Controls.ListView list) =>
        list.Items.Groups is [System.Windows.Data.CollectionViewGroup { Name: Core.Sorting.EntryGroup first }, ..]
            ? first.Label
            : "not grouped";

    private static int CountVisual<T>(System.Windows.DependencyObject root) where T : System.Windows.DependencyObject
    {
        int total = root is T ? 1 : 0;

        int count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
            total += CountVisual<T>(System.Windows.Media.VisualTreeHelper.GetChild(root, i));

        return total;
    }

    /// <summary>
    /// Zooming a panel: the ladder, the floor at 100%, and the panel really being scaled.
    /// </summary>
    /// <remarks>
    /// The gestures themselves -- Ctrl with the wheel, Ctrl +/- -- cannot be driven from
    /// here: both read the live modifier state, and this machine's keyboard belongs to the
    /// person sitting at it. So the chain is checked from the step down: that the view
    /// model walks the ladder and refuses to go below 100, that the panel a slot holds is
    /// actually given a transform, and that a panel has the hook the gestures call. What
    /// is left for a person to try is the two gestures themselves.
    /// </remarks>
    private static async Task TestPanelZoom(MainViewModel viewModel)
    {
        var slot = viewModel.Slots[0];
        int started = slot.Zoom;

        slot.Zoom = 100;
        slot.AdjustZoom(-1);
        bool floor = slot.Zoom == 100;

        slot.AdjustZoom(1);
        int first = slot.Zoom;
        slot.AdjustZoom(1);
        int second = slot.Zoom;
        slot.AdjustZoom(-1);
        bool steps = first == 105 && second == 110 && slot.Zoom == 105;

        // 5% steps up to 150%, then 10% steps up to 200%.
        slot.Zoom = 145;
        slot.AdjustZoom(1);
        int at150 = slot.Zoom;
        slot.AdjustZoom(1);
        int after150 = slot.Zoom;
        bool stepChange = at150 == 150 && after150 == 160 && PanelSlotViewModel.ZoomSteps[^1] == 200;

        Report("a panel zooms in steps and stops at 100%", floor && steps && stepChange,
            $"100 -> {(floor ? "100" : slot.Zoom.ToString())} going down; up: 100 -> {first} -> {second}, 145 -> {at150} -> {after150}, max={PanelSlotViewModel.ZoomSteps[^1]}");

        // The ceiling holds however long the wheel is turned, and Ctrl+0 is the way back.
        for (int i = 0; i < 20; i++) slot.AdjustZoom(1);
        int ceiling = slot.Zoom;

        slot.Zoom = 42;
        int clampedLow = slot.Zoom;
        slot.Zoom = 5000;
        int clampedHigh = slot.Zoom;

        slot.AdjustZoom(0);
        Report("zoom is clamped at both ends and Ctrl+0 resets it",
            ceiling == PanelSlotViewModel.ZoomSteps[^1] && clampedLow == 100
            && clampedHigh == PanelSlotViewModel.ZoomSteps[^1] && slot.Zoom == 100,
            $"ceiling={ceiling}, 42 -> {clampedLow}, 5000 -> {clampedHigh}, reset -> {slot.Zoom}");

        // And the panel is genuinely laid out larger, which is the part a wrong binding
        // would quietly skip while every number above stayed right.
        slot.Zoom = 150;
        await Pump();

        var view = FindPanelView(slot.SelectedTab);
        var list = view is null ? null : FindVisual<System.Windows.Controls.ListView>(view);
        double scaled = Scale(list);
        double rowHeight = RowHeight(list);

        slot.Zoom = 100;
        await Pump();
        double plain = Scale(list);
        double plainRow = RowHeight(list);

        // The transform is on the rows, so a row really is taller on screen; the toolbar
        // above it is deliberately left alone.
        bool taller = rowHeight > 0 && plainRow > 0 && rowHeight > plainRow * 1.4;

        Report("the rows are really scaled", Math.Abs(scaled - 1.5) < 0.001
                                             && Math.Abs(plain - 1.0) < 0.001 && taller,
            $"at 150% the list transform is {scaled:N2} and a row is {rowHeight:N0} px on screen, "
            + $"back at 100% {plain:N2} and {plainRow:N0} px");

        Report("the zoom gestures have something to call",
            slot.SelectedTab.Context.AdjustZoom is not null,
            slot.SelectedTab.Context.AdjustZoom is not null ? "AdjustZoom wired" : "no hook: Ctrl +/- would do nothing");

        slot.Zoom = started;
        await Pump();
    }

    /// <summary>
    /// The horizontal scale the list is drawn at, 1 when nothing scales it. The transform
    /// sits on the list's parent, which is what the zoom binding targets.
    /// </summary>
    private static double Scale(System.Windows.Controls.ListView? list)
    {
        var node = list is null ? null : System.Windows.Media.VisualTreeHelper.GetParent(list);

        while (node is not null)
        {
            if (node is System.Windows.FrameworkElement { LayoutTransform: System.Windows.Media.ScaleTransform scale })
                return scale.ScaleX;

            node = System.Windows.Media.VisualTreeHelper.GetParent(node);
        }

        return 1.0;
    }

    /// <summary>A realized row's height on screen, scaling included.</summary>
    private static double RowHeight(System.Windows.Controls.ListView? list)
    {
        if (list is null || list.Items.Count == 0) return 0;

        if (list.ItemContainerGenerator.ContainerFromIndex(0) is not System.Windows.Controls.ListViewItem row)
            return 0;

        var size = row.TransformToAncestor(list).TransformBounds(new System.Windows.Rect(row.RenderSize));
        return size.Height * Scale(list);
    }

    /// <summary>
    /// A burst of device messages has to become one reload, and a stream of them has to
    /// still produce one about once a second.
    /// </summary>
    /// <remarks>
    /// Each reload reads every drive on the machine, and a disconnected network drive can
    /// take seconds to answer, so the difference between one reload and fifty is the
    /// difference between plugging in a hub and watching the sidebar stutter. Counted by
    /// the Reset the list raises when it is refilled.
    /// </remarks>
    private static async Task TestDeviceChangeCoalescing(MainViewModel viewModel)
    {
        int reloads = 0;
        void Count(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset) reloads++;
        }

        viewModel.Drives.CollectionChanged += Count;

        try
        {
            // What a hub, a dock or a mounted image sends: many messages at once.
            for (int i = 0; i < 50; i++) viewModel.RequestDriveRefresh();

            await WaitFor(() => reloads > 0, 3000);
            await Task.Delay(400);

            Report("a burst of device changes is one reload", reloads == 1,
                $"{reloads} reload(s) for 50 messages");

            // And a stream that does not stop: the cap has to fire while they are still
            // arriving, or a long enumeration would show nothing until it ended.
            reloads = 0;
            var clock = Stopwatch.StartNew();
            while (clock.ElapsedMilliseconds < 1400)
            {
                viewModel.RequestDriveRefresh();
                await Task.Delay(60);
            }

            Report("a stream of device changes still reloads about once a second", reloads >= 1,
                $"{reloads} reload(s) during 1.4 s of messages "
                + $"(cap {Core.FileSystem.DirectoryWatcher.MaxDelay.TotalMilliseconds:N0} ms)");
        }
        finally
        {
            viewModel.Drives.CollectionChanged -= Count;
            await Task.Delay(400);
        }
    }

    /// <summary>
    /// The shell's drive events reach the sidebar too, beside WM_DEVICECHANGE: a mounted
    /// ISO's disc becoming ready raises no device message. A "media inserted" for C: is
    /// announced the way the shell would, and must ask for a drive refresh.
    /// </summary>
    private static async Task TestShellDriveNotifications(MainViewModel viewModel)
    {
        if (System.Windows.Application.Current?.MainWindow is not MainWindow main)
        {
            Report("shell drive events refresh the sidebar", false, "no main window");
            return;
        }

        bool registered = main.HasDriveNotifications;
        int before = viewModel.DriveRefreshRequests;
        Shell.DriveNotifications.AnnounceMediaInserted(@"C:\");

        var clock = Stopwatch.StartNew();
        while (viewModel.DriveRefreshRequests == before && clock.ElapsedMilliseconds < 3000) await Pump();
        bool heard = viewModel.DriveRefreshRequests > before;

        // Let the coalesced reload run, so the next case starts from a settled list.
        await Task.Delay(400);
        await Pump();

        Report("shell drive events refresh the sidebar", registered && heard,
            $"registered={registered}, heard={heard} after {clock.ElapsedMilliseconds} ms, drives={viewModel.Drives.Count}");
    }

    /// <summary>
    /// The Recycle Bin at the end of quick access: it shows what the shell says the bin
    /// holds, reads it again when the shell announces a change, and offers "Empty" only
    /// when there is something to empty. Never empties anything, and never puts anything
    /// into the user's bin: the change is announced the way the shell would.
    /// </summary>
    private static async Task TestRecycleBinEntry(MainViewModel viewModel)
    {
        const string name = "the Recycle Bin entry shows the bin and follows its changes";
        if (System.Windows.Application.Current?.MainWindow is not MainWindow main
            || main.FindName("RecycleBinButton") is not System.Windows.Controls.Button button
            || main.FindName("EmptyRecycleBinItem") is not System.Windows.Controls.MenuItem emptyItem)
        {
            Report(name, false, "no entry");
            return;
        }

        bool visible = viewModel.ShowRecycleBin && button.IsVisible;
        bool watching = main.IsWatchingRecycleBin;

        // The first read starts with the window and is not waited for.
        await WaitFor(() => viewModel.RecycleBinReads > 0, 5000);
        var shell = Shell.RecycleBin.Query();
        bool matches = viewModel.RecycleBinContents is { } shown && shell is { } actual
                       && shown.Items == actual.Items && shown.Bytes == actual.Bytes;
        bool summary = viewModel.RecycleBinSummary.Length > 0;

        int before = viewModel.RecycleBinReads;
        Shell.RecycleBin.AnnounceChanged();
        var clock = Stopwatch.StartNew();
        await WaitFor(() => viewModel.RecycleBinReads > before, 3000);
        bool heard = viewModel.RecycleBinReads > before;
        long heardAfter = clock.ElapsedMilliseconds;

        // The menu only binds once it is open; "Empty" must follow whether there is anything.
        var menu = button.ContextMenu!;
        menu.PlacementTarget = button;
        menu.IsOpen = true;
        await Pump();
        bool emptyFollows = emptyItem.IsEnabled == viewModel.CanEmptyRecycleBin;
        menu.IsOpen = false;
        await Pump();

        // Hidden, it is neither watched nor read.
        viewModel.ShowRecycleBin = false;
        await Pump();
        int hiddenBefore = viewModel.RecycleBinReads;
        Shell.RecycleBin.AnnounceChanged();
        await Task.Delay(400);
        await Pump();
        bool quietWhenHidden = !main.IsWatchingRecycleBin && viewModel.RecycleBinReads == hiddenBefore
                               && button.Visibility != System.Windows.Visibility.Visible;
        viewModel.ShowRecycleBin = true;
        await WaitFor(() => viewModel.RecycleBinReads > hiddenBefore, 3000);
        bool back = main.IsWatchingRecycleBin && button.IsVisible;

        Report(name, visible && watching && matches && summary && heard && emptyFollows && quietWhenHidden && back,
            $"visible={visible}, watching={watching}, matches={matches} ({shell?.Items} items), " +
            $"summary=\"{viewModel.RecycleBinSummary}\", heard={heard} after {heardAfter} ms, " +
            $"emptyFollows={emptyFollows}, quietWhenHidden={quietWhenHidden}, back={back}");
    }

    /// <summary>
    /// The entries this app adds to the native menu are worded like native entries, and
    /// the same strings are stripped for the fallback menu that WPF draws.
    /// </summary>
    private static void TestShellMenuLabels()
    {
        string[] keys =
        [
            "S_Shell_OpenInNewTab", "S_Shell_OpenInOtherPanel",
            "S_Shell_CopyToOtherPanel", "S_Shell_MoveToOtherPanel",
            "S_Shell_View", "S_Shell_SortBy", "S_Shell_GroupBy",
            "S_Shell_Paste", "S_Shell_Refresh", "S_Shell_BatchRename",
        ];

        var wrong = new List<string>();
        foreach (string key in keys)
        {
            string label = Settings.Loc.Text(key);

            // One accelerator, not at the end: "&" last would mark nothing and Win32 would
            // swallow it. And the key has to exist at all, which a missing string fails by
            // coming back as its own name.
            int amp = label.IndexOf('&');
            if (label == key || amp < 0 || amp == label.Length - 1 || label.IndexOf('&', amp + 1) >= 0)
                wrong.Add(key + "=" + label);
        }

        Report("the menu entries this app adds are worded for a native menu", wrong.Count == 0,
            wrong.Count == 0 ? string.Join(" | ", keys) : string.Join(", ", wrong));

        // The fallback menu shares those strings, so it has to take the mark out: WPF uses
        // "_" and would draw a literal "&".
        if (System.Windows.Application.Current?.MainWindow is not MainWindow window)
        {
            Report("the drive fallback menu is built from the same words", false, "no main window");
            return;
        }

        var menu = new System.Windows.Controls.ContextMenu();
        var drive = new Core.FileSystem.DriveEntry(@"C:\", "Local Disk (C:)", DriveType.Fixed, true, 0, 0);
        window.BuildDriveFallbackMenu(menu, drive);

        var headers = new List<string>();
        foreach (object? item in menu.Items)
        {
            if (item is System.Windows.Controls.MenuItem { Header: string header }) headers.Add(header);
        }

        bool clean = headers.Count == 3;
        foreach (string header in headers)
        {
            if (header.Contains('&') || header.Length == 0) clean = false;
        }

        Report("the drive fallback menu is built from the same words", clean,
            string.Join(" | ", headers));
    }

    /// <summary>
    /// The folder memory, on its own: what it keeps, what it forgets, and that it stays
    /// bounded however long the app is used.
    /// </summary>
    /// <remarks>
    /// The bound is the point of the case. A per-folder memory is the kind of feature that
    /// works perfectly and then quietly grows for two years, so the rules that stop it are
    /// asserted rather than trusted: only a choice is recorded, choosing the default
    /// forgets the folder outright, and the list is capped with the least recently chosen
    /// dropped first.
    /// </remarks>
    private static void TestFolderViewStore()
    {
        var entries = new List<Settings.FolderView>();
        var store = new Settings.FolderViewStore(entries);

        // Browsing records nothing: a folder nobody chose anything for is not in here, and
        // asking about it does not put it there.
        var unknown = store.GroupFor(@"C:\never\chosen");
        bool silentRead = unknown == Core.Sorting.GroupKey.None && store.Count == 0;

        store.Remember(@"C:\a", Core.Sorting.GroupKey.Type);
        store.Remember(@"C:\b", Core.Sorting.GroupKey.Size);

        bool kept = store.GroupFor(@"C:\a") == Core.Sorting.GroupKey.Type
                    && store.GroupFor(@"C:\b") == Core.Sorting.GroupKey.Size
                    && store.Count == 2;

        // Windows paths do not care about case, and neither does this.
        bool anyCase = store.GroupFor(@"c:\A") == Core.Sorting.GroupKey.Type;

        Report("the folder memory keeps what was chosen", silentRead && kept && anyCase,
            $"silent read={silentRead}, kept={kept}, any case={anyCase}");

        // Back to the default: the folder leaves rather than being stored as "no grouping".
        store.Remember(@"C:\a", Core.Sorting.GroupKey.None);
        bool forgotten = store.Count == 1 && store.GroupFor(@"C:\a") == Core.Sorting.GroupKey.None;
        bool noOp = !store.Remember(@"C:\never\chosen", Core.Sorting.GroupKey.None);

        Report("choosing None forgets the folder", forgotten && noOp,
            $"count={store.Count}, forgetting an unknown folder changed nothing={noOp}");

        // Far more folders than the cap, to see that it holds and drops the oldest.
        for (int i = 0; i < Settings.FolderViewStore.MaxFolders + 50; i++)
            store.Remember($@"C:\many\{i:D4}", Core.Sorting.GroupKey.Name);

        bool capped = store.Count == Settings.FolderViewStore.MaxFolders;
        bool oldestGone = store.GroupFor(@"C:\many\0000") == Core.Sorting.GroupKey.None;
        bool newestKept = store.GroupFor($@"C:\many\{Settings.FolderViewStore.MaxFolders + 49:D4}")
                          == Core.Sorting.GroupKey.Name;

        Report("the folder memory stays bounded", capped && oldestGone && newestKept,
            $"{store.Count} folders after {Settings.FolderViewStore.MaxFolders + 50} choices, "
            + $"oldest dropped={oldestGone}, newest kept={newestKept}");

        // Choosing again for a folder already known moves it to the safe end rather than
        // adding a second entry for it.
        int before = store.Count;
        store.Remember(@"C:\many\0250", Core.Sorting.GroupKey.Size);
        Report("choosing again replaces rather than piles up",
            store.Count == before && store.GroupFor(@"C:\many\0250") == Core.Sorting.GroupKey.Size,
            $"{before} -> {store.Count}");

        MeasureFolderViewCost();
    }

    /// <summary>
    /// What a full folder memory actually costs, in bytes and in microseconds.
    /// </summary>
    /// <remarks>
    /// Measured rather than reasoned about, because "does this leak or slow anything down"
    /// was the question this feature had to answer before it was worth having. Allocation
    /// is read per thread, so the image workers and the directory watchers running
    /// alongside cannot muddy it. The budgets are loose on purpose: they are here to catch
    /// a structural mistake -- a lookup that became quadratic, an entry that grew a
    /// hundredfold -- not to police a few bytes.
    /// </remarks>
    private static void MeasureFolderViewCost()
    {
        // The paths are built inside the measurement on purpose. The store keeps a
        // reference rather than a copy, so in the running app those strings already exist
        // as each panel's current folder -- counting them here is the pessimistic answer.
        long before = GC.GetAllocatedBytesForCurrentThread();
        var full = new Settings.FolderViewStore(new List<Settings.FolderView>());
        for (int i = 0; i < Settings.FolderViewStore.MaxFolders; i++)
            full.Remember($@"D:\_Dev\WinApp\Explorer\src\Explorer.App\Views\some\folder-{i:D4}", Core.Sorting.GroupKey.Type);
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;

        // The expensive lookup is the one that finds nothing, which is also the common one:
        // every navigation to a folder nobody grouped scans the whole list.
        const int Lookups = 20_000;
        var miss = @"D:\_Dev\WinApp\Explorer\src\Explorer.App\Views\some\folder-never";

        full.GroupFor(miss);
        var clock = Stopwatch.StartNew();
        for (int i = 0; i < Lookups; i++) full.GroupFor(miss);
        clock.Stop();

        double micros = clock.Elapsed.TotalMilliseconds * 1000.0 / Lookups;
        double kb = bytes / 1024.0;

        Report("the folder memory is cheap to keep and to read", kb < 400 && micros < 50,
            $"{Settings.FolderViewStore.MaxFolders} folders cost {kb:N0} KB; a miss costs {micros:N2} us");
    }

    /// <summary>
    /// The same thing through the real panels: a folder comes back grouped the way it was
    /// left, and only that folder.
    /// </summary>
    private static async Task TestGroupingIsRemembered(MainViewModel viewModel, string root)
    {
        string grouped = Path.Combine(root, "remembered");
        string plain = Path.Combine(root, "plain");
        Directory.CreateDirectory(grouped);
        Directory.CreateDirectory(plain);
        for (int i = 0; i < 6; i++)
        {
            File.WriteAllText(Path.Combine(grouped, $"file-{i}.txt"), "x");
            File.WriteAllText(Path.Combine(plain, $"file-{i}.txt"), "x");
        }

        var panel = viewModel.Slots[0].SelectedTab;
        await panel.NavigateAsync(grouped, recordHistory: false);
        await WaitFor(() => panel.Entries.Count >= 6, 5000);

        int remembered = viewModel.FolderViews.Count;
        panel.GroupByCommand.Execute(Core.Sorting.GroupKey.Type);
        await Pump();
        bool recorded = viewModel.FolderViews.Count == remembered + 1;

        // Somewhere else, which must open ungrouped.
        await panel.NavigateAsync(plain, recordHistory: false);
        await WaitFor(() => panel.Entries.Count >= 6, 5000);
        bool otherFolderPlain = panel.Group == Core.Sorting.GroupKey.None;

        // And back, which must not.
        await panel.NavigateAsync(grouped, recordHistory: false);
        await WaitFor(() => panel.Entries.Count >= 6, 5000);
        await Pump();
        bool restored = panel.Group == Core.Sorting.GroupKey.Type;

        Report("a folder comes back grouped the way it was left",
            recorded && otherFolderPlain && restored,
            $"recorded={recorded}, other folder plain={otherFolderPlain}, restored={restored}");

        // It belongs to the folder, not to the panel that was looking at it.
        var other = viewModel.Slots[1].SelectedTab;
        string wasAt = other.CurrentPath;
        await other.NavigateAsync(grouped, recordHistory: false);
        await WaitFor(() => other.Entries.Count >= 6, 5000);
        await Pump();
        bool otherPanelToo = other.Group == Core.Sorting.GroupKey.Type;

        var view = FindPanelView(other);
        var list = view is null ? null : FindVisual<System.Windows.Controls.ListView>(view);
        bool headersDrawn = list?.Items.Groups is { Count: > 0 };

        Report("the grouping belongs to the folder, not the panel",
            otherPanelToo && headersDrawn,
            $"second panel grouped={otherPanelToo}, headers drawn={headersDrawn}");

        // Turning it off has to be remembered as well, or a folder could never go back.
        panel.GroupByCommand.Execute(Core.Sorting.GroupKey.None);
        await Pump();
        await panel.NavigateAsync(plain, recordHistory: false);
        await WaitFor(() => panel.Entries.Count >= 6, 5000);
        await panel.NavigateAsync(grouped, recordHistory: false);
        await WaitFor(() => panel.Entries.Count >= 6, 5000);
        await Pump();

        Report("turning grouping off is remembered too",
            panel.Group == Core.Sorting.GroupKey.None && viewModel.FolderViews.Count == remembered,
            $"group={panel.Group}, folders remembered {remembered} -> {viewModel.FolderViews.Count}");

        if (!string.IsNullOrEmpty(wasAt)) await other.NavigateAsync(wasAt, recordHistory: false);
    }

    /// <summary>
    /// The two string dictionaries have to stay key-for-key identical.
    /// </summary>
    /// <remarks>
    /// The same rule the two palettes live under, and for the same reason: the app swaps
    /// one file for the other, so a key only one of them defines is a control that renders
    /// its own key name in that language. Nothing about the window looks wrong until you
    /// open it in Korean, which is exactly the sort of thing a person stops checking.
    /// <para>
    /// The Korean file is also the only non-ASCII file in the tree, so this is where a
    /// mis-decoded build would show: its text would come back as mojibake with not a
    /// single Hangul syllable in it.
    /// </para>
    /// </remarks>
    private static void TestStringDictionaries()
    {
        var english = LoadStrings(Settings.Loc.FileFor(Settings.AppLanguage.English));
        var korean = LoadStrings(Settings.Loc.FileFor(Settings.AppLanguage.Korean));

        if (english is null || korean is null)
        {
            Report("both languages define the same keys", false, "a strings dictionary did not load");
            return;
        }

        var missing = new List<string>();
        foreach (object key in english.Keys)
        {
            if (!korean.Contains(key)) missing.Add(key.ToString() ?? "?");
        }

        var extra = new List<string>();
        foreach (object key in korean.Keys)
        {
            if (!english.Contains(key)) extra.Add(key.ToString() ?? "?");
        }

        Report("both languages define the same keys", missing.Count == 0 && extra.Count == 0,
            $"{english.Count} keys; missing from Korean: {Join(missing)}; not in English: {Join(extra)}");

        // Every value is a non-empty string, and no Korean value was left as its English
        // original by accident -- except the ones that are words in both.
        var blank = new List<string>();
        int same = 0;
        foreach (object key in english.Keys)
        {
            string? left = english[key] as string;
            string? right = korean.Contains(key) ? korean[key] as string : null;

            if (string.IsNullOrEmpty(left) || string.IsNullOrEmpty(right))
            {
                blank.Add(key.ToString() ?? "?");
                continue;
            }

            if (string.Equals(left, right, StringComparison.Ordinal)) same++;
        }

        // "English", "0 - 9" and the two-by-two layout read the same in both files.
        Report("every string has a value in both languages", blank.Count == 0,
            $"blank: {Join(blank)}; identical in both: {same}");

        int hangul = 0;
        foreach (object key in korean.Keys)
        {
            if (korean[key] is string text && HasHangul(text)) hangul++;
        }

        Report("the Korean file is read as UTF-8", hangul > korean.Count / 2,
            $"{hangul} of {korean.Count} values contain Hangul");
    }

    private static System.Windows.ResourceDictionary? LoadStrings(string relativePath)
    {
        try
        {
            return new System.Windows.ResourceDictionary
            {
                Source = new Uri(relativePath, UriKind.Relative),
            };
        }
        catch (Exception ex)
        {
            Log("strings dictionary " + relativePath + " failed: " + ex.Message);
            return null;
        }
    }

    private static bool HasHangul(string text)
    {
        foreach (char c in text)
        {
            if (c is >= '가' and <= '힣') return true;
        }

        return false;
    }

    private static string Join(List<string> values) =>
        values.Count == 0 ? "none" : string.Join(", ", values.ToArray(), 0, Math.Min(values.Count, 8));

    /// <summary>
    /// The settings window: a page per category, and each answer reaching the panels.
    /// </summary>
    private static async Task TestSettingsWindow(MainViewModel viewModel)
    {
        var window = new Views.SettingsWindow(viewModel)
        {
            Owner = System.Windows.Application.Current?.MainWindow,
            ShowActivated = false,
        };

        window.Show();
        await Pump();

        try
        {
            Report("the settings window has a page per category",
                window.Categories.Items.Count == 3, $"{window.Categories.Items.Count} categories");

            // The layout radios are generated from the one shared list and show what is in
            // force, so the window and the toolbar menu cannot disagree.
            int ticked = 0;
            var tickedLayout = default(Settings.PanelLayout?);
            foreach (object? child in window.LayoutOptions.Children)
            {
                if (child is System.Windows.Controls.RadioButton { IsChecked: true, Tag: Settings.PanelLayout layout })
                {
                    ticked++;
                    tickedLayout = layout;
                }
            }

            Report("the layout page shows the layout in force",
                window.LayoutOptions.Children.Count == MainViewModel.LayoutChoices.Length
                && ticked == 1 && tickedLayout == viewModel.Layout,
                $"{window.LayoutOptions.Children.Count} options, ticked {tickedLayout?.ToString() ?? "none"}, in force {viewModel.Layout}");

            window.Categories.SelectedIndex = 1;
            await Pump();

            bool wasOff = !viewModel.ShowThumbnails;
            window.ThumbnailsCheck.IsChecked = true;
            await Pump();

            Report("previews start off and the window turns them on everywhere",
                wasOff && viewModel.ShowThumbnails && AllTabsShowThumbnails(viewModel, true),
                $"was off={wasOff}, setting={viewModel.ShowThumbnails}, every tab={AllTabsShowThumbnails(viewModel, true)}");

            window.ThumbnailsCheck.IsChecked = false;
            await Pump();

            Report("turning previews off again reaches every tab too",
                !viewModel.ShowThumbnails && AllTabsShowThumbnails(viewModel, false),
                $"setting={viewModel.ShowThumbnails}");

            // Hidden items are decided while a folder is being read, so this one reloads
            // every open folder as well as setting the flag.
            window.HiddenCheck.IsChecked = true;
            await Pump();
            bool hiddenOn = viewModel.ShowHiddenItems && AllTabs(viewModel, tab => tab.ShowHidden);

            window.HiddenCheck.IsChecked = false;
            await WaitFor(() => !AllTabs(viewModel, tab => tab.IsLoading), 5000);
            bool hiddenOff = !viewModel.ShowHiddenItems && AllTabs(viewModel, tab => !tab.ShowHidden);

            Report("showing hidden items reaches every tab and goes back", hiddenOn && hiddenOff,
                $"on={hiddenOn}, off={hiddenOff}");

            // The Recycle Bin entry: the checkbox hides it and stops the window listening
            // to the bin, and turning it back on brings both back.
            if (System.Windows.Application.Current?.MainWindow is MainWindow binWindow
                && binWindow.FindName("RecycleBinButton") is System.Windows.FrameworkElement binButton)
            {
                window.RecycleBinCheck.IsChecked = false;
                await Pump();
                bool hidden = !viewModel.ShowRecycleBin && binButton.Visibility != System.Windows.Visibility.Visible
                              && !binWindow.IsWatchingRecycleBin;

                window.RecycleBinCheck.IsChecked = true;
                await Pump();
                bool shown = viewModel.ShowRecycleBin && binButton.Visibility == System.Windows.Visibility.Visible
                             && binWindow.IsWatchingRecycleBin;

                Report("the settings checkbox hides the Recycle Bin and stops watching it", hidden && shown,
                    $"hidden={hidden}, shown={shown}");
            }
            else
            {
                Report("the settings checkbox hides the Recycle Bin and stops watching it", false, "no entry");
            }

            window.Categories.SelectedIndex = 2;
            await Pump();

            window.CommanderKeysRadio.IsChecked = true;
            await Pump();
            bool commander = viewModel.IsCommanderKeys
                             && Settings.KeyMap.Resolve(viewModel.KeyScheme, System.Windows.Input.Key.F5,
                                 System.Windows.Input.ModifierKeys.None) == Settings.PanelKeyAction.CopyToOtherPanel;

            window.WindowsKeysRadio.IsChecked = true;
            await Pump();
            bool windows = !viewModel.IsCommanderKeys
                           && Settings.KeyMap.Resolve(viewModel.KeyScheme, System.Windows.Input.Key.F5,
                               System.Windows.Input.ModifierKeys.None) == Settings.PanelKeyAction.Refresh;

            Report("the scheme radios move F5 between copy and refresh", commander && windows,
                $"commander={commander}, windows={windows}");

            await TestRecordingChosenShortcut(viewModel, window);

            await TestLanguageSwitch(viewModel, window);
        }
        finally
        {
            window.Close();
            await Pump();
        }
    }

    /// <summary>
    /// The Everything wire format, both ways, with no Everything involved: the query
    /// buffer's layout, and a reply built by hand the way everything_ipc.h lays it out.
    /// </summary>
    private static void TestEverythingProtocol()
    {
        static uint U(byte[] b, int at) => BitConverter.ToUInt32(b, at);

        byte[] query = EverythingIpc.BuildQuery(new IntPtr(0x1234), 0x41680007, "ab", 50, EverythingSort.SizeDescending);
        bool queryOk =
            query.Length == 28 + 3 * 2 &&
            U(query, 0) == 0x1234 && U(query, 4) == 0x41680007 && U(query, 16) == 50 &&
            U(query, 20) == EverythingIpc.DefaultRequest && U(query, 24) == (uint)EverythingSort.SizeDescending &&
            query[28] == 'a' && query[30] == 'b' && query[32] == 0 && query[33] == 0;

        // Reply: total 7, two items -- a file with every field, and the drive C:.
        var modified = new DateTime(2026, 11, 20, 9, 30, 0, DateTimeKind.Utc);
        var data = new List<byte>();
        void Put(uint v) => data.AddRange(BitConverter.GetBytes(v));
        void PutLong(long v) => data.AddRange(BitConverter.GetBytes(v));
        void PutText(string t)
        {
            Put((uint)t.Length);
            foreach (char c in t) data.AddRange(BitConverter.GetBytes(c));
            data.AddRange(new byte[2]);
        }

        Put(7); Put(2); Put(0); Put(EverythingIpc.DefaultRequest); Put(1);
        int itemHeaders = data.Count;
        Put(0); Put(0); // file: flags, offset (patched below)
        Put(2); Put(0); // drive

        int fileAt = data.Count;
        PutText("report.txt"); PutText(@"D:\work\docs"); PutLong(12345); PutLong(modified.ToFileTimeUtc());
        int driveAt = data.Count;
        PutText("C:"); PutText(""); PutLong(-1); PutLong(-1);

        byte[] reply = data.ToArray();
        BitConverter.GetBytes((uint)fileAt).CopyTo(reply, itemHeaders + 4);
        BitConverter.GetBytes((uint)driveAt).CopyTo(reply, itemHeaders + 12);

        var parsed = EverythingIpc.ParseList(reply);
        var file = parsed.Items.Count > 0 ? parsed.Items[0] : null;
        var drive = parsed.Items.Count > 1 ? parsed.Items[1] : null;
        var driveEntry = drive is null ? null : Search.SearchViewModel.ToEntry(drive);

        bool replyOk =
            parsed.Total == 7 && parsed.Items.Count == 2 &&
            file is { Name: "report.txt", Directory: @"D:\work\docs", IsFolder: false, Size: 12345 } &&
            file.ModifiedUtc == modified &&
            drive is { IsFolder: true, Size: 0 } && drive.ModifiedUtc == DateTime.MinValue &&
            driveEntry?.FullPath == @"C:\";

        Report("everything: query layout and reply parsing", queryOk && replyOk,
            $"query={queryOk}, reply={replyOk}, file={file}, drive={drive}, drive path={driveEntry?.FullPath}");
    }

    /// <summary>
    /// The index itself: words, wildcards, hidden items, the cap and the sort; a rescan
    /// that adds, removes and finds a new subtree; and a save that compacts and loads back.
    /// </summary>
    private static void TestFileIndex(string root)
    {
        // The rows the search window case looks for, left untouched here.
        string deep = Path.Combine(root, "search-deep", "a", "b");
        Directory.CreateDirectory(deep);
        File.WriteAllText(Path.Combine(deep, "needle-report.txt"), "x");
        File.WriteAllText(Path.Combine(root, "search-deep", "Needle notes.md"), "x");
        File.WriteAllText(Path.Combine(root, "search-deep", "haystack.txt"), "x");
        string secret = Path.Combine(root, "search-deep", "secret-needle.txt");
        File.WriteAllText(secret, "x");
        File.SetAttributes(secret, FileAttributes.Hidden);

        var index = new Core.Search.FileIndex();
        index.AddRoot(Path.Combine(root, "search-deep"));

        Core.Search.IndexSearchResult Find(string query, bool hidden = false, int max = 100,
            Core.Search.IndexSortKey key = Core.Search.IndexSortKey.Name, bool descending = false) =>
            index.Search(query, max, hidden, key, descending);

        var all = Find("needle");
        var withHidden = Find("needle", hidden: true);
        var both = Find("REPORT needle");
        var wild = Find("needle*.md");
        var capped = Find("needle", max: 1);
        var down = Find("needle", descending: true);
        var blank = Find("   ");
        var empty = new Core.Search.FileIndex().Search("needle", 10, false, Core.Search.IndexSortKey.Name, false);

        bool queries =
            all.Total == 2 && withHidden.Total == 3 &&
            both.Total == 1 && string.Equals(both.Items[0].Directory, deep, StringComparison.OrdinalIgnoreCase) &&
            wild.Total == 1 && wild.Items[0].Name == "Needle notes.md" &&
            capped.Total == 2 && capped.Items.Count == 1 &&
            all.Items[0].Name == "Needle notes.md" && down.Items[0].Name == "needle-report.txt" &&
            blank.Total == 0 && empty.Total == 0;

        // Keeping current, in a corner of its own.
        string live = Path.Combine(root, "search-deep", "live");
        Directory.CreateDirectory(Path.Combine(live, "old"));
        File.WriteAllText(Path.Combine(live, "old", "pinfile-gone.txt"), "x");
        index.Rescan(Path.Combine(root, "search-deep"));
        bool picked = Find("pinfile-gone").Total == 1;

        File.WriteAllText(Path.Combine(live, "pinfile-new.txt"), "x");
        index.Rescan(live);
        bool added = Find("pinfile-new").Total == 1;

        Directory.Delete(Path.Combine(live, "old"), recursive: true);
        index.Rescan(live);
        bool removed = Find("pinfile-gone").Total == 0;

        // A folder the index has never seen: the rescan climbs to a known one.
        Directory.CreateDirectory(Path.Combine(live, "x", "y"));
        File.WriteAllText(Path.Combine(live, "x", "y", "pinfile-deep.txt"), "x");
        index.Rescan(Path.Combine(live, "x", "y"));
        var deepHit = Find("pinfile-deep");
        bool climbed = deepHit.Total == 1 &&
                       string.Equals(deepHit.Items[0].Directory, Path.Combine(live, "x", "y"), StringComparison.OrdinalIgnoreCase);

        string file = Path.Combine(root, "test-index.bin");
        index.Save(file);
        var loaded = Core.Search.FileIndex.Load(file);
        bool roundTrip =
            loaded is not null && loaded.Count == index.Count &&
            loaded.Search("needle", 100, true, Core.Search.IndexSortKey.Name, false).Total == 3 &&
            loaded.Search("pinfile", 100, false, Core.Search.IndexSortKey.Name, false).Total == 2 &&
            loaded.Search("pinfile-gone", 100, false, Core.Search.IndexSortKey.Name, false).Total == 0;

        Report("file index: queries, rescans, save and load", queries && picked && added && removed && climbed && roundTrip,
            $"queries={queries} (all={all.Total}, hidden={withHidden.Total}, both={both.Total}, wild={wild.Total}), " +
            $"picked={picked}, added={added}, removed={removed}, climbed={climbed}, round trip={roundTrip} " +
            $"({index.Count} -> {loaded?.Count})");
    }

    /// <summary>
    /// The two measured changes to the index: a scan keeps a shortlist per thread rather
    /// than ordering every match, and a root is walked on several threads at once.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The shortlist is right only if asking for five rows gives the first five of asking
    /// for five hundred, in every order the window offers. The trap is a comparison that
    /// is not a total order: ties would then be broken by whichever thread happened to see
    /// a row, and the five would come and go.
    /// </para>
    /// <para>
    /// The walk is right only if a parent still precedes its children in the arrays
    /// whichever thread added it, which is what compaction and loading are built on.
    /// <see cref="Core.Search.FileIndex.Load"/> refuses a file where it does not hold, so
    /// a round trip is the assertion; the same tree walked on one thread gives the count
    /// to compare against.
    /// </para>
    /// </remarks>
    private static void TestShortlistAndWalk(string root)
    {
        // Wide and deep enough that the reading threads have folders to take from one
        // another, small enough not to add a second to the run.
        string top = Path.Combine(root, "shortlist");
        const int branches = 8, levels = 3, perLeaf = 15;
        for (int b = 0; b < branches; b++)
        {
            for (int l = 0; l < levels; l++)
            {
                string leaf = Path.Combine(top, "branch-" + b, "level-" + l, "leaf");
                Directory.CreateDirectory(leaf);
                for (int n = 0; n < perLeaf; n++)
                {
                    // Sizes and dates that differ, so the orders are not all the name order.
                    string file = Path.Combine(leaf, $"row-{b}-{l}-{n}.txt");
                    File.WriteAllText(file, new string('x', (n * 7) + 1));
                    File.SetLastWriteTimeUtc(file, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(n));
                }
            }
        }

        const int files = branches * levels * perLeaf;

        var many = new Core.Search.FileIndex();
        many.AddRoot(top);

        int threads = Core.Search.FileIndex.Workers;
        Core.Search.FileIndex.Workers = 1;
        var alone = new Core.Search.FileIndex();
        try { alone.AddRoot(top); }
        finally { Core.Search.FileIndex.Workers = threads; }

        bool sameTree = many.Count == alone.Count && many.Count > files;

        string saved = Path.Combine(root, "shortlist-index.bin");
        many.Save(saved);
        var loaded = Core.Search.FileIndex.Load(saved);
        bool roundTrip = loaded is not null && loaded.Count == many.Count;

        bool shortlist = true;
        string ordersTried = string.Empty;
        foreach (var key in new[]
                 {
                     Core.Search.IndexSortKey.Name, Core.Search.IndexSortKey.Folder,
                     Core.Search.IndexSortKey.Size, Core.Search.IndexSortKey.Modified,
                 })
        {
            foreach (bool down in new[] { false, true })
            {
                var all = many.Search("row-", 500, true, key, down);
                var five = many.Search("row-", 5, true, key, down);

                bool same = all.Total == files && five.Total == files && five.Items.Count == 5;
                for (int i = 0; same && i < five.Items.Count; i++)
                {
                    same = five.Items[i].Name == all.Items[i].Name
                           && string.Equals(five.Items[i].Directory, all.Items[i].Directory,
                               StringComparison.OrdinalIgnoreCase);
                }

                if (!same) ordersTried += $" {key}{(down ? "-desc" : "-asc")} DIFFERS";
                shortlist &= same;
            }
        }

        Report("index: a shortlist per thread, and a root walked on several",
            sameTree && roundTrip && shortlist,
            $"{threads} threads gave {many.Count} rows, one thread {alone.Count}, round trip={roundTrip}, "
            + $"first five of {files} the same in all eight orders={shortlist}{ordersTried}");
    }

    /// <summary>
    /// The Everything-style syntax the index answers itself: one query per feature, each
    /// against a small tree whose answer is known.
    /// </summary>
    private static void TestSearchSyntax(string root)
    {
        string top = Path.Combine(root, "syntax");
        string projects = Path.Combine(top, "Projects");
        string archive = Path.Combine(top, "Archive");
        Directory.CreateDirectory(Path.Combine(projects, "old"));
        Directory.CreateDirectory(Path.Combine(archive, "2026 report"));

        File.WriteAllBytes(Path.Combine(projects, "plan.dwg"), []);
        string old = Path.Combine(projects, "old", "plan-2020.dwg");
        File.WriteAllBytes(old, []);
        File.SetLastWriteTime(old, new DateTime(2020, 5, 1, 12, 0, 0));
        File.WriteAllBytes(Path.Combine(projects, "notes.txt"), new byte[2048]);
        using (var big = File.Create(Path.Combine(archive, "big.bin"))) big.SetLength(2 * 1024 * 1024);
        File.WriteAllBytes(Path.Combine(archive, "2026 report", "summary.pdf"), []);
        File.WriteAllText(Path.Combine(top, "my file.txt"), "x");

        var index = new Core.Search.FileIndex();
        index.AddRoot(top);
        int Count(string query) => index.Search(query, 100, true, Core.Search.IndexSortKey.Name, false).Total;

        var cases = new (string Query, int Expected)[]
        {
            ("plan", 2),
            ("plan !2020", 1),
            ("notes | summary", 2),
            ("notes|summary", 2),
            ("ext:dwg", 2),
            ("ext:dwg;pdf", 3),
            ("folder:", 4),
            ("folder:2026", 1),
            ("file:plan", 2),
            ("!folder: !file:plan", 4),
            ("path:Archive", 4),
            (projects + @"\ .dwg", 2),
            ("parent:" + projects, 3),
            ("parent:\"" + Path.Combine(archive, "2026 report") + "\\\"", 1),
            ("size:>1mb", 1),
            ("size:1kb..4kb", 1),
            ("size:empty", 3),
            ("\"my file\"", 1),
            ("\"file my\"", 0),
            ("file my", 1),
            ("dm:2020", 1),
            ("dm:<2021", 1),
            ("dm:2020..2020-05", 1),
            ("dm:today !folder:", 5),
            ("size:abc", 0),
            ("regex:plan", 0),
        };

        var wrong = new List<string>();

        // Pins combine as separate queries: the | in the first cannot reach the second.
        int combined = index.Search(Core.Search.SearchQuery.All(["plan | notes", "!2020"]), 100, true,
            Core.Search.IndexSortKey.Name, false).Total;
        if (combined != 2) wrong.Add($"[plan | notes] + [!2020] {combined} not 2");

        foreach (var (query, expected) in cases)
        {
            int got = Count(query);
            if (got != expected) wrong.Add($"[{query}] {got} not {expected}");
        }

        Report("search syntax without Everything: words, | ! \"\", path, parent, folder/file, ext, size, dm",
            wrong.Count == 0,
            wrong.Count == 0 ? $"{cases.Length} queries" : string.Join("; ", wrong));
    }

    /// <summary>
    /// The backup engine on its own: a first backup, a second the same day with one file
    /// added, one deleted and one changed, an unchanged third, a cancelled fourth that must
    /// not become the baseline, the log's lines, and the targets it refuses.
    /// </summary>
    private static void TestBackupEngine(string root)
    {
        string source = Path.Combine(root, "backup-src");
        string target = Path.Combine(root, "backup-dst");
        Directory.CreateDirectory(Path.Combine(source, "sub", "deep"));
        File.WriteAllText(Path.Combine(source, "a.txt"), "1");
        File.WriteAllText(Path.Combine(source, "sub", "b.txt"), "bb");
        File.WriteAllBytes(Path.Combine(source, "sub", "deep", "c.bin"), new byte[4096]);
        var day = new DateTime(2026, 11, 21, 10, 0, 0);

        bool refuses =
            Core.Backup.BackupEngine.Validate(source, Path.Combine(source, "backups")) == "S_Backup_Err_TargetInSource" &&
            Core.Backup.BackupEngine.Validate(source, source + "\\") == "S_Backup_Err_TargetInSource" &&
            Core.Backup.BackupEngine.Validate(Path.Combine(root, "nowhere"), target) == "S_Backup_Err_NoSource" &&
            Core.Backup.BackupEngine.Validate(source, " ") == "S_Backup_Err_NoTarget" &&
            Core.Backup.BackupEngine.Validate(source, target) is null &&
            Core.Backup.BackupEngine.Validate(source, source + "-copies") is null;

        // First: everything is new, and the copy keeps the modified time.
        var plan1 = Core.Backup.BackupEngine.Plan(source, target, day);
        var run1 = Core.Backup.BackupEngine.Run(plan1, "첫 백업", started: day);
        string copied = Path.Combine(plan1.Destination, "sub", "deep", "c.bin");
        var record1 = Core.Backup.BackupEngine.ReadRecord(plan1.Destination);
        bool first =
            Path.GetFileName(plan1.Destination) == "2026-11-21" && plan1.Previous is null &&
            plan1.Changes.Count == 5 && plan1.FileCount == 3 &&
            run1.Status == Core.Backup.BackupStatus.Completed && run1.FilesCopied == 3 &&
            File.Exists(copied) &&
            File.GetLastWriteTimeUtc(copied) == File.GetLastWriteTimeUtc(Path.Combine(source, "sub", "deep", "c.bin")) &&
            record1 is { Status: Core.Backup.BackupStatus.Completed, Comment: "첫 백업", Added: 5 };

        // Second, the same day: one added, one deleted, one changed, nothing else.
        File.WriteAllText(Path.Combine(source, "new.txt"), "n");
        File.Delete(Path.Combine(source, "sub", "b.txt"));
        File.WriteAllText(Path.Combine(source, "a.txt"), "12345");
        File.SetLastWriteTime(Path.Combine(source, "a.txt"), DateTime.Now.AddMinutes(5));

        var plan2 = Core.Backup.BackupEngine.Plan(source, target, day);
        var run2 = Core.Backup.BackupEngine.Run(plan2, "", started: day.AddMinutes(1));
        string log2 = File.ReadAllText(run2.LogFile);
        bool second =
            Path.GetFileName(plan2.Destination) == "2026-11-21_2" &&
            string.Equals(plan2.Previous, plan1.Destination, StringComparison.OrdinalIgnoreCase) &&
            plan2.Changes.Count == 3 &&
            plan2.Changes.Any(c => c is { Kind: Core.Backup.BackupChangeKind.Added, RelativePath: "new.txt" }) &&
            plan2.Changes.Any(c => c is { Kind: Core.Backup.BackupChangeKind.Deleted, RelativePath: @"sub\b.txt" }) &&
            plan2.Changes.Any(c => c is { Kind: Core.Backup.BackupChangeKind.Changed, RelativePath: "a.txt" }) &&
            log2.Contains("+ new.txt") && log2.Contains(@"- sub\b.txt") && log2.Contains("~ a.txt") &&
            log2.Contains("Completed") && !log2.Contains("StatusCompleted") && !log2.Contains("CopiedValue") &&
            (log2.Contains("# comment: \n") || log2.Contains("# comment: \r\n"));

        // Third: nothing changed, and the previous backup's own log is not a deleted file.
        var plan3 = Core.Backup.BackupEngine.Plan(source, target, day);
        bool unchanged = plan3.Changes.Count == 0 &&
                         string.Equals(plan3.Previous, plan2.Destination, StringComparison.OrdinalIgnoreCase);
        Core.Backup.BackupEngine.Run(plan3, "같음", started: day.AddMinutes(2));

        // Fourth, cancelled before the first file: logged, listed, never the baseline.
        File.WriteAllText(Path.Combine(source, "later.txt"), "l");
        var plan4 = Core.Backup.BackupEngine.Plan(source, target, day);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        var run4 = Core.Backup.BackupEngine.Run(plan4, null, null, cancel.Token, started: day.AddMinutes(3));
        var history = Core.Backup.BackupEngine.History(target);
        bool cancelled =
            run4.Status == Core.Backup.BackupStatus.Cancelled && run4.FilesCopied == 0 &&
            history.Count == 4 && history[0].Status == Core.Backup.BackupStatus.Cancelled &&
            string.Equals(Core.Backup.BackupEngine.FindPrevious(target), plan3.Destination, StringComparison.OrdinalIgnoreCase);

        Report("backup engine: dated folders, added/deleted/changed, log, cancel, refusals",
            refuses && first && second && unchanged && cancelled,
            $"refuses={refuses}, first={first}, second={second} ({plan2.Changes.Count} changes), " +
            $"unchanged={unchanged} ({plan3.Changes.Count}), cancelled={cancelled} (history {history.Count})");
    }

    /// <summary>
    /// The backup window: the shortcut opens it, a profile is made and switched, Start
    /// scans and asks for a comment, the copy runs and lands in the history.
    /// </summary>
    /// <summary>
    /// What a backup profile leaves out: extensions, file names and folder names. The
    /// patterns on their own, then a real backup that honours them and says so in its log.
    /// </summary>
    /// <remarks>
    /// The rules are matched against the name alone, never the path, so a profile means
    /// the same thing after its source folder is moved -- which is also why the case
    /// checks that a folder rule prunes the subtree rather than merely skipping the
    /// folder row: a kept child of a dropped parent would be copied to nowhere.
    /// </remarks>
    private static void TestBackupExclusions(string root)
    {
        var rules = new Core.Backup.BackupExclusions(
            Core.Backup.BackupExclusions.Parse("tmp, .bak, *.log"),
            Core.Backup.BackupExclusions.Parse("Thumbs.db, ~$*"),
            Core.Backup.BackupExclusions.Parse("node_modules, .git"));

        bool byExtension = rules.ExcludesFile("draft.tmp") && rules.ExcludesFile("sheet.BAK")
                           && rules.ExcludesFile("run.log") && !rules.ExcludesFile("notes.txt")
                           && !rules.ExcludesFile("tmp");            // the name, not an extension
        bool byName = rules.ExcludesFile("Thumbs.db") && rules.ExcludesFile("~$report.docx")
                      && !rules.ExcludesFile("report.docx");
        bool byFolder = rules.ExcludesFolder("node_modules") && rules.ExcludesFolder(".git")
                        && !rules.ExcludesFolder("src");
        bool wildcards = Core.Backup.BackupExclusions.Matches("a.part", "*.part")
                         && Core.Backup.BackupExclusions.Matches("ab", "a?")
                         && Core.Backup.BackupExclusions.Matches("abcabd", "a*b?")
                         && !Core.Backup.BackupExclusions.Matches("abc", "a?")
                         && Core.Backup.BackupExclusions.Matches("x", "*");
        bool nothingExcludesNothing = !Core.Backup.BackupExclusions.None.ExcludesFile("draft.tmp");

        // And through a real backup.
        string source = Path.Combine(root, "exclude-src");
        string target = Path.Combine(root, "exclude-dst");
        Directory.CreateDirectory(Path.Combine(source, "src"));
        Directory.CreateDirectory(Path.Combine(source, "node_modules", "deep"));
        File.WriteAllText(Path.Combine(source, "keep.txt"), "keep");
        File.WriteAllText(Path.Combine(source, "draft.tmp"), "drop");
        File.WriteAllText(Path.Combine(source, "Thumbs.db"), "drop");
        File.WriteAllText(Path.Combine(source, "src", "main.cs"), "keep");
        File.WriteAllText(Path.Combine(source, "node_modules", "deep", "huge.js"), "drop");

        var day = new DateTime(2026, 11, 24, 9, 0, 0);
        var plan = Core.Backup.BackupEngine.Plan(source, target, day, default, rules);
        var paths = plan.Items.Select(i => i.RelativePath).ToList();

        bool planned = paths.Contains("keep.txt") && paths.Contains(@"src\main.cs")
                       && !paths.Contains("draft.tmp") && !paths.Contains("Thumbs.db")
                       && !paths.Any(p => p.StartsWith("node_modules", StringComparison.OrdinalIgnoreCase));

        var result = Core.Backup.BackupEngine.Run(plan, "exclusions", started: day);
        Core.Backup.BackupEngine.WriteLog(result, key =>
            Core.Backup.BackupEngine.EnglishWords.GetValueOrDefault(key, key));

        bool copied = File.Exists(Path.Combine(plan.Destination, "keep.txt"))
                      && File.Exists(Path.Combine(plan.Destination, "src", "main.cs"))
                      && !File.Exists(Path.Combine(plan.Destination, "draft.tmp"))
                      && !Directory.Exists(Path.Combine(plan.Destination, "node_modules"));

        // A backup that quietly lacks files is worse than no backup: the log says which
        // rules were in force.
        string log = File.ReadAllText(result.LogFile);
        bool logged = log.Contains("Left out") && log.Contains("*.tmp")
                      && log.Contains("Thumbs.db") && log.Contains(@"node_modules\");

        Report("a backup leaves out the extensions, names and folders a profile excludes",
            byExtension && byName && byFolder && wildcards && nothingExcludesNothing
            && planned && copied && logged,
            $"extensions={byExtension}, names={byName}, folders={byFolder}, wildcards={wildcards}, " +
            $"none={nothingExcludesNothing}, planned {plan.Items.Count} items={planned}, copied={copied}, logged={logged}");
    }

    private static async Task TestBackupWindow(MainViewModel viewModel, string root)
    {
        if (System.Windows.Application.Current?.MainWindow is not MainWindow main)
        {
            Report("backup window", false, "no main window");
            return;
        }

        foreach (var old in viewModel.BackupProfiles.ToList()) viewModel.RemoveBackupProfile(old);

        string source = Path.Combine(root, "backup-ui-src");
        string target = Path.Combine(root, "backup-ui-dst");
        Directory.CreateDirectory(Path.Combine(source, "docs"));
        File.WriteAllText(Path.Combine(source, "docs", "plan.txt"), "p");

        bool opened = main.RunChosenShortcut(System.Windows.Input.Key.B,
            System.Windows.Input.ModifierKeys.Control | System.Windows.Input.ModifierKeys.Shift);
        await Pump();
        var window = FindWindow<Views.BackupWindow>();
        if (window is null)
        {
            Report("backup window", false, $"shortcut ran={opened}, no window");
            return;
        }

        try
        {
            bool emptyAtFirst = window.SelectedProfile is null && !window.StartButton.IsEnabled;

            window.BeginNaming(null);
            window.NameBox.Text = "문서 백업";
            window.CommitNaming();
            bool made = window.SelectedProfile is { Name: "문서 백업" } && viewModel.BackupProfiles.Count == 1;

            window.SourceBox.Text = source;
            window.TargetBox.Text = target;
            window.CommitFields();
            bool kept = viewModel.BackupProfiles[0] is var p && p.Source == source && p.Target == target;

            bool planned = await window.PlanAsync();
            bool asked = planned && window.CommentPanel.Visibility == System.Windows.Visibility.Visible && window.PendingPlan is not null;

            var result = await window.ConfirmAsync("UI 테스트");
            await Pump();
            bool backedUp = result is { Status: Core.Backup.BackupStatus.Completed, FilesCopied: 1 }
                            && window.HistoryList.Items.Count == 1 && window.OpenLogButton.IsEnabled
                            && File.Exists(Path.Combine(result.Plan.Destination, "docs", "plan.txt"))
                            && Core.Backup.BackupEngine.ReadRecord(result.Plan.Destination)?.Comment == "UI 테스트";

            // A second profile, then back: each shows its own folders.
            window.BeginNaming(null);
            window.NameBox.Text = "다른 것";
            window.CommitNaming();
            var other = window.SelectedProfile;
            window.SourceBox.Text = Path.Combine(root, "elsewhere");
            window.CommitFields();
            window.Select(viewModel.BackupProfiles[0]);
            bool switched = window.SourceBox.Text == source && window.TargetBox.Text == target
                            && window.HistoryList.Items.Count == 1;

            // Refused before anything is read.
            window.TargetBox.Text = Path.Combine(source, "inside");
            bool refused = !await window.PlanAsync() && window.StatusText.Text.Length > 0;
            window.TargetBox.Text = target;
            window.CommitFields();

            // A plan dropped at the comment step writes nothing.
            int before = Core.Backup.BackupEngine.History(target).Count;
            await window.PlanAsync();
            window.CancelPlan();
            bool dropped = Core.Backup.BackupEngine.History(target).Count == before && window.PendingPlan is null;

            window.BeginNaming(viewModel.BackupProfiles[0]);
            window.NameBox.Text = "문서";
            window.CommitNaming();
            bool renamed = viewModel.BackupProfiles[0].Name == "문서" && window.SelectedProfile?.Name == "문서";

            if (other is not null) window.DeleteProfile(viewModel.BackupProfiles.First(x => x.Name == "다른 것"));
            bool deleted = viewModel.BackupProfiles.Count == 1;

            Report("backup window: profile, switch, scan, comment, copy, history, refuse, rename",
                opened && emptyAtFirst && made && kept && asked && backedUp && switched && refused && dropped && renamed && deleted,
                $"opened={opened}, empty={emptyAtFirst}, made={made}, kept={kept}, asked={asked}, backed up={backedUp}, " +
                $"switched={switched}, refused={refused}, dropped={dropped}, renamed={renamed}, deleted={deleted}");
        }
        finally
        {
            window.Close();
            await Pump();
            foreach (var left in viewModel.BackupProfiles.ToList()) viewModel.RemoveBackupProfile(left);
        }
    }

    /// <summary>
    /// The service: builds, saves its cache, and follows a change on disk through its
    /// watcher, coalesced, with no rescan asked for.
    /// </summary>
    private static async Task TestFileIndexService(string root)
    {
        string scope = Path.Combine(root, "index-service");
        Directory.CreateDirectory(scope);
        File.WriteAllText(Path.Combine(scope, "pinfile-first.txt"), "x");
        string cache = Path.Combine(root, "service-index.bin");

        using var service = new Search.FileIndexService([scope], cache);
        int changes = 0, rebuilds = 0;
        service.Changed += () => Interlocked.Increment(ref changes);
        service.Rebuilt += () => Interlocked.Increment(ref rebuilds);
        service.EnsureStarted();
        await service.WaitUntilBuiltAsync(TimeSpan.FromSeconds(20));

        bool built = !service.IsBuilding && service.IsFresh && !service.IsPartial && File.Exists(cache) &&
                     rebuilds == 1 &&
                     service.Index.Search("pinfile-first", 10, false, Core.Search.IndexSortKey.Name, false).Total == 1;

        File.WriteAllText(Path.Combine(scope, "pinfile-watched.txt"), "x");
        var clock = Stopwatch.StartNew();
        bool followed = false;
        while (!followed && clock.Elapsed.TotalSeconds < 5)
        {
            await Task.Delay(100);
            followed = service.Index.Search("pinfile-watched", 10, false, Core.Search.IndexSortKey.Name, false).Total == 1;
        }

        // A second service on the same cache has the rows before it has walked anything.
        var reloaded = Core.Search.FileIndex.Load(cache);
        bool cached = reloaded?.Search("pinfile-first", 10, false, Core.Search.IndexSortKey.Name, false).Total == 1;

        // And it does not call itself partial while it walks: the cache it loaded is a
        // whole index, which is what keeps the search window quiet at every start. The
        // first Changed is that load -- it is raised before the build's own first one --
        // so reading the flag there is a question with one right answer, not a race.
        using var second = new Search.FileIndexService([scope], cache);
        bool? partialOnLoad = null;
        second.Changed += () => partialOnLoad ??= second.IsPartial;
        second.EnsureStarted();
        await second.WaitUntilBuiltAsync(TimeSpan.FromSeconds(20));
        bool quiet = partialOnLoad == false;

        Report("file index service: build, cache, watcher", built && followed && cached && quiet && changes > 0,
            $"built={built} (rebuilds={rebuilds}), followed={followed} in {clock.ElapsedMilliseconds} ms, "
            + $"cached={cached}, partial while checking a loaded cache={partialOnLoad}, changes={changes}");

        // Watcher overflow bursts are coalesced and respect the rebuild cooldown instead of
        // hammering the drives with back-to-back full walks. Exercise on `second`, which
        // just completed its build so its cooldown window is freshly active.
        var savedQuiet = Search.FileIndexService.RebuildQuiet;
        var savedCooldown = Search.FileIndexService.RebuildCooldown;
        Search.FileIndexService.RebuildQuiet = TimeSpan.FromMilliseconds(80);
        Search.FileIndexService.RebuildCooldown = TimeSpan.FromMilliseconds(500);
        int secondRebuilds = 0;
        second.Rebuilt += () => Interlocked.Increment(ref secondRebuilds);
        try
        {
            for (int i = 0; i < 5; i++) second.RequestRebuild();

            // Must not have rebuilt immediately inside the cooldown window.
            await Task.Delay(150);
            bool deferred = secondRebuilds == 0;

            bool coalesced = await WaitFor(() => secondRebuilds == 1 && !second.IsBuilding, 5000);
            await Task.Delay(250);
            bool onlyOnce = secondRebuilds == 1;

            Report("file index service coalesces watcher overflow rebuilds", deferred && coalesced && onlyOnce,
                $"deferred={deferred}, rebuilds={secondRebuilds}");
        }
        finally
        {
            Search.FileIndexService.RebuildQuiet = savedQuiet;
            Search.FileIndexService.RebuildCooldown = savedCooldown;
        }
    }

    /// <summary>
    /// The shortcut opens the search window; without Everything it walks the active
    /// folder and says so; sorting reverses; and Show in panel lands on the file, selected.
    /// </summary>
    private static async Task TestSearchWindow(MainViewModel viewModel, FilePanelViewModel panel, string root)
    {
        if (System.Windows.Application.Current?.MainWindow is not MainWindow main)
        {
            Report("search window", false, "no main window");
            return;
        }

        panel.Activate();
        await panel.NavigateAsync(root, recordHistory: false);

        // The shortcut path, as the window's key handler takes it.
        bool ran = main.RunChosenShortcut(System.Windows.Input.Key.E, System.Windows.Input.ModifierKeys.Control);
        await Pump();
        var opened = FindWindow<Views.SearchWindow>();
        bool single = main.OpenSearchWindow() == opened;
        opened?.Close();
        await Pump();
        bool closed = FindWindow<Views.SearchWindow>() is null;

        // A window with no Everything connection: the app's own index, deterministically.
        string target = Path.Combine(root, "search-deep", "a", "b", "needle-report.txt");
        string? revealed = null;
        string scope = Path.Combine(root, "search-deep");
        using var service = new Search.FileIndexService([scope], Path.Combine(root, "window-index.bin"));
        service.EnsureStarted();
        await service.WaitUntilBuiltAsync(TimeSpan.FromSeconds(20));

        var search = new Search.SearchViewModel(service, () => false, null);
        var window = new Views.SearchWindow(search, _ => { }, path => revealed = path, viewModel)
        {
            Owner = main,
            ShowActivated = false,
        };
        window.Show();
        await Pump();

        try
        {
            search.Query = "needle";
            search.RunNow();
            await search.Completion;
            await Pump();

            bool found =
                search.Engine == Search.SearchEngine.Index && search.Results.Count == 2 &&
                window.ResultList.Items.Count == 2 &&
                search.StatusText.Contains("ahnDir index", StringComparison.Ordinal);

            // A search that came back at once leaves the next keystroke a short wait. Over
            // this tree it cannot be anything but quick, so the long wait here would mean
            // the pacing never shortens -- which is all the user would feel of it.
            bool brisk = search.WaitBeforeSearching <= TimeSpan.FromMilliseconds(30);

            var firstBefore = search.Results[0].Name;
            search.SortBy(Search.SearchSortKey.Name);
            await search.Completion;
            bool reversed = search.SortDescending && search.Results[^1].Name == firstBefore;

            Core.Model.FsEntry? entry = null;
            foreach (var row in search.Results)
            {
                if (row.Name == "needle-report.txt") entry = row;
            }

            if (entry is not null) window.Reveal(entry);
            bool handedOver = string.Equals(revealed, target, StringComparison.OrdinalIgnoreCase);

            // What the main window does with it: the folder, with the file selected.
            await panel.RevealAsync(target);
            bool shown =
                string.Equals(panel.CurrentPath, Path.GetDirectoryName(target), StringComparison.OrdinalIgnoreCase) &&
                string.Equals(panel.SelectedEntry?.FullPath, target, StringComparison.OrdinalIgnoreCase);

            await TestSavedSearches(viewModel, main, window, search);
            await TestSearchResultActions(main, root);

            Report("search window: shortcut, own index, sort, show in panel",
                ran && opened is not null && single && closed && found && reversed && handedOver && shown && brisk,
                $"shortcut={ran}, opened={opened is not null}, single={single}, closed={closed}, found={found} " +
                $"({search.Results.Count}, {search.Engine}), reversed={reversed}, reveal={handedOver}, " +
                $"panel shows it={shown}, next wait={search.WaitBeforeSearching.TotalMilliseconds:0} ms");
        }
        finally
        {
            window.Close();
            await Pump();
            await panel.NavigateAsync(root, recordHistory: false);
        }
    }

    /// <summary>
    /// Rows picked in the search window act like files in a panel: several at once, from
    /// several folders, onto the clipboard (copy and cut), and deleted in one shell
    /// operation, after which the gone rows -- and the rows under a gone folder -- leave the
    /// list without a new search, and the selection takes the first one's place.
    /// </summary>
    private static async Task TestSearchResultActions(MainWindow main, string root)
    {
        string scope = Path.Combine(root, "search-actions");
        string one = Path.Combine(scope, "a", "zap-one.txt");
        string two = Path.Combine(scope, "b", "zap-two.txt");
        string keep = Path.Combine(scope, "b", "zap-keep.txt");
        string folder = Path.Combine(scope, "c", "zap-folder");
        string inner = Path.Combine(folder, "inner-zap.txt");
        foreach (string file in new[] { one, two, keep, inner })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "x");
        }

        using var service = new Search.FileIndexService([scope], Path.Combine(root, "actions-index.bin"));
        service.EnsureStarted();
        await service.WaitUntilBuiltAsync(TimeSpan.FromSeconds(20));

        var search = new Search.SearchViewModel(service, () => false, null);
        var window = new Views.SearchWindow(search, _ => { }, _ => { }) { Owner = main, ShowActivated = false };
        window.Show();
        await Pump();

        void Select(params string[] paths)
        {
            window.ResultList.SelectedItems.Clear();
            foreach (var row in search.Results)
            {
                if (paths.Contains(row.FullPath, StringComparer.OrdinalIgnoreCase))
                    window.ResultList.SelectedItems.Add(row);
            }
        }

        try
        {
            search.Query = "zap";
            search.RunNow();
            await search.Completion;
            await Pump();
            int before = search.Results.Count;

            // Copy, then cut: the drop list carries every row's full path, from both folders.
            Select(one, two);
            window.PutOnClipboard(move: false);
            bool copied = Operations.FileClipboard.TryGetFiles(out var copiedPaths, out bool copyMoves) &&
                          !copyMoves && copiedPaths.Order().SequenceEqual(new[] { one, two }.Order(), StringComparer.OrdinalIgnoreCase);
            window.PutOnClipboard(move: true);
            bool cut = Operations.FileClipboard.TryGetFiles(out var cutPaths, out bool cutMoves) &&
                       cutMoves && cutPaths.Count == 2;
            Operations.FileClipboard.Clear();
            Report("search results: copy and cut to the clipboard", before == 5 && copied && cut,
                $"rows={before}, copied={copied}, cut={cut}");

            // Delete across folders, a folder among them. Permanent and silent: a test must
            // neither fill the Recycle Bin nor wait on a dialog nobody can answer.
            Select(one, two, folder);
            var result = await window.DeleteSelectionAsync(permanent: true, silent: true);
            await Pump();

            bool onDisk = !File.Exists(one) && !File.Exists(two) && !Directory.Exists(folder) && File.Exists(keep);
            var left = search.Results.Select(row => row.Name).ToList();
            bool listed = left is ["zap-keep.txt"];
            bool selected = window.ResultList.SelectedItems.Count == 1 &&
                            (window.ResultList.SelectedItem as Core.Model.FsEntry)?.FullPath == keep;
            Report("search results: delete across folders", result is { Succeeded: true } && onDisk && listed && selected,
                $"result={result?.Succeeded}, onDisk={onDisk}, left=[{string.Join(", ", left)}], selected={selected}");
        }
        finally
        {
            window.Close();
            await Pump();
        }
    }

    /// <summary>
    /// Saved searches and pins together: naming on save, the sidebar list, pinning to
    /// search within results, saving a pinned search, running and renaming one, and the
    /// main window opening search on a plain query.
    /// </summary>
    private static async Task TestSavedSearches(
        MainViewModel viewModel, MainWindow main, Views.SearchWindow window, Search.SearchViewModel search)
    {
        foreach (var old in viewModel.SearchFavorites.ToList()) viewModel.RemoveFavorite(old);
        async Task Settle() { await search.Completion; await Pump(); }

        // Saving asks for a name, proposing the search itself.
        search.Load([], "needle");
        await Settle();
        bool offAtFirst = window.SaveSearchButton.IsEnabled && (string)window.SaveSearchButton.Content == "";
        window.ToggleSaved();
        bool asked = window.IsNaming && window.NameBox.Text == "needle";
        window.NameBox.Text = "바늘 찾기";
        window.CommitNaming();
        var first = viewModel.SearchFavorites.FirstOrDefault();
        bool named = viewModel.SearchFavorites.Count == 1 && first is { Name: "바늘 찾기", Query: "needle", Pinned.Count: 0 }
                     && !window.IsNaming && (string)window.SaveSearchButton.Content == ""
                     && window.FavoriteList.Items.Count == 1;

        // Pinning: the box empties and the next query searches within the pinned results.
        window.PinQuery();
        await Settle();
        bool pinned = search.Pinned is ["needle"] && search.Query.Length == 0 && search.Results.Count == 2
                      && window.PinnedList.Items.Count == 1;
        search.Query = "report";
        search.RunNow();
        await Settle();
        bool within = search.Results.Count == 1 && search.Results[0].Name == "needle-report.txt";
        search.Query = "haystack";
        search.RunNow();
        await Settle();
        bool outside = search.Results.Count == 0;

        // A pinned search saves with its pins; its default name shows both parts.
        search.Query = "report";
        search.RunNow();
        await Settle();
        window.BeginNaming(null);
        bool proposed = window.NameBox.Text == "needle  ›  report";
        window.NameBox.Text = "보고서";
        window.CommitNaming();
        var second = viewModel.SearchFavorites.LastOrDefault();
        bool savedPinned = viewModel.SearchFavorites.Count == 2 && second is { Name: "보고서", Query: "report" }
                           && second.Pinned is ["needle"];

        // Running a saved search restores its pins; running the plain one clears them.
        window.RunFavorite(first!);
        await Settle();
        bool ranPlain = search.Pinned.Count == 0 && search.Query == "needle" && search.Results.Count == 2;
        window.RunFavorite(second!);
        await Settle();
        bool ranPinned = search.Pinned is ["needle"] && search.Query == "report" && search.Results.Count == 1
                         && (string)window.SaveSearchButton.Content == "";

        window.BeginNaming(second);
        bool renameShowsName = window.NameBox.Text == "보고서";
        window.NameBox.Text = "Report";
        window.CommitNaming();
        bool renamed = viewModel.SearchFavorites.Count == 2 && viewModel.SearchFavorites[1].Name == "Report";

        // Unpinning widens again; the star forgets a saved search.
        search.Unpin(0);
        await Settle();
        bool unpinned = search.Pinned.Count == 0 && search.Results.Count >= 1;
        window.RunFavorite(viewModel.SearchFavorites[0]);
        await Settle();
        window.ToggleSaved();
        bool forgotten = viewModel.SearchFavorites.Count == 1 && viewModel.SearchFavorites[0].Name == "Report";

        bool everything = Search.SearchViewModel.ForEverything(["a | b", "c"]) == "<a | b> <c>"
                          && Search.SearchViewModel.ForEverything(["a"]) == "a";

        // The main window's way in is a plain query, with no pins carried over.
        var opened = main.OpenSearchWindow("needle");
        await Pump();
        bool reopened = opened.ViewModel.Query == "needle" && opened.ViewModel.Pinned.Count == 0;

        foreach (var left in viewModel.SearchFavorites.ToList()) viewModel.RemoveFavorite(left);

        Report("saved searches and pins: name, sidebar, pin within, run, rename, forget",
            offAtFirst && asked && named && pinned && within && outside && proposed && savedPinned &&
            ranPlain && ranPinned && renameShowsName && renamed && unpinned && forgotten && everything && reopened,
            $"off={offAtFirst}, asked={asked}, named={named}, pinned={pinned}, within={within}, outside={outside}, " +
            $"proposed={proposed}, saved pinned={savedPinned}, ran plain={ranPlain}, ran pinned={ranPinned}, " +
            $"rename shows name={renameShowsName}, renamed={renamed}, unpinned={unpinned}, forgotten={forgotten}, " +
            $"everything={everything}, reopened={reopened}");
    }

    /// <summary>
    /// The real Everything, when it is running: a file made just now is found by name.
    /// Skipped -- not failed -- without it, since it is a program the user installs.
    /// </summary>
    private static async Task TestEverythingLive(string root)
    {
        if (!EverythingIpc.IsRunning)
        {
            Log("SKIP  everything live query           Everything is not running");
            return;
        }

        string name = "ahndir-everything-" + Guid.NewGuid().ToString("N")[..12] + ".txt";
        string file = Path.Combine(root, name);
        File.WriteAllText(file, "x");

        using var connection = new Search.EverythingConnection();
        var clock = Stopwatch.StartNew();
        EverythingResult? answer = null;
        bool found = false;
        bool answered = false;

        // Everything picks the new file up from the USN journal, usually within a second.
        while (!found && clock.Elapsed.TotalSeconds < 8)
        {
            answer = await connection.QueryAsync(name, 10, EverythingSort.NameAscending, default);
            answered |= answer is not null;
            if (answer is not null)
            {
                foreach (var item in answer.Items)
                {
                    found |= string.Equals(Path.Combine(item.Directory, item.Name), file, StringComparison.OrdinalIgnoreCase);
                }
            }

            if (!found) await Task.Delay(250);
        }

        Report("everything live query finds a new file", answered && found,
            $"answered={answered}, found={found}, rows={answer?.Items.Count ?? -1}, {clock.ElapsedMilliseconds} ms");
    }

    private static T? FindWindow<T>() where T : System.Windows.Window
    {
        foreach (System.Windows.Window w in System.Windows.Application.Current.Windows)
        {
            if (w is T match && match.IsLoaded) return match;
        }

        return null;
    }

    /// <summary>
    /// The settings page records a new key for a chosen shortcut, refuses one that is
    /// taken, and clears it.
    /// </summary>
    private static async Task TestRecordingChosenShortcut(MainViewModel viewModel, Views.SettingsWindow window)
    {
        var copy = Settings.ChosenShortcut.CopyToOtherPanel;
        var alt = System.Windows.Input.ModifierKeys.Alt;
        var ctrl = System.Windows.Input.ModifierKeys.Control;
        var shift = System.Windows.Input.ModifierKeys.Shift;
        string original = viewModel.CopyToOtherShortcut;

        try
        {
            bool rows = window.ChosenRows.Count == Enum.GetValues<Settings.ChosenShortcut>().Length
                        && window.ChosenRows[copy].KeyText.Text == original;

            window.ToggleRecording(copy);
            await Pump();
            bool listening = window.ChosenRows[copy].KeyText.Text == Settings.Loc.Text("S_Settings_ShortcutRecord");

            // Ctrl+T is New tab and Ctrl+Shift+T the terminal: both refused, still listening.
            bool refusedFixed = !window.TryRecord(System.Windows.Input.Key.T, ctrl);
            bool refusedChosen = !window.TryRecord(System.Windows.Input.Key.T, ctrl | shift);
            bool warned = window.ShortcutWarning.Visibility == System.Windows.Visibility.Visible;
            bool unchanged = viewModel.CopyToOtherShortcut == original;

            bool taken = window.TryRecord(System.Windows.Input.Key.K, alt | shift);
            await Pump();
            bool stored = viewModel.CopyToOtherShortcut == "Alt+Shift+K"
                          && window.ChosenRows[copy].KeyText.Text == "Alt+Shift+K"
                          && window.ShortcutWarning.Visibility != System.Windows.Visibility.Visible;

            window.ChosenRows[copy].ClearButton.RaiseEvent(
                new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            await Pump();
            bool cleared = viewModel.CopyToOtherShortcut.Length == 0
                           && window.ChosenRows[copy].KeyText.Text == Settings.Loc.Text("S_Settings_ShortcutNone");

            Report("the settings page records, refuses and clears a chosen shortcut",
                rows && listening && refusedFixed && refusedChosen && warned && unchanged && taken && stored && cleared,
                $"rows={rows}, listening={listening}, refused={refusedFixed}/{refusedChosen}, warned={warned}, " +
                $"unchanged={unchanged}, stored={stored}, cleared={cleared}");
        }
        finally
        {
            viewModel.CopyToOtherShortcut = original;
        }
    }

    /// <summary>
    /// Alt+C and Alt+M reach the active panel's copy and move to the other panel through
    /// the main window's key handler, and a cleared shortcut does nothing.
    /// </summary>
    private static async Task TestChosenTransferKeys(
        MainViewModel viewModel, FilePanelViewModel panel, FilePanelViewModel other, string root, string inbox)
    {
        if (System.Windows.Application.Current?.MainWindow is not MainWindow window)
        {
            Report("Alt+C copies and Alt+M moves to the other panel", false, "no main window");
            return;
        }

        // The other panel is the one active before this one, so activate it first.
        other.Activate();
        panel.Activate();
        bool active = ReferenceEquals(viewModel.ActivePanel, panel);

        var alt = System.Windows.Input.ModifierKeys.Alt;
        string copyFile = Path.Combine(root, "alt-c.txt");
        string moveFile = Path.Combine(root, "alt-m.txt");
        File.WriteAllText(copyFile, "c");
        File.WriteAllText(moveFile, "m");
        await panel.RefreshAsync();

        SelectOnly(panel, copyFile);
        bool copyRan = window.RunChosenShortcut(System.Windows.Input.Key.C, alt);
        await Settle(panel);
        bool copied = File.Exists(Path.Combine(inbox, "alt-c.txt")) && File.Exists(copyFile);

        SelectOnly(panel, moveFile);
        bool moveRan = window.RunChosenShortcut(System.Windows.Input.Key.M, alt);
        await Settle(panel);
        bool moved = File.Exists(Path.Combine(inbox, "alt-m.txt")) && !File.Exists(moveFile);

        // Cleared, the key is no longer the window's to take.
        string original = viewModel.CopyToOtherShortcut;
        viewModel.CopyToOtherShortcut = string.Empty;
        bool ignoredWhenCleared = !window.RunChosenShortcut(System.Windows.Input.Key.C, alt);
        viewModel.CopyToOtherShortcut = original;

        Report("Alt+C copies and Alt+M moves to the other panel",
            active && copyRan && copied && moveRan && moved && ignoredWhenCleared,
            $"active={active}, copy ran={copyRan} landed={copied}, move ran={moveRan} landed={moved}, cleared ignored={ignoredWhenCleared}");
    }

    /// <summary>
    /// Choosing Korean has to change the words everywhere at once, with nothing reopened.
    /// </summary>
    /// <remarks>
    /// Three mechanisms carry the text and each can fail on its own, so each is checked
    /// where it shows: a DynamicResource label in XAML (the page headers), a string this
    /// window builds in code (the footer), and a string a panel composes for itself (the
    /// status line). A header that follows while the status line does not is a view model
    /// that never heard about the change.
    /// </remarks>
    private static async Task TestLanguageSwitch(MainViewModel viewModel, Views.SettingsWindow window)
    {
        var started = viewModel.Language;

        window.Categories.SelectedIndex = 0;
        await Pump();

        string headerBefore = PageHeader(window, 0);
        string statusBefore = viewModel.ActivePanel.StatusText;

        window.LanguageKoreanRadio.IsChecked = true;
        await Pump();

        string header = PageHeader(window, 0);
        string footer = window.StorePath.Text;
        string status = viewModel.ActivePanel.StatusText;

        bool switched = viewModel.Language == Settings.AppLanguage.Korean;
        bool headerFollowed = HasHangul(header) && header != headerBefore;
        bool footerFollowed = HasHangul(footer);
        bool statusFollowed = HasHangul(status) && status != statusBefore;

        // The colour entries are generated once, from a list that lives as long as the
        // app, so they carry their own notification. Without it the tab menu would keep
        // the words it was built with for the rest of the run.
        bool colourFollowed = HasHangul(PanelSlotViewModel.TabColors[1].Name);

        Report("choosing Korean changes the words the app says itself",
            switched && headerFollowed && footerFollowed && statusFollowed && colourFollowed,
            $"page header={headerFollowed}, footer={footerFollowed}, panel status={statusFollowed}, tab colours={colourFollowed}");

        // A grouped panel is re-sorted on the way through, because the header labels are
        // what gather the rows: the group a file is in is its label.
        var panel = viewModel.ActivePanel;
        panel.GroupByCommand.Execute(Core.Sorting.GroupKey.DateModified);
        await Pump();
        string groupedKorean = FirstGroupOf(panel);

        window.LanguageEnglishRadio.IsChecked = true;
        await Pump();
        string groupedEnglish = FirstGroupOf(panel);
        panel.GroupByCommand.Execute(Core.Sorting.GroupKey.None);
        await Pump();

        Report("group headers follow the language too",
            HasHangul(groupedKorean) && !HasHangul(groupedEnglish) && groupedEnglish.Length > 0,
            $"Korean '{groupedKorean}' -> English '{groupedEnglish}'");

        Report("switching back restores English",
            viewModel.Language == Settings.AppLanguage.English && !HasHangul(PageHeader(window, 0)),
            PageHeader(window, 0));

        viewModel.Language = started;
        await Pump();
    }

    private static string PageHeader(Views.SettingsWindow window, int index) =>
        window.Categories.Items[index] is System.Windows.Controls.TabItem { Header: string header } ? header : "-";

    /// <summary>The label of the first group header in a panel, or empty when it has none.</summary>
    private static string FirstGroupOf(FilePanelViewModel panel)
    {
        var view = FindPanelView(panel);
        var list = view is null ? null : FindVisual<System.Windows.Controls.ListView>(view);
        return list is null ? string.Empty : FirstGroup(list);
    }

    private static bool AllTabsShowThumbnails(MainViewModel viewModel, bool expected) =>
        AllTabs(viewModel, tab => tab.ShowThumbnails == expected);

    /// <summary>Whether every tab of every slot holds, background tabs included.</summary>
    private static bool AllTabs(MainViewModel viewModel, Func<FilePanelViewModel, bool> predicate)
    {
        foreach (var slot in viewModel.Slots)
        {
            foreach (var tab in slot.Tabs)
            {
                if (!predicate(tab)) return false;
            }
        }

        return true;
    }

    /// <summary>
    /// What a fresh install does, and what the preview setting actually changes.
    /// </summary>
    private static void TestViewDefaults()
    {
        var fresh = new Settings.AppSettings();
        Report("a fresh settings file has previews off",
            !fresh.ShowThumbnails && !fresh.ShowHiddenItems && fresh.SidebarVisible,
            $"thumbnails={fresh.ShowThumbnails}, hidden={fresh.ShowHiddenItems}, sidebar={fresh.SidebarVisible}");

        var image = new Core.Model.FsEntry("photo.png", @"C:\x", false, 1024,
            DateTime.UtcNow, DateTime.UtcNow, FileAttributes.Normal);
        var off = Imaging.ShellImagePolicy.GetMode(image, false);
        var on = Imaging.ShellImagePolicy.GetMode(image, true);

        // This is the cost the setting is about: off, the whole folder shares one cached
        // image per extension; on, every image file is a shell call of its own.
        Report("off, an image row falls back to its type icon",
            off == Imaging.ImageMode.GenericIcon && on == Imaging.ImageMode.Thumbnail,
            $"off={off}, on={on}");

        var loaded = new Settings.AppSettings { ShowThumbnails = true };
        var saved = new MainViewModel(isDarkMode: false, loaded);
        bool applied = saved.Slots[0].SelectedTab.ShowThumbnails;
        foreach (var slot in saved.Slots) slot.DisposeTabs();

        Report("a panel starts with the saved answer", applied, $"new tab shows previews={applied}");
    }

    /// <summary>
    /// Profiles in a scratch data folder: a new one starts as a copy of the current settings;
    /// settings and history follow the running profile while the drive index stays shared;
    /// rename; one claim per profile; removal; an unknown profile falls back to the default;
    /// and the window's menu, "save as new" and title.
    /// </summary>
    private static async Task TestProfiles(string root)
    {
        string? previousDir = Environment.GetEnvironmentVariable("EXPLORER_DATA_DIR");
        string data = Path.Combine(root, "profiles-data");
        Directory.CreateDirectory(data);
        Environment.SetEnvironmentVariable("EXPLORER_DATA_DIR", data);
        var main = System.Windows.Application.Current?.MainWindow as MainWindow;

        try
        {
            File.WriteAllText(Path.Combine(data, "settings.json"),
                "{ \"Bookmarks\": [ { \"Label\": \"work\", \"Path\": \"C:\\\\\" } ] }");

            bool onlyDefault = Settings.ProfileStore.List("Default") is [{ Id: "default", Name: "Default" }];

            var work = Settings.ProfileStore.Create("업무", Settings.ProfileStore.DefaultId);
            string folder = Settings.ProfileStore.DirectoryOf(work.Id);
            bool copied = File.Exists(Path.Combine(folder, "settings.json"))
                          && File.ReadAllText(Path.Combine(folder, "settings.json")).Contains("\"work\"")
                          && Settings.ProfileStore.List().Count == 2
                          && Settings.ProfileStore.Find(work.Id)?.Name == "업무";

            // Running it: settings and history are the profile's, the index the machine's.
            Settings.ProfileStore.Use(work.Id);
            bool follows = Settings.ProfileStore.Current == work.Id
                           && string.Equals(Settings.SettingsStore.DataDirectory, folder, StringComparison.OrdinalIgnoreCase)
                           && Settings.SettingsStore.Load().Bookmarks.Count == 1
                           && Operations.OperationHistory.FilePath.StartsWith(folder, StringComparison.OrdinalIgnoreCase)
                           && string.Equals(Path.GetDirectoryName(Search.FileIndexService.DefaultCacheFile), data, StringComparison.OrdinalIgnoreCase);

            // The window: its title and menu, then "save as new" without opening it.
            bool window = true;
            string menuShape = "-";
            if (main is not null)
            {
                main.SyncProfile();
                bool titled = main.Title == "ahnDir - 업무" && main.ProfileNameText.Text == "업무";
                var menu = main.BuildProfileMenu();
                var items = menu.Items.OfType<System.Windows.Controls.MenuItem>().ToList();
                menuShape = string.Join(",", items.Select(i => i.Tag as string ?? "?"));
                bool ticked = items.FirstOrDefault(i => (i.Tag as string) == work.Id)?.IsChecked == true
                              && items.FirstOrDefault(i => (i.Tag as string) == "default")?.IsChecked == false;
                bool shape = menuShape == $"default,{work.Id},save-as,rename,delete";

                var branched = main.SaveAsNewProfile("갈래", open: false);
                bool saved = branched is not null
                             && File.Exists(Path.Combine(Settings.ProfileStore.DirectoryOf(branched.Id), "settings.json"))
                             && Settings.ProfileStore.List().Count == 3;
                window = titled && ticked && shape && saved;
                if (branched is not null) Settings.ProfileStore.Remove(branched.Id);
            }

            Settings.ProfileStore.Rename(work.Id, "Work");
            Settings.ProfileStore.Rename(Settings.ProfileStore.DefaultId, "집");
            bool renamed = Settings.ProfileStore.List("Default").Select(x => x.Name).SequenceEqual(new[] { "집", "Work" });

            // One window per profile.
            var first = Settings.ProfileStore.Claim(work.Id);
            var second = Settings.ProfileStore.Claim(work.Id);
            bool single = first is not null && second is null;
            first?.Dispose();
            using (var again = Settings.ProfileStore.Claim(work.Id)) single &= again is not null;

            bool parsed = Settings.ProfileStore.ParseArgument(["a", "--profile", "p123"]) == "p123"
                          && Settings.ProfileStore.ParseArgument(["--theme", "light"]) is null;

            Settings.ProfileStore.Use(null);
            bool removed = !Settings.ProfileStore.Remove(Settings.ProfileStore.DefaultId)
                           && Settings.ProfileStore.Remove(work.Id)
                           && Settings.ProfileStore.List().Count == 1;
            Settings.ProfileStore.Use(work.Id);
            bool fallback = Settings.ProfileStore.Current == Settings.ProfileStore.DefaultId;

            Report("profiles: branch off, own folder, shared index, rename, one window each, menu",
                onlyDefault && copied && follows && window && renamed && single && parsed && removed && fallback,
                $"default={onlyDefault}, copied={copied}, follows={follows}, window={window} ({menuShape}), renamed={renamed}, " +
                $"single={single}, parsed={parsed}, removed={removed}, fallback={fallback}");
        }
        finally
        {
            Settings.ProfileStore.Use(null);
            Environment.SetEnvironmentVariable("EXPLORER_DATA_DIR", previousDir);
            main?.SyncProfile();
            await Pump();
        }
    }

    /// <summary>
    /// The sort a panel was left with comes back after a restart.
    /// </summary>
    /// <remarks>
    /// Both halves, because each fails on its own: the session has to write the sort of
    /// every tab, and a panel has to be put back on it before it navigates, so the folder
    /// is scanned and sorted once rather than listed by name and re-sorted on arrival.
    /// The second half is checked by the order of the rows, not by the spec, since that
    /// is the part the user actually sees.
    /// </remarks>
    private static async Task TestSortSurvivesRestart(MainViewModel viewModel, string root)
    {
        string dir = Path.Combine(root, "sorted");
        Directory.CreateDirectory(dir);

        // Sizes that disagree with the name order, so sorting by size is a real reshuffle.
        for (int i = 0; i < 8; i++)
            File.WriteAllText(Path.Combine(dir, $"f-{i}.txt"), new string('x', (i * 100) + 1));

        var slot = viewModel.Slots[0];
        var panel = slot.SelectedTab;
        await panel.NavigateAsync(dir, recordHistory: false);
        await WaitFor(() => panel.Entries.Count >= 8, 5000);

        // A different key from the default, which for Size starts descending.
        panel.SortByCommand.Execute(Core.Sorting.SortKey.Size);
        await Pump();
        var chosen = panel.Sort;

        // What closing the window would write down.
        string? previousDir = Environment.GetEnvironmentVariable("EXPLORER_DATA_DIR");
        bool previousReadOnly = Settings.SettingsStore.ReadOnly;
        Settings.AppSettings saved;
        try
        {
            Environment.SetEnvironmentVariable("EXPLORER_DATA_DIR", Path.Combine(root, "sort-session"));
            Settings.SettingsStore.ReadOnly = false;
            viewModel.SaveSession();
            saved = Settings.SettingsStore.Load();
        }
        finally
        {
            Environment.SetEnvironmentVariable("EXPLORER_DATA_DIR", previousDir);
            Settings.SettingsStore.ReadOnly = previousReadOnly;
        }

        int index = slot.Tabs.IndexOf(panel);
        var stored = saved.Session.Count > 0 && index >= 0 && index < saved.Session[0].TabStates.Count
            ? saved.Session[0].TabStates[index]
            : null;

        Report("the session writes down each tab's sort",
            stored is not null && stored.Sort == chosen.Key
            && stored.SortDescending == (chosen.Direction == Core.Sorting.SortDirection.Descending),
            stored is null
                ? "no tab state for the panel"
                : $"{stored.Sort}, descending={stored.SortDescending}");

        // The other half, the way startup does it: put the sort back, then navigate.
        var other = viewModel.Slots[1].SelectedTab;
        var before = other.Sort;
        other.Group = Core.Sorting.GroupKey.Type;
        other.RestoreSort(Core.Sorting.SortKey.Size, descending: true);

        bool groupKept = other.Sort.Group == Core.Sorting.GroupKey.Type;

        await other.NavigateAsync(dir, recordHistory: false);
        await WaitFor(() => other.Entries.Count >= 8, 5000);

        string first = other.Entries.Count > 0 ? other.Entries[0].Name : "-";

        Report("a restored sort is in force on the first listing",
            first == "f-7.txt" && other.Sort.Key == Core.Sorting.SortKey.Size && !other.SortAscending,
            $"biggest file first = {first}, sort {other.Sort.Key} ascending={other.SortAscending}");

        // Restoring a sort must not disturb the grouping, which belongs to the folder.
        // Reported as it was right after the call: the navigation above has since put the
        // folder's own grouping back, which is a different thing and would read as a
        // contradiction here.
        Report("restoring a sort leaves the grouping alone", groupKept,
            $"group right after RestoreSort = {(groupKept ? Core.Sorting.GroupKey.Type : other.Sort.Group)}");

        other.Group = Core.Sorting.GroupKey.None;
        other.RestoreSort(before.Key, before.Direction == Core.Sorting.SortDirection.Descending);
        await Pump();
    }

    private static void TestSettingsRoundTrip(string root)
    {
        string? previousDir = Environment.GetEnvironmentVariable("EXPLORER_DATA_DIR");
        bool previousReadOnly = Settings.SettingsStore.ReadOnly;
        try
        {
            Environment.SetEnvironmentVariable("EXPLORER_DATA_DIR", Path.Combine(root, "settings"));
            Settings.SettingsStore.ReadOnly = false;

            var written = new Settings.AppSettings
            {
                Layout = Settings.PanelLayout.Columns3,
                KeyScheme = Settings.KeyScheme.Commander,
                Language = Settings.AppLanguage.Korean,
                FolderViews =
                {
                    new Settings.FolderView { Path = root, Group = Core.Sorting.GroupKey.Size },
                },
                Bookmarks = { new Settings.BookmarkData { Label = "x", Path = root } },
                BackupProfiles = { new Settings.BackupProfileData { Name = "문서", Source = @"C:\a", Target = @"D:\b" } },
                SearchFavorites =
                {
                    new Settings.SearchFavoriteData { Name = "보고서", Query = "report", Pinned = { "needle" } },
                },
                Session =
                {
                    new Settings.SlotState
                    {
                        Tabs = { root, root },
                        Selected = 1,
                        Zoom = 150,
                        TabStates =
                        {
                            new Settings.TabState
                            {
                                Pinned = true,
                                Color = "#3C93E0",
                                Sort = Core.Sorting.SortKey.Size,
                                SortDescending = true,
                            },
                            new Settings.TabState(),
                        },
                    },
                },
            };
            Settings.SettingsStore.Save(written);
            var read = Settings.SettingsStore.Load();

            bool ok = read.Layout == written.Layout && read.KeyScheme == written.KeyScheme &&
                      read.Language == Settings.AppLanguage.Korean &&
                      read.Session[0].Zoom == 150 &&
                      read.Bookmarks.Count == 1 && read.Session.Count == 1 &&
                      read.Session[0].Tabs.Count == 2 && read.Session[0].Selected == 1 &&
                      read.SearchFavorites is [{ Name: "보고서", Query: "report", Pinned: ["needle"] }] &&
                      read.SavedSearches is null &&
                      read.BackupProfiles is [{ Name: "문서", Source: @"C:\a", Target: @"D:\b" }];
            Report("settings save and load", ok, Settings.SettingsStore.FilePath);

            // A settings.json from before saved searches had names: it must still load, tabs
            // and all, and each old query becomes a saved search named after itself.
            File.WriteAllText(Settings.SettingsStore.FilePath,
                "{ \"Layout\": \"Columns3\", \"SavedSearches\": [ \"old query\", \"ext:pdf\" ] }");
            var legacy = Settings.SettingsStore.Load();
            var migrated = new MainViewModel(isDarkMode: false, legacy);
            bool migratedOk =
                legacy.Layout == Settings.PanelLayout.Columns3 &&
                migrated.SearchFavorites is [{ Name: "old query", Query: "old query" }, { Name: "ext:pdf", Query: "ext:pdf" }] &&
                legacy.SavedSearches is null && legacy.SearchFavorites.Count == 2;
            foreach (var slot in migrated.Slots) slot.DisposeTabs();
            Report("saved searches from before names carry over", migratedOk,
                string.Join(", ", migrated.SearchFavorites.Select(f => f.Name)));

            bool folders = read.FolderViews.Count == 1
                           && string.Equals(read.FolderViews[0].Path, root, StringComparison.OrdinalIgnoreCase)
                           && read.FolderViews[0].Group == Core.Sorting.GroupKey.Size;
            Report("a folder's grouping survives a save", folders,
                read.FolderViews.Count == 1
                    ? $"{read.FolderViews[0].Path} -> {read.FolderViews[0].Group}"
                    : $"{read.FolderViews.Count} folders");

            var marks = read.Session[0].TabStates;
            bool tabMarks = marks.Count == 2 && marks[0] is { Pinned: true, Color: "#3C93E0" }
                            && marks[1] is { Pinned: false, Color: null };
            Report("tab pin and colour survive a save", tabMarks,
                marks.Count == 2 ? $"first pinned={marks[0].Pinned} colour={marks[0].Color}" : $"states={marks.Count}");

            // A tab written before the sort was stored has to come back on the app's own
            // default rather than on whatever zero happens to mean.
            bool sortSaved = marks.Count == 2
                             && marks[0] is { Sort: Core.Sorting.SortKey.Size, SortDescending: true }
                             && marks[1] is { Sort: Core.Sorting.SortKey.Name, SortDescending: false };
            Report("a tab's sort survives a save", sortSaved,
                marks.Count == 2 ? $"{marks[0].Sort} desc={marks[0].SortDescending}, default {marks[1].Sort}" : "no states");

            // A hand-written file, as a user (or an older version) would leave it.
            File.WriteAllText(Settings.SettingsStore.FilePath, """
                {
                  "Layout": "Grid4",
                  "KeyScheme": "Windows",
                  "Bookmarks": [ { "Label": "x", "Path": "C:\\Windows" } ],
                  "Session": [ { "Tabs": [ "C:\\Windows" ], "Selected": 0 } ]
                }
                """);
            var hand = Settings.SettingsStore.Load();
            bool handOk = hand.Layout == Settings.PanelLayout.Grid4 && hand.Bookmarks.Count == 1;
            Report("hand-written settings load", handOk, Settings.SettingsStore.LastLoadError ?? "loaded");

            // That file predates TabStates and the panel zoom, which is the shape every
            // settings.json written before them has. It must still load, with the marks
            // simply absent and the panel at its normal size rather than at nothing.
            bool oldFileOk = hand.Session.Count == 1 && hand.Session[0].Tabs.Count == 1
                             && hand.Session[0].TabStates.Count == 0
                             && hand.Session[0].Zoom == 100;
            Report("settings without tab marks still load", oldFileOk,
                hand.Session.Count == 1
                    ? $"tabs={hand.Session[0].Tabs.Count}, marks={hand.Session[0].TabStates.Count}, zoom={hand.Session[0].Zoom}"
                    : "no session");
        }
        finally
        {
            Environment.SetEnvironmentVariable("EXPLORER_DATA_DIR", previousDir);
            Settings.SettingsStore.ReadOnly = previousReadOnly;
        }
    }

    private static Core.Model.FsEntry? FindRow(FilePanelViewModel panel, string name)
    {
        foreach (var entry in panel.Entries)
        {
            if (string.Equals(entry.Name, name, StringComparison.OrdinalIgnoreCase)) return entry;
        }

        return null;
    }

    private static bool HasRow(FilePanelViewModel panel, string name) => FindRow(panel, name) is not null;

    /// <summary>Yields to the dispatcher until the condition holds or the timeout passes.</summary>
    private static async Task<bool> WaitFor(Func<bool> condition, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (condition()) return true;
            await Task.Delay(25);
        }

        return condition();
    }

    private static bool ContainsAll(IReadOnlyList<string> verbs, params string[] required)
    {
        foreach (string verb in required)
        {
            if (!verbs.Contains(verb)) return false;
        }

        return true;
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>
    /// Points the panel selection at exactly one path, standing in for a click in the list.
    /// </summary>
    private static void SelectOnly(FilePanelViewModel panel, string fullPath)
    {
        foreach (var entry in panel.Entries)
        {
            if (!string.Equals(entry.FullPath, fullPath, StringComparison.OrdinalIgnoreCase)) continue;

            panel.SelectedEntry = entry;

            // The real provider is the ListView; here we substitute the single row so the
            // commands see the same shape of selection they would in the UI.
            panel.Context.Selection = () => new List<Core.Model.FsEntry> { entry };
            return;
        }

        Report("select " + Path.GetFileName(fullPath), false, "row not present in the listing");
    }

    /// <summary>
    /// Waits for a fire-and-forget command to finish its shell operation and refresh.
    /// </summary>
    /// <remarks>
    /// The commands are deliberately void-returning, so there is no task to await. Polling
    /// IsOperationRunning with a dispatcher yield is how a test observes completion without
    /// adding test-only plumbing to the view model.
    /// </remarks>
    private static async Task Settle(FilePanelViewModel panel)
    {
        var deadline = Stopwatch.StartNew();

        // Give the operation a moment to start before watching for it to end.
        await Task.Delay(120);

        while (panel.IsOperationRunning && deadline.Elapsed.TotalSeconds < 20)
            await Task.Delay(50);

        await Task.Delay(150);
    }

    private static void Report(string name, bool passed, string detail)
    {
        if (passed) _passed++;
        else _failed++;

        Log($"{(passed ? "PASS" : "FAIL")}  {name,-38} {detail}");
    }

    /// <summary>
    /// Results go to the trace log and to their own file. The trace log is shared with
    /// binding diagnostics and is locked by any other running instance, so a self-test run
    /// next to an open window would otherwise report nothing.
    /// </summary>
    private static void TestOperationHistory()
    {
        var history = new Operations.OperationHistory();

        history.Record(new Explorer.Shell.Interop.FileOperationRequest
        {
            Kind = Explorer.Shell.Interop.FileOperationKind.Copy,
            Sources = [@"C:\src\report.txt"],
            DestinationFolder = @"D:\dst",
        }, Explorer.Shell.Interop.FileOperationResult.Ok(aborted: false));

        history.Record(new Explorer.Shell.Interop.FileOperationRequest
        {
            Kind = Explorer.Shell.Interop.FileOperationKind.Move,
            Sources = [@"C:\src\a.txt", @"C:\src\b.txt"],
            DestinationFolder = @"D:\archive",
        }, Explorer.Shell.Interop.FileOperationResult.Ok(aborted: false));

        history.Record(new Explorer.Shell.Interop.FileOperationRequest
        {
            Kind = Explorer.Shell.Interop.FileOperationKind.Delete,
            Sources = [@"C:\src\old.log"],
            PermanentDelete = true,
        }, Explorer.Shell.Interop.FileOperationResult.Ok(aborted: false));

        bool orderOk = history.Entries.Count == 3 &&
                       history.Entries[0].Kind == Explorer.Shell.Interop.FileOperationKind.Delete &&
                       history.Entries[1].Kind == Explorer.Shell.Interop.FileOperationKind.Move &&
                       history.Entries[2].Kind == Explorer.Shell.Interop.FileOperationKind.Copy;
        bool summaryOk = history.Entries[2].PathSummary.Contains(@"D:\dst") &&
                         history.Entries[1].ItemDisplay.Contains("a.txt") &&
                         history.Entries[0].DetailText.Contains(@"C:\src\old.log");
        bool filterOk = history.Entries[2].Matches("report.txt", Explorer.Shell.Interop.FileOperationKind.Copy) &&
                        !history.Entries[2].Matches("report.txt", Explorer.Shell.Interop.FileOperationKind.Move);

        var window = new Views.OperationHistoryWindow(history, null);
        window.Show();
        window.HistoryList.SelectedIndex = 0;
        bool windowOk = window.HistoryList.Items.Count == 3 &&
                        window.DetailBox.Text.Contains(@"C:\src\old.log");
        window.Close();

        history.Clear();
        bool cleared = history.Entries.Count == 0;

        Report("operation history: record, filter, window, clear",
            orderOk && summaryOk && filterOk && windowOk && cleared,
            $"order={orderOk}, summary={summaryOk}, filter={filterOk}, window={windowOk}, cleared={cleared}");
    }

    private static async Task TestSameFolderCopyAndMove(FilePanelViewModel panel, string root)
    {
        string work = Path.Combine(root, "same-folder-ops");
        string external = Path.Combine(root, "same-folder-external");
        Directory.CreateDirectory(work);
        Directory.CreateDirectory(external);

        // 1. PathUtil.IsInDirectory normalization edge cases.
        bool pathHelperOk =
            PathUtil.IsInDirectory(@"C:\Temp\a.txt", @"C:\Temp") &&
            PathUtil.IsInDirectory(@"C:\Temp\sub\", @"C:\Temp\") &&
            PathUtil.IsInDirectory(@"C:/Temp/a.txt", @"C:\Temp/") &&
            PathUtil.IsInDirectory(@"C:\a.txt", @"C:\") &&
            !PathUtil.IsInDirectory(@"C:\", @"C:\") &&
            !PathUtil.IsInDirectory(@"C:\Temp\sub\a.txt", @"C:\Temp");

        Report("PathUtil.IsInDirectory edge cases", pathHelperOk,
            pathHelperOk ? "all cases matched" : "normalization mismatch");

        // 2. Repeated same-folder file copy creates distinct localized copies without error.
        string file = Path.Combine(work, "note.txt");
        File.WriteAllText(file, "payload");

        var firstCopy = await Explorer.Shell.Interop.FileOperations.ExecuteAsync(new Explorer.Shell.Interop.FileOperationRequest
        {
            Kind = Explorer.Shell.Interop.FileOperationKind.Copy,
            Sources = [file],
            DestinationFolder = work,
            Silent = true,
        });

        string[] afterFirst = Directory.GetFiles(work);
        var secondCopy = await Explorer.Shell.Interop.FileOperations.ExecuteAsync(new Explorer.Shell.Interop.FileOperationRequest
        {
            Kind = Explorer.Shell.Interop.FileOperationKind.Copy,
            Sources = [file],
            DestinationFolder = work,
            Silent = true,
        });

        string[] afterSecond = Directory.GetFiles(work);
        bool fileCopyOk = firstCopy.Succeeded && !firstCopy.Aborted &&
                          secondCopy.Succeeded && !secondCopy.Aborted &&
                          File.Exists(file) &&
                          afterFirst.Length == 2 &&
                          afterSecond.Length == 3 &&
                          afterSecond.All(f => File.ReadAllText(f) == "payload");

        Report("same-folder file copy creates copies", fileCopyOk,
            $"r1={firstCopy.Succeeded}, r2={secondCopy.Succeeded}, files=[{string.Join(", ", afterSecond.Select(Path.GetFileName))}]");

        // 3. Same-folder directory copy duplicates subtree without error.
        string sub = Path.Combine(work, "folderA");
        Directory.CreateDirectory(sub);
        File.WriteAllText(Path.Combine(sub, "child.txt"), "nested");

        var dirCopy = await Explorer.Shell.Interop.FileOperations.ExecuteAsync(new Explorer.Shell.Interop.FileOperationRequest
        {
            Kind = Explorer.Shell.Interop.FileOperationKind.Copy,
            Sources = [sub],
            DestinationFolder = work,
            Silent = true,
        });

        string[] dirs = Directory.GetDirectories(work);
        string? dupDir = dirs.FirstOrDefault(d => !string.Equals(d, sub, StringComparison.OrdinalIgnoreCase));
        bool dirCopyOk = dirCopy.Succeeded && !dirCopy.Aborted &&
                         dirs.Length == 2 &&
                         dupDir is not null &&
                         File.Exists(Path.Combine(dupDir, "child.txt")) &&
                         File.ReadAllText(Path.Combine(dupDir, "child.txt")) == "nested";

        Report("same-folder folder copy creates copy", dirCopyOk,
            $"ok={dirCopy.Succeeded}, dirs=[{string.Join(", ", dirs.Select(Path.GetFileName))}]");

        // 4. Mixed batch (cross-folder + same-folder) succeeds for both and signals Finished.
        string extFile = Path.Combine(external, "outside.txt");
        string localFile = Path.Combine(work, "inside.txt");
        File.WriteAllText(extFile, "ext");
        File.WriteAllText(localFile, "loc");

        bool finishedSeen = false;
        int maxDone = 0;
        var mixedCopy = await Explorer.Shell.Interop.FileOperations.ExecuteAsync(new Explorer.Shell.Interop.FileOperationRequest
        {
            Kind = Explorer.Shell.Interop.FileOperationKind.Copy,
            Sources = [extFile, localFile],
            DestinationFolder = work,
            Silent = true,
            OnProgress = p =>
            {
                if (p.Finished) finishedSeen = true;
                maxDone = Math.Max(maxDone, p.ItemsDone);
            },
        });

        string[] localMatches = Directory.GetFiles(work, "inside*.txt");
        bool mixedOk = mixedCopy.Succeeded && !mixedCopy.Aborted &&
                       File.Exists(Path.Combine(work, "outside.txt")) &&
                       File.ReadAllText(Path.Combine(work, "outside.txt")) == "ext" &&
                       localMatches.Length == 2 &&
                       finishedSeen;

        Report("mixed-folder copy splits cleanly", mixedOk,
            $"ok={mixedCopy.Succeeded}, outside={File.Exists(Path.Combine(work, "outside.txt"))}, insideCount={localMatches.Length}, finished={finishedSeen}, done={maxDone}");

        // 5. Same-folder move is a no-op (Ctrl+X -> Ctrl+V and DropAsync move), while
        //    same-folder DropAsync copy (Ctrl+Drag) creates a copy through RunOperationAsync.
        string moveDir = Path.Combine(root, "same-folder-move");
        Directory.CreateDirectory(moveDir);
        string stayFile = Path.Combine(moveDir, "stay.txt");
        File.WriteAllText(stayFile, "keep");

        await panel.NavigateAsync(moveDir);
        SelectOnly(panel, stayFile);

        panel.CutCommand.Execute(null);
        panel.PasteCommand.Execute(null);
        await Settle(panel);

        var dropMoveResult = await panel.DropAsync([stayFile], moveDir, move: true);
        bool sameMoveOk = File.Exists(stayFile) &&
                          File.ReadAllText(stayFile) == "keep" &&
                          Directory.GetFiles(moveDir).Length == 1 &&
                          panel.ErrorText is null &&
                          dropMoveResult is null;

        Report("same-folder move is a clean no-op", sameMoveOk,
            $"exists={File.Exists(stayFile)}, count={Directory.GetFiles(moveDir).Length}, err={panel.ErrorText ?? "none"}, dropMoveNull={dropMoveResult is null}");

        var dropCopyResult = await panel.DropAsync([stayFile], moveDir, move: false);
        await Settle(panel);
        string[] afterDropCopy = Directory.GetFiles(moveDir);
        bool dropCopyOk = dropCopyResult is { Succeeded: true, Aborted: false } &&
                          afterDropCopy.Length == 2 &&
                          panel.ErrorText is null;

        Report("same-folder DropAsync copy creates copy", dropCopyOk,
            $"ok={dropCopyResult?.Succeeded}, files=[{string.Join(", ", afterDropCopy.Select(Path.GetFileName))}], err={panel.ErrorText ?? "none"}");
    }

    private static async Task TestScrollAndRefreshStability(MainViewModel viewModel, string root)
    {
        if (viewModel.Slots.Count < 2)
            viewModel.SetLayout(Settings.PanelLayout.Columns2);
        await Pump();

        var source = viewModel.Slots[0].SelectedTab;
        var target = viewModel.Slots[1].SelectedTab;
        source.ViewMode = Settings.PanelViewMode.Details;
        source.Group = Core.Sorting.GroupKey.None;
        target.ViewMode = Settings.PanelViewMode.Details;
        target.Group = Core.Sorting.GroupKey.None;

        string srcDir = Path.Combine(root, "scroll-stability-src");
        string dstDir = Path.Combine(root, "scroll-stability-dst");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(dstDir);

        for (int i = 0; i < 180; i++)
            File.WriteAllText(Path.Combine(srcDir, $"item-{i:D3}.txt"), "x");

        await source.NavigateAsync(srcDir, recordHistory: false);
        await target.NavigateAsync(dstDir, recordHistory: false);
        await WaitFor(() => source.Entries.Count == 180, 5000);
        await Pump();

        var view = FindPanelView(source);
        var list = view is null ? null : FindVisual<System.Windows.Controls.ListView>(view);
        var scroller = list is null ? null : FindVisual<System.Windows.Controls.ScrollViewer>(list);
        if (list is null || scroller is null)
        {
            Report("multi-file move keeps scroll and refreshes once", false, "no list or scroll viewer");
            return;
        }

        // Scroll well past the first screenful so a reset to row 0 would be unmistakable.
        scroller.ScrollToVerticalOffset(80);
        await Pump();
        double beforeOffset = scroller.VerticalOffset;

        // Select 15 rows inside the current viewport (rows 85..99) and focus the first one.
        string expectedNext = source.Entries[100].Name;
        var toMove = new List<string>(15);
        list.SelectedItems.Clear();
        for (int i = 85; i < 100; i++)
        {
            var entry = source.Entries[i];
            list.SelectedItems.Add(entry);
            toMove.Add(entry.FullPath);
        }
        source.SelectedEntry = source.Entries[85];
        view!.FocusList();
        await Pump();

        int sourceReplaces = 0;
        int targetReplaces = 0;
        double offsetAtReplace = -1;

        EventHandler onSourceReplaced = (_, _) =>
        {
            sourceReplaces++;
            // Captured synchronously right after FilePanelView.OnListingReplaced runs:
            // scroll must ALREADY be restored before WPF reaches Render (never 0).
            offsetAtReplace = scroller.VerticalOffset;
        };
        EventHandler onTargetReplaced = (_, _) => targetReplaces++;

        source.ListingReplaced += onSourceReplaced;
        target.ListingReplaced += onTargetReplaced;
        try
        {
            // Move all 15 files into the other panel in one operation, then wait well past
            // DirectoryWatcher.QuietPeriod (150 ms) to catch any redundant trailing refresh.
            var moveResult = await source.DropAsync(toMove, dstDir, move: true);
            await Pump();
            await Task.Delay(400);
            await Pump();

            double afterOffset = scroller.VerticalOffset;
            bool scrollStable = beforeOffset > 20 &&
                                Math.Abs(offsetAtReplace - beforeOffset) < 1.5 &&
                                Math.Abs(afterOffset - beforeOffset) < 1.5;
            bool singleRefresh = sourceReplaces == 1 && targetReplaces == 1;
            bool nextSelected = source.SelectedEntry?.Name == expectedNext;

            Report("multi-file move keeps scroll and refreshes once",
                moveResult is { Succeeded: true, Aborted: false } && scrollStable && singleRefresh && nextSelected,
                $"offset {beforeOffset:0.#} -> atReplace={offsetAtReplace:0.#} -> after={afterOffset:0.#}, replaces=({sourceReplaces},{targetReplaces}), sel={source.SelectedEntry?.Name ?? "-"} (expected {expectedNext})");

            // No-op in-place refresh (nothing changed on disk) must not replace the listing.
            sourceReplaces = 0;
            await source.RefreshAsync();
            await Pump();
            Report("no-op refresh skips redundant listing replacement",
                sourceReplaces == 0 && Math.Abs(scroller.VerticalOffset - afterOffset) < 1.0,
                $"replaces={sourceReplaces}, offset={scroller.VerticalOffset:0.#}");

            // Background refresh while scrolled far away from selection must not yank back.
            list.SelectedItems.Clear();
            source.SelectedEntry = source.Entries[0];
            await Pump();
            scroller.ScrollToVerticalOffset(90);
            await Pump();
            double farOffset = scroller.VerticalOffset;

            File.WriteAllText(Path.Combine(srcDir, "zzz-background.txt"), "bg");
            await source.RefreshAsync();
            await Pump();
            double afterBgOffset = scroller.VerticalOffset;

            Report("background refresh keeps scrolled viewport",
                farOffset > 20 && Math.Abs(afterBgOffset - farOffset) < 1.5 && FindRow(source, "zzz-background.txt") is not null,
                $"offset {farOffset:0.#} -> {afterBgOffset:0.#}");
        }
        finally
        {
            source.ListingReplaced -= onSourceReplaced;
            target.ListingReplaced -= onTargetReplaced;
        }
    }

    private sealed class DelayedTempDropDataObject(string tempDir, string fileName, byte[] payload) : System.Windows.IDataObject
    {
        public string TempDir => tempDir;
        public int GetDataCalls { get; private set; }

        public object? GetData(string format) => GetData(format, autoConvert: true);
        public object? GetData(Type format) => null;

        public object? GetData(string format, bool autoConvert)
        {
            if (format != System.Windows.DataFormats.FileDrop) return null;
            GetDataCalls++;
            Directory.CreateDirectory(tempDir);
            string file = Path.Combine(tempDir, fileName);
            if (!File.Exists(file)) File.WriteAllBytes(file, payload);
            return new[] { file };
        }

        public bool GetDataPresent(string format) => format == System.Windows.DataFormats.FileDrop;
        public bool GetDataPresent(Type format) => false;
        public bool GetDataPresent(string format, bool autoConvert) => format == System.Windows.DataFormats.FileDrop;
        public string[] GetFormats() => [System.Windows.DataFormats.FileDrop];
        public string[] GetFormats(bool autoConvert) => [System.Windows.DataFormats.FileDrop];
        public void SetData(object data) { }
        public void SetData(string format, object data) { }
        public void SetData(Type format, object data) { }
        public void SetData(string format, object data, bool autoConvert) { }
    }

    /// <summary>
    /// Simulates 7-Zip / WinRAR / Bandizip dragging an archive entry out: the file is
    /// extracted into a temporary folder during Drop's GetData(CF_HDROP) call, and the
    /// source immediately deletes that temp folder the moment Drop returns.
    /// </summary>
    private static async Task TestExternalTempDropLifetime(MainViewModel viewModel, string root)
    {
        var panel = viewModel.Slots[0].SelectedTab;
        string destDir = Path.Combine(root, "external-drop-dest");
        Directory.CreateDirectory(destDir);
        await panel.NavigateAsync(destDir, recordHistory: false);
        await Pump();

        var view = FindPanelView(panel);
        if (view is null)
        {
            Report("external temp drop survives immediate source cleanup", false, "no panel view");
            return;
        }

        byte[] payload = new byte[2 * 1024 * 1024];
        for (int i = 0; i < payload.Length; i += 4096) payload[i] = (byte)(i & 0xFF);

        // 1. Copy-only source (tests AllowedEffects constraining same-volume Move -> Copy
        //    and waiting until the 2 MB copy completes before returning to the source).
        string copyTemp = Path.Combine(root, "7z-sim-copy");
        var copyData = new DelayedTempDropDataObject(copyTemp, "payload-copy.bin", payload);
        var copyEffect = view.PerformDrop(
            copyData,
            System.Windows.DragDropEffects.Copy,
            System.Windows.DragDropKeyStates.None,
            originalSource: null);

        // Immediately delete the source temp folder, just as 7-Zip does on DoDragDrop return.
        if (Directory.Exists(copyTemp)) Directory.Delete(copyTemp, recursive: true);
        await Pump();

        string copyDest = Path.Combine(destDir, "payload-copy.bin");
        bool copyOk = copyEffect == System.Windows.DragDropEffects.Copy
                      && copyData.GetDataCalls == 1
                      && File.Exists(copyDest)
                      && new FileInfo(copyDest).Length == payload.Length
                      && panel.ErrorText is null;

        // 2. Same-volume Move source + immediate temp cleanup.
        string moveTemp = Path.Combine(root, "7z-sim-move");
        var moveData = new DelayedTempDropDataObject(moveTemp, "payload-move.bin", payload);
        var moveEffect = view.PerformDrop(
            moveData,
            System.Windows.DragDropEffects.Copy | System.Windows.DragDropEffects.Move,
            System.Windows.DragDropKeyStates.None,
            originalSource: null);

        if (Directory.Exists(moveTemp)) Directory.Delete(moveTemp, recursive: true);
        await Pump();

        string moveDest = Path.Combine(destDir, "payload-move.bin");
        bool moveOk = moveEffect == System.Windows.DragDropEffects.Move
                      && moveData.GetDataCalls == 1
                      && File.Exists(moveDest)
                      && new FileInfo(moveDest).Length == payload.Length
                      && panel.ErrorText is null;

        Report("external temp drop survives immediate source cleanup", copyOk && moveOk,
            $"copy=(effect={copyEffect}, calls={copyData.GetDataCalls}, ok={copyOk}), move=(effect={moveEffect}, calls={moveData.GetDataCalls}, ok={moveOk}), err={panel.ErrorText ?? "none"}");
    }

    private static void TestNativeMenuDarkMode(MainViewModel viewModel)
    {
        bool initial = App.IsDark;
        try
        {
            bool darkOk = Explorer.Shell.WindowBackdrop.TrySetMenuDarkMode(true);
            Explorer.Shell.WindowBackdrop.TrySyncWindowDarkMode(viewModel.OwnerWindow);
            bool lightOk = Explorer.Shell.WindowBackdrop.TrySetMenuDarkMode(false);
            Explorer.Shell.WindowBackdrop.TrySyncWindowDarkMode(viewModel.OwnerWindow);

            bool supported = Explorer.Shell.WindowBackdrop.SupportsDarkMenus;
            bool ok = !supported || (darkOk && lightOk);
            Report("native shell menu dark mode toggles cleanly", ok,
                $"supported={supported}, dark={darkOk}, light={lightOk}");
        }
        finally
        {
            Explorer.Shell.WindowBackdrop.TrySetMenuDarkMode(initial);
            Explorer.Shell.WindowBackdrop.TrySyncWindowDarkMode(viewModel.OwnerWindow);
        }
    }

    private static async Task TestBackgroundMenuPaste(MainViewModel viewModel, string root)
    {
        var panel = viewModel.Slots[0].SelectedTab;
        string srcDir = Path.Combine(root, "bg-paste-src");
        string dstDir = Path.Combine(root, "bg-paste-dst");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(dstDir);

        string srcFile = Path.Combine(srcDir, "copied.txt");
        File.WriteAllText(srcFile, "bg-paste");

        await panel.NavigateAsync(dstDir, recordHistory: false);
        await Pump();

        // Empty clipboard: Paste appears on the folder background menu, disabled.
        FileClipboard.Clear();
        var emptyCmds = panel.BuildShellCommands([], hasOther: true);
        var pasteWhenEmpty = emptyCmds.FirstOrDefault(c => c.Id == (int)FilePanelViewModel.MenuCommand.Paste);
        bool disabledWhenEmpty = pasteWhenEmpty is { Enabled: false };

        // File on clipboard: Paste is enabled and RunMenuCommand pastes into CurrentPath.
        bool setOk = FileClipboard.SetFiles([srcFile], move: false);
        var filledCmds = panel.BuildShellCommands([], hasOther: true);
        var pasteWhenFilled = filledCmds.FirstOrDefault(c => c.Id == (int)FilePanelViewModel.MenuCommand.Paste);
        bool enabledWhenFilled = setOk && pasteWhenFilled is { Enabled: true };

        panel.RunMenuCommand(FilePanelViewModel.MenuCommand.Paste, [], null);
        await Settle(panel);
        bool pasted = File.Exists(Path.Combine(dstDir, "copied.txt"));

        Report("background shell menu includes Paste and pastes files",
            disabledWhenEmpty && enabledWhenFilled && pasted,
            $"disabledEmpty={disabledWhenEmpty}, enabledFilled={enabledWhenFilled}, pasted={pasted}");
    }

    private static async Task TestSortToolbarAndContextSubmenus(MainViewModel viewModel, string root)
    {
        var panel = viewModel.Slots[0].SelectedTab;
        string dir = Path.Combine(root, "sort-menu-test");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "a-small.txt"), "1");
        File.WriteAllText(Path.Combine(dir, "b-large.txt"), new string('x', 500));

        await panel.NavigateAsync(dir, recordHistory: false);
        panel.ViewMode = Settings.PanelViewMode.MediumIcons;
        panel.Group = Core.Sorting.GroupKey.None;
        panel.RestoreSort(Core.Sorting.SortKey.Name, descending: false);
        await Pump();

        var view = FindPanelView(panel);
        bool sortMenuOk = false;
        if (view is not null)
        {
            // Open the toolbar Sort menu in MediumIcons view (no column headers).
            view.OpenSortMenu();
            await Pump();

            var menu = view.SortMenu;
            if (menu is not null)
            {
                var menuItems = menu.Items.OfType<System.Windows.Controls.MenuItem>().ToList();
                var sizeItem = menuItems.FirstOrDefault(m => string.Equals(m.Header as string, FilePanelViewModel.SortKeyLabel(Core.Sorting.SortKey.Size), StringComparison.Ordinal));
                var ascItem = menuItems.FirstOrDefault(m => string.Equals(m.Header as string, Settings.Loc.Text("S_Sort_Ascending"), StringComparison.Ordinal));

                bool hasAll = menuItems.Count == FilePanelViewModel.SortChoices.Length + 2
                              && sizeItem is not null && ascItem is { IsChecked: true };

                sizeItem?.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent));
                await Pump();
                bool sortedBySizeDesc = panel.Sort.Key == Core.Sorting.SortKey.Size
                                        && !panel.SortAscending
                                        && panel.IsCustomSort
                                        && panel.Entries[0].Name == "b-large.txt";

                ascItem?.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent));
                await Pump();
                bool flippedAsc = panel.Sort.Key == Core.Sorting.SortKey.Size
                                  && panel.SortAscending
                                  && panel.Entries[0].Name == "a-small.txt";

                menu.IsOpen = false;
                sortMenuOk = hasAll && sortedBySizeDesc && flippedAsc;
            }
        }

        Report("toolbar Sort menu works in icon view", sortMenuOk,
            $"key={panel.Sort.Key}, asc={panel.SortAscending}, first={panel.Entries.FirstOrDefault()?.Name ?? "-"}");

        // Background context menu submenus obey the Settings toggles and execute commands.
        bool prevView = viewModel.ContextMenuView;
        bool prevSort = viewModel.ContextMenuSort;
        bool prevGroup = viewModel.ContextMenuGroup;
        try
        {
            viewModel.ContextMenuView = true;
            viewModel.ContextMenuSort = true;
            viewModel.ContextMenuGroup = true;

            var allCmds = panel.BuildShellCommands([], hasOther: true);
            var viewSub = allCmds.FirstOrDefault(c => c.Text == Settings.Loc.Text("S_Shell_View"));
            var sortSub = allCmds.FirstOrDefault(c => c.Text == Settings.Loc.Text("S_Shell_SortBy"));
            var groupSub = allCmds.FirstOrDefault(c => c.Text == Settings.Loc.Text("S_Shell_GroupBy"));

            bool allPresent = viewSub?.Children is { Count: > 0 }
                              && sortSub?.Children is { Count: > 0 }
                              && groupSub?.Children is { Count: > 0 }
                              && allCmds.Any(c => c.IsSeparator);

            // Toggle settings individually: View off, Sort off, Group on.
            viewModel.ContextMenuView = false;
            viewModel.ContextMenuSort = false;
            viewModel.ContextMenuGroup = true;
            var onlyGroup = panel.BuildShellCommands([], hasOther: true);
            bool partialOk = onlyGroup.All(c => c.Text != Settings.Loc.Text("S_Shell_View"))
                             && onlyGroup.All(c => c.Text != Settings.Loc.Text("S_Shell_SortBy"))
                             && onlyGroup.Any(c => c.Text == Settings.Loc.Text("S_Shell_GroupBy") && c.Children is { Count: > 0 });

            // Toggle all three off: no submenus and no leading separator.
            viewModel.ContextMenuGroup = false;
            var none = panel.BuildShellCommands([], hasOther: true);
            bool noneOk = none.All(c => c.Children is null) && none.All(c => !c.IsSeparator);

            // Executing submenu leaf commands applies View, Sort and Group.
            panel.RunMenuCommand(FilePanelViewModel.MenuCommand.ViewLargeIcons, [], null);
            panel.RunMenuCommand(FilePanelViewModel.MenuCommand.SortName, [], null);
            panel.RunMenuCommand(FilePanelViewModel.MenuCommand.SortDescending, [], null);
            panel.RunMenuCommand(FilePanelViewModel.MenuCommand.GroupType, [], null);
            bool commandsOk = panel.ViewMode == Settings.PanelViewMode.LargeIcons
                              && panel.Sort.Key == Core.Sorting.SortKey.Name
                              && !panel.SortAscending
                              && panel.Group == Core.Sorting.GroupKey.Type;

            Report("background context menu View/Sort/Group submenus follow settings",
                allPresent && partialOk && noneOk && commandsOk,
                $"all={allPresent}, partial={partialOk}, none={noneOk}, cmds={commandsOk}");
        }
        finally
        {
            viewModel.ContextMenuView = prevView;
            viewModel.ContextMenuSort = prevSort;
            viewModel.ContextMenuGroup = prevGroup;
            panel.ViewMode = Settings.PanelViewMode.Details;
            panel.Group = Core.Sorting.GroupKey.None;
            panel.RestoreSort(Core.Sorting.SortKey.Name, descending: false);
        }
    }

    private static readonly string ResultsPath = Path.Combine(Path.GetTempPath(), "explorer-selftest.log");

    private static void Log(string message)
    {
        Trace.WriteLine("# selftest: " + message);
        try
        {
            File.AppendAllText(ResultsPath, message + Environment.NewLine);
        }
        catch (Exception)
        {
            // Results still reach the trace log.
        }
    }

    private static void TryCleanup(string root)
    {
        try
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
        catch (Exception ex)
        {
            Log("cleanup failed: " + ex.Message);
        }
    }
}
#endif
