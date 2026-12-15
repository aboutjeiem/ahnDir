using System.Diagnostics;

namespace Explorer.Shell;

/// <summary>
/// Launching files and folders through the shell.
/// </summary>
/// <remarks>
/// <c>UseShellExecute</c> covers "open with the default handler" without any COM. The
/// native context menu lives in <see cref="ShellContextMenu"/>, copy/move/delete in
/// <c>FileOperations</c>.
/// <para>
/// Every method is async because <c>ShellExecute</c> can block for a surprisingly long
/// time -- a cold-started handler, an offline cloud file, a dead network path.
/// </para>
/// </remarks>
public static class ShellActions
{
    /// <summary>Opens a file or folder with its default handler.</summary>
    public static Task<bool> OpenAsync(string path) => Task.Run(() =>
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true,
            });
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    });

    /// <summary>
    /// Opens the Windows "Open with" picker for a file and launches the chosen app.
    /// </summary>
    /// <remarks>
    /// <c>SHOpenWithDialog</c> rather than <c>rundll32 shell32.dll,OpenAs_RunDLL</c>: the
    /// rundll32 route takes the path as an unquoted command-line tail, so names with
    /// spaces or commas can break it, and it starts a second process for nothing. The
    /// dialog is modal, so it runs on its own STA thread to keep the window painting.
    /// </remarks>
    public static Task<bool> OpenWithAsync(string path, IntPtr owner = default)
    {
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var thread = new Thread(() =>
        {
            try
            {
                Interop.ShellItemFactory.EnsureComInitializedSta();

                var info = new Interop.OpenAsInfo
                {
                    pcszFile = path,
                    pcszClass = null,
                    oaifInFlags = Interop.ContextMenuNative.OaifAllowRegistration
                                  | Interop.ContextMenuNative.OaifRegisterExt
                                  | Interop.ContextMenuNative.OaifExec,
                };

                // S_OK when an app was picked and launched; cancelling returns a failure HRESULT.
                completion.SetResult(Interop.ContextMenuNative.SHOpenWithDialog(owner, ref info) == 0);
            }
            catch (Exception)
            {
                completion.SetResult(false);
            }
        })
        {
            Name = "OpenWith",
            IsBackground = true,
        };

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        return completion.Task;
    }

    /// <summary>
    /// Shows the shell Properties sheet for one or more items in the same folder. Must be
    /// called on the UI thread; the shell opens the sheet on a thread of its own and
    /// returns at once.
    /// </summary>
    public static bool ShowProperties(IntPtr owner, IReadOnlyList<string> items)
        => ShellContextMenu.InvokeVerb(owner, items, "properties");

    /// <summary>Opens File Explorer with the item selected.</summary>
    public static Task<bool> RevealAsync(string path) => Task.Run(() =>
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = "/select,\"" + path + "\"",
                UseShellExecute = true,
            });
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    });

    /// <summary>Opens a terminal in the given directory.</summary>
    public static Task<bool> OpenTerminalAsync(string directory) => Task.Run(() =>
    {
        // Windows Terminal's default profile often pins startingDirectory to %USERPROFILE%,
        // which ignores ProcessStartInfo.WorkingDirectory unless -d is passed explicitly.
        // Trailing backslashes (such as "D:\") are stripped or doubled before the closing
        // quote so wt's command-line parser does not read \" as an escaped quote.
        string cleanDir = directory.TrimEnd('\\');
        if (cleanDir.EndsWith(':')) cleanDir += "\\\\";

        foreach (var (exe, args) in new (string Exe, string? Args)[]
        {
            ("wt.exe", $"-d \"{cleanDir}\""),
            ("powershell.exe", null),
        })
        {
            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = exe,
                    WorkingDirectory = directory,
                    UseShellExecute = true,
                };
                if (args is not null) startInfo.Arguments = args;

                using var process = Process.Start(startInfo);
                return true;
            }
            catch (Exception)
            {
                // Try the next one.
            }
        }

        return false;
    });
}
