using System.ComponentModel;
using System.Runtime.InteropServices;
using Explorer.Core.FileSystem;

namespace Explorer.Shell;

/// <summary>How a connect attempt ended.</summary>
public enum ConnectOutcome
{
    Connected,
    Cancelled,
    Failed,
}

public sealed record ConnectResult(ConnectOutcome Outcome, string? Error = null);

/// <summary>
/// Connecting to a share with other credentials, and mapping or disconnecting a network
/// drive, all through Windows' own dialogs.
/// </summary>
/// <remarks>
/// <para>
/// The app never sees a user name or a password. <c>WNetAddConnection3</c> with
/// <c>CONNECT_INTERACTIVE | CONNECT_PROMPT</c> puts up the same "Enter network credentials"
/// window File Explorer shows, with its own "remember my credentials" box, and the
/// credentials go from that window into the session's connection table and, if the user
/// ticks it, the Credential Manager. Once a server has a connection, every later listing,
/// copy and preview of it simply works, because they all go through the same table.
/// </para>
/// <para>
/// The connect runs on a thread of its own: after the dialog closes, Windows goes on to
/// make the connection, and against a server that has gone away that is the same 21 s
/// wait as any other question asked of it. The dialog is still owned by the main window,
/// so it opens in front of it.
/// </para>
/// </remarks>
public static class NetworkConnections
{
    /// <summary>
    /// The resource to connect to for <paramref name="path"/>: its share, or, for a bare
    /// server, the server's IPC$ -- which is what File Explorer connects to as well, and
    /// which then carries the credentials to every share on that server.
    /// </summary>
    public static string? ResourceFor(string path)
    {
        if (NetworkPaths.ShareOf(path) is { } share) return share;
        if (NetworkPaths.ServerOf(path) is { } server) return server + @"\IPC$";

        // A mapped drive: connect to the share it stands for. Connecting the drive letter
        // itself would fail, since it is already in the table.
        if (path.Length >= 2 && path[1] == ':') return NetworkPaths.RemoteNameOf(path[..2]);
        return null;
    }

    /// <summary>
    /// Asks Windows for credentials for the share holding <paramref name="path"/> and
    /// connects with them. Resolves on the caller's context once the connect is done.
    /// </summary>
    public static Task<ConnectResult> ConnectAsync(IntPtr owner, string path)
    {
        string? remote = ResourceFor(path);
        if (remote is null) return Task.FromResult(new ConnectResult(ConnectOutcome.Failed));

        var done = new TaskCompletionSource<ConnectResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var resource = new NetResource { Type = ResourceTypeDisk, RemoteName = remote };
                int status = WNetAddConnection3W(owner, ref resource, null, null,
                    ConnectInteractive | ConnectPrompt);

                done.TrySetResult(status switch
                {
                    0 => new ConnectResult(ConnectOutcome.Connected),
                    ErrorCancelled => new ConnectResult(ConnectOutcome.Cancelled),
                    _ => new ConnectResult(ConnectOutcome.Failed, new Win32Exception(status).Message),
                });
            }
            catch (Exception ex)
            {
                done.TrySetResult(new ConnectResult(ConnectOutcome.Failed, ex.Message));
            }
        })
        {
            IsBackground = true,
            Name = "Network connect",
        };

        // The credentials dialog is a window; its thread needs to be an STA.
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }

    /// <summary>
    /// Windows' "Map Network Drive" dialog. True when a drive was mapped. Modal on the
    /// caller's thread, as the dialog is designed to be: it shows its own progress.
    /// </summary>
    public static bool ShowMapDriveDialog(IntPtr owner) =>
        WNetConnectionDialog(owner, ResourceTypeDisk) == 0;

    /// <summary>
    /// Disconnects a mapped drive (<c>Z:</c>), forgetting it for the next sign-in as well.
    /// Not forced: a file open on it is a reason to refuse, which the message says.
    /// </summary>
    public static ConnectResult Disconnect(string drive)
    {
        if (drive.Length < 2 || drive[1] != ':') return new ConnectResult(ConnectOutcome.Failed);

        int status = WNetCancelConnection2W(drive[..2], ConnectUpdateProfile, false);
        return status == 0
            ? new ConnectResult(ConnectOutcome.Connected)
            : new ConnectResult(ConnectOutcome.Failed, new Win32Exception(status).Message);
    }

    // ---------------------------------------------------------------- interop

    private const int ResourceTypeDisk = 1;
    private const int ConnectUpdateProfile = 0x1;
    private const int ConnectInteractive = 0x8;
    private const int ConnectPrompt = 0x10;
    private const int ErrorCancelled = 1223;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NetResource
    {
        public int Scope;
        public int Type;
        public int DisplayType;
        public int Usage;
        public string? LocalName;
        public string? RemoteName;
        public string? Comment;
        public string? Provider;
    }

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetAddConnection3W(
        IntPtr owner, ref NetResource resource, string? password, string? userName, int flags);

    [DllImport("mpr.dll")]
    private static extern int WNetConnectionDialog(IntPtr owner, int type);

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetCancelConnection2W(string name, int flags, bool force);
}
