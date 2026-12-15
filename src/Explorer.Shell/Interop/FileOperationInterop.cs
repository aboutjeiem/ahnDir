using System.Runtime.InteropServices;
using Explorer.Core.Util;

namespace Explorer.Shell.Interop;

/// <summary>
/// <c>IFileOperation</c>, the shell's own copy/move/delete/rename engine.
/// </summary>
/// <remarks>
/// <para>
/// Declared in full vtable order. A <c>ComImport</c> interface is a vtable layout, not a
/// contract the compiler checks: a missing or reordered slot calls the wrong function
/// pointer at runtime. The unused slots are therefore present and must stay where they
/// are -- do not "tidy up" by deleting one.
/// </para>
/// <para>
/// The interface carries UI (progress, conflict resolution, elevation prompts), so every
/// call must happen on an STA thread. <see cref="FileOperations"/> owns that.
/// </para>
/// </remarks>
[ComImport]
[Guid("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IFileOperation
{
    [PreserveSig] int Advise(IntPtr pfops, out uint pdwCookie);
    [PreserveSig] int Unadvise(uint dwCookie);
    [PreserveSig] int SetOperationFlags(uint dwOperationFlags);
    [PreserveSig] int SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string pszMessage);
    [PreserveSig] int SetProgressDialog(IntPtr popd);
    [PreserveSig] int SetProperties(IntPtr pproparray);
    [PreserveSig] int SetOwnerWindow(IntPtr hwndOwner);
    [PreserveSig] int ApplyPropertiesToItem(IShellItem psiItem);
    [PreserveSig] int ApplyPropertiesToItems(IntPtr punkItems);

    [PreserveSig]
    int RenameItem(IShellItem psiItem, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName, IntPtr pfopsItem);

    [PreserveSig]
    int RenameItems(IntPtr pUnkItems, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName);

    [PreserveSig]
    int MoveItem(
        IShellItem psiItem,
        IShellItem psiDestinationFolder,
        [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName,
        IntPtr pfopsItem);

    [PreserveSig]
    int MoveItems(IntPtr punkItems, IShellItem psiDestinationFolder);

    [PreserveSig]
    int CopyItem(
        IShellItem psiItem,
        IShellItem psiDestinationFolder,
        [MarshalAs(UnmanagedType.LPWStr)] string? pszCopyName,
        IntPtr pfopsItem);

    [PreserveSig]
    int CopyItems(IntPtr punkItems, IShellItem psiDestinationFolder);

    [PreserveSig] int DeleteItem(IShellItem psiItem, IntPtr pfopsItem);
    [PreserveSig] int DeleteItems(IntPtr punkItems);

    [PreserveSig]
    int NewItem(
        IShellItem psiDestinationFolder,
        uint dwFileAttributes,
        [MarshalAs(UnmanagedType.LPWStr)] string pszName,
        [MarshalAs(UnmanagedType.LPWStr)] string? pszTemplateName,
        IntPtr pfopsItem);

    [PreserveSig] int PerformOperations();

    [PreserveSig] int GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool pfAnyOperationsAborted);
}

/// <summary>FOF_* and FOFX_* operation flags.</summary>
[Flags]
public enum FileOperationFlags : uint
{
    None = 0,

    /// <summary>Do not show a progress dialog.</summary>
    Silent = 0x0004,

    /// <summary>Auto-rename instead of asking, when the destination name is taken.</summary>
    RenameOnCollision = 0x0008,

    /// <summary>Answer every confirmation prompt with yes.</summary>
    NoConfirmation = 0x0010,

    /// <summary>Make the operation undoable, and send deletions to the Recycle Bin.</summary>
    AllowUndo = 0x0040,

    /// <summary>Create intermediate directories without asking.</summary>
    NoConfirmMkDir = 0x0200,

    /// <summary>Suppress the shell's error dialogs; errors come back as an HRESULT instead.</summary>
    NoErrorUi = 0x0400,

    /// <summary>Delete to the Recycle Bin even without AllowUndo.</summary>
    RecycleOnDelete = 0x00080000,

    /// <summary>Fail the whole batch on the first error rather than continuing.</summary>
    EarlyFailure = 0x00100000,

    /// <summary>
    /// Force the old extension back onto a renamed file, discarding the one the new name
    /// carries. Not what it sounds like, and not used: see <c>BuildFlags</c>.
    /// </summary>
    PreserveFileExtensions = 0x00200000,

    NoMinimizeBox = 0x01000000,

    /// <summary>Add the operation to the shell's global undo stack (Ctrl+Z in Explorer).</summary>
    AddUndoRecord = 0x20000000,
}

public enum FileOperationKind
{
    Copy,
    Move,
    Delete,
    Rename,
    NewFolder,
}

public sealed record FileOperationRequest
{
    public required FileOperationKind Kind { get; init; }

    /// <summary>Items to act on. Empty for <see cref="FileOperationKind.NewFolder"/>.</summary>
    public IReadOnlyList<string> Sources { get; init; } = [];

    /// <summary>Target folder for copy, move and new-folder operations.</summary>
    public string? DestinationFolder { get; init; }

    /// <summary>
    /// New name for a rename, the folder name for new-folder, or the name of the copy for
    /// a single-item copy (duplicate as).
    /// </summary>
    public string? NewName { get; init; }

    /// <summary>
    /// A batch rename: the new name of each of <see cref="Sources"/>, in the same order.
    /// One operation, so one undo record and one entry in the history.
    /// </summary>
    public IReadOnlyList<string>? NewNames { get; init; }

    /// <summary>Bypass the Recycle Bin. Only meaningful for a delete.</summary>
    public bool PermanentDelete { get; init; }

    /// <summary>
    /// Suppress all shell UI. Intended for automated tests; interactive use wants the
    /// native progress and conflict dialogs.
    /// </summary>
    public bool Silent { get; init; }

    /// <summary>Window the shell parents its dialogs to.</summary>
    public IntPtr OwnerWindow { get; init; }

    /// <summary>
    /// Called with progress while the operation runs, on the operation's own thread, at
    /// most ten times a second plus once at the end. Null asks the shell for no callbacks.
    /// </summary>
    public Action<FileOperationProgress>? OnProgress { get; init; }
}

public sealed record FileOperationResult(bool Succeeded, bool Aborted, int HResult, string? Error)
{
    public static FileOperationResult Ok(bool aborted) => new(true, aborted, 0, null);

    public static FileOperationResult Fail(int hr, string error) => new(false, false, hr, error);
}

/// <summary>
/// Runs file operations through the shell.
/// </summary>
/// <remarks>
/// <para>
/// Everything here is a thin wrapper, and that is the design. Handing the work to
/// <c>IFileOperation</c> buys the native progress dialog, per-conflict "replace or skip"
/// prompts, correct Recycle Bin behaviour, UAC elevation when a destination needs it, and
/// a place in the shell's undo stack so Ctrl+Z in File Explorer reverses our copy. A
/// hand-rolled <c>File.Copy</c> loop would have none of that and would still be slower,
/// because the shell knows about sparse files, hard links, reparse points and
/// volume-to-volume ACL rules.
/// </para>
/// <para>
/// <see cref="ExecuteAsync"/> is the entry point callers should use: it moves the work to
/// a dedicated STA thread, which the interface requires and which also keeps a long copy
/// off the UI thread.
/// </para>
/// </remarks>
public static class FileOperations
{
    private static readonly Guid ClsidFileOperation = new("3ad05575-8857-4850-9277-11b85bdb8e09");

    private const uint FileAttributeDirectory = 0x00000010;

    /// <summary>
    /// Runs the operation on a dedicated STA thread and completes when the shell is done.
    /// </summary>
    public static Task<FileOperationResult> ExecuteAsync(FileOperationRequest request)
    {
        var completion = new TaskCompletionSource<FileOperationResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var thread = new Thread(() =>
        {
            try
            {
                completion.SetResult(Execute(request));
            }
            catch (Exception ex)
            {
                completion.SetResult(FileOperationResult.Fail(ex.HResult, ex.Message));
            }
        })
        {
            Name = "FileOperation",
            IsBackground = true,
        };

        // STA is mandatory: IFileOperation shows dialogs.
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        return completion.Task;
    }

    /// <summary>
    /// Synchronous execution. Must be called on an STA thread; prefer
    /// <see cref="ExecuteAsync"/>, which arranges that.
    /// </summary>
    public static FileOperationResult Execute(FileOperationRequest request)
    {
        // Copying an item into the folder it already lives in cannot overwrite itself:
        // without FOF_RENAMEONCOLLISION the shell displays "source and destination file
        // names are the same" with only Skip / Cancel. Mirror File Explorer by enabling
        // RenameOnCollision for same-folder sources, letting Windows generate the
        // localized copy name ("... - Copy", "... - 복사본", "(2)", ...). Skip this when
        // an explicit NewName is given (Ctrl+D duplicate-as), where a taken name should
        // still prompt. A mixed batch splits so cross-folder items keep native conflict UI.
        if (request.Kind == FileOperationKind.Copy
            && string.IsNullOrWhiteSpace(request.NewName)
            && !string.IsNullOrWhiteSpace(request.DestinationFolder)
            && request.Sources.Count > 0)
        {
            int sameCount = 0;
            foreach (string source in request.Sources)
            {
                if (PathUtil.IsInDirectory(source, request.DestinationFolder))
                    sameCount++;
            }

            if (sameCount == request.Sources.Count)
                return ExecuteSingle(request, renameOnCollision: true);

            if (sameCount > 0)
            {
                var otherFolder = new List<string>(request.Sources.Count - sameCount);
                var sameFolder = new List<string>(sameCount);
                foreach (string source in request.Sources)
                {
                    if (PathUtil.IsInDirectory(source, request.DestinationFolder))
                        sameFolder.Add(source);
                    else
                        otherFolder.Add(source);
                }

                return ExecuteMixedCopy(request, otherFolder, sameFolder);
            }
        }

        return ExecuteSingle(request, renameOnCollision: false);
    }

    private static FileOperationResult ExecuteMixedCopy(
        FileOperationRequest request,
        IReadOnlyList<string> otherFolder,
        IReadOnlyList<string> sameFolder)
    {
        Action<FileOperationProgress>? report = request.OnProgress;
        int firstDone = 0;

        var firstRequest = request with
        {
            Sources = otherFolder,
            OnProgress = report is null ? null : p =>
            {
                firstDone = Math.Max(firstDone, p.ItemsDone);
                report(p with { Finished = false });
            },
        };

        var first = ExecuteSingle(firstRequest, renameOnCollision: false);
        if (!first.Succeeded || first.Aborted)
        {
            report?.Invoke(new FileOperationProgress(first.Succeeded ? 1 : null, firstDone, null, Finished: true));
            return first;
        }

        var secondRequest = request with
        {
            Sources = sameFolder,
            OnProgress = report is null ? null : p =>
                report(p with { ItemsDone = firstDone + p.ItemsDone }),
        };

        return ExecuteSingle(secondRequest, renameOnCollision: true);
    }

    private static FileOperationResult ExecuteSingle(FileOperationRequest request, bool renameOnCollision)
    {
        ShellItemFactory.EnsureComInitializedSta();

        object? instance = null;
        var createdItems = new List<object>();

        try
        {
            var type = Type.GetTypeFromCLSID(ClsidFileOperation);
            if (type is null) return FileOperationResult.Fail(-1, "FileOperation class not registered.");

            instance = Activator.CreateInstance(type);
            if (instance is not IFileOperation operation)
                return FileOperationResult.Fail(-1, "Could not obtain IFileOperation.");

            int hr = operation.SetOperationFlags((uint)BuildFlags(request, renameOnCollision));
            if (hr != 0) return FileOperationResult.Fail(hr, "SetOperationFlags failed.");

            if (request.OwnerWindow != IntPtr.Zero)
                operation.SetOwnerWindow(request.OwnerWindow);

            var queued = Queue(operation, request, createdItems);
            if (queued is not null) return queued;

            // The progress sink, when someone is listening. Advise takes the interface
            // pointer of a COM-callable wrapper around the managed sink; the reference is
            // released once the shell has let go of it (Unadvise).
            IntPtr sinkPointer = IntPtr.Zero;
            uint cookie = 0;
            if (request.OnProgress is { } onProgress)
            {
                sinkPointer = Marshal.GetComInterfaceForObject(new ProgressSink(onProgress), typeof(IFileOperationProgressSink));
                if (operation.Advise(sinkPointer, out cookie) != 0) cookie = 0;
            }

            try
            {
                hr = operation.PerformOperations();
            }
            finally
            {
                if (cookie != 0) operation.Unadvise(cookie);
                if (sinkPointer != IntPtr.Zero) Marshal.Release(sinkPointer);
            }

            // COPYENGINE_E_USER_CANCELLED and friends surface as a failed HRESULT even
            // though nothing went wrong, so the aborted flag is the better signal.
            operation.GetAnyOperationsAborted(out bool aborted);

            if (hr != 0 && !aborted)
                return FileOperationResult.Fail(hr, DescribeHResult(hr));

            return FileOperationResult.Ok(aborted);
        }
        catch (Exception ex)
        {
            return FileOperationResult.Fail(ex.HResult, ex.Message);
        }
        finally
        {
            foreach (object item in createdItems) ShellItemFactory.Release(item);
            ShellItemFactory.Release(instance);
        }
    }

    /// <summary>
    /// Queues the individual operations. Returns a failure result, or null when everything
    /// was queued successfully.
    /// </summary>
    /// <remarks>
    /// Items are queued one by one rather than through an <c>IShellItemArray</c>. The
    /// shell still treats the batch as a single operation with one progress dialog and one
    /// undo record, so the array adds interop surface for nothing.
    /// </remarks>
    private static FileOperationResult? Queue(
        IFileOperation operation, FileOperationRequest request, List<object> createdItems)
    {
        switch (request.Kind)
        {
            case FileOperationKind.NewFolder:
            {
                if (string.IsNullOrWhiteSpace(request.DestinationFolder))
                    return FileOperationResult.Fail(-1, "New folder needs a destination.");
                if (string.IsNullOrWhiteSpace(request.NewName))
                    return FileOperationResult.Fail(-1, "New folder needs a name.");

                var destination = ShellItemFactory.TryCreate(request.DestinationFolder);
                if (destination is null)
                    return FileOperationResult.Fail(-1, "Destination not found: " + request.DestinationFolder);

                createdItems.Add(destination);

                int hr = operation.NewItem(
                    destination, FileAttributeDirectory, request.NewName!, null, IntPtr.Zero);

                return hr == 0 ? null : FileOperationResult.Fail(hr, "NewItem failed.");
            }

            case FileOperationKind.Rename when request.NewNames is { } names:
            {
                if (names.Count != request.Sources.Count || names.Count == 0)
                    return FileOperationResult.Fail(-1, "Batch rename needs one new name per item.");

                for (int i = 0; i < names.Count; i++)
                {
                    var item = ShellItemFactory.TryCreate(request.Sources[i]);
                    if (item is null)
                        return FileOperationResult.Fail(-1, "Item not found: " + request.Sources[i]);

                    createdItems.Add(item);

                    int hr = operation.RenameItem(item, names[i], IntPtr.Zero);
                    if (hr != 0) return FileOperationResult.Fail(hr, "RenameItem failed for " + request.Sources[i]);
                }

                return null;
            }

            case FileOperationKind.Rename:
            {
                if (request.Sources.Count != 1)
                    return FileOperationResult.Fail(-1, "Rename takes exactly one item.");
                if (string.IsNullOrWhiteSpace(request.NewName))
                    return FileOperationResult.Fail(-1, "Rename needs a new name.");

                var item = ShellItemFactory.TryCreate(request.Sources[0]);
                if (item is null)
                    return FileOperationResult.Fail(-1, "Item not found: " + request.Sources[0]);

                createdItems.Add(item);

                int hr = operation.RenameItem(item, request.NewName!, IntPtr.Zero);
                return hr == 0 ? null : FileOperationResult.Fail(hr, "RenameItem failed.");
            }

            case FileOperationKind.Delete:
            {
                if (request.Sources.Count == 0)
                    return FileOperationResult.Fail(-1, "Nothing to delete.");

                foreach (string source in request.Sources)
                {
                    var item = ShellItemFactory.TryCreate(source);
                    if (item is null)
                        return FileOperationResult.Fail(-1, "Item not found: " + source);

                    createdItems.Add(item);

                    int hr = operation.DeleteItem(item, IntPtr.Zero);
                    if (hr != 0) return FileOperationResult.Fail(hr, "DeleteItem failed for " + source);
                }

                return null;
            }

            case FileOperationKind.Copy:
            case FileOperationKind.Move:
            {
                if (request.Sources.Count == 0)
                    return FileOperationResult.Fail(-1, "Nothing to transfer.");
                if (string.IsNullOrWhiteSpace(request.DestinationFolder))
                    return FileOperationResult.Fail(-1, "Transfer needs a destination.");

                var destination = ShellItemFactory.TryCreate(request.DestinationFolder);
                if (destination is null)
                    return FileOperationResult.Fail(-1, "Destination not found: " + request.DestinationFolder);

                createdItems.Add(destination);

                foreach (string source in request.Sources)
                {
                    var item = ShellItemFactory.TryCreate(source);
                    if (item is null)
                        return FileOperationResult.Fail(-1, "Item not found: " + source);

                    createdItems.Add(item);

                    // A single-item copy may carry a new name: "duplicate as" (Ctrl+D)
                    // copies into the same folder under the name the user typed.
                    string? copyName = request.Sources.Count == 1 && !string.IsNullOrWhiteSpace(request.NewName)
                        ? request.NewName
                        : null;

                    int hr = request.Kind == FileOperationKind.Copy
                        ? operation.CopyItem(item, destination, copyName, IntPtr.Zero)
                        : operation.MoveItem(item, destination, null, IntPtr.Zero);

                    if (hr != 0) return FileOperationResult.Fail(hr, "Queueing failed for " + source);
                }

                return null;
            }

            default:
                return FileOperationResult.Fail(-1, "Unsupported operation.");
        }
    }

    private static FileOperationFlags BuildFlags(FileOperationRequest request, bool renameOnCollision)
    {
        // AddUndoRecord puts the operation on the shell's undo stack, so Ctrl+Z in File
        // Explorer reverses what we did. AllowUndo is what routes deletes to the Recycle
        // Bin; a permanent delete is simply its absence.
        var flags = FileOperationFlags.NoConfirmMkDir | FileOperationFlags.AddUndoRecord;

        if (request.Kind == FileOperationKind.Delete && request.PermanentDelete)
        {
            // No AllowUndo: the shell then deletes outright, and still asks the user to
            // confirm unless we silence it.
        }
        else
        {
            flags |= FileOperationFlags.AllowUndo;
        }

        if (renameOnCollision)
            flags |= FileOperationFlags.RenameOnCollision;

        // Nothing here preserves the extension of a renamed file. FOFX_PRESERVEFILEEXTENSIONS
        // was set for a single rename on the theory that it keeps the extension "unless the
        // user types a new one", and it does no such thing: it replaces whatever extension the
        // new name carries with the old one. So "note.txt" -> "note.md" became "note.txt", a
        // rename of a file onto itself, which the shell refused as an existing name (0x80270003),
        // and "note.txt" -> "memo.md" quietly landed as "memo.txt". Keeping the extension is the
        // rename box's business, and it does it by preselecting the base name only, exactly as
        // File Explorer does; what the user leaves in the box is what the file is called.

        if (request.Silent)
        {
            // Test and scripted paths only. Interactive callers want the shell to ask
            // before replacing a file, which is exactly what these flags remove.
            flags |= FileOperationFlags.Silent
                     | FileOperationFlags.NoConfirmation
                     | FileOperationFlags.NoErrorUi
                     | FileOperationFlags.EarlyFailure;
        }

        return flags;
    }

    private static string DescribeHResult(int hr) => hr switch
    {
        unchecked((int)0x80270000) => "Operation cancelled.",
        unchecked((int)0x80070005) => "Access denied.",
        unchecked((int)0x80070002) => "File not found.",
        unchecked((int)0x80070050) => "The file already exists.",
        unchecked((int)0x80070091) => "The directory is not empty.",
        _ => $"Shell operation failed (0x{hr:X8}).",
    };
}
