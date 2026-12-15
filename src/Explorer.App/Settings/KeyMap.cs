using System.Collections.Generic;
using System.Windows.Input;

namespace Explorer.App.Settings;

/// <summary>Panel actions whose key depends on the <see cref="KeyScheme"/>.</summary>
public enum PanelKeyAction
{
    None,
    Refresh,
    SwitchPanel,
    CopyToOtherPanel,
    MoveToOtherPanel,
    NewFolder,
    Delete,
    DeletePermanently,
    Rename,
}

/// <summary>
/// The shortcuts the user picks for themselves on the settings page. Each is stored as a
/// gesture string in <see cref="AppSettings"/>, and an empty one is switched off.
/// </summary>
public enum ChosenShortcut
{
    OpenTerminal,
    CopyToOtherPanel,
    MoveToOtherPanel,
    Search,
    Backup,
}

/// <summary>
/// The one place that knows which function key does what in each scheme.
/// </summary>
/// <remarks>
/// Kept as a pure function so both the window and the panel views resolve keys the same
/// way, and so the mapping can be checked without a keyboard. Keys that mean the same in
/// both schemes (Enter, Backspace, Ctrl+C ...) stay where they were.
/// </remarks>
public static class KeyMap
{
    public static PanelKeyAction Resolve(KeyScheme scheme, Key key, ModifierKeys modifiers)
    {
        bool shift = (modifiers & ModifierKeys.Shift) != 0;
        bool ctrl = (modifiers & ModifierKeys.Control) != 0;
        bool alt = (modifiers & ModifierKeys.Alt) != 0;
        if (alt) return PanelKeyAction.None;

        if (scheme == KeyScheme.Commander)
        {
            return key switch
            {
                Key.F5 when !ctrl && !shift => PanelKeyAction.CopyToOtherPanel,
                Key.F6 when !ctrl && shift => PanelKeyAction.Rename,
                Key.F6 when !ctrl => PanelKeyAction.MoveToOtherPanel,
                Key.F7 when !ctrl => PanelKeyAction.NewFolder,
                Key.F8 when !ctrl && shift => PanelKeyAction.DeletePermanently,
                Key.F8 when !ctrl => PanelKeyAction.Delete,
                Key.R when ctrl && !shift => PanelKeyAction.Refresh,
                Key.Tab when !ctrl => PanelKeyAction.SwitchPanel,
                _ => PanelKeyAction.None,
            };
        }

        return key switch
        {
            Key.F5 when !ctrl && !shift => PanelKeyAction.Refresh,
            Key.F6 when !ctrl && !shift => PanelKeyAction.SwitchPanel,
            _ => PanelKeyAction.None,
        };
    }

    // ---------------------------------------------------------------- reference list

    /// <summary>One line of the shortcut list the settings window shows.</summary>
    public sealed record ShortcutInfo(string Gesture, string Action, string Section);

    /// <summary>
    /// Every shortcut, as a list to read, in the language the app is set to.
    /// </summary>
    /// <remarks>
    /// The scheme-dependent half is *derived* by asking <see cref="Resolve"/> about each
    /// key it could answer for, rather than written out a second time. A hand-kept list
    /// would be wrong the first time a key moved; this one cannot disagree with the code
    /// that actually handles the keystroke.
    /// <para>
    /// The gestures stay as they are: a key is called F5 and Ctrl in every language, and
    /// what Windows prints on the key is not ours to translate.
    /// </para>
    /// </remarks>
    public static IReadOnlyList<ShortcutInfo> Describe(
        KeyScheme scheme, IReadOnlyDictionary<ChosenShortcut, string>? chosen = null)
    {
        var lines = new List<ShortcutInfo>();
        string functionKeys = Loc.Text("S_Keys_Section_Function");

        foreach (var key in SchemeKeys)
        {
            var plain = Resolve(scheme, key, ModifierKeys.None);

            foreach (var modifiers in SchemeModifiers)
            {
                var action = Resolve(scheme, key, modifiers);
                if (action == PanelKeyAction.None) continue;

                // Several of the mappings ignore Shift, so the shifted key resolves to the
                // same action as the bare one. Listing it twice would read as two
                // shortcuts; it is one that tolerates a modifier.
                if (modifiers != ModifierKeys.None && action == plain) continue;

                lines.Add(new ShortcutInfo(Gesture(key, modifiers), Name(action), functionKeys));
            }
        }

        foreach (var (gesture, actionKey, sectionKey) in Fixed)
            lines.Add(new ShortcutInfo(gesture, Loc.Text(actionKey), Loc.Text(sectionKey)));

        if (chosen is not null)
        {
            foreach (var (action, gesture) in chosen)
            {
                if (string.IsNullOrWhiteSpace(gesture)) continue;
                lines.Add(new ShortcutInfo(gesture, Name(action), Loc.Text(Section(action))));
            }
        }

        return lines;
    }

