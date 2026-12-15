using System.Runtime.InteropServices;

namespace Explorer.Shell;

/// <summary>Sort orders Everything can return results in (EVERYTHING_SORT_*).</summary>
public enum EverythingSort : uint
{
    NameAscending = 1,
    NameDescending = 2,
    PathAscending = 3,
    PathDescending = 4,
    SizeAscending = 5,
    SizeDescending = 6,
    DateModifiedAscending = 13,
    DateModifiedDescending = 14,
}

/// <summary>One result row as Everything reported it.</summary>
public sealed record EverythingItem(
    string Name, string Directory, bool IsFolder, long Size, DateTime ModifiedUtc);

/// <summary>One page of results, and how many matched in all.</summary>
public sealed record EverythingResult(int Total, IReadOnlyList<EverythingItem> Items);

/// <summary>
/// The wire format of voidtools Everything's IPC (QUERY2), spoken directly over
/// <c>WM_COPYDATA</c>.
/// </summary>
/// <remarks>
/// <para>
/// Talking the protocol ourselves rather than loading the SDK's <c>Everything64.dll</c>
/// keeps the app free of a native dependency to ship: all the DLL does is build this
/// buffer, post it, and parse the reply. The layouts follow <c>everything_ipc.h</c>.
/// </para>
/// <para>
/// The exchange is asynchronous. The query is sent to Everything's hidden window; it
/// returns at once, and Everything later <em>sends</em> the answer back to the window
/// named in the query as a <c>WM_COPYDATA</c> whose <c>dwData</c> is the id we chose. That
/// reply buffer only lives while the message is being handled, so
/// <see cref="TryReadReply"/> copies everything out before returning.
/// </para>
/// <para>
/// No window, no message is sent and nothing is armed: when Everything is not running the
/// caller is told so straight away and searches a folder itself.
/// </para>
/// </remarks>
public static class EverythingIpc
{
    public const int WmCopyData = 0x004A;

    private const nuint CopyDataQuery2W = 18;

    private const uint RequestName = 0x00000001;
    private const uint RequestPath = 0x00000002;
    private const uint RequestFullPathAndName = 0x00000004;
    private const uint RequestExtension = 0x00000008;
    private const uint RequestSize = 0x00000010;
    private const uint RequestDateCreated = 0x00000020;
    private const uint RequestDateModified = 0x00000040;

    private const uint ItemFolder = 0x1;
    private const uint ItemDrive = 0x2;

    /// <summary>What every query asks for: enough to draw a row and to act on it.</summary>
    public const uint DefaultRequest = RequestName | RequestPath | RequestSize | RequestDateModified;

    // Everything 1.4 and the 1.5 alpha register different window classes.
    private static readonly string[] WindowClasses =
        ["EVERYTHING_TASKBAR_NOTIFICATION", "EVERYTHING_TASKBAR_NOTIFICATION_(1.5a)"];

    /// <summary>Everything's IPC window, or zero when it is not running.</summary>
    public static IntPtr FindWindow()
    {
        foreach (string name in WindowClasses)
        {
            IntPtr hwnd = FindWindowW(name, null);
            if (hwnd != IntPtr.Zero) return hwnd;
        }

        return IntPtr.Zero;
    }

    public static bool IsRunning => FindWindow() != IntPtr.Zero;

    /// <summary>
    /// The QUERY2 buffer: seven DWORDs (reply window, reply id, search flags, offset,
    /// max results, request flags, sort) followed by the search text, null-terminated.
    /// </summary>
    public static byte[] BuildQuery(
        IntPtr replyWindow, uint replyId, string search, int maxResults, EverythingSort sort,
        uint request = DefaultRequest)
    {
        var buffer = new byte[7 * 4 + (search.Length + 1) * 2];
        var span = buffer.AsSpan();

        WriteUInt(span, 0, (uint)replyWindow.ToInt64());
        WriteUInt(span, 4, replyId);
        WriteUInt(span, 8, 0);
        WriteUInt(span, 12, 0);
        WriteUInt(span, 16, (uint)Math.Max(0, maxResults));
        WriteUInt(span, 20, request);
        WriteUInt(span, 24, (uint)sort);
        MemoryMarshal.AsBytes(search.AsSpan()).CopyTo(span[28..]);

        return buffer;
    }

    /// <summary>
    /// Hands a query to Everything. False when it is not running or did not accept it;
    /// the answer, if any, arrives later as <c>WM_COPYDATA</c> on <paramref name="replyWindow"/>.
    /// </summary>
    /// <remarks>
    /// <c>SendMessageTimeout</c> with abort-if-hung, so an Everything that has stopped
    /// responding costs the UI thread at most a second, never a freeze. Not
    /// <c>SMTO_BLOCK</c>: Everything may send its reply while this call is still waiting,
    /// and a thread blocked to sent messages would sit out the whole timeout instead of
    /// taking it. The caller must therefore be ready for the reply <em>before</em> sending.
    /// </remarks>
    public static unsafe bool SendQuery(
        IntPtr replyWindow, uint replyId, string search, int maxResults, EverythingSort sort)
    {
        IntPtr target = FindWindow();
        if (target == IntPtr.Zero) return false;

        byte[] query = BuildQuery(replyWindow, replyId, search, maxResults, sort);
        fixed (byte* data = query)
        {
            var copy = new CopyDataStruct
            {
                dwData = CopyDataQuery2W,
                cbData = (uint)query.Length,
                lpData = (IntPtr)data,
            };

            IntPtr sent = SendMessageTimeoutW(
                target, WmCopyData, replyWindow, (IntPtr)(&copy),
                SmtoAbortIfHung, 1000, out IntPtr accepted);

            return sent != IntPtr.Zero && accepted != IntPtr.Zero;
        }
    }

