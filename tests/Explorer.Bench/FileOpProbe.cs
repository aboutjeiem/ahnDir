using System.Diagnostics;
using Explorer.Shell.Interop;

namespace Explorer.Bench;

/// <summary>
/// Exercises every <see cref="FileOperations"/> path against real files in a sandbox and
/// asserts the result on disk.
/// </summary>
/// <remarks>
/// <para>
/// This is the only honest way to validate <c>IFileOperation</c>. It is a COM vtable we
/// declared by hand: a wrong slot order does not fail to compile and does not necessarily
/// throw -- it calls a different function. A copy that silently does nothing, or a delete
/// that silently hits the wrong item, is exactly the class of bug this catches.
/// </para>
/// <para>
/// Every request runs with <c>Silent</c> so no dialog can block the run. That is a test-only
/// setting: interactive callers want the shell's conflict prompts.
/// </para>
/// </remarks>
internal static class FileOpProbe
{
    private static int _passed;
    private static int _failed;

    public static int Run(string sandboxRoot)
    {
        string root = Path.Combine(sandboxRoot, "fileops-" + DateTime.Now.ToString("HHmmss"));

        Console.WriteLine("sandbox: " + root);
        Console.WriteLine();

        try
        {
            Directory.CreateDirectory(root);

            TestCopyFile(root);
            TestCopyFolderRecursive(root);
            TestMoveFile(root);
            TestMoveMultiple(root);
            TestRename(root);
            TestRenamePreservesExtension(root);
            TestNewFolder(root);
            TestDeleteToRecycleBin(root);
            TestPermanentDelete(root);
            TestCollisionReplaces(root);
            TestMissingSourceFails(root);
        }
        finally
        {
            TryCleanup(root);
        }

        Console.WriteLine();
        Console.WriteLine($"  passed {_passed}, failed {_failed}");
        return _failed == 0 ? 0 : 1;
    }

    // ---------------------------------------------------------------- tests

    private static void TestCopyFile(string root)
    {
        var (source, destination) = MakePair(root, "copy-file");
        string file = WriteFile(source, "a.txt", "hello");

        var result = Run(new FileOperationRequest
        {
            Kind = FileOperationKind.Copy,
            Sources = [file],
            DestinationFolder = destination,
            Silent = true,
        });

        Check("copy file", result,
            File.Exists(Path.Combine(destination, "a.txt")) && File.Exists(file),
            "destination copy exists and source is untouched");
    }

    private static void TestCopyFolderRecursive(string root)
    {
        var (source, destination) = MakePair(root, "copy-folder");
        string nested = Path.Combine(source, "tree", "deep");
        Directory.CreateDirectory(nested);
        File.WriteAllText(Path.Combine(nested, "leaf.txt"), "leaf");

        var result = Run(new FileOperationRequest
        {
            Kind = FileOperationKind.Copy,
            Sources = [Path.Combine(source, "tree")],
            DestinationFolder = destination,
            Silent = true,
        });

        Check("copy folder recursively", result,
            File.Exists(Path.Combine(destination, "tree", "deep", "leaf.txt")),
            "nested file arrived with the folder");
    }

    private static void TestMoveFile(string root)
    {
        var (source, destination) = MakePair(root, "move-file");
        string file = WriteFile(source, "b.txt", "move me");

        var result = Run(new FileOperationRequest
        {
            Kind = FileOperationKind.Move,
            Sources = [file],
            DestinationFolder = destination,
            Silent = true,
        });

        Check("move file", result,
            File.Exists(Path.Combine(destination, "b.txt")) && !File.Exists(file),
            "file is at the destination and gone from the source");
    }

    private static void TestMoveMultiple(string root)
    {
        var (source, destination) = MakePair(root, "move-many");
        string[] files =
        [
            WriteFile(source, "m1.txt", "1"),
            WriteFile(source, "m2.txt", "2"),
            WriteFile(source, "m3.txt", "3"),
        ];

        var result = Run(new FileOperationRequest
        {
            Kind = FileOperationKind.Move,
            Sources = files,
            DestinationFolder = destination,
            Silent = true,
        });

        bool allMoved = files.All(f => File.Exists(Path.Combine(destination, Path.GetFileName(f))))
                        && files.All(f => !File.Exists(f));

        Check("move three files as one batch", result, allMoved, "all three moved, none left behind");
    }

    private static void TestRename(string root)
    {
        string folder = MakeFolder(root, "rename");
        string file = WriteFile(folder, "before.dat", "x");

        var result = Run(new FileOperationRequest
        {
            Kind = FileOperationKind.Rename,
            Sources = [file],
            NewName = "after.dat",
            Silent = true,
        });

        Check("rename file", result,
            File.Exists(Path.Combine(folder, "after.dat")) && !File.Exists(file),
            "new name exists, old name gone");
    }

