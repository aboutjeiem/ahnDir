using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using Explorer.App.Settings;
using Explorer.App.ViewModels;

namespace Explorer.App.Views;

/// <summary>
/// The settings window: one page per category, every answer applied as it is clicked.
/// </summary>
/// <remarks>
/// <para>
/// There is no OK and no Cancel, and nothing is staged: each control writes straight
/// through to <see cref="MainViewModel"/>, whose setters save <c>settings.json</c>
/// themselves. A dialog that collected answers and applied them on OK would need a second
/// copy of every setting and could not show the user what a view setting actually looks
/// like, which is the whole reason this window is modeless.
/// </para>
/// <para>
/// The checkboxes bind two-way to the view model and need nothing here. The two groups of
/// radio buttons do: the panel layout is generated from one shared list, and the key scheme
/// is exposed as a read-only pair of flags, so both are set in code and synced back when
/// something outside this window changes them -- the layout also has a toolbar menu.
/// </para>
/// </remarks>
public partial class SettingsWindow : Window
{
    private readonly MainViewModel _viewModel;

    /// <summary>Set while this window is writing the radios, so the echo is ignored.</summary>
    private bool _syncing;

    public SettingsWindow(MainViewModel viewModel)
    {
        _viewModel = viewModel;

        InitializeComponent();
        DataContext = viewModel;

        BuildLayoutOptions();
        BuildChosenShortcutRows();
        SyncKeyScheme();
        SyncLanguage();
        SyncText();

        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        Loc.Changed += SyncText;
        Closed += (_, _) =>
        {
            viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            Loc.Changed -= SyncText;
        };
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MainViewModel.Layout):
                SyncLayout();
                break;

            case nameof(MainViewModel.KeyScheme):
                SyncKeyScheme();
                SyncShortcuts();
                break;

            case nameof(MainViewModel.TerminalShortcut):
            case nameof(MainViewModel.CopyToOtherShortcut):
            case nameof(MainViewModel.MoveToOtherShortcut):
            case nameof(MainViewModel.SearchShortcut):
            case nameof(MainViewModel.BackupShortcut):
                SyncShortcuts();
                break;

