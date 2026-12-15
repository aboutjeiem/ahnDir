using System;
using Explorer.Shell;

namespace Explorer.App.Operations;

/// <summary>
/// App-wide "is there something to paste" flag, updated only when the clipboard changes.
/// </summary>
/// <remarks>
/// The main window owns the listener registration and calls <see cref="Refresh"/> from its
/// <c>WM_CLIPBOARDUPDATE</c> hook. Panels subscribe to <see cref="Changed"/> to re-query
/// their Paste command, and unsubscribe when their tab is closed.
/// </remarks>
public static class ClipboardState
{
    private static bool _hasFiles;

    /// <summary>Raised on the UI thread when <see cref="HasFiles"/> flips.</summary>
    public static event EventHandler? Changed;

    public static bool HasFiles => _hasFiles;

    /// <summary>Re-reads the clipboard format list. Cheap: no clipboard lock is taken.</summary>
    public static void Refresh()
    {
        bool now = ClipboardWatcher.ContainsFiles();
        if (now == _hasFiles) return;

        _hasFiles = now;
        Changed?.Invoke(null, EventArgs.Empty);
    }
}
