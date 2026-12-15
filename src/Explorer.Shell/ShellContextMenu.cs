using System.Runtime.InteropServices;
using Explorer.Shell.Interop;
using static Explorer.Shell.Interop.ContextMenuNative;

namespace Explorer.Shell;

/// <summary>One of the app's own commands (or a submenu / separator), merged into the native menu.</summary>
public sealed record ShellMenuCommand(
    int Id,
    string Text,
    bool Enabled = true,
    bool Checked = false,
    bool IsSeparator = false,
    IReadOnlyList<ShellMenuCommand>? Children = null)
{
    public static ShellMenuCommand Separator { get; } = new(0, string.Empty, IsSeparator: true);
}

/// <summary>What to show and where.</summary>
public sealed class ShellMenuRequest
{
    /// <summary>Owner window. Must be the window whose message hook calls
    /// <see cref="ShellContextMenu.TryHandleMenuMessage"/>.</summary>
    public required IntPtr OwnerWindow { get; init; }

    /// <summary>
    /// Selected items, all in the same folder. Empty means the folder background menu
    /// for <see cref="Folder"/> (New, Paste, Properties of the folder ...).
    /// </summary>
    public IReadOnlyList<string> Items { get; init; } = [];

    /// <summary>The folder the panel shows. Used for the background menu and as the working directory.</summary>
    public required string Folder { get; init; }

    public int ScreenX { get; init; }
    public int ScreenY { get; init; }

    /// <summary>Shift held: include extended verbs ("Copy as path", "Open PowerShell here" ...).</summary>
    public bool Extended { get; init; }

    /// <summary>App commands merged into the menu.</summary>
    public IReadOnlyList<ShellMenuCommand> Commands { get; init; } = [];

    /// <summary>
    /// Called with the canonical verb ("rename", "delete", "open" ...) of the chosen shell
    /// item before it is invoked. Return true when the app handled it itself, which
    /// suppresses the shell's own handling.
    /// </summary>
    public Func<string, bool>? InterceptVerb { get; init; }
}

public enum ShellMenuOutcome
{
    /// <summary>Dismissed without a choice.</summary>
    Cancelled,

    /// <summary>One of <see cref="ShellMenuRequest.Commands"/> was chosen; see <see cref="ShellMenuResult.CommandId"/>.</summary>
    Command,

    /// <summary>A shell verb was chosen and <see cref="ShellMenuRequest.InterceptVerb"/> took it.</summary>
    Intercepted,

    /// <summary>A shell verb was chosen and handed to its handler.</summary>
    Invoked,

    /// <summary>A handler was invoked and reported failure.</summary>
    Failed,

    /// <summary>The menu could not be built at all; the caller may show its own instead.</summary>
    Unavailable,
}

public readonly record struct ShellMenuResult(ShellMenuOutcome Outcome, int CommandId = 0, string? Verb = null);

/// <summary>
/// The native Windows shell context menu: the same <c>IContextMenu</c> File Explorer
/// shows, including third-party extensions (7-Zip, TortoiseGit, Defender, Send to).
/// </summary>
/// <remarks>
/// <para>
/// Everything here runs on the UI thread. That is not a shortcut: the menu needs an STA
/// with a message loop, its handlers own-draw into our window, and
/// <c>TrackPopupMenuEx</c> runs a modal loop on the calling thread anyway. Nothing is
/// built ahead of time -- the handlers are loaded when the user right-clicks and released
/// when the menu closes, so the shell extensions cost nothing while the app is idle.
/// </para>
/// <para>
/// Command ids are split in two ranges: <see cref="FirstShellId"/>..<see cref="LastShellId"/>
/// belong to the shell handlers, everything from <see cref="FirstAppId"/> up is ours. That
/// is how the result of a single <c>TrackPopupMenuEx</c> call is routed.
/// </para>
/// </remarks>
public static class ShellContextMenu
{
    private const uint FirstShellId = 1;
    private const uint LastShellId = 0x7FFF;
    private const uint FirstAppId = 0x8000;

