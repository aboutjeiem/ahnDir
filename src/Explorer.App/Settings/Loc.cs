using System;
using System.Globalization;
using System.Windows;

namespace Explorer.App.Settings;

/// <summary>Which language the app's own words are in.</summary>
public enum AppLanguage
{
    /// <summary>Follow the language Windows is set to.</summary>
    System,

    English,
    Korean,
}

/// <summary>
/// The app's own words, and the one place that swaps them.
/// </summary>
/// <remarks>
/// <para>
/// Built exactly like the palette, and for the same reason: one merged dictionary holds
/// every string, <see cref="Apply"/> swaps it for the other language's, and every piece of
/// XAML reads its text with <c>DynamicResource</c>, so the live visual tree simply
/// re-renders. No restart, no reloaded windows, and no second copy of the UI.
/// </para>
/// <para>
/// Text composed in code -- the status line, the menus built on click -- cannot use
/// DynamicResource, so it calls <see cref="Text"/> and listens to <see cref="Changed"/> to
/// rebuild. That is the whole reason this class is here rather than being a plain lookup.
/// </para>
/// <para>
/// Anything Windows words stays as Windows words: the native context menu, shell type
/// names, drive labels, Properties, and the text of a shell error. Translating those here
/// would make the app disagree with File Explorer on the same machine.
/// </para>
/// </remarks>
public static class Loc
{
    /// <summary>What the user chose, which may be <see cref="AppLanguage.System"/>.</summary>
    public static AppLanguage Current { get; private set; } = AppLanguage.System;

    /// <summary>Raised after the dictionary has been swapped, for text composed in code.</summary>
    public static event Action? Changed;

    /// <summary>Turns <see cref="AppLanguage.System"/> into the language actually used.</summary>
    public static AppLanguage Resolve(AppLanguage language)
    {
        if (language != AppLanguage.System) return language;

        return string.Equals(CultureInfo.CurrentUICulture.TwoLetterISOLanguageName, "ko", StringComparison.OrdinalIgnoreCase)
            ? AppLanguage.Korean
            : AppLanguage.English;
    }

    /// <summary>
    /// Swaps the string dictionary. Safe to call with the language already in force.
    /// </summary>
    public static void Apply(AppLanguage language)
    {
        Current = language;

        if (Application.Current is not { } app) return;

        var merged = app.Resources.MergedDictionaries;

        // Drop whichever strings file is already merged, wherever it sits. Leaving both in
        // would let the loser's keys show through wherever the winner is missing one,
        // which is worse than an obvious hole.
        for (int i = merged.Count - 1; i >= 0; i--)
        {
            string? source = merged[i].Source?.OriginalString;
            if (source is not null && source.Contains("Themes/Strings.", StringComparison.OrdinalIgnoreCase))
                merged.RemoveAt(i);
        }

        merged.Add(new ResourceDictionary { Source = new Uri(FileFor(Resolve(language)), UriKind.Relative) });

        Changed?.Invoke();
    }

    public static string FileFor(AppLanguage resolved) =>
        resolved == AppLanguage.Korean ? "Themes/Strings.ko.xaml" : "Themes/Strings.en.xaml";

    /// <summary>
    /// The string for a key, or the key itself when it is missing.
    /// </summary>
    /// <remarks>
    /// Returning the key rather than empty text is deliberate: a missing string then shows
    /// up as <c>S_Tip_Settings</c> on the button instead of a blank one, which is the
    /// difference between noticing it and shipping it.
    /// </remarks>
    public static string Text(string key) => Find(key) ?? key;

    /// <summary>The string for a key, or null when it is missing.</summary>
    public static string? Find(string key) => Application.Current?.TryFindResource(key) as string;

    public static string Format(string key, params object?[] args) =>
        string.Format(CultureInfo.CurrentCulture, Text(key), args);
}