            case nameof(MainViewModel.Language):
                SyncLanguage();
                break;
        }
    }

    // ---------------------------------------------------------------- layout

    private void BuildLayoutOptions()
    {
        var style = (Style)FindResource("SettingsRadioStyle");

        // Rebuilt wholesale when the language changes, with the echo suppressed: adding a
        // radio that starts checked raises Checked, which would otherwise read as the user
        // picking the layout that is already in force.
        _syncing = true;
        LayoutOptions.Children.Clear();

        foreach (var (layout, key) in MainViewModel.LayoutChoices)
        {
            // The diagram first, then the words: the picture is what the eye picks the
            // layout from, and the sentence is there to settle which one it is.
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(LayoutGlyph.Create(layout, 24, 17));
            row.Children.Add(new TextBlock
            {
                Text = Loc.Text(key),
                Margin = new Thickness(10, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            });

            var radio = new RadioButton
            {
                Content = row,
                GroupName = "PanelLayout",
                Style = style,
                Tag = layout,
                IsChecked = _viewModel.Layout == layout,
            };

            radio.Checked += Layout_Checked;
            LayoutOptions.Children.Add(radio);
        }

        _syncing = false;
    }

    private void Layout_Checked(object sender, RoutedEventArgs e)
    {
        if (_syncing) return;
        if (sender is RadioButton { Tag: PanelLayout layout }) _viewModel.SetLayout(layout);
    }

    private void SyncLayout()
    {
        _syncing = true;
        try
        {
            foreach (var child in LayoutOptions.Children)
            {
                if (child is RadioButton { Tag: PanelLayout layout } radio)
                    radio.IsChecked = _viewModel.Layout == layout;
            }
        }
        finally
        {
            _syncing = false;
        }
    }

    // ---------------------------------------------------------------- language

    private void Language_Checked(object sender, RoutedEventArgs e)
    {
        if (_syncing) return;

        _viewModel.Language =
            ReferenceEquals(sender, LanguageKoreanRadio) ? AppLanguage.Korean :
            ReferenceEquals(sender, LanguageEnglishRadio) ? AppLanguage.English :
            AppLanguage.System;
    }

    private void SyncLanguage()
    {
        _syncing = true;
        try
        {
            var language = _viewModel.Language;
            LanguageSystemRadio.IsChecked = language == AppLanguage.System;
            LanguageEnglishRadio.IsChecked = language == AppLanguage.English;
            LanguageKoreanRadio.IsChecked = language == AppLanguage.Korean;
        }
        finally
        {
            _syncing = false;
        }
    }

    /// <summary>
    /// Re-reads everything this window words itself, after a language change.
    /// </summary>
    /// <remarks>
    /// The labels in XAML follow the dictionary on their own. These three do not: the
    /// layout options are built in code, the shortcut list is generated, and the footer is
    /// a sentence with a path in it.
    /// </remarks>
    private void SyncText()
    {
        BuildLayoutOptions();
        SyncShortcuts();
        StorePath.Text = Loc.Format("S_Settings_StoredIn", SettingsStore.FilePath);
    }

    // ---------------------------------------------------------------- shortcuts

    private void KeyScheme_Checked(object sender, RoutedEventArgs e)
    {
        if (_syncing) return;

        _viewModel.KeyScheme = ReferenceEquals(sender, CommanderKeysRadio)
            ? KeyScheme.Commander
            : KeyScheme.Windows;
    }

    private void SyncKeyScheme()
    {
        _syncing = true;
        try
        {
            bool commander = _viewModel.IsCommanderKeys;
            CommanderKeysRadio.IsChecked = commander;
            WindowsKeysRadio.IsChecked = !commander;
        }
        finally
        {
            _syncing = false;
        }
    }

    /// <summary>
    /// Rebuilds the reference list for the scheme in force, since the function-key half of
    /// it is derived from <see cref="KeyMap.Resolve"/> rather than written out. The rows of
    /// chosen shortcuts are re-read with it, since they change on the same occasions.
    /// </summary>
    private void SyncShortcuts()
    {
        if (Resources["ShortcutGroups"] is CollectionViewSource source)
            source.Source = KeyMap.Describe(_viewModel.KeyScheme, _viewModel.ChosenShortcuts);

        foreach (var row in _chosenRows.Values) row.Sync(this);
    }

    // ---------------------------------------------------------------- chosen shortcuts

    /// <summary>The controls of one chosen-shortcut row.</summary>
    internal sealed class ShortcutRow
    {
        public required ChosenShortcut Action { get; init; }
        public required TextBlock Label { get; init; }
        public required Border Pill { get; init; }
        public required TextBlock KeyText { get; init; }
        public required Button ChangeButton { get; init; }
        public required Button ClearButton { get; init; }

        public void Sync(SettingsWindow window)
        {
            string gesture = window._viewModel.GetShortcut(Action);
            bool recording = window._recording == Action;

            Label.Text = KeyMap.Name(Action);
            KeyText.Text = recording ? Loc.Text("S_Settings_ShortcutRecord")
                : string.IsNullOrWhiteSpace(gesture) ? Loc.Text("S_Settings_ShortcutNone")
                : gesture;
            Pill.SetResourceReference(Border.BorderBrushProperty, recording ? "AccentBrush" : "CardStrokeBrush");
            ClearButton.Visibility = string.IsNullOrWhiteSpace(gesture) ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    private readonly Dictionary<ChosenShortcut, ShortcutRow> _chosenRows = [];

    /// <summary>The shortcut waiting for a key press, or null when none is.</summary>
    private ChosenShortcut? _recording;

    internal IReadOnlyDictionary<ChosenShortcut, ShortcutRow> ChosenRows => _chosenRows;

    private void BuildChosenShortcutRows()
    {
        var buttonStyle = (Style)FindResource("BreadcrumbButtonStyle");
        var textStyle = (Style)FindResource("BodyTextStyle");

        foreach (var action in Enum.GetValues<ChosenShortcut>())
        {
            int rowIndex = ChosenShortcutRows.RowDefinitions.Count;
            ChosenShortcutRows.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var label = new TextBlock
            {
                Style = textStyle,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 3, 12, 3),
            };

            var keyText = new TextBlock { Style = textStyle, HorizontalAlignment = HorizontalAlignment.Center };
            var pill = new Border
            {
                Padding = new Thickness(10, 4, 10, 4),
                CornerRadius = new CornerRadius(5),
                MinWidth = 130,
                BorderThickness = new Thickness(1),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 3, 0, 3),
                Child = keyText,
            };
            pill.SetResourceReference(Border.BackgroundProperty, "SubtleHoverBrush");

            var change = new Button
            {
                Style = buttonStyle,
                Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            change.SetResourceReference(ContentControl.ContentProperty, "S_Settings_ShortcutChange");
            change.Click += (_, _) => ToggleRecording(action);

            var clear = new Button
            {
                Style = buttonStyle,
                Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(4, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            clear.SetResourceReference(ContentControl.ContentProperty, "S_Settings_ShortcutClear");
            clear.Click += (_, _) =>
            {
                StopRecording();
                _viewModel.SetShortcut(action, string.Empty);
            };

            Place(label, rowIndex, 0);
            Place(pill, rowIndex, 1);
            Place(change, rowIndex, 2);
            Place(clear, rowIndex, 3);

            var row = new ShortcutRow
            {
                Action = action,
                Label = label,
                Pill = pill,
                KeyText = keyText,
                ChangeButton = change,
                ClearButton = clear,
            };
            _chosenRows[action] = row;
            row.Sync(this);
        }
    }

    private void Place(UIElement element, int row, int column)
    {
        Grid.SetRow(element, row);
        Grid.SetColumn(element, column);
        ChosenShortcutRows.Children.Add(element);
    }

    /// <summary>Change starts listening for a key; pressing it again stops.</summary>
    internal void ToggleRecording(ChosenShortcut action)
    {
        bool wasThis = _recording == action;
        StopRecording();
        if (wasThis) return;

        _recording = action;
        _chosenRows[action].Sync(this);
        _chosenRows[action].ChangeButton.Focus();
    }

    private void StopRecording()
    {
        if (_recording is not { } action) return;

        _recording = null;
        ShortcutWarning.Visibility = Visibility.Collapsed;
        _chosenRows[action].Sync(this);
    }

    /// <summary>
    /// Takes a key press for the shortcut being recorded. Returns false when there was
    /// nothing to record, or when something else already uses that key -- which the page
    /// then says, and keeps listening.
    /// </summary>
    internal bool TryRecord(Key key, ModifierKeys modifiers)
    {
        if (_recording is not { } action) return false;
        if (KeyMap.FormatGesture(key, modifiers) is not { } gesture) return false;

        // The chosen shortcuts are checked before everything else in the window's key
        // handler, so one that is already taken would not share the key -- it would
        // quietly take it.
        if (KeyMap.FindConflict(_viewModel.KeyScheme, key, modifiers, _viewModel.ChosenShortcuts, action) is { } owner)
        {
            ShortcutWarning.Text = Loc.Format("S_Settings_ShortcutTaken", gesture, owner);
            ShortcutWarning.Visibility = Visibility.Visible;
            return false;
        }

        StopRecording();
        _viewModel.SetShortcut(action, gesture);
        return true;
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_recording is not null)
        {
            Key key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (key == Key.Escape) StopRecording();
            else TryRecord(key, Keyboard.Modifiers);

            e.Handled = true;
            return;
        }

        if (e.Key != Key.Escape) return;

        Close();
        e.Handled = true;
    }
}