    private const int WmDrawItem = 0x002B;
    private const int WmMeasureItem = 0x002C;
    private const int WmInitMenuPopup = 0x0117;
    private const int WmMenuChar = 0x0120;

    // The menu currently on screen, if any. Only ever touched on the UI thread.
    private static IContextMenu2? _active2;
    private static IContextMenu3? _active3;

    /// <summary>
    /// Forwards the messages that owner-drawn and lazily populated submenus depend on.
    /// Call from the owner window's message hook; returns false when no menu is open.
    /// </summary>
    public static bool TryHandleMenuMessage(int msg, IntPtr wParam, IntPtr lParam, out IntPtr result)
    {
        result = IntPtr.Zero;
        if (_active2 is null && _active3 is null) return false;

        if (msg is not (WmInitMenuPopup or WmDrawItem or WmMeasureItem or WmMenuChar)) return false;

        try
        {
            if (_active3 is not null)
            {
                if (_active3.HandleMenuMsg2((uint)msg, wParam, lParam, out result) == 0) return true;
            }
            else if (_active2 is not null && msg != WmMenuChar)
            {
                if (_active2.HandleMenuMsg((uint)msg, wParam, lParam) == 0)
                {
                    // WM_DRAWITEM and WM_MEASUREITEM report "handled" by returning TRUE.
                    result = msg is WmDrawItem or WmMeasureItem ? new IntPtr(1) : IntPtr.Zero;
                    return true;
                }
            }
        }
        catch (Exception)
        {
            // A misbehaving extension must not take the window procedure down.
        }

        return false;
    }

    /// <summary>Shows the menu and runs whatever was picked. Blocks until the menu closes.</summary>
    public static ShellMenuResult Show(ShellMenuRequest request)
    {
        var pidls = new List<IntPtr>();
        IContextMenu? menu = null;
        IntPtr hmenu = IntPtr.Zero;

        try
        {
            menu = request.Items.Count > 0
                ? CreateItemMenu(request.OwnerWindow, request.Items, pidls)
                : CreateBackgroundMenu(request.OwnerWindow, request.Folder, pidls);

            if (menu is null) return new ShellMenuResult(ShellMenuOutcome.Unavailable);

            hmenu = CreatePopupMenu();
            if (hmenu == IntPtr.Zero) return new ShellMenuResult(ShellMenuOutcome.Unavailable);

            uint flags = CmfExplore;
            if (request.Items.Count > 0) flags |= CmfCanRename;
            if (request.Extended) flags |= CmfExtendedVerbs;

            if (menu.QueryContextMenu(hmenu, 0, FirstShellId, LastShellId, flags) < 0)
                return new ShellMenuResult(ShellMenuOutcome.Unavailable);

            InsertAppCommands(hmenu, request.Commands, atTop: request.Items.Count == 0);

            _active3 = menu as IContextMenu3;
            _active2 = _active3 is null ? menu as IContextMenu2 : null;

            WindowBackdrop.TrySyncWindowDarkMode(request.OwnerWindow);

            uint chosen;
            try
            {
                chosen = TrackPopupMenuEx(hmenu, TpmReturnCmd | TpmRightButton,
                    request.ScreenX, request.ScreenY, request.OwnerWindow, IntPtr.Zero);
            }
            finally
            {
                _active2 = null;
                _active3 = null;
            }

            if (chosen == 0) return new ShellMenuResult(ShellMenuOutcome.Cancelled);

            if (chosen >= FirstAppId)
                return new ShellMenuResult(ShellMenuOutcome.Command, (int)(chosen - FirstAppId));

            uint offset = chosen - FirstShellId;
            string? verb = GetVerb(menu, offset);

            if (verb is not null && request.InterceptVerb?.Invoke(verb) == true)
                return new ShellMenuResult(ShellMenuOutcome.Intercepted, Verb: verb);

            bool ok = Invoke(menu, new IntPtr(offset), IntPtr.Zero, request);
            return new ShellMenuResult(ok ? ShellMenuOutcome.Invoked : ShellMenuOutcome.Failed, Verb: verb);
        }
        catch (Exception)
        {
            return new ShellMenuResult(ShellMenuOutcome.Failed);
        }
        finally
        {
            if (hmenu != IntPtr.Zero) DestroyMenu(hmenu);
            ShellItemFactory.Release(menu);
            foreach (var pidl in pidls) Marshal.FreeCoTaskMem(pidl);
        }
    }

