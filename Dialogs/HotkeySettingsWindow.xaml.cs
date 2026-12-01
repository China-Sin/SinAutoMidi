using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MidiAutoPlayer.Core;
using MidiAutoPlayer.Services;

namespace MidiAutoPlayer.Dialogs;

public partial class HotkeySettingsWindow : Window
{
    public HotkeyConfig ResultConfig { get; private set; }

    public HotkeySettingsWindow(HotkeyConfig current)
    {
        InitializeComponent();
        ResultConfig = new HotkeyConfig
        {
            PlayPause = current.PlayPause,
            EmergencyStop = current.EmergencyStop,
            PrevSong = current.PrevSong,
            NextSong = current.NextSong,
            ToggleFloatingBar = current.ToggleFloatingBar
        };
        LoadToBoxes(ResultConfig);
    }

    private void LoadToBoxes(HotkeyConfig cfg)
    {
        TxtPlayPause.Text = cfg.PlayPause;
        TxtStop.Text = cfg.EmergencyStop;
        TxtPrev.Text = cfg.PrevSong;
        TxtNext.Text = cfg.NextSong;
        TxtFloat.Text = cfg.ToggleFloatingBar;
    }

    private void HotkeyBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        e.Handled = true;
        if (sender is not TextBox box) return;

        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Escape)
        {
            box.Text = string.Empty;
            return;
        }
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
            return;

        int vk = KeyInterop.VirtualKeyFromKey(key);
        if (vk <= 0) return;

        var parts = new List<string>();
        var mods = Keyboard.Modifiers;
        if (mods.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (mods.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (mods.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        parts.Add(MidiAutoPlayer.Core.KeyBinding.VkToDisplayName((ushort)vk));

        string spec = string.Join("+", parts);
        if (MidiAutoPlayer.Core.KeyBinding.TryParseKeySpec(spec, out _, out _, out _, out _, out var norm))
        {
            box.Text = norm;
        }
    }

    private void BtnReset_Click(object sender, RoutedEventArgs e) => LoadToBoxes(new HotkeyConfig());
    private void BtnCancel_Click(object sender, RoutedEventArgs e) { DialogResult = false; Close(); }

    private void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        ResultConfig = new HotkeyConfig
        {
            PlayPause = TxtPlayPause.Text.Trim(),
            EmergencyStop = TxtStop.Text.Trim(),
            PrevSong = TxtPrev.Text.Trim(),
            NextSong = TxtNext.Text.Trim(),
            ToggleFloatingBar = TxtFloat.Text.Trim()
        };
        DialogResult = true;
        Close();
    }
}
