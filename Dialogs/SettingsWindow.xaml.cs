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
    private readonly OnlineLibraryService _onlineService;
    private readonly WebDavSyncService _webDavService;
    private readonly IReadOnlyList<string> _knownLocalPaths;
    private readonly MidiSongData? _currentSong;
    private readonly KeyMapPreset _currentPreset;
    private readonly HashSet<int>? _enabledTrackIndices;
    private readonly int _currentTranspose;
    private readonly int _currentOctaveShift;
    private readonly double _currentSpeed;
    private bool _isInitializing = true;
    private int _activeTab; // 0 = Playback, 1 = Hotkeys, 2 = Online Sources, 3 = WebDAV

    public int ResultCountdownSeconds { get; private set; }
    public NotePressMode ResultPressMode { get; private set; }
    public OutOfRangePolicy ResultOutOfRange { get; private set; }
    public bool ResultSkipDrums { get; private set; }
    public SemitonePolicy ResultSemitone { get; private set; }
    public bool ResultOnlyWhenGameFocused { get; private set; }
    public bool ResultAutoSmartTransposeBelowThreshold { get; private set; }
    public int ResultSmartTransposeThresholdPercent { get; private set; }
    public int ResultChordSpreadMs { get; private set; }
    public int ResultHumanizeMs { get; private set; }
    public int ResultSameKeyGapMs { get; private set; } = 12;
    public double ResultFloatingBarOpacity { get; private set; } = 0.92;
    public HotkeyConfig ResultHotkeys { get; private set; } = new();
    public bool OnlineSourcesChanged { get; private set; }
    public bool WebDavSyncedLibrary { get; private set; }

    public SettingsWindow(
        AppConfig config,
        OnlineLibraryService onlineService,
        WebDavSyncService webDavService,
        IReadOnlyList<string> knownLocalPaths,
        MidiSongData? currentSong,
        KeyMapPreset currentPreset,
        double currentSpeed,
        int currentTranspose,
        int currentOctaveShift,
        HashSet<int>? enabledTrackIndices,
        int initialTab = 0)
    {
        InitializeComponent();
        _config = config;
        _onlineService = onlineService;
        _webDavService = webDavService;
        _knownLocalPaths = knownLocalPaths;
        _currentSong = currentSong;
        _currentPreset = currentPreset;
        _currentSpeed = currentSpeed;
        _currentTranspose = currentTranspose;
        _currentOctaveShift = currentOctaveShift;
        _enabledTrackIndices = enabledTrackIndices;

        SourceInitialized += (_, _) =>
        {
            WindowBoundsHelper.SetImmersiveDarkTitleBar(new WindowInteropHelper(this).Handle, _config.IsDarkTheme);
        };

        // Load global playback settings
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
        PanelHitRateThreshold.Visibility = _config.AutoSmartTransposeBelowThreshold ? Visibility.Visible : Visibility.Collapsed;

        SldChordSpread.Value = Math.Clamp(_config.ChordSpreadMs, 0, 25);
        SldHumanize.Value = Math.Clamp(_config.HumanizeMs, 0, 15);
        SldSameKeyGap.Value = Math.Clamp(_config.SameKeyGapMs, 4, 40);
        UpdateTimingTuningLabels();

        SldFloatingOpacity.Value = Math.Clamp(_config.FloatingBarOpacity, 0.25, 1.0);
        TxtFloatingOpacityVal.Text = $"{(int)Math.Round(SldFloatingOpacity.Value * 100)}%";

        // Load hotkeys
        LoadHotkeysToBoxes(_config.Hotkeys);

        // Load Online sources summary
        RefreshOnlineSummary();

        // Load WebDAV settings
        ChkWebDavEnabled.IsChecked = _config.WebDav.Enabled;
        TxtWebDavUrl.Text = _config.WebDav.ServerUrl;
        TxtWebDavFolder.Text = string.IsNullOrWhiteSpace(_config.WebDav.RemoteFolder) ? "SinAutoMidi" : _config.WebDav.RemoteFolder;
        TxtWebDavUser.Text = _config.WebDav.Username;
        PwdWebDavPass.Password = CredentialVault.Unprotect(_config.WebDav.EncryptedPassword);
        ChkWebDavAutoUpload.IsChecked = _config.WebDav.AutoUploadFavorites;
        SelectComboByTag(CmbWebDavInterval, _config.WebDav.AutoSyncIntervalMinutes.ToString(), 0);
        ChkWebDavAutoSyncStartup.IsChecked = _config.WebDav.AutoSyncOnStartup;
        RefreshWebDavLastSyncText();

        _isInitializing = false;
        UpdateHitRateHint();
        SwitchTab(initialTab);
    }

    private void SwitchTab(int idx)
    {
        _activeTab = idx;
        PanelPlayback.Visibility = idx == 0 ? Visibility.Visible : Visibility.Collapsed;
        PanelHotkeys.Visibility = idx == 1 ? Visibility.Visible : Visibility.Collapsed;
        PanelOnlineSources.Visibility = idx == 2 ? Visibility.Visible : Visibility.Collapsed;
        PanelWebDav.Visibility = idx == 3 ? Visibility.Visible : Visibility.Collapsed;

        BtnTabPlayback.Style = (Style)FindResource(idx == 0 ? "PrimaryButton" : "GhostButton");
        BtnTabHotkeys.Style = (Style)FindResource(idx == 1 ? "PrimaryButton" : "GhostButton");
        BtnTabOnline.Style = (Style)FindResource(idx == 2 ? "PrimaryButton" : "GhostButton");
        BtnTabWebDav.Style = (Style)FindResource(idx == 3 ? "PrimaryButton" : "GhostButton");

        BtnReset.Visibility = idx <= 1 ? Visibility.Visible : Visibility.Collapsed;
        BtnReset.Content = idx == 0 ? "恢复默认演奏参数" : "恢复默认热键";
    }

    private void BtnTabPlayback_Click(object sender, RoutedEventArgs e) => SwitchTab(0);
    private void BtnTabHotkeys_Click(object sender, RoutedEventArgs e) => SwitchTab(1);
    private void BtnTabOnline_Click(object sender, RoutedEventArgs e) => SwitchTab(2);
    private void BtnTabWebDav_Click(object sender, RoutedEventArgs e) => SwitchTab(3);

    private void RefreshOnlineSummary()
    {
        bool loggedIn = !string.IsNullOrWhiteSpace(_onlineService.GetGitHubToken());
        TxtOnlineAccountStatus.Text = loggedIn
            ? $"GitHub 账号：已登录 (@{(string.IsNullOrWhiteSpace(_config.Online.GitHubUsername) ? "GitHub" : _config.Online.GitHubUsername)})"
            : "GitHub 账号：未登录（内置免费源无需登录即可搜索）";
        TxtOnlineSourcesSummary.Text = $"已订阅 {_config.Online.GitHubRepos.Count} 个 GitHub 仓库 · {_config.Online.CustomSources.Count} 个自定义曲库源";
    }

    private void BtnManageOnlineAccounts_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OnlineAccountsWindow(_config, _onlineService) { Owner = this };
        dlg.ShowDialog();
        if (dlg.Changed)
        {
            OnlineSourcesChanged = true;
            RefreshOnlineSummary();
        }
    }

    private void RefreshWebDavLastSyncText()
    {
        if (DateTime.TryParse(_config.WebDav.LastSyncUtc, out var dt))
            TxtWebDavLastSync.Text = $"上次同步：{dt.ToLocalTime():yyyy-MM-dd HH:mm:ss}";
        else
            TxtWebDavLastSync.Text = "上次同步：尚未同步";
    }

    private void ApplyWebDavInputsToConfig()
    {
        _config.WebDav.Enabled = ChkWebDavEnabled.IsChecked == true;
        _config.WebDav.ServerUrl = TxtWebDavUrl.Text.Trim();
        _config.WebDav.RemoteFolder = string.IsNullOrWhiteSpace(TxtWebDavFolder.Text) ? "SinAutoMidi" : TxtWebDavFolder.Text.Trim();
        _config.WebDav.Username = TxtWebDavUser.Text.Trim();
        _config.WebDav.EncryptedPassword = CredentialVault.Protect(PwdWebDavPass.Password);
        _config.WebDav.AutoUploadFavorites = ChkWebDavAutoUpload.IsChecked == true;
        _config.WebDav.AutoSyncIntervalMinutes = GetComboTagInt(CmbWebDavInterval, 30);
        _config.WebDav.AutoSyncOnStartup = ChkWebDavAutoSyncStartup.IsChecked == true;
    }

    private void SetWebDavButtonsEnabled(bool enabled)
    {
        BtnWebDavTest.IsEnabled = enabled;
        BtnWebDavUploadNow.IsEnabled = enabled;
        BtnWebDavSyncNow.IsEnabled = enabled;
    }

    private async void BtnWebDavTest_Click(object sender, RoutedEventArgs e)
    {
        ApplyWebDavInputsToConfig();
        SetWebDavButtonsEnabled(false);
        TxtWebDavStatus.Text = "正在测试 WebDAV 连接...";
        try
        {
            var res = await _webDavService.TestConnectionAsync(_config.WebDav, PwdWebDavPass.Password);
            if (!IsLoaded) return;
            TxtWebDavStatus.Text = res.Message;
            if (res.Success)
            {
                ChkWebDavEnabled.IsChecked = true;
                _config.WebDav.Enabled = true;
                ConfigStore.Save(_config);
            }
        }
        catch (Exception ex)
        {
            if (IsLoaded) TxtWebDavStatus.Text = $"测试异常：{ex.Message}";
        }
        finally
        {
            if (IsLoaded) SetWebDavButtonsEnabled(true);
        }
    }

    private async void BtnWebDavUploadNow_Click(object sender, RoutedEventArgs e)
    {
        ApplyWebDavInputsToConfig();
        ConfigStore.Save(_config);
        SetWebDavButtonsEnabled(false);
        TxtWebDavStatus.Text = "正在上传收藏夹与自定义列表到 WebDAV...";
        try
        {
            var res = await _webDavService.UploadFavoritesAsync(_config);
            if (!IsLoaded) return;
            TxtWebDavStatus.Text = res.Message;
            RefreshWebDavLastSyncText();
        }
        catch (Exception ex)
        {
            if (IsLoaded) TxtWebDavStatus.Text = $"上传异常：{ex.Message}";
        }
        finally
        {
            if (IsLoaded) SetWebDavButtonsEnabled(true);
        }
    }

    private async void BtnWebDavSyncNow_Click(object sender, RoutedEventArgs e)
    {
        ApplyWebDavInputsToConfig();
        ConfigStore.Save(_config);
        SetWebDavButtonsEnabled(false);
        TxtWebDavStatus.Text = "正在双向同步 WebDAV 收藏夹...";
        try
        {
            var res = await _webDavService.SyncFavoritesAsync(_config, _knownLocalPaths);
            if (!IsLoaded) return;
            TxtWebDavStatus.Text = res.Message;
            RefreshWebDavLastSyncText();
            if (res.Success) WebDavSyncedLibrary = true;
        }
        catch (Exception ex)
        {
            if (IsLoaded) TxtWebDavStatus.Text = $"同步异常：{ex.Message}";
        }
        finally
        {
            if (IsLoaded) SetWebDavButtonsEnabled(true);
        }
    }

    private void SldFloatingOpacity_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (TxtFloatingOpacityVal != null)
            TxtFloatingOpacityVal.Text = $"{(int)Math.Round(SldFloatingOpacity.Value * 100)}%";
    }

    private void SldTimingTuning_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        UpdateTimingTuningLabels();
    }

    private void UpdateTimingTuningLabels()
    {
        if (TxtChordSpreadVal != null)
        {
            int v = (int)Math.Round(SldChordSpread.Value);
            TxtChordSpreadVal.Text = v == 0 ? "关闭" : $"{v} ms";
        }
        if (TxtHumanizeVal != null)
        {
            int v = (int)Math.Round(SldHumanize.Value);
            TxtHumanizeVal.Text = v == 0 ? "关闭" : $"±{v} ms";
        }
        if (TxtSameKeyGapVal != null)
        {
            int v = (int)Math.Round(SldSameKeyGap.Value);
            TxtSameKeyGapVal.Text = $"{v} ms";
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

    private void ChkAutoSmartTranspose_Changed(object sender, RoutedEventArgs e)
    {
        if (PanelHitRateThreshold != null)
            PanelHitRateThreshold.Visibility = ChkAutoSmartTranspose.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (!_isInitializing) UpdateHitRateHint();
    }

    private void BtnToggleAdvanced_Click(object sender, RoutedEventArgs e)
    {
        bool show = PanelAdvancedPlayback.Visibility != Visibility.Visible;
        PanelAdvancedPlayback.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        TxtAdvancedArrow.Text = show ? "▴" : "▾";
    }

    private void Option_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitializing)
        {
            UpdateHitRateHint();
        }
    }

    private PlaybackOptions BuildPreviewOptions()
    {
        return new PlaybackOptions
        {
            Speed = _currentSpeed,
            TransposeSemitones = _currentTranspose,
            OctaveShift = _currentOctaveShift,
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
            TxtParamHint.Text = $"提示：倍速、移调与八度已改为按单曲单独记录（在主界面右侧直接调节）；命中率低于 {threshold}% 时会提示开启智能移调。";
            return;
        }

        var opts = BuildPreviewOptions();
        var eval = PitchMapper.EvaluateHitRate(_currentSong, _currentPreset, opts);
        string detail = eval.FoldedHits > 0
            ? $"（原音域 {eval.InRangeHitPercent:0.0}% + 八度折返精确命中）"
            : string.Empty;
        TxtParamHint.Text = $"当前曲目在「{_currentPreset.Name}」下的精确命中率：{eval.ExactHitPercent:0.0}%{detail}";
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
            SelectComboByTag(CmbCountdown, "3", 2);
            SelectComboByTag(CmbPressMode, "0", 0);
            SelectComboByTag(CmbOutOfRange, "0", 0);
            ChkSkipDrums.IsChecked = true;
            ChkNearestSemitone.IsChecked = true;
            ChkOnlyGameFocused.IsChecked = false;
            SldHitRateThreshold.Value = 85;
            UpdateThresholdLabel(85);
            ChkAutoSmartTranspose.IsChecked = false;
            PanelHitRateThreshold.Visibility = Visibility.Collapsed;
            SldChordSpread.Value = 0;
            SldHumanize.Value = 0;
            SldSameKeyGap.Value = 12;
            UpdateTimingTuningLabels();
            SldFloatingOpacity.Value = 0.92;
            TxtFloatingOpacityVal.Text = "92%";
            _isInitializing = false;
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
        ResultCountdownSeconds = GetComboTagInt(CmbCountdown, 3);
        ResultPressMode = (NotePressMode)GetComboTagInt(CmbPressMode, 0);
        ResultOutOfRange = (OutOfRangePolicy)GetComboTagInt(CmbOutOfRange, 0);
        ResultSkipDrums = ChkSkipDrums.IsChecked == true;
        ResultSemitone = ChkNearestSemitone.IsChecked == true ? SemitonePolicy.NearestNatural : SemitonePolicy.Ignore;
        ResultOnlyWhenGameFocused = ChkOnlyGameFocused.IsChecked == true;
        ResultAutoSmartTransposeBelowThreshold = ChkAutoSmartTranspose.IsChecked == true;
        ResultSmartTransposeThresholdPercent = Math.Clamp((int)Math.Round(SldHitRateThreshold.Value), 50, 99);
        ResultChordSpreadMs = Math.Clamp((int)Math.Round(SldChordSpread.Value), 0, 25);
        ResultHumanizeMs = Math.Clamp((int)Math.Round(SldHumanize.Value), 0, 15);
        ResultSameKeyGapMs = Math.Clamp((int)Math.Round(SldSameKeyGap.Value), 4, 40);
        ResultFloatingBarOpacity = Math.Round(Math.Clamp(SldFloatingOpacity.Value, 0.25, 1.0), 2);
        ResultHotkeys = new HotkeyConfig
        {
            PlayPause = TxtPlayPause.Text.Trim(),
            EmergencyStop = TxtStop.Text.Trim(),
            PrevSong = TxtPrev.Text.Trim(),
            NextSong = TxtNext.Text.Trim(),
            ToggleFloatingBar = TxtFloat.Text.Trim()
        };

        ApplyWebDavInputsToConfig();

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