    /// <summary>
    /// Runs a verb on items without showing a menu -- "properties" for Alt+Enter, for
    /// example. Items must share a parent folder.
    /// </summary>
    public static bool InvokeVerb(IntPtr owner, IReadOnlyList<string> items, string verb)
    {
        if (items.Count == 0) return false;

        var pidls = new List<IntPtr>();
        IContextMenu? menu = null;
        IntPtr hmenu = IntPtr.Zero;
        IntPtr verbA = IntPtr.Zero;

        try
        {
            menu = CreateItemMenu(owner, items, pidls);
            if (menu is null) return false;

            // Many handlers only know their verbs once QueryContextMenu has run.
            hmenu = CreatePopupMenu();
            if (menu.QueryContextMenu(hmenu, 0, FirstShellId, LastShellId, CmfNormal) < 0) return false;

            verbA = Marshal.StringToCoTaskMemAnsi(verb);
            var request = new ShellMenuRequest { OwnerWindow = owner, Folder = Path.GetDirectoryName(items[0]) ?? items[0] };
            return Invoke(menu, verbA, verb, request);
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            if (verbA != IntPtr.Zero) Marshal.FreeCoTaskMem(verbA);
            if (hmenu != IntPtr.Zero) DestroyMenu(hmenu);
            ShellItemFactory.Release(menu);
            foreach (var pidl in pidls) Marshal.FreeCoTaskMem(pidl);
        }
    }

    /// <summary>
    /// Builds the menu without showing it and returns the canonical verbs on it, top level
    /// only. For diagnostics and tests: it exercises the same binding and
    /// <c>QueryContextMenu</c>/<c>GetCommandString</c> path as <see cref="Show"/>.
    /// </summary>
    public static IReadOnlyList<string> ListVerbs(IntPtr owner, string folder, IReadOnlyList<string> items)
    {
        var verbs = new List<string>();
        var pidls = new List<IntPtr>();
        IContextMenu? menu = null;
        IntPtr hmenu = IntPtr.Zero;

        try
        {
            menu = items.Count > 0
                ? CreateItemMenu(owner, items, pidls)
                : CreateBackgroundMenu(owner, folder, pidls);
            if (menu is null) return verbs;

            hmenu = CreatePopupMenu();
            uint flags = CmfExplore | (items.Count > 0 ? CmfCanRename : 0);
            if (menu.QueryContextMenu(hmenu, 0, FirstShellId, LastShellId, flags) < 0) return verbs;

            int count = GetMenuItemCount(hmenu);
            for (int i = 0; i < count; i++)
            {
                var info = new MenuItemInfo { cbSize = Marshal.SizeOf<MenuItemInfo>(), fMask = MiimId | MiimFType };
                if (!GetMenuItemInfoW(hmenu, (uint)i, true, ref info)) continue;
                if ((info.fType & MftSeparator) != 0 || info.wID < FirstShellId || info.wID > LastShellId) continue;

                string? verb = GetVerb(menu, info.wID - FirstShellId);
                if (verb is not null) verbs.Add(verb);
            }
        }
        catch (Exception)
        {
            // Diagnostics only; an empty list is the failure signal.
        }
        finally
        {
            if (hmenu != IntPtr.Zero) DestroyMenu(hmenu);
            ShellItemFactory.Release(menu);
            foreach (var pidl in pidls) Marshal.FreeCoTaskMem(pidl);
        }

        return verbs;
    }

    // ---------------------------------------------------------------- building

