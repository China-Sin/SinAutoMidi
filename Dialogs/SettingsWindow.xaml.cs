using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using MidiAutoPlayer.Core;
using MidiAutoPlayer.Services;

namespace MidiAutoPlayer.Dialogs;

public partial class SettingsWindow : Window
{
    private readonly AppConfig _config;
    private readonly MidiSongData? _currentSong;
    private readonly KeyMapPreset _currentPreset;
    private readonly HashSet<int>? _enabledTrackIndices;
    private bool _isInitializing = true;
    private int _activeTab; // 0 = Playback, 1 = Hotkeys

    public double ResultSpeed { get; private set; }
    public int ResultTranspose { get; private set; }
    public int ResultOctaveShift { get; private set; }
    public int ResultCountdownSeconds { get; private set; }
    public NotePressMode ResultPressMode { get; private set; }
    public OutOfRangePolicy ResultOutOfRange { get; private set; }
    public bool ResultSkipDrums { get; private set; }
    public SemitonePolicy ResultSemitone { get; private set; }
    public bool ResultOnlyWhenGameFocused { get; private set; }
    public bool ResultAutoSmartTransposeBelowThreshold { get; private set; }
    public int ResultSmartTransposeThresholdPercent { get; private set; }
    public bool UserModifiedTransposeInDialog { get; private set; }
    public HotkeyConfig ResultHotkeys { get; private set; } = new();

    public SettingsWindow(
        AppConfig config,
        MidiSongData? currentSong,
        KeyMapPreset currentPreset,
        int currentTranspose,
        int currentOctaveShift,
        HashSet<int>? enabledTrackIndices,
        int initialTab = 0)
    {
        InitializeComponent();
        _config = config;
        _currentSong = currentSong;
        _currentPreset = currentPreset;
        _enabledTrackIndices = enabledTrackIndices;

        SourceInitialized += (_, _) =>
        {
            WindowBoundsHelper.SetImmersiveDarkTitleBar(new WindowInteropHelper(this).Handle, _config.IsDarkTheme);
        };

        // Load playback settings
        SldSpeed.Value = Math.Clamp(_config.Speed, 0.5, 2.0);
        TxtSpeedVal.Text = $"{SldSpeed.Value:0.00}x";

        SldTranspose.Value = Math.Clamp(currentTranspose, -12, 12);
        TxtTransposeVal.Text = ((int)Math.Round(SldTranspose.Value)).ToString("+#;-#;0");

        SelectComboByTag(CmbOctave, Math.Clamp(currentOctaveShift, -2, 2).ToString(), 2);
        SelectComboByTag(CmbCountdown, _config.CountdownSeconds.ToString(), 2);
        SelectComboByTag(CmbPressMode, ((int)_config.PressMode).ToString(), 0);
        SelectComboByTag(CmbOutOfRange, ((int)_config.OutOfRange).ToString(), 0);

        ChkSkipDrums.IsChecked = _config.SkipDrums;
        ChkNearestSemitone.IsChecked = _config.Semitone == SemitonePolicy.NearestNatural;
        ChkOnlyGameFocused.IsChecked = _config.OnlyWhenGameFocused;

        int threshold = Math.Clamp(_config.SmartTransposeThresholdPercent, 50, 99);
        SldHitRateThreshold.Value = threshold;
        UpdateThresholdLabel(threshold);
        ChkAutoSmartTranspose.IsChecked = _config.AutoSmartTransposeBelowThreshold;

        BtnSmartTranspose.IsEnabled = _currentSong != null;

        // Load hotkeys
        LoadHotkeysToBoxes(_config.Hotkeys);

        _isInitializing = false;
        UpdateHitRateHint();
        SwitchTab(initialTab);
    }

    private void SwitchTab(int idx)
    {
        _activeTab = idx;
        PanelPlayback.Visibility = idx == 0 ? Visibility.Visible : Visibility.Collapsed;
        PanelHotkeys.Visibility = idx == 1 ? Visibility.Visible : Visibility.Collapsed;
        BtnTabPlayback.Style = (Style)FindResource(idx == 0 ? "PrimaryButton" : "GhostButton");
        BtnTabHotkeys.Style = (Style)FindResource(idx == 1 ? "PrimaryButton" : "GhostButton");
        BtnReset.Content = idx == 0 ? "恢复默认演奏参数" : "恢复默认热键";
    }

