using System.Windows;
using System.Windows.Input;

namespace Emulator.App;

/// <summary>A one-field prompt, for naming a script on save.</summary>
public partial class PromptWindow : Window
{
    public string Answer => AnswerBox.Text;

    public PromptWindow(string title, string prompt, string initial = "")
    {
        InitializeComponent();

        Title = title;
        PromptText.Text = prompt;
        AnswerBox.Text = initial;

        Loaded += (_, _) =>
        {
            AnswerBox.Focus();
            AnswerBox.SelectAll();
        };
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
            OnOk(sender, e);
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