    /// <summary>
    /// Menu for selected items, obtained from their parent folder with
    /// <c>GetUIObjectOf</c> -- the same call File Explorer makes, so the same handlers load.
    /// </summary>
    private static IContextMenu? CreateItemMenu(IntPtr owner, IReadOnlyList<string> paths, List<IntPtr> pidls)
    {
        IntPtr first = Parse(paths[0]);
        if (first == IntPtr.Zero) return null;
        pidls.Add(first);

        if (SHBindToParent(first, in IidShellFolder, out object? parentObject, out IntPtr firstChild) != 0 ||
            parentObject is not IShellFolder parent)
        {
            ShellItemFactory.Release(parentObject);
            return null;
        }

        try
        {
            var children = new List<IntPtr>(paths.Count) { firstChild };
            string? parentDirectory = Path.GetDirectoryName(paths[0]);

            for (int i = 1; i < paths.Count; i++)
            {
                // GetUIObjectOf takes child ids of one folder; anything elsewhere is skipped.
                if (!string.Equals(Path.GetDirectoryName(paths[i]), parentDirectory, StringComparison.OrdinalIgnoreCase))
                    continue;

                IntPtr pidl = Parse(paths[i]);
                if (pidl == IntPtr.Zero) continue;

                pidls.Add(pidl);
                children.Add(ILFindLastID(pidl));
            }

            int hr = parent.GetUIObjectOf(owner, (uint)children.Count, children.ToArray(),
                in IidContextMenu, IntPtr.Zero, out object? menu);

            if (hr == 0 && menu is IContextMenu contextMenu) return contextMenu;

            ShellItemFactory.Release(menu);
            return null;
        }
        finally
        {
            ShellItemFactory.Release(parent);
        }
    }

    /// <summary>Menu for the empty area of a folder: New, Paste, Properties and so on.</summary>
    private static IContextMenu? CreateBackgroundMenu(IntPtr owner, string folderPath, List<IntPtr> pidls)
    {
        IntPtr pidl = Parse(folderPath);
        if (pidl == IntPtr.Zero) return null;
        pidls.Add(pidl);

        if (SHBindToObject(IntPtr.Zero, pidl, IntPtr.Zero, in IidShellFolder, out object? folderObject) != 0 ||
            folderObject is not IShellFolder folder)
        {
            ShellItemFactory.Release(folderObject);
            return null;
        }

        try
        {
            int hr = folder.CreateViewObject(owner, in IidContextMenu, out object? menu);
            if (hr == 0 && menu is IContextMenu contextMenu) return contextMenu;

            ShellItemFactory.Release(menu);
            return null;
        }
        finally
        {
            ShellItemFactory.Release(folder);
        }
    }

    private static IntPtr Parse(string path)
    {
        try
        {
            return SHParseDisplayName(path, IntPtr.Zero, out IntPtr pidl, 0, out _) == 0 ? pidl : IntPtr.Zero;
        }
        catch (Exception)
        {
            return IntPtr.Zero;
        }
    }

    /// <summary>
    /// Adds the app's commands. For items they go after the first group (Open, Open
    /// with ...), so the default verb stays first, as in File Explorer. For the background
    /// they go on top.
    /// </summary>
    private static void InsertAppCommands(IntPtr hmenu, IReadOnlyList<ShellMenuCommand> commands, bool atTop)
    {
        if (commands.Count == 0) return;

        int count = GetMenuItemCount(hmenu);
        int position = 0;
        if (!atTop)
        {
            int separator = FindFirstSeparator(hmenu, count);
            position = separator >= 0 ? separator + 1 : count;
        }

        bool appended = position >= count;

        if (appended && count > 0)
            InsertMenuW(hmenu, (uint)position++, MfByPosition | MfSeparator, UIntPtr.Zero, null);

        position = PopulateAppCommands(hmenu, commands, position);

        if (!appended)
            InsertMenuW(hmenu, (uint)position, MfByPosition | MfSeparator, UIntPtr.Zero, null);
    }

