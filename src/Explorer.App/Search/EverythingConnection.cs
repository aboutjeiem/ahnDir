using System.Windows.Interop;
using Explorer.Shell;

namespace Explorer.App.Search;

/// <summary>
/// A message-only window that receives Everything's answers, turning the IPC's
/// send-then-reply exchange into one awaitable call.
/// </summary>
/// <remarks>
/// <para>
/// Owned by the search window and disposed with it, so nothing exists while search is
/// closed. It lives on the UI thread, which is where Everything's reply is delivered.
/// </para>
/// <para>
/// Every query gets a fresh reply id. A reply carrying any other id is an answer to a
/// query the user has already typed past, and is dropped rather than shown.
/// </para>
/// </remarks>
public sealed class EverythingConnection : IDisposable
{
    /// <summary>How long to wait for an answer before treating Everything as absent.</summary>
    private static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(3);

    private const uint ReplyIdBase = 0x41680000;

    private readonly HwndSource _window;
    private uint _sequence;
    private uint _pendingId;
    private TaskCompletionSource<EverythingResult?>? _pending;

    public EverythingConnection()
    {
        // HWND_MESSAGE parent: a window that only receives messages, never shows.
        _window = new HwndSource(new HwndSourceParameters("ahnDir.Everything")
        {
            ParentWindow = new IntPtr(-3),
            WindowStyle = 0,
        });
        _window.AddHook(WndProc);
    }

    /// <summary>
    /// Asks Everything; null when it is not running, refused the query or did not answer
    /// in time -- the caller then searches a folder instead.
    /// </summary>
    public async Task<EverythingResult?> QueryAsync(
        string search, int maxResults, EverythingSort sort, CancellationToken ct)
    {
        // Whatever was waiting is superseded; let it finish as "no answer".
        _pending?.TrySetResult(null);

        uint id = ReplyIdBase | (++_sequence & 0xFFFF);
        var pending = new TaskCompletionSource<EverythingResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingId = id;
        _pending = pending;

        // Registered before sending: the reply may arrive while the send is still waiting.
        if (!EverythingIpc.SendQuery(_window.Handle, id, search, maxResults, sort))
        {
            Clear(pending);
            return null;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ReplyTimeout);
        using (timeout.Token.Register(() => pending.TrySetResult(null)))
        {
            var result = await pending.Task;
            Clear(pending);
            return result;
        }
    }

    private void Clear(TaskCompletionSource<EverythingResult?> pending)
    {
        if (!ReferenceEquals(_pending, pending)) return;
        _pending = null;
        _pendingId = 0;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != EverythingIpc.WmCopyData) return IntPtr.Zero;

        if (EverythingIpc.TryReadReply(lParam, out uint id, out var result)
            && id == _pendingId && _pending is { } pending)
        {
            pending.TrySetResult(result);
        }

        handled = true;
        return new IntPtr(1);
    }

    public void Dispose()
    {
        _pending?.TrySetResult(null);
        _window.RemoveHook(WndProc);
        _window.Dispose();
    }
}
