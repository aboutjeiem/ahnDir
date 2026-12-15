using System.Windows;
using System.Windows.Interop;
using Explorer.Shell;

namespace Explorer.App.Views;

/// <summary>Asks for one line of text; <see cref="Ask"/> returns it, or null when cancelled.</summary>
public partial class TextPromptWindow : Window
{
    public TextPromptWindow(string title, string label, string initial)
    {
        InitializeComponent();
        Title = title;
        PromptLabel.Text = label;
        AnswerBox.Text = initial;

        SourceInitialized += (_, _) =>
            WindowBackdrop.TrySetDarkTitleBar(new WindowInteropHelper(this).Handle, App.IsDark);
        Loaded += (_, _) =>
        {
            AnswerBox.Focus();
            AnswerBox.SelectAll();
        };
    }

    public string Answer => AnswerBox.Text.Trim();

    /// <summary>Shows the prompt over <paramref name="owner"/>; the trimmed answer, or null for Cancel or blank.</summary>
    public static string? Ask(Window owner, string title, string label, string initial)
    {
        var prompt = new TextPromptWindow(title, label, initial) { Owner = owner };
        return prompt.ShowDialog() == true && prompt.Answer.Length > 0 ? prompt.Answer : null;
    }

    private void Ok_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
