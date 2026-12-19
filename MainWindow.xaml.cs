using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;
using MidiAutoPlayer.Core;
using MidiAutoPlayer.Dialogs;
using MidiAutoPlayer.Services;

namespace MidiAutoPlayer;

public partial class MainWindow : Window
{
    private enum NavMode
    {
        LocalDefault,
        Favorites,
        CustomPlaylist,
        Online,
        AddScore
    }

    private sealed class NavPlaylistItem
    {
        public string Id { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public int Count { get; init; }
        public string DisplayLabel => $"📁  {Name}";
        public Style? ButtonStyle { get; init; }
    }

    private sealed class OnlineSourceOption
    {
        public string Id { get; init; } = string.Empty;
        public string DisplayName { get; init; } = string.Empty;
        public override string ToString() => DisplayName;
    }

    private enum StatusLevel { Info, Success, Warning, Error }

    private readonly AppConfig _config;
    private readonly PlaybackEngine _engine = new();
    private readonly MidiPreviewEngine _previewEngine = new();
    private readonly LibraryMetadataCache _metaCache = new(ConfigStore.LibraryMetaCachePath);
    private readonly GlobalHotkeyManager _hotkeys = new();
    private readonly FloatingBarWindow _floatingBar = new();
    private readonly OnlineLibraryService _onlineService;
    private readonly WebDavSyncService _webDavService = new();
    private readonly LibraryFolderWatcher _libraryWatcher = new();
    private readonly Random _rng = new();

    private readonly List<KeyMapPreset> _allPresets = new();
    private readonly List<LibrarySongItem> _allLibrarySongs = new();
    private readonly List<LibrarySongItem> _allFavoriteSongs = new();
    private readonly List<LibrarySongItem> _currentViewSourceSongs = new();
    private readonly List<OnlineTrackItem> _allOnlineMatches = new();
    private readonly BulkObservableCollection<LibrarySongItem> _filteredLibrary = new();
    private readonly System.Windows.Threading.DispatcherTimer _searchDebounceTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private readonly ObservableCollection<MidiTrackInfo> _currentTracks = new();
    private readonly ObservableCollection<OnlineTrackItem> _onlineResults = new();
    private readonly ObservableCollection<string> _watchedFolders = new();

    private int _onlinePage = 1;
    private int _onlinePageSize = 6;

    private MidiSongData? _currentSong;
    private KeyMapPreset _currentPreset;
    private MidiPreviewMode _previewMode = MidiPreviewMode.Mapped;
    private bool _isLocalPreviewMode;
    private int _rightTabIndex;
    private double? _loopStartMs;
    private double? _loopEndMs;
    private int _libraryRefreshVersion;
    private double _currentSpeed = 1.0;
    private int _transposeSemitones;
    private int _octaveShift;
    private bool _lastTransposeWasAuto;
    private bool _isInitializing = true;
    private bool _isDraggingProgress;
    private bool _isClosing;
    private bool _onlineLoadedOnce;
    private bool _isBatchMode;
    private NavMode _navMode = NavMode.LocalDefault;
    private string? _activeCustomPlaylistId;
    private CancellationTokenSource? _onlineSearchCts;
    private CancellationTokenSource? _autoUploadCts;