    /// <summary>
    /// What already uses this key press, or null when nothing does.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Asked before a shortcut is recorded, because the configurable one is checked ahead
    /// of everything else in the window's key handler: binding it to Ctrl+C would not sit
    /// alongside Copy, it would replace it, and the user would be left with a file manager
    /// that cannot copy and no hint as to why.
    /// </para>
    /// <para>
    /// Built from the same places the shortcuts really live -- <see cref="Resolve"/> for
    /// the function keys of the scheme in force, and the fixed list the reference page is
    /// printed from -- so a key that moves is still found here. The last block is for the
    /// handful that one gesture string cannot express: a range of keys, and the keys that
    /// exist twice on a keyboard.
    /// </para>
    /// </remarks>
    public static string? FindConflict(
        KeyScheme scheme, Key key, ModifierKeys modifiers,
        IReadOnlyDictionary<ChosenShortcut, string>? chosen = null, ChosenShortcut? except = null)
    {
        var action = Resolve(scheme, key, modifiers);
        if (action != PanelKeyAction.None) return Name(action);

        // The chosen shortcuts are all tested ahead of the rest, in a fixed order, so two of
        // them on one key would leave the second unreachable. The one being recorded is
        // left out: pressing its own key again is not a clash.
        if (chosen is not null)
        {
            foreach (var (other, gesture) in chosen)
            {
                if (other == except) continue;
                if (MatchesGesture(gesture, key, modifiers)) return Name(other);
            }
        }

        foreach (var (gesture, actionKey, _) in Fixed)
        {
            if (MatchesGesture(gesture, key, modifiers)) return Loc.Text(actionKey);
        }

        if (modifiers == ModifierKeys.Control)
        {
            if (key is Key.OemPlus or Key.Add) return Loc.Text("S_Act_ZoomIn");
            if (key is Key.OemMinus or Key.Subtract) return Loc.Text("S_Act_ZoomOut");
            if (key is Key.D0 or Key.NumPad0) return Loc.Text("S_Act_ZoomReset");
            if (key is >= Key.D1 and <= Key.D9) return Loc.Text("S_Act_GoToTab");
        }

        if (modifiers == (ModifierKeys.Control | ModifierKeys.Shift)
            && key is >= Key.D1 and <= Key.D6)
        {
            return Loc.Text("S_Act_ChangeView");
        }

        return null;
    }

    /// <summary>
    /// Formats a key press into a canonical gesture string (e.g. "Ctrl+Shift+T", "F12"),
    /// or returns null when the key is a bare modifier.
    /// </summary>
    public static string? FormatGesture(Key key, ModifierKeys modifiers)
    {
        if (key is Key.None
            or Key.LeftCtrl or Key.RightCtrl
            or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift
            or Key.LWin or Key.RWin
            or Key.System)
        {
            return null;
        }

        // Plain keys without Ctrl/Alt are only accepted for function keys (F1..F24),
        // so normal typing or navigation keys like Enter, Space, Backspace or letters
        // are not accidentally bound without a modifier.
        bool isFunctionKey = key is >= Key.F1 and <= Key.F24;
        if ((modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) == 0 && !isFunctionKey)
            return null;

        var parts = new List<string>(4);
        if ((modifiers & ModifierKeys.Control) != 0) parts.Add("Ctrl");
        if ((modifiers & ModifierKeys.Alt) != 0) parts.Add("Alt");
        if ((modifiers & ModifierKeys.Shift) != 0) parts.Add("Shift");
        parts.Add(FormatKeyName(key));

        return string.Join("+", parts);
    }

    /// <summary>
    /// Parses a stored gesture string (e.g. "Ctrl+Shift+T" or "Ctrl+`") and checks whether
    /// it matches the current key and modifiers.
    /// </summary>
    public static bool MatchesGesture(string? gesture, Key key, ModifierKeys modifiers)
    {
        if (!TryParseGesture(gesture, out Key targetKey, out ModifierKeys targetModifiers))
            return false;

        return key == targetKey && modifiers == targetModifiers;
    }

