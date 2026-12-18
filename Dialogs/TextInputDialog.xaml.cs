using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using MidiAutoPlayer.Services;

namespace MidiAutoPlayer.Dialogs;

public partial class TextInputDialog : Window
{
    public string InputText => TxtInput.Text.Trim();

    public TextInputDialog(string title, string prompt, string initial = "", bool isDarkTheme = true)
    {
        InitializeComponent();
        Title = title;
        TxtPrompt.Text = prompt;
        TxtInput.Text = initial;
        SourceInitialized += (_, _) =>
        {
            WindowBoundsHelper.SetImmersiveDarkTitleBar(new WindowInteropHelper(this).Handle, isDarkTheme);
        };
        Loaded += (_, _) =>
        {
            TxtInput.Focus();
            TxtInput.SelectAll();
        };
    }

    private void TxtInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { DialogResult = true; Close(); }
        else if (e.Key == Key.Escape) { DialogResult = false; Close(); }
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e) { DialogResult = false; Close(); }
    private void BtnOk_Click(object sender, RoutedEventArgs e) { DialogResult = true; Close(); }
}