    public MainWindow(AppConfig config)
    {
        _config = config;
        _onlineService = new OnlineLibraryService(_config.Online, ConfigStore.OnlineDownloadsDirectory, ConfigStore.DataDirectory);
        InitializeComponent();

        WindowBoundsHelper.ApplySafePlacement(this, _config.MainWindowRect, 1180, 660, centerIfInvalid: true);
        WindowBoundsHelper.ApplySafePlacement(_floatingBar, _config.FloatingBarRect, 424, 112, centerIfInvalid: false);
        if (double.IsNaN(_floatingBar.Left) || double.IsNaN(_floatingBar.Top))
        {
            var wa = SystemParameters.WorkArea;
            _floatingBar.Left = Math.Max(wa.Left + 20, wa.Right - 450);
            _floatingBar.Top = wa.Top + 24;
        }

        _currentPreset = KeyMapPreset.CreateBuiltInPresets()[0];

        LstLibrary.ItemsSource = _filteredLibrary;
        _searchDebounceTimer.Tick += (_, _) => { _searchDebounceTimer.Stop(); ApplyLibraryFilter(); };
        LstTracks.ItemsSource = _currentTracks;
        LstOnline.ItemsSource = _onlineResults;
        LstWatchedFolders.ItemsSource = _watchedFolders;

        InitPresets();
        InitControlsFromConfig();
        InitOnlineSources();
        WireEngineEvents();
        WireFloatingBarEvents();
        WireLibraryWatcher();
        RefreshLibrary();
        UpdateAdminBadge();
        UpdateHotkeyHint();
        UpdateParamsSummary();
        SwitchNav(NavMode.LocalDefault);

        _isInitializing = false;

        if (_filteredLibrary.Count > 0)
        {
            LoadSongByPath(_filteredLibrary[0].FilePath, autoSmartTranspose: false);
        }
        UpdateCurrentFavoriteButton();

        SourceInitialized += MainWindow_SourceInitialized;
        Loaded += MainWindow_Loaded;
        Activated += MainWindow_Activated;
        Closing += MainWindow_Closing;
    }

    private void MainWindow_SourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        WindowBoundsHelper.SetImmersiveDarkTitleBar(hwnd, _config.IsDarkTheme);
        _hotkeys.Attach(hwnd);
        _hotkeys.HotkeyPressed += OnGlobalHotkey;
        ApplyHotkeys();
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            WindowBoundsHelper.EnsureOnScreen(this);
            if (_config.ShowFloatingBar)
            {
                ShowFloatingBar();
            }
            UpdateFloatingToggleVisual();