    public static bool TryParseGesture(string? gesture, out Key key, out ModifierKeys modifiers)
    {
        key = Key.None;
        modifiers = ModifierKeys.None;

        if (string.IsNullOrWhiteSpace(gesture)) return false;

        string[] tokens = gesture.Split('+', System.StringSplitOptions.RemoveEmptyEntries | System.StringSplitOptions.TrimEntries);
        if (tokens.Length == 0) return false;

        for (int i = 0; i < tokens.Length - 1; i++)
        {
            switch (tokens[i].ToUpperInvariant())
            {
                case "CTRL":
                case "CONTROL":
                    modifiers |= ModifierKeys.Control;
                    break;
                case "ALT":
                    modifiers |= ModifierKeys.Alt;
                    break;
                case "SHIFT":
                    modifiers |= ModifierKeys.Shift;
                    break;
                default:
                    return false;
            }
        }

        return TryParseKeyName(tokens[^1], out key);
    }

    private static string FormatKeyName(Key key) => key switch
    {
        >= Key.D0 and <= Key.D9 => ((char)('0' + (key - Key.D0))).ToString(),
        Key.OemTilde => "`",
        Key.OemMinus => "-",
        Key.OemPlus => "=",
        Key.OemOpenBrackets => "[",
        Key.OemCloseBrackets => "]",
        Key.OemPipe => "\\",
        Key.OemSemicolon => ";",
        Key.OemQuotes => "'",
        Key.OemComma => ",",
        Key.OemPeriod => ".",
        Key.OemQuestion => "/",
        _ => key.ToString(),
    };

    private static bool TryParseKeyName(string token, out Key key)
    {
        if (token.Length == 1 && token[0] is >= '0' and <= '9')
        {
            key = Key.D0 + (token[0] - '0');
            return true;
        }

        key = token switch
        {
            "`" or "~" => Key.OemTilde,
            "-" => Key.OemMinus,
            "=" or "+" => Key.OemPlus,
            "[" => Key.OemOpenBrackets,
            "]" => Key.OemCloseBrackets,
            "\\" => Key.OemPipe,
            ";" => Key.OemSemicolon,
            "'" => Key.OemQuotes,
            "," => Key.OemComma,
            "." => Key.OemPeriod,
            "/" => Key.OemQuestion,
            _ => System.Enum.TryParse(token, ignoreCase: true, out Key parsed) ? parsed : Key.None,
        };

        return key != Key.None;
    }

    private static readonly Key[] SchemeKeys =
        [Key.F5, Key.F6, Key.F7, Key.F8, Key.F9, Key.R, Key.Tab];

    private static readonly ModifierKeys[] SchemeModifiers =
        [ModifierKeys.None, ModifierKeys.Shift, ModifierKeys.Control];

    private static string Gesture(Key key, ModifierKeys modifiers)
    {
        string prefix = modifiers switch
        {
            ModifierKeys.Shift => "Shift+",
            ModifierKeys.Control => "Ctrl+",
            _ => string.Empty,
        };

        return prefix + key;
    }

    private static string Name(PanelKeyAction action) => action switch
    {
        PanelKeyAction.Refresh => Loc.Text("S_Act_Refresh"),
        PanelKeyAction.SwitchPanel => Loc.Text("S_Act_SwitchPanel"),
        PanelKeyAction.CopyToOtherPanel => Loc.Text("S_Act_CopyOther"),
        PanelKeyAction.MoveToOtherPanel => Loc.Text("S_Act_MoveOther"),
        PanelKeyAction.NewFolder => Loc.Text("S_Act_NewFolder"),
        PanelKeyAction.Delete => Loc.Text("S_Act_Delete"),
        PanelKeyAction.DeletePermanently => Loc.Text("S_Act_DeletePermanently"),
        PanelKeyAction.Rename => Loc.Text("S_Act_Rename"),
        _ => action.ToString(),
    };