    private void BtnTabPlayback_Click(object sender, RoutedEventArgs e) => SwitchTab(0);
    private void BtnTabHotkeys_Click(object sender, RoutedEventArgs e) => SwitchTab(1);

    private void SldSpeed_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (TxtSpeedVal != null) TxtSpeedVal.Text = $"{SldSpeed.Value:0.00}x";
    }

    private void SldTranspose_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (TxtTransposeVal != null)
            TxtTransposeVal.Text = ((int)Math.Round(SldTranspose.Value)).ToString("+#;-#;0");
        if (!_isInitializing)
        {
            UserModifiedTransposeInDialog = true;
            UpdateHitRateHint();
        }
    }

    private void SldHitRateThreshold_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        int threshold = (int)Math.Round(SldHitRateThreshold.Value);
        UpdateThresholdLabel(threshold);
        if (!_isInitializing) UpdateHitRateHint();
    }

    private void UpdateThresholdLabel(int threshold)
    {
        if (TxtHitRateThresholdVal != null)
            TxtHitRateThresholdVal.Text = $"{threshold}%";
        if (ChkAutoSmartTranspose != null)
            ChkAutoSmartTranspose.Content = $"切歌 / 换键位时，精确命中率低于 {threshold}% 自动开启智能移调";
    }

    private void Option_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitializing)
        {
            if (sender == CmbOctave) UserModifiedTransposeInDialog = true;
            UpdateHitRateHint();
        }
    }

    private void BtnSmartTranspose_Click(object sender, RoutedEventArgs e)
    {
        if (_currentSong == null) return;
        var opts = BuildPreviewOptions();
        var best = PitchMapper.FindBestTranspose(_currentSong, _currentPreset, opts);

        _isInitializing = true;
        SldTranspose.Value = Math.Clamp(best.TransposeSemitones, -12, 12);
        TxtTransposeVal.Text = best.TransposeSemitones.ToString("+#;-#;0");
        SelectComboByTag(CmbOctave, Math.Clamp(best.OctaveShift, -2, 2).ToString(), 2);
        _isInitializing = false;
        UserModifiedTransposeInDialog = true;

        var eval = PitchMapper.EvaluateHitRate(_currentSong, _currentPreset, BuildPreviewOptions());
        string detail = eval.FoldedHits > 0
            ? $"（原音域 {eval.InRangeHitPercent:0.0}% + 八度折返精确命中）"
            : string.Empty;
        TxtParamHint.Text = $"智能移调完成：推荐移调 {best.TransposeSemitones:+#;-#;0} 半音、八度 {best.OctaveShift:+#;-#;0}，精确命中率 {eval.ExactHitPercent:0.0}%{detail}（点击“保存并应用”后生效）";
    }

    private PlaybackOptions BuildPreviewOptions()
    {
        return new PlaybackOptions
        {
            Speed = SldSpeed.Value,
            TransposeSemitones = (int)Math.Round(SldTranspose.Value),
            OctaveShift = GetComboTagInt(CmbOctave, 0),
            CountdownSeconds = GetComboTagInt(CmbCountdown, 3),
            PressMode = (NotePressMode)GetComboTagInt(CmbPressMode, 0),
            OutOfRange = (OutOfRangePolicy)GetComboTagInt(CmbOutOfRange, 0),
            Semitone = ChkNearestSemitone.IsChecked == true ? SemitonePolicy.NearestNatural : SemitonePolicy.Ignore,
            SkipDrums = ChkSkipDrums.IsChecked == true,
            OnlyWhenGameFocused = ChkOnlyGameFocused.IsChecked == true,
            EnabledTrackIndices = _enabledTrackIndices
        };
    }

    private void UpdateHitRateHint()
    {
        if (TxtParamHint == null) return;
        int threshold = (int)Math.Round(SldHitRateThreshold.Value);
        if (_currentSong == null)
        {
            TxtParamHint.Text = $"提示：主界面会在精确命中率低于 {threshold}% 时建议开启智能移调；勾选上方开关可在切歌/换键位时自动移调。";
            return;
        }

        var opts = BuildPreviewOptions();
        var eval = PitchMapper.EvaluateHitRate(_currentSong, _currentPreset, opts);
        var best = PitchMapper.FindBestTranspose(_currentSong, _currentPreset, opts);
        string detail = eval.FoldedHits > 0
            ? $"（原音域 {eval.InRangeHitPercent:0.0}% + 八度折返精确命中）"
            : string.Empty;
        bool canImprove = best.ExactHitPercent > eval.ExactHitPercent + 0.05
            && (best.TransposeSemitones != opts.TransposeSemitones || best.OctaveShift != opts.OctaveShift);
        string suffix = eval.ExactHitPercent < threshold
            ? (canImprove
                ? $" · 低于阈值 {threshold}%，建议点击上方「⚡ 智能移调」（可提至 {best.ExactHitPercent:0.0}%）"
                : " · 已是当前键位最佳调性")
            : string.Empty;
        TxtParamHint.Text = $"《{_currentSong.Title}》在「{_currentPreset.Name}」下的精确命中率：{eval.ExactHitPercent:0.0}%{detail}{suffix}";
    }

    private void LoadHotkeysToBoxes(HotkeyConfig cfg)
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

    private void BtnReset_Click(object sender, RoutedEventArgs e)
    {
        if (_activeTab == 0)
        {
            _isInitializing = true;
            SldSpeed.Value = 1.0;
            TxtSpeedVal.Text = "1.00x";
            SldTranspose.Value = 0;
            TxtTransposeVal.Text = "0";
            SelectComboByTag(CmbOctave, "0", 2);
            SelectComboByTag(CmbCountdown, "3", 2);
            SelectComboByTag(CmbPressMode, "0", 0);
            SelectComboByTag(CmbOutOfRange, "0", 0);
            ChkSkipDrums.IsChecked = true;
            ChkNearestSemitone.IsChecked = true;
            ChkOnlyGameFocused.IsChecked = false;
            SldHitRateThreshold.Value = 85;
            UpdateThresholdLabel(85);
            ChkAutoSmartTranspose.IsChecked = false;
            _isInitializing = false;
            UserModifiedTransposeInDialog = true;
            UpdateHitRateHint();
        }
        else
        {
            LoadHotkeysToBoxes(new HotkeyConfig());
        }
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        ResultSpeed = Math.Round(SldSpeed.Value, 2);
        ResultTranspose = (int)Math.Round(SldTranspose.Value);
        ResultOctaveShift = GetComboTagInt(CmbOctave, 0);
        ResultCountdownSeconds = GetComboTagInt(CmbCountdown, 3);
        ResultPressMode = (NotePressMode)GetComboTagInt(CmbPressMode, 0);
        ResultOutOfRange = (OutOfRangePolicy)GetComboTagInt(CmbOutOfRange, 0);
        ResultSkipDrums = ChkSkipDrums.IsChecked == true;
        ResultSemitone = ChkNearestSemitone.IsChecked == true ? SemitonePolicy.NearestNatural : SemitonePolicy.Ignore;
        ResultOnlyWhenGameFocused = ChkOnlyGameFocused.IsChecked == true;
        ResultAutoSmartTransposeBelowThreshold = ChkAutoSmartTranspose.IsChecked == true;
        ResultSmartTransposeThresholdPercent = Math.Clamp((int)Math.Round(SldHitRateThreshold.Value), 50, 99);
        ResultHotkeys = new HotkeyConfig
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

    private static void SelectComboByTag(ComboBox cb, string tag, int fallbackIdx)
    {
        for (int i = 0; i < cb.Items.Count; i++)
        {
            if (cb.Items[i] is ComboBoxItem item && string.Equals(item.Tag?.ToString(), tag, StringComparison.Ordinal))
            {
                cb.SelectedIndex = i;
                return;
            }
        }
        if (cb.Items.Count > fallbackIdx) cb.SelectedIndex = fallbackIdx;
    }

    private static int GetComboTagInt(ComboBox cb, int fallback) =>
        cb.SelectedItem is ComboBoxItem item && int.TryParse(item.Tag?.ToString(), out int v) ? v : fallback;
}