            UpdateWebDavSyncTimer();
            if (_config.WebDav.Enabled && _config.WebDav.IsConfigured)
            {
                if (_config.WebDav.AutoSyncOnStartup)
                {
                    await RunWebDavSyncAsync(isSilentStartup: true);
                }
                else if (_config.WebDav.HasPendingUpload && _config.WebDav.AutoUploadFavorites)
                {
                    _webDavDirty = true;
                    await RunPeriodicWebDavUploadIfDirtyAsync();
                }
            }
        }
        catch (Exception ex)
        {
            App.WriteCrashLog("MainWindow_Loaded", ex);
            SetStatus($"启动初始化异常：{ex.Message}", StatusLevel.Warning);
        }
    }

    private void MainWindow_Activated(object? sender, EventArgs e)
    {
        if (_isInitializing || _isClosing) return;

        // Lightweight check: if any displayed local file was externally deleted, refresh immediately
        bool anyMissing = _allLibrarySongs.Any(s => !File.Exists(s.FilePath))
            || _allFavoriteSongs.Any(s => !File.Exists(s.FilePath))
            || (_currentSong != null && !File.Exists(_currentSong.FilePath));
        if (anyMissing)
        {
            RefreshLibrary();
        }
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _isClosing = true;
        _webDavSyncTimer?.Stop();
        _onlineSearchCts?.Cancel();
        _onlineSearchCts?.Dispose();
        _autoUploadCts?.Cancel();
        _autoUploadCts?.Dispose();
        _libraryWatcher.Dispose();
        _webDavService.Dispose();
        _onlineService.Dispose();
        _previewEngine.Dispose();
        _engine.Dispose();
        _hotkeys.Dispose();
        Win32Input.ReleaseAllKeys();

        _config.MainWindowRect = WindowBoundsHelper.Capture(this);
        _config.FloatingBarRect = WindowBoundsHelper.Capture(_floatingBar);
        ConfigStore.Save(_config);

        _floatingBar.Close();
    }

    public void RestoreAndActivate()
    {
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        WindowBoundsHelper.EnsureOnScreen(this);
        Show();
        Topmost = true;
        Topmost = false;
        Activate();
    }

    private void InitPresets()
    {
        _allPresets.Clear();
        _allPresets.AddRange(KeyMapPreset.CreateBuiltInPresets());
        foreach (var cp in _config.CustomPresets)
        {
            cp.RebuildIndex();
            _allPresets.Add(cp);
        }

        CmbPreset.ItemsSource = null;
        CmbPreset.ItemsSource = _allPresets;
        var selected = _allPresets.FirstOrDefault(p => p.Id == _config.SelectedPresetId) ?? _allPresets[0];
        _currentPreset = selected;
        CmbPreset.SelectedItem = selected;
    }

    private void InitControlsFromConfig()
    {
        BtnThemeToggle.Content = _config.IsDarkTheme ? "浅色" : "深色";
        UpdateRepeatButtonText();
    }

    private void WireEngineEvents()
    {
        _engine.StateChanged += state => Dispatcher.BeginInvoke(() =>
        {
            switch (state)
            {
                case PlaybackState.CountingDown:
                    BtnPlayPause.Content = "⏸ 取消倒计时";
                    CountdownBanner.Visibility = Visibility.Visible;
                    break;
                case PlaybackState.Playing:
                    BtnPlayPause.Content = "⏸ 暂停演奏";
                    CountdownBanner.Visibility = Visibility.Collapsed;
                    break;
                case PlaybackState.Paused:
                    BtnPlayPause.Content = "▶ 继续演奏";
                    CountdownBanner.Visibility = Visibility.Collapsed;
                    break;
                default:
                    BtnPlayPause.Content = _isLocalPreviewMode
                        ? (_previewEngine.IsPlaying ? "⏹ 停止试听" : "🔊 开始试听")
                        : "▶ 开始演奏";
                    CountdownBanner.Visibility = Visibility.Collapsed;
                    break;
            }
            _floatingBar.UpdateState(state);
        });

        _engine.CountdownTick += sec => Dispatcher.BeginInvoke(() =>
        {
            if (sec > 0)
            {
                TxtCountdownBanner.Text = $"⏳ {sec} 秒后开始演奏，请立即切回游戏窗口！（按 {_config.Hotkeys.EmergencyStop} 急停）";
                CountdownBanner.Visibility = Visibility.Visible;
                _floatingBar.UpdateState(PlaybackState.CountingDown, sec);
            }
            else
            {
                CountdownBanner.Visibility = Visibility.Collapsed;
            }
        });

        _engine.ProgressUpdated += (cur, total) => Dispatcher.BeginInvoke(() =>
        {
            if (!_isDraggingProgress)
            {
                SldProgress.Maximum = Math.Max(1, total);
                SldProgress.Value = Math.Clamp(cur, 0, SldProgress.Maximum);
            }
            TxtTimeCurrent.Text = LibrarySongItem.FormatMs(cur);
            TxtTimeTotal.Text = LibrarySongItem.FormatMs(total);
            _floatingBar.UpdateProgress(cur, total);
        });

        _engine.ActiveKeysChanged += keys => Dispatcher.BeginInvoke(() =>
        {
            if (string.IsNullOrWhiteSpace(keys))
            {
                MainKeysBadge.Visibility = Visibility.Collapsed;
            }
            else
            {
                TxtMainActiveKeys.Text = keys;
                MainKeysBadge.Visibility = Visibility.Visible;
            }
            _floatingBar.UpdateActiveKeys(keys);
        });

        _engine.StatusMessage += msg => Dispatcher.BeginInvoke(() => SetStatus(msg));
        _engine.SongCompleted += () => Dispatcher.BeginInvoke(HandleSongCompleted);

        _previewEngine.StateChanged += playing => Dispatcher.BeginInvoke(() => UpdatePreviewButtonVisual(playing));
        _previewEngine.ProgressUpdated += (cur, total) => Dispatcher.BeginInvoke(() =>
        {
            if (_engine.State == PlaybackState.Stopped && !_isDraggingProgress)
            {
                SldProgress.Maximum = Math.Max(1, total);
                SldProgress.Value = Math.Clamp(cur, 0, SldProgress.Maximum);
                TxtTimeCurrent.Text = LibrarySongItem.FormatMs(cur);
                TxtTimeTotal.Text = LibrarySongItem.FormatMs(total);
            }
        });
        _previewEngine.StatusMessage += msg => Dispatcher.BeginInvoke(() => SetStatus(msg));
        _previewEngine.PreviewCompleted += () => Dispatcher.BeginInvoke(() =>
        {
            UpdatePreviewButtonVisual(false);
            SetStatus("本地试听结束", StatusLevel.Info);
        });
    }

    private void WireFloatingBarEvents()
    {
        _floatingBar.PlayPauseClicked += TogglePlayPause;
        _floatingBar.StopClicked += EmergencyStop;
        _floatingBar.PrevClicked += PlayPrevSong;
        _floatingBar.NextClicked += PlayNextSong;
        _floatingBar.HideRequested += () =>
        {
            _floatingBar.Hide();
            _config.ShowFloatingBar = false;
            UpdateFloatingToggleVisual();
        };
        _floatingBar.LockStateChanged += locked =>
        {
            _config.FloatingBarLocked = locked;
            ConfigStore.Save(_config);
            SetStatus(locked ? "悬浮条已锁定（仅查看，鼠标可穿透，点击 🔒 解锁）" : "悬浮条已解锁");
        };
        _floatingBar.SetBaseOpacity(_config.FloatingBarOpacity);
        _floatingBar.SetLocked(_config.FloatingBarLocked, notify: false);
    }

    private void WireLibraryWatcher()
    {
        _libraryWatcher.LibraryChanged += () => Dispatcher.BeginInvoke(() =>
        {
            if (!_isClosing) RefreshLibrary();
        });
    }

    private void OnGlobalHotkey(HotkeyAction action)
    {
        Dispatcher.BeginInvoke(() =>
        {
            switch (action)
            {
                case HotkeyAction.PlayPause: TogglePlayPause(); break;
                case HotkeyAction.EmergencyStop: EmergencyStop(); break;
                case HotkeyAction.PrevSong: PlayPrevSong(); break;
                case HotkeyAction.NextSong: PlayNextSong(); break;
                case HotkeyAction.ToggleFloatingBar: ToggleFloatingBar(); break;
            }
        });
    }

    private void ApplyHotkeys()
    {
        var warnings = _hotkeys.ApplyConfig(_config.Hotkeys);
        UpdateHotkeyHint();
        if (warnings.Count > 0)
        {
            SetStatus("部分热键注册冲突：" + string.Join("；", warnings), StatusLevel.Warning);
        }
    }

    private void UpdateHotkeyHint()
    {
        var h = _config.Hotkeys;
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(h.PlayPause)) parts.Add($"{h.PlayPause} 播放/暂停");
        if (!string.IsNullOrWhiteSpace(h.EmergencyStop)) parts.Add($"{h.EmergencyStop} 急停");
        if (!string.IsNullOrWhiteSpace(h.PrevSong) || !string.IsNullOrWhiteSpace(h.NextSong))
            parts.Add($"{(string.IsNullOrWhiteSpace(h.PrevSong) ? "-" : h.PrevSong)}/{(string.IsNullOrWhiteSpace(h.NextSong) ? "-" : h.NextSong)} 上下曲");
        if (!string.IsNullOrWhiteSpace(h.ToggleFloatingBar)) parts.Add($"{h.ToggleFloatingBar} 悬浮条");
        TxtHotkeyHint.Text = parts.Count > 0 ? string.Join("  ·  ", parts) : "未设置全局热键（可在「设置」中配置）";
    }

    private void SetStatus(string text, StatusLevel level = StatusLevel.Info)
    {
        TxtStatus.Text = text;
        string brushKey = level switch
        {
            StatusLevel.Success => "SuccessBrush",
            StatusLevel.Warning => "WarningBrush",
            StatusLevel.Error => "DangerBrush",
            _ => "TextPrimaryBrush"
        };
        TxtStatus.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
    }

    private void UpdateAdminBadge()
    {
        bool isAdmin = Win32Input.IsRunningAsAdministrator();
        TxtAdminStatus.Text = isAdmin ? "管理员权限已就绪" : "非管理员（部分游戏可能拦截按键）";
        AdminBadge.Background = new SolidColorBrush(isAdmin ? Color.FromArgb(38, 34, 197, 94) : Color.FromArgb(42, 245, 158, 11));
        TxtAdminStatus.Foreground = (Brush)FindResource(isAdmin ? "SuccessBrush" : "WarningBrush");
    }

    private void UpdateParamsSummary()
    {
        string pressText = _config.PressMode == NotePressMode.Tap ? "短按" : "延音";
        string rangeText = _config.OutOfRange switch
        {
            OutOfRangePolicy.Clamp => "吸附边界",
            OutOfRangePolicy.Ignore => "忽略超音域",
            _ => "八度折返"
        };
        string transText = _transposeSemitones.ToString("+#;-#;0");
        string octText = _octaveShift.ToString("+#;-#;0");
        string autoText = _config.AutoSmartTransposeBelowThreshold
            ? $" · 自动移调(<{_config.SmartTransposeThresholdPercent}%)"
            : string.Empty;
        string tuneText = string.Empty;
        if (_config.ChordSpreadMs > 0) tuneText += $" · 错峰{_config.ChordSpreadMs}ms";
        if (_config.HumanizeMs > 0) tuneText += $" · 拟人±{_config.HumanizeMs}ms";

        bool prevInit = _isInitializing;
        _isInitializing = true;
        if (SldQuickSpeed != null) SldQuickSpeed.Value = Math.Clamp(_currentSpeed, 0.5, 2.0);
        if (TxtQuickSpeedVal != null) TxtQuickSpeedVal.Text = $"{_currentSpeed:0.00}x";
        if (TxtQuickTransposeVal != null) TxtQuickTransposeVal.Text = transText;
        if (TxtQuickOctaveVal != null) TxtQuickOctaveVal.Text = octText;
        _isInitializing = prevInit;

        TxtParamsSummary.Text =
            $"倒计时 {_config.CountdownSeconds}s · 按键：{pressText} · 超音域：{rangeText}{autoText}{tuneText}";
    }


    private void BtnSettings_Click(object sender, RoutedEventArgs e) => OpenSettingsDialog(initialTab: 0);

    private async void OpenSettingsDialog(int initialTab)
    {
        try
        {
            var enabledTracks = _currentTracks.Where(t => t.IsEnabled).Select(t => t.Index).ToHashSet();
            var knownPaths = _allLibrarySongs.Select(s => s.FilePath).ToList();
            var dlg = new SettingsWindow(
                _config,
                _onlineService,
                _webDavService,
                knownPaths,
                _currentSong,
                _currentPreset,
                _currentSpeed,
                _transposeSemitones,
                _octaveShift,
                enabledTracks,
                initialTab: initialTab)
            {
                Owner = this
            };

            bool? res = dlg.ShowDialog();
            if (dlg.WebDavSyncedLibrary)
            {
                RefreshLibrary();
                if (_currentSong != null && _config.TryGetSongProfile(_currentSong.FilePath, _currentPreset.Id, out var syncedProf))
                {
                    _currentSpeed = syncedProf.Speed;
                    _transposeSemitones = syncedProf.TransposeSemitones;
                    _octaveShift = syncedProf.OctaveShift;
                    ApplySavedTrackSelection(syncedProf.EnabledTrackIndices);
                    ApplySavedLoopRange(syncedProf.LoopStartMs, syncedProf.LoopEndMs);
                    UpdateSongMetaText();
                    UpdateParamsSummary();
                    SyncFloatingBarSongInfo();
                }
            }

            // Apply and persist settings BEFORE any async online refresh so changes are never lost or delayed
            if (res == true)
            {
                _config.CountdownSeconds = dlg.ResultCountdownSeconds;
                _config.PressMode = dlg.ResultPressMode;
                _config.OutOfRange = dlg.ResultOutOfRange;
                _config.SkipDrums = dlg.ResultSkipDrums;
                _config.Semitone = dlg.ResultSemitone;
                _config.OnlyWhenGameFocused = dlg.ResultOnlyWhenGameFocused;
                _config.AutoSmartTransposeBelowThreshold = dlg.ResultAutoSmartTransposeBelowThreshold;
                _config.SmartTransposeThresholdPercent = dlg.ResultSmartTransposeThresholdPercent;
                _config.ChordSpreadMs = dlg.ResultChordSpreadMs;
                _config.HumanizeMs = dlg.ResultHumanizeMs;
                _config.SameKeyGapMs = dlg.ResultSameKeyGapMs;
                _config.FloatingBarOpacity = dlg.ResultFloatingBarOpacity;
                _floatingBar.SetBaseOpacity(_config.FloatingBarOpacity);
                _config.Hotkeys = dlg.ResultHotkeys;

                if (_config.AutoSmartTransposeBelowThreshold && _currentSong != null && !_config.TryGetSongProfile(_currentSong.FilePath, _currentPreset.Id, out _))
                    TryAutoSmartTransposeIfBelowThreshold(silent: true);

                ApplyHotkeys();
                UpdateWebDavSyncTimer();
                ApplyLiveTransposeIfPlaying();
                UpdateSongMetaText();
                UpdateParamsSummary();
                SyncFloatingBarSongInfo();
                ConfigStore.Save(_config);
                SetStatus("设置已保存生效", StatusLevel.Success);
            }

            if (dlg.OnlineSourcesChanged)
            {
                InitOnlineSources();
                if (PanelOnlineLibrary.Visibility == Visibility.Visible)
                    await PerformOnlineSearchAsync(forceRefresh: true);
            }
        }
        catch (Exception ex)
        {
            App.WriteCrashLog("OpenSettingsDialog", ex);
            SetStatus($"应用设置异常：{ex.Message}", StatusLevel.Error);
        }
    }

    private void BtnFloatingToggle_Click(object sender, RoutedEventArgs e) => ToggleFloatingBar();

    private void ToggleFloatingBar()
    {
        if (_floatingBar.IsVisible)
        {
            _floatingBar.Hide();
            _config.ShowFloatingBar = false;
        }
        else
        {
            ShowFloatingBar();
            _config.ShowFloatingBar = true;
        }
        UpdateFloatingToggleVisual();
        ConfigStore.Save(_config);
    }

    private void ShowFloatingBar()
    {
        WindowBoundsHelper.EnsureOnScreen(_floatingBar);
        SyncFloatingBarSongInfo();
        _floatingBar.UpdateState(_engine.State);
        _floatingBar.UpdateProgress(_engine.CurrentPositionMs, _engine.TotalDurationMs);
        _floatingBar.Show();
    }

    private void UpdateFloatingToggleVisual()
    {
        BtnFloatingToggle.Content = _floatingBar.IsVisible ? "隐藏悬浮条" : "悬浮条";
    }

    private void BtnThemeToggle_Click(object sender, RoutedEventArgs e)
    {
        _config.IsDarkTheme = !_config.IsDarkTheme;
        ((App)Application.Current).ApplyTheme(_config.IsDarkTheme);
        WindowBoundsHelper.SetImmersiveDarkTitleBar(new WindowInteropHelper(this).Handle, _config.IsDarkTheme);
        BtnThemeToggle.Content = _config.IsDarkTheme ? "浅色" : "深色";
        UpdateAdminBadge();
        UpdateCurrentFavoriteButton();
        UpdateSongMetaText();
        UpdateSidebarVisuals();
        ConfigStore.Save(_config);
    }

}