    /// <summary>
    /// Reads a <c>WM_COPYDATA</c> message's payload when it is a reply, copying it out of
    /// the sender's buffer. <paramref name="replyId"/> is the id the reply carries, so the
    /// caller can drop an answer to a query that has since been replaced.
    /// </summary>
    public static unsafe bool TryReadReply(IntPtr lParam, out uint replyId, out EverythingResult? result)
    {
        replyId = 0;
        result = null;
        if (lParam == IntPtr.Zero) return false;

        var copy = (CopyDataStruct*)lParam;
        if (copy->lpData == IntPtr.Zero || copy->cbData < 20) return false;

        replyId = (uint)copy->dwData;
        var data = new ReadOnlySpan<byte>((void*)copy->lpData, (int)copy->cbData);

        try
        {
            result = ParseList(data);
            return true;
        }
        catch (Exception)
        {
            // A reply we cannot read is treated as no reply; the caller falls back.
            return false;
        }
    }

    /// <summary>
    /// Parses an EVERYTHING_IPC_LIST2: five DWORDs (total, count, offset, request flags,
    /// sort), then per item a (flags, data offset) pair. Each item's data holds the
    /// requested properties in flag order -- strings as a DWORD length and the characters
    /// plus a terminator, sizes and dates as eight bytes.
    /// </summary>
    public static EverythingResult ParseList(ReadOnlySpan<byte> data)
    {
        uint total = ReadUInt(data, 0);
        uint count = ReadUInt(data, 4);
        uint request = ReadUInt(data, 12);

        var items = new List<EverythingItem>((int)Math.Min(count, 100_000));
        for (int i = 0; i < count; i++)
        {
            int header = 20 + i * 8;
            uint flags = ReadUInt(data, header);
            int at = (int)ReadUInt(data, header + 4);

            string name = string.Empty, directory = string.Empty;
            long size = 0;
            DateTime modified = DateTime.MinValue;

            if ((request & RequestName) != 0) name = ReadString(data, ref at);
            if ((request & RequestPath) != 0) directory = ReadString(data, ref at);
            if ((request & RequestFullPathAndName) != 0) ReadString(data, ref at);
            if ((request & RequestExtension) != 0) ReadString(data, ref at);
            if ((request & RequestSize) != 0) { size = ReadLong(data, at); at += 8; }
            if ((request & RequestDateCreated) != 0) at += 8;
            if ((request & RequestDateModified) != 0) { modified = FromFileTime(ReadLong(data, at)); at += 8; }

            bool isFolder = (flags & (ItemFolder | ItemDrive)) != 0;

            // A drive comes back as "C:" with no path; make it a root a panel can open.
            if ((flags & ItemDrive) != 0 && directory.Length == 0)
            {
                directory = name.EndsWith('\\') ? name : name + "\\";
                name = directory;
                directory = string.Empty;
            }

            items.Add(new EverythingItem(name, directory, isFolder, isFolder || size < 0 ? 0 : size, modified));
        }

        return new EverythingResult((int)Math.Min(total, int.MaxValue), items);
    }

    // ---------------------------------------------------------------- helpers

    private static string ReadString(ReadOnlySpan<byte> data, ref int at)
    {
        int length = (int)ReadUInt(data, at);
        at += 4;
        string text = new(MemoryMarshal.Cast<byte, char>(data.Slice(at, length * 2)));
        at += (length + 1) * 2;
        return text;
    }

    /// <summary>A FILETIME, or MinValue for the all-ones "unknown" Everything sends.</summary>
    private static DateTime FromFileTime(long value)
    {
        if (value <= 0 || value == long.MaxValue) return DateTime.MinValue;
        try { return DateTime.FromFileTimeUtc(value); }
        catch (ArgumentOutOfRangeException) { return DateTime.MinValue; }
    }

    private static uint ReadUInt(ReadOnlySpan<byte> data, int at) =>
        System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(data[at..]);

    private static long ReadLong(ReadOnlySpan<byte> data, int at) =>
        System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(data[at..]);

    private static void WriteUInt(Span<byte> data, int at, uint value) =>
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(data[at..], value);

    // ---------------------------------------------------------------- interop

    [StructLayout(LayoutKind.Sequential)]
    private struct CopyDataStruct
    {
        public nuint dwData;
        public uint cbData;
        public IntPtr lpData;
    }

    private const uint SmtoAbortIfHung = 0x0002;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowW(string? className, string? windowName);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessageTimeoutW(
        IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);
}