    private static int PopulateAppCommands(IntPtr hmenu, IReadOnlyList<ShellMenuCommand> commands, int position)
    {
        foreach (var command in commands)
        {
            if (command.IsSeparator)
            {
                InsertMenuW(hmenu, (uint)position++, MfByPosition | MfSeparator, UIntPtr.Zero, null);
                continue;
            }

            if (command.Children is { Count: > 0 } children)
            {
                IntPtr sub = CreatePopupMenu();
                if (sub == IntPtr.Zero) continue;

                PopulateAppCommands(sub, children, 0);
                uint subFlags = MfByPosition | MfPopup | MfString | (command.Enabled ? 0 : MfGrayed);
                if (InsertMenuW(hmenu, (uint)position, subFlags, new UIntPtr(unchecked((ulong)sub.ToInt64())), command.Text))
                    position++;
                else
                    DestroyMenu(sub);
                continue;
            }

            uint flags = MfByPosition | MfString
                         | (command.Enabled ? 0 : MfGrayed)
                         | (command.Checked ? MfChecked : 0);
            InsertMenuW(hmenu, (uint)position++, flags, new UIntPtr(FirstAppId + (uint)command.Id), command.Text);
        }

        return position;
    }

    private static int FindFirstSeparator(IntPtr hmenu, int count)
    {
        for (int i = 0; i < count; i++)
        {
            var info = new MenuItemInfo { cbSize = Marshal.SizeOf<MenuItemInfo>(), fMask = MiimFType };
            if (GetMenuItemInfoW(hmenu, (uint)i, true, ref info) && (info.fType & MftSeparator) != 0)
                return i;
        }

        return -1;
    }

    // ---------------------------------------------------------------- invoking

    private static string? GetVerb(IContextMenu menu, uint offset)
    {
        const int capacity = 256;
        IntPtr buffer = Marshal.AllocCoTaskMem(capacity * 2);
        try
        {
            Marshal.WriteInt16(buffer, 0);
            int hr = menu.GetCommandString(new UIntPtr(offset), GcsVerbW, IntPtr.Zero, buffer, capacity);
            if (hr != 0) return null;

            string? verb = Marshal.PtrToStringUni(buffer);
            return string.IsNullOrEmpty(verb) ? null : verb.ToLowerInvariant();
        }
        catch (Exception)
        {
            // Some handlers throw for ids they do not own a verb for. That is not an error.
            return null;
        }
        finally
        {
            Marshal.FreeCoTaskMem(buffer);
        }
    }

    private static bool Invoke(IContextMenu menu, IntPtr verbA, IntPtr verbW, ShellMenuRequest request)
        => InvokeCore(menu, verbA, verbW == IntPtr.Zero ? verbA : verbW, request);

    private static bool Invoke(IContextMenu menu, IntPtr verbA, string verbW, ShellMenuRequest request)
    {
        IntPtr unicode = Marshal.StringToCoTaskMemUni(verbW);
        try
        {
            return InvokeCore(menu, verbA, unicode, request);
        }
        finally
        {
            Marshal.FreeCoTaskMem(unicode);
        }
    }

    private static bool InvokeCore(IContextMenu menu, IntPtr verbA, IntPtr verbW, ShellMenuRequest request)
    {
        IntPtr directory = Marshal.StringToCoTaskMemUni(request.Folder);
        try
        {
            uint mask = CmicMaskUnicode | CmicMaskPtInvoke;
            if ((GetKeyState(VkShift) & 0x8000) != 0) mask |= CmicMaskShiftDown;
            if ((GetKeyState(VkControl) & 0x8000) != 0) mask |= CmicMaskControlDown;

            var info = new CmInvokeCommandInfoEx
            {
                cbSize = Marshal.SizeOf<CmInvokeCommandInfoEx>(),
                fMask = mask,
                hwnd = request.OwnerWindow,
                lpVerb = verbA,
                lpVerbW = verbW,
                lpDirectoryW = directory,
                nShow = SwShowNormal,
                ptInvokeX = request.ScreenX,
                ptInvokeY = request.ScreenY,
            };

            return menu.InvokeCommand(ref info) == 0;
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            Marshal.FreeCoTaskMem(directory);
        }
    }

    private const int VkShift = 0x10;
    private const int VkControl = 0x11;

    [DllImport("user32.dll")]
    private static extern short GetKeyState(int nVirtKey);
}
