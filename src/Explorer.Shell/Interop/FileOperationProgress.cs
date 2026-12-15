using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Explorer.Shell.Interop;

/// <summary>
/// Where a running file operation has got to.
/// </summary>
/// <param name="Fraction">0..1 of the work, or null while the shell has not sized it yet.</param>
/// <param name="ItemsDone">Items finished so far, files inside folders included.</param>
/// <param name="CurrentItem">The name of the item being worked on, when known.</param>
/// <param name="Finished">True on the last report, after the shell has finished.</param>
public sealed record FileOperationProgress(double? Fraction, int ItemsDone, string? CurrentItem, bool Finished);

/// <summary>
/// <c>IFileOperationProgressSink</c>: the shell's callbacks while an operation runs.
/// </summary>
/// <remarks>
/// Declared in full vtable order, as every COM interface here is. Items are taken as raw
/// pointers: most callbacks need nothing from them, and wrapping each one in a runtime
/// callable wrapper would cost an allocation per file of a large copy.
/// </remarks>
[ComImport]
[Guid("04b0f1a7-9490-44bc-96e1-4296a31252e2")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IFileOperationProgressSink
{
    [PreserveSig] int StartOperations();
    [PreserveSig] int FinishOperations(int hrResult);

    [PreserveSig] int PreRenameItem(uint dwFlags, IntPtr psiItem, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName);

    [PreserveSig]
    int PostRenameItem(uint dwFlags, IntPtr psiItem, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName,
        int hrRename, IntPtr psiNewlyCreated);

    [PreserveSig]
    int PreMoveItem(uint dwFlags, IntPtr psiItem, IntPtr psiDestinationFolder,
        [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName);

    [PreserveSig]
    int PostMoveItem(uint dwFlags, IntPtr psiItem, IntPtr psiDestinationFolder,
        [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName, int hrMove, IntPtr psiNewlyCreated);

    [PreserveSig]
    int PreCopyItem(uint dwFlags, IntPtr psiItem, IntPtr psiDestinationFolder,
        [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName);

    [PreserveSig]
    int PostCopyItem(uint dwFlags, IntPtr psiItem, IntPtr psiDestinationFolder,
        [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName, int hrCopy, IntPtr psiNewlyCreated);

    [PreserveSig] int PreDeleteItem(uint dwFlags, IntPtr psiItem);
    [PreserveSig] int PostDeleteItem(uint dwFlags, IntPtr psiItem, int hrDelete, IntPtr psiNewlyCreated);

    [PreserveSig] int PreNewItem(uint dwFlags, IntPtr psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName);

    [PreserveSig]
    int PostNewItem(uint dwFlags, IntPtr psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName,
        [MarshalAs(UnmanagedType.LPWStr)] string? pszTemplateName, uint dwFileAttributes, int hrNew, IntPtr psiNewItem);

    [PreserveSig] int UpdateProgress(uint iWorkTotal, uint iWorkSoFar);
    [PreserveSig] int ResetTimer();
    [PreserveSig] int PauseTimer();
    [PreserveSig] int ResumeTimer();
}

/// <summary>
/// Turns the shell's callbacks into <see cref="FileOperationProgress"/> reports, at most
/// ten a second.
/// </summary>
/// <remarks>
/// <para>
/// The shell calls back on the thread running the operation, once per item -- a copy of
/// a folder of 50,000 small files is 100,000 calls -- so reports are coalesced: one goes
/// out when 100 ms have passed since the last, and one always goes out at the end. The
/// name of the current item is only read from its shell item when a report is due.
/// </para>
/// <para>
/// Every method returns S_OK. A failing pre-callback would cancel the operation, and
/// cancelling is the shell's own dialog's job.
/// </para>
/// </remarks>
[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
public sealed class ProgressSink(Action<FileOperationProgress> report) : IFileOperationProgressSink
{
    private const int SOk = 0;
    private static readonly long Interval = Stopwatch.Frequency / 10;

    private long _lastReport;
    private double? _fraction;
    private int _done;
    private string? _current;

    public int StartOperations()
    {
        Send(force: true);
        return SOk;
    }

    public int FinishOperations(int hrResult)
    {
        if (hrResult >= 0) _fraction = 1;
        report(new FileOperationProgress(_fraction, _done, null, Finished: true));
        return SOk;
    }

    public int PreRenameItem(uint dwFlags, IntPtr psiItem, string? pszNewName) => Pre(psiItem);
    public int PostRenameItem(uint dwFlags, IntPtr psiItem, string? pszNewName, int hrRename, IntPtr psiNewlyCreated) => Post(hrRename);
    public int PreMoveItem(uint dwFlags, IntPtr psiItem, IntPtr psiDestinationFolder, string? pszNewName) => Pre(psiItem);
    public int PostMoveItem(uint dwFlags, IntPtr psiItem, IntPtr psiDestinationFolder, string? pszNewName, int hrMove, IntPtr psiNewlyCreated) => Post(hrMove);
    public int PreCopyItem(uint dwFlags, IntPtr psiItem, IntPtr psiDestinationFolder, string? pszNewName) => Pre(psiItem);
    public int PostCopyItem(uint dwFlags, IntPtr psiItem, IntPtr psiDestinationFolder, string? pszNewName, int hrCopy, IntPtr psiNewlyCreated) => Post(hrCopy);
    public int PreDeleteItem(uint dwFlags, IntPtr psiItem) => Pre(psiItem);
    public int PostDeleteItem(uint dwFlags, IntPtr psiItem, int hrDelete, IntPtr psiNewlyCreated) => Post(hrDelete);
    public int PreNewItem(uint dwFlags, IntPtr psiDestinationFolder, string? pszNewName) => SOk;
    public int PostNewItem(uint dwFlags, IntPtr psiDestinationFolder, string? pszNewName, string? pszTemplateName, uint dwFileAttributes, int hrNew, IntPtr psiNewItem) => Post(hrNew);

    public int UpdateProgress(uint iWorkTotal, uint iWorkSoFar)
    {
        if (iWorkTotal > 0) _fraction = Math.Clamp((double)iWorkSoFar / iWorkTotal, 0, 1);
        Send(force: false);
        return SOk;
    }

    public int ResetTimer() => SOk;
    public int PauseTimer() => SOk;
    public int ResumeTimer() => SOk;

    private int Pre(IntPtr item)
    {
        if (Due()) _current = NameOf(item) ?? _current;
        Send(force: false);
        return SOk;
    }

    private int Post(int hr)
    {
        if (hr >= 0) _done++;
        Send(force: false);
        return SOk;
    }

    private bool Due() => Stopwatch.GetTimestamp() - _lastReport >= Interval;

    private void Send(bool force)
    {
        if (!force && !Due()) return;
        _lastReport = Stopwatch.GetTimestamp();
        report(new FileOperationProgress(_fraction, _done, _current, Finished: false));
    }

    /// <summary>The display name of a shell item the shell lent us for the length of a call.</summary>
    private static string? NameOf(IntPtr item)
    {
        if (item == IntPtr.Zero) return null;

        object? wrapper = null;
        IntPtr text = IntPtr.Zero;
        try
        {
            wrapper = Marshal.GetObjectForIUnknown(item);
            if (wrapper is not IShellItem shellItem || shellItem.GetDisplayName(Sigdn.NormalDisplay, out text) != 0)
                return null;
            return Marshal.PtrToStringUni(text);
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException)
        {
            return null;
        }
        finally
        {
            if (text != IntPtr.Zero) Marshal.FreeCoTaskMem(text);
            if (wrapper is not null && Marshal.IsComObject(wrapper)) Marshal.ReleaseComObject(wrapper);
        }
    }
}