    private static void TestRenamePreservesExtension(string root)
    {
        string folder = MakeFolder(root, "rename-ext");
        string file = WriteFile(folder, "keep.txt", "x");

        // PreserveFileExtensions is set for renames, so a bare base name keeps ".txt".
        var result = Run(new FileOperationRequest
        {
            Kind = FileOperationKind.Rename,
            Sources = [file],
            NewName = "renamed",
            Silent = true,
        });

        bool keptExtension = File.Exists(Path.Combine(folder, "renamed.txt"));
        string actual = string.Join(", ", Directory.GetFiles(folder).Select(Path.GetFileName));

        Check("rename keeps the extension", result, keptExtension, "produced: " + actual);
    }

    private static void TestNewFolder(string root)
    {
        string folder = MakeFolder(root, "new-folder");

        var result = Run(new FileOperationRequest
        {
            Kind = FileOperationKind.NewFolder,
            DestinationFolder = folder,
            NewName = "Created",
            Silent = true,
        });

        Check("create folder", result,
            Directory.Exists(Path.Combine(folder, "Created")),
            "folder exists");
    }

    private static void TestDeleteToRecycleBin(string root)
    {
        string folder = MakeFolder(root, "delete-recycle");
        string file = WriteFile(folder, "trash.txt", "bye");

        var result = Run(new FileOperationRequest
        {
            Kind = FileOperationKind.Delete,
            Sources = [file],
            PermanentDelete = false,
            Silent = true,
        });

        Check("delete to Recycle Bin", result, !File.Exists(file), "gone from its original path");
    }

    private static void TestPermanentDelete(string root)
    {
        string folder = MakeFolder(root, "delete-permanent");
        string file = WriteFile(folder, "gone.txt", "bye");

        var result = Run(new FileOperationRequest
        {
            Kind = FileOperationKind.Delete,
            Sources = [file],
            PermanentDelete = true,
            Silent = true,
        });

        Check("permanent delete", result, !File.Exists(file), "gone from disk");
    }

    private static void TestCollisionReplaces(string root)
    {
        var (source, destination) = MakePair(root, "collision");
        string file = WriteFile(source, "same.txt", "new content");
        File.WriteAllText(Path.Combine(destination, "same.txt"), "old content");

        // Silent implies NoConfirmation, which answers "replace" to the collision prompt.
        var result = Run(new FileOperationRequest
        {
            Kind = FileOperationKind.Copy,
            Sources = [file],
            DestinationFolder = destination,
            Silent = true,
        });

        string content = File.ReadAllText(Path.Combine(destination, "same.txt"));
        Check("collision with NoConfirmation replaces", result,
            content == "new content", "destination content: \"" + content + "\"");
    }

    private static void TestMissingSourceFails(string root)
    {
        string folder = MakeFolder(root, "missing");
        string ghost = Path.Combine(folder, "does-not-exist.txt");

        var result = Run(new FileOperationRequest
        {
            Kind = FileOperationKind.Copy,
            Sources = [ghost],
            DestinationFolder = folder,
            Silent = true,
        });

        // A missing source must surface as a failure, not a silent success.
        Report("missing source reports failure", !result.Succeeded,
            result.Succeeded ? "reported success, which hides the error" : "error: " + result.Error);
    }

    // ---------------------------------------------------------------- helpers

    private static FileOperationResult Run(FileOperationRequest request)
    {
        var sw = Stopwatch.StartNew();
        var result = FileOperations.ExecuteAsync(request).GetAwaiter().GetResult();
        sw.Stop();

        if (sw.Elapsed.TotalSeconds > 10)
            Console.WriteLine($"     (slow: {sw.Elapsed.TotalSeconds:F1} s)");

        return result;
    }

    private static void Check(string name, FileOperationResult result, bool condition, string detail)
    {
        if (!result.Succeeded)
        {
            Report(name, false, $"operation failed: {result.Error} (0x{result.HResult:X8})");
            return;
        }

        Report(name, condition, detail);
    }

    private static void Report(string name, bool passed, string detail)
    {
        if (passed) _passed++;
        else _failed++;

        Console.WriteLine($"  {(passed ? "PASS" : "FAIL")}  {name,-42} {detail}");
    }

    private static string MakeFolder(string root, string name)
    {
        string path = Path.Combine(root, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private static (string Source, string Destination) MakePair(string root, string name)
    {
        string source = MakeFolder(root, name + Path.DirectorySeparatorChar + "src");
        string destination = MakeFolder(root, name + Path.DirectorySeparatorChar + "dst");
        return (source, destination);
    }

    private static string WriteFile(string folder, string name, string content)
    {
        string path = Path.Combine(folder, name);
        File.WriteAllText(path, content);
        return path;
    }

    private static void TryCleanup(string root)
    {
        try
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
        catch (Exception ex)
        {
            Console.WriteLine("  (cleanup failed: " + ex.Message + ")");
        }
    }
}