    public static string Name(ChosenShortcut action) => action switch
    {
        ChosenShortcut.OpenTerminal => Loc.Text("S_Act_OpenTerminal"),
        ChosenShortcut.CopyToOtherPanel => Loc.Text("S_Act_CopyOther"),
        ChosenShortcut.MoveToOtherPanel => Loc.Text("S_Act_MoveOther"),
        ChosenShortcut.Search => Loc.Text("S_Act_Search"),
        ChosenShortcut.Backup => Loc.Text("S_Act_Backup"),
        _ => action.ToString(),
    };

    private static string Section(ChosenShortcut action) => action switch
    {
        ChosenShortcut.OpenTerminal => "S_Keys_Section_Navigation",
        ChosenShortcut.Search => "S_Keys_Section_Finding",
        _ => "S_Keys_Section_Files",
    };

    /// <summary>
    /// The keys that mean the same whichever scheme is in force, as (gesture, action key,
    /// section key).
    /// </summary>
    private static readonly (string Gesture, string Action, string Section)[] Fixed =
    [
        ("Enter", "S_Act_Open", "S_Keys_Section_Navigation"),
        ("Backspace", "S_Act_Up", "S_Keys_Section_Navigation"),
        ("Alt+Up", "S_Act_Up", "S_Keys_Section_Navigation"),
        ("Alt+Left", "S_Act_Back", "S_Keys_Section_Navigation"),
        ("Alt+Right", "S_Act_Forward", "S_Keys_Section_Navigation"),
        ("Alt+D", "S_Act_EditPath", "S_Keys_Section_Navigation"),
        ("Ctrl+L", "S_Act_EditPath", "S_Keys_Section_Navigation"),
        ("F4", "S_Act_EditPath", "S_Keys_Section_Navigation"),
        ("Space", "S_Act_QuickLook", "S_Keys_Section_Navigation"),
        ("Alt+Enter", "S_Act_Properties", "S_Keys_Section_Navigation"),

        ("Ctrl+C", "S_Act_Copy", "S_Keys_Section_Files"),
        ("Ctrl+Shift+C", "S_Act_CopyPath", "S_Keys_Section_Files"),
        ("Ctrl+X", "S_Act_Cut", "S_Keys_Section_Files"),
        ("Ctrl+V", "S_Act_Paste", "S_Keys_Section_Files"),
        ("Ctrl+A", "S_Act_SelectAll", "S_Keys_Section_Files"),
        ("F2", "S_Act_Rename", "S_Keys_Section_Files"),
        ("Ctrl+M", "S_Act_BatchRename", "S_Keys_Section_Files"),
        ("Ctrl+D", "S_Act_Duplicate", "S_Keys_Section_Files"),
        ("Delete", "S_Act_Delete", "S_Keys_Section_Files"),
        ("Shift+Delete", "S_Act_DeletePermanently", "S_Keys_Section_Files"),
        ("Ctrl+Shift+N", "S_Act_NewFolder", "S_Keys_Section_Files"),
        ("Ctrl+H", "S_Act_OperationHistory", "S_Keys_Section_Files"),

        ("Ctrl+T", "S_Act_NewTab", "S_Keys_Section_Tabs"),
        ("Ctrl+W", "S_Act_CloseTab", "S_Keys_Section_Tabs"),
        ("Ctrl+Tab", "S_Act_NextTab", "S_Keys_Section_Tabs"),
        ("Ctrl+Shift+Tab", "S_Act_PrevTab", "S_Keys_Section_Tabs"),
        ("Ctrl+1 ... Ctrl+9", "S_Act_GoToTab", "S_Keys_Section_Tabs"),
        ("Ctrl+Shift+1 ... Ctrl+Shift+6", "S_Act_ChangeView", "S_Keys_Section_Tabs"),
        ("Ctrl+Right", "S_Act_OpenInOther", "S_Keys_Section_Tabs"),
        ("Ctrl+Plus", "S_Act_ZoomIn", "S_Keys_Section_Tabs"),
        ("Ctrl+Minus", "S_Act_ZoomOut", "S_Keys_Section_Tabs"),
        ("Ctrl+0", "S_Act_ZoomReset", "S_Keys_Section_Tabs"),

        ("Ctrl+F", "S_Act_FilterPanel", "S_Keys_Section_Finding"),
        ("Ctrl+Shift+F", "S_Act_FilterAll", "S_Keys_Section_Finding"),
        ("Esc", "S_Act_ClearFilter", "S_Keys_Section_Finding"),
        ("Ctrl+B", "S_Act_Bookmark", "S_Keys_Section_Finding"),
    ];
}
