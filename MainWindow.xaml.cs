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
    private readonly ObservableCollection<LibrarySongItem> _filteredLibrary = new();
    private readonly ObservableCollection<MidiTrackInfo> _currentTracks = new();
    private readonly ObservableCollection<OnlineTrackItem> _onlineResults = new();
    private readonly ObservableCollection<string> _watchedFolders = new();

    private int _onlinePage = 1;
    private int _onlinePageSize = 6;

    private MidiSongData? _currentSong;
    private KeyMapPreset _currentPreset;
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
        WindowBoundsHelper.EnsureOnScreen(this);
        if (_config.ShowFloatingBar)
        {
            ShowFloatingBar();
        }
        UpdateFloatingToggleVisual();

        if (_config.WebDav.Enabled && _config.WebDav.AutoSyncOnStartup && _config.WebDav.IsConfigured)
        {
            await RunWebDavSyncAsync(isSilentStartup: true);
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
        _onlineSearchCts?.Cancel();
        _onlineSearchCts?.Dispose();
        _autoUploadCts?.Cancel();
        _autoUploadCts?.Dispose();
        _libraryWatcher.Dispose();
        _webDavService.Dispose();
        _onlineService.Dispose();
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
                    BtnPlayPause.Content = "▶ 开始演奏";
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

        bool prevInit = _isInitializing;
        _isInitializing = true;
        if (SldQuickSpeed != null) SldQuickSpeed.Value = Math.Clamp(_currentSpeed, 0.5, 2.0);
        if (TxtQuickSpeedVal != null) TxtQuickSpeedVal.Text = $"{_currentSpeed:0.00}x";
        if (TxtQuickTransposeVal != null) TxtQuickTransposeVal.Text = transText;
        if (TxtQuickOctaveVal != null) TxtQuickOctaveVal.Text = octText;
        _isInitializing = prevInit;

        TxtParamsSummary.Text =
            $"倒计时 {_config.CountdownSeconds}s · 按键：{pressText} · 超音域：{rangeText}{autoText}";
    }

    private void SaveCurrentSongProfile()
    {
        if (_currentSong == null || string.IsNullOrWhiteSpace(_currentSong.FilePath)) return;
        _config.SetSongProfile(_currentSong.FilePath, _currentSpeed, _transposeSemitones, _octaveShift);
        ConfigStore.Save(_config);
        ScheduleAutoUploadFavorites();
    }

    private void SldQuickSpeed_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isInitializing) return;
        _currentSpeed = Math.Round(SldQuickSpeed.Value, 2);
        if (TxtQuickSpeedVal != null) TxtQuickSpeedVal.Text = $"{_currentSpeed:0.00}x";
        ApplyLiveTransposeIfPlaying();
        SyncFloatingBarSongInfo();
        SaveCurrentSongProfile();
    }

    private void BtnQuickTransposeDown_Click(object sender, RoutedEventArgs e) => AdjustQuickTranspose(-1);
    private void BtnQuickTransposeUp_Click(object sender, RoutedEventArgs e) => AdjustQuickTranspose(+1);
    private void BtnQuickOctaveDown_Click(object sender, RoutedEventArgs e) => AdjustQuickOctave(-1);
    private void BtnQuickOctaveUp_Click(object sender, RoutedEventArgs e) => AdjustQuickOctave(+1);

    private void AdjustQuickTranspose(int delta)
    {
        int next = Math.Clamp(_transposeSemitones + delta, -12, 12);
        if (next == _transposeSemitones) return;
        _transposeSemitones = next;
        _lastTransposeWasAuto = false;
        ApplyLiveTransposeIfPlaying();
        UpdateSongMetaText();
        UpdateParamsSummary();
        SaveCurrentSongProfile();
    }

    private void AdjustQuickOctave(int delta)
    {
        int next = Math.Clamp(_octaveShift + delta, -2, 2);
        if (next == _octaveShift) return;
        _octaveShift = next;
        _lastTransposeWasAuto = false;
        ApplyLiveTransposeIfPlaying();
        UpdateSongMetaText();
        UpdateParamsSummary();
        SaveCurrentSongProfile();
    }

    private void UpdateQueueIndicator()
    {
        string label = _navMode switch
        {
            NavMode.Favorites => "收藏夹",
            NavMode.CustomPlaylist => GetActiveCustomPlaylist()?.Name ?? "自定义列表",
            NavMode.Online => "在线曲库",
            _ => "默认曲库"
        };
        TxtQueueIndicator.Text = $"· 上下曲：{label}";
    }

    // ---------------- Left Sidebar Navigation & Custom Playlists ----------------

    private PlaylistModel? GetActiveCustomPlaylist() =>
        _activeCustomPlaylistId == null ? null : _config.Playlists.FirstOrDefault(p => p.Id == _activeCustomPlaylistId);

    private void SwitchNav(NavMode mode, string? customPlaylistId = null)
    {
        _navMode = mode;
        _activeCustomPlaylistId = mode == NavMode.CustomPlaylist ? customPlaylistId : null;

        if (_isBatchMode && mode is NavMode.Online or NavMode.AddScore)
            SetBatchMode(false);

        bool isSongListView = mode is NavMode.LocalDefault or NavMode.Favorites or NavMode.CustomPlaylist;
        PanelSongList.Visibility = isSongListView ? Visibility.Visible : Visibility.Collapsed;
        PanelOnlineLibrary.Visibility = mode == NavMode.Online ? Visibility.Visible : Visibility.Collapsed;
        PanelAddScore.Visibility = mode == NavMode.AddScore ? Visibility.Visible : Visibility.Collapsed;

        // Contextual buttons in Song List header
        BtnUploadFavorites.Visibility = mode == NavMode.Favorites ? Visibility.Visible : Visibility.Collapsed;
        BtnSyncFavorites.Visibility = mode == NavMode.Favorites ? Visibility.Visible : Visibility.Collapsed;
        BtnClearFavorites.Visibility = mode == NavMode.Favorites ? Visibility.Visible : Visibility.Collapsed;
        BtnRenameCurrentPlaylist.Visibility = mode == NavMode.CustomPlaylist ? Visibility.Visible : Visibility.Collapsed;
        BtnRefreshLibrary.Visibility = mode == NavMode.LocalDefault ? Visibility.Visible : Visibility.Collapsed;
        BtnBatchMode.Visibility = isSongListView ? Visibility.Visible : Visibility.Collapsed;

        TxtViewTitle.Text = mode switch
        {
            NavMode.LocalDefault => "默认曲库",
            NavMode.Favorites => "★ 收藏夹",
            NavMode.CustomPlaylist => GetActiveCustomPlaylist()?.Name ?? "自定义列表",
            _ => string.Empty
        };

        BtnBatchRemove.Content = mode switch
        {
            NavMode.Favorites => "取消收藏",
            NavMode.CustomPlaylist => "移出列表",
            _ => "移出"
        };

        TxtListFooterHint.Text = mode switch
        {
            NavMode.Favorites => "提示：双击演奏；点击右上角「☁ 上传收藏」或开启自动上传即可跨设备同步",
            NavMode.CustomPlaylist => "提示：在默认曲库右键曲目选择「添加到列表」即可往此列表添加歌曲",
            _ => "提示：双击演奏；右键曲目可添加到自定义列表或删除本地文件"
        };

        UpdateSidebarVisuals();
        if (isSongListView)
        {
            RebuildCurrentViewSongs();
        }
        else if (mode == NavMode.AddScore)
        {
            RefreshWatchedFoldersList();
        }

        UpdateQueueIndicator();
    }

    private void UpdateSidebarVisuals()
    {
        var activeStyle = (Style)FindResource("NavButtonActive");
        var normalStyle = (Style)FindResource("NavButton");

        NavLocalDefault.Style = _navMode == NavMode.LocalDefault ? activeStyle : normalStyle;
        NavFavorites.Style = _navMode == NavMode.Favorites ? activeStyle : normalStyle;
        NavOnline.Style = _navMode == NavMode.Online ? activeStyle : normalStyle;
        NavAddScore.Style = _navMode == NavMode.AddScore ? activeStyle : normalStyle;

        TxtNavDefaultCount.Text = _allLibrarySongs.Count.ToString();
        TxtNavFavCount.Text = _allFavoriteSongs.Count.ToString();

        var customNavItems = _config.Playlists.Select(pl => new NavPlaylistItem
        {
            Id = pl.Id,
            Name = pl.Name,
            Count = pl.SongPaths.Count(File.Exists),
            ButtonStyle = _navMode == NavMode.CustomPlaylist && _activeCustomPlaylistId == pl.Id ? activeStyle : normalStyle
        }).ToList();
        NavCustomPlaylists.ItemsSource = customNavItems;
    }

    private void NavLocalDefault_Click(object sender, RoutedEventArgs e) => SwitchNav(NavMode.LocalDefault);

    private void NavFavorites_Click(object sender, RoutedEventArgs e)
    {
        RefreshFavoritesList();
        SwitchNav(NavMode.Favorites);
    }

    private void NavCustomPlaylist_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string id)
        {
            SwitchNav(NavMode.CustomPlaylist, id);
        }
    }

    private async void NavOnline_Click(object sender, RoutedEventArgs e)
    {
        SwitchNav(NavMode.Online);
        if (!_onlineLoadedOnce)
        {
            _onlineLoadedOnce = true;
            await PerformOnlineSearchAsync(forceRefresh: false);
        }
    }

    private void NavAddScore_Click(object sender, RoutedEventArgs e) => SwitchNav(NavMode.AddScore);

    private void BtnNewPlaylist_Click(object sender, RoutedEventArgs e)
    {
        CreateNewPlaylistInteractive();
    }

    private PlaylistModel? CreateNewPlaylistInteractive()
    {
        var dlg = new TextInputDialog("新建曲库列表", "请输入新列表名称（例如：原神常弹、古筝曲目）：") { Owner = this };
        if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.InputText))
            return null;

        string name = dlg.InputText.Trim();
        if (_config.Playlists.Any(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            SetStatus($"已存在同名列表「{name}」", StatusLevel.Warning);
            return null;
        }

        var pl = new PlaylistModel { Name = name };
        _config.Playlists.Add(pl);
        ConfigStore.Save(_config);
        SwitchNav(NavMode.CustomPlaylist, pl.Id);
        ScheduleAutoUploadFavorites();
        SetStatus($"已创建自定义列表「{name}」", StatusLevel.Success);
        return pl;
    }

    private void MenuRenamePlaylist_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is string id) RenamePlaylistById(id);
    }

    private void BtnRenameCurrentPlaylist_Click(object sender, RoutedEventArgs e)
    {
        if (_activeCustomPlaylistId != null) RenamePlaylistById(_activeCustomPlaylistId);
    }

    private void RenamePlaylistById(string id)
    {
        var pl = _config.Playlists.FirstOrDefault(p => p.Id == id);
        if (pl == null) return;

        var dlg = new TextInputDialog("重命名列表", "请输入新的列表名称：", pl.Name) { Owner = this };
        if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.InputText)) return;

        string newName = dlg.InputText.Trim();
        if (_config.Playlists.Any(p => p.Id != id && p.Name.Equals(newName, StringComparison.OrdinalIgnoreCase)))
        {
            SetStatus($"已存在同名列表「{newName}」", StatusLevel.Warning);
            return;
        }

        pl.Name = newName;
        ConfigStore.Save(_config);
        if (_navMode == NavMode.CustomPlaylist && _activeCustomPlaylistId == id)
            TxtViewTitle.Text = newName;
        UpdateSidebarVisuals();
        UpdateQueueIndicator();
        ScheduleAutoUploadFavorites();
        SetStatus($"已将列表重命名为「{newName}」", StatusLevel.Success);
    }

    private void MenuDeletePlaylist_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem mi || mi.Tag is not string id) return;
        var pl = _config.Playlists.FirstOrDefault(p => p.Id == id);
        if (pl == null) return;

        if (MessageBox.Show($"确定删除列表「{pl.Name}」吗？（不会删除本地 MIDI 文件）",
                "删除列表", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        _config.Playlists.Remove(pl);
        ConfigStore.Save(_config);
        if (_navMode == NavMode.CustomPlaylist && _activeCustomPlaylistId == id)
            SwitchNav(NavMode.LocalDefault);
        else
            UpdateSidebarVisuals();
        ScheduleAutoUploadFavorites();
        SetStatus($"已删除列表「{pl.Name}」");
    }

    // ---------------- Library, Favorites & Pruning ----------------

    private void RefreshLibrary()
    {
        // Prune any files/folders that were deleted externally on disk
        bool pruned = _config.PruneMissingFiles();
        if (pruned) ConfigStore.Save(_config);

        _allLibrarySongs.Clear();
        var files = ConfigStore.ScanMidiFiles(_config.LibraryFolders, _config.ImportedFiles, _config.ExcludedFiles);

        foreach (var path in files)
        {
            try
            {
                var song = MidiParser.ParseFile(path);
                _allLibrarySongs.Add(new LibrarySongItem
                {
                    FilePath = path,
                    OriginalTitle = song.Title,
                    Title = _config.GetDisplayTitle(path, song.Title),
                    DurationMs = song.DurationMs,
                    TrackCount = song.Tracks.Count,
                    NoteCount = song.Notes.Count,
                    InitialBpm = song.InitialBpm,
                    IsFavorite = _config.IsFavorite(path),
                    BatchCheckVisibility = _isBatchMode ? Visibility.Visible : Visibility.Collapsed
                });
            }
            catch
            {
                // Skip invalid MIDI files silently
            }
        }

        // Sync online results downloaded status if local files were removed externally
        bool onlineChanged = false;
        foreach (var it in _allOnlineMatches)
        {
            if (it.IsDownloaded && (string.IsNullOrEmpty(it.LocalPath) || !File.Exists(it.LocalPath)))
            {
                it.IsDownloaded = false;
                it.IsFavorite = false;
                it.LocalPath = string.Empty;
                onlineChanged = true;
            }
        }
        if (onlineChanged) LstOnline.Items.Refresh();

        // Clear player if currently loaded song was deleted externally
        if (_currentSong != null && !File.Exists(_currentSong.FilePath))
        {
            HandleRemovedCurrentSong(AppConfig.NormalizePath(_currentSong.FilePath));
        }

        RefreshFavoritesList();
        RebuildCurrentViewSongs();
        RefreshWatchedFoldersList();
        UpdateCurrentFavoriteButton();
        UpdateSidebarVisuals();
        _libraryWatcher.UpdateWatchedPaths(_config.LibraryFolders, _config.ImportedFiles);
    }

    private void RefreshFavoritesList()
    {
        _allFavoriteSongs.Clear();
        var lookup = _allLibrarySongs.ToDictionary(s => AppConfig.NormalizePath(s.FilePath), StringComparer.OrdinalIgnoreCase);
        var validPaths = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in _config.FavoritePaths)
        {
            string path = AppConfig.NormalizePath(raw);
            if (string.IsNullOrEmpty(path) || !File.Exists(path) || !seen.Add(path)) continue;
            validPaths.Add(path);

            if (lookup.TryGetValue(path, out var existing))
            {
                existing.IsFavorite = true;
                _allFavoriteSongs.Add(existing);
            }
            else
            {
                try
                {
                    var parsed = MidiParser.ParseFile(path);
                    _allFavoriteSongs.Add(new LibrarySongItem
                    {
                        FilePath = path,
                        OriginalTitle = parsed.Title,
                        Title = _config.GetDisplayTitle(path, parsed.Title),
                        DurationMs = parsed.DurationMs,
                        TrackCount = parsed.Tracks.Count,
                        NoteCount = parsed.Notes.Count,
                        InitialBpm = parsed.InitialBpm,
                        IsFavorite = true,
                        BatchCheckVisibility = _isBatchMode ? Visibility.Visible : Visibility.Collapsed
                    });
                }
                catch { }
            }
        }
        _config.FavoritePaths = validPaths;
    }

    private void RebuildCurrentViewSongs()
    {
        _currentViewSourceSongs.Clear();

        if (_navMode == NavMode.LocalDefault)
        {
            _currentViewSourceSongs.AddRange(_allLibrarySongs);
        }
        else if (_navMode == NavMode.Favorites)
        {
            _currentViewSourceSongs.AddRange(_allFavoriteSongs);
        }
        else if (_navMode == NavMode.CustomPlaylist)
        {
            var pl = GetActiveCustomPlaylist();
            if (pl != null)
            {
                var lookup = _allLibrarySongs.ToDictionary(s => AppConfig.NormalizePath(s.FilePath), StringComparer.OrdinalIgnoreCase);
                foreach (var raw in pl.SongPaths)
                {
                    string norm = AppConfig.NormalizePath(raw);
                    if (string.IsNullOrEmpty(norm) || !File.Exists(norm)) continue;
                    if (lookup.TryGetValue(norm, out var existing))
                    {
                        _currentViewSourceSongs.Add(existing);
                    }
                    else
                    {
                        try
                        {
                            var parsed = MidiParser.ParseFile(norm);
                            _currentViewSourceSongs.Add(new LibrarySongItem
                            {
                                FilePath = norm,
                                OriginalTitle = parsed.Title,
                                Title = _config.GetDisplayTitle(norm, parsed.Title),
                                DurationMs = parsed.DurationMs,
                                TrackCount = parsed.Tracks.Count,
                                NoteCount = parsed.Notes.Count,
                                InitialBpm = parsed.InitialBpm,
                                IsFavorite = _config.IsFavorite(norm),
                                BatchCheckVisibility = _isBatchMode ? Visibility.Visible : Visibility.Collapsed
                            });
                        }
                        catch { }
                    }
                }
            }
        }

        ApplyLibraryFilter();
    }

    private void ApplyLibraryFilter()
    {
        string q = TxtSearch.Text.Trim();
        TxtSearchPlaceholder.Visibility = string.IsNullOrEmpty(q) ? Visibility.Visible : Visibility.Collapsed;

        _filteredLibrary.Clear();
        foreach (var item in _currentViewSourceSongs)
        {
            item.BatchCheckVisibility = _isBatchMode ? Visibility.Visible : Visibility.Collapsed;
            if (string.IsNullOrEmpty(q)
                || item.Title.Contains(q, StringComparison.OrdinalIgnoreCase)
                || item.OriginalTitle.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                _filteredLibrary.Add(item);
            }
        }

        TxtViewCount.Text = string.IsNullOrEmpty(q)
            ? $"{_currentViewSourceSongs.Count} 首"
            : $"{_filteredLibrary.Count} / {_currentViewSourceSongs.Count} 首";

        if (_filteredLibrary.Count == 0)
        {
            TxtSongListEmpty.Visibility = Visibility.Visible;
            TxtSongListEmpty.Text = !string.IsNullOrEmpty(q)
                ? "没有匹配搜索关键词的曲谱"
                : _navMode switch
                {
                    NavMode.Favorites => "还没有收藏的曲谱\n在曲库、在线曲库或播放栏点击 ☆ 即可收藏",
                    NavMode.CustomPlaylist => "此列表还没有曲谱\n可在「默认」曲库右键歌曲 →「添加到列表」",
                    _ => "本地曲库为空\n点击左侧「➕ 添加曲谱」导入目录或拖入 .mid 文件"
                };
        }
        else
        {
            TxtSongListEmpty.Visibility = Visibility.Collapsed;
        }

        UpdateBatchCountText();
    }

    private void RefreshWatchedFoldersList()
    {
        _watchedFolders.Clear();
        string onlineDir = AppConfig.NormalizePath(ConfigStore.OnlineDownloadsDirectory);
        string webDavDir = AppConfig.NormalizePath(ConfigStore.WebDavSyncedDirectory);

        foreach (var folder in _config.LibraryFolders)
        {
            string norm = AppConfig.NormalizePath(folder);
            if (norm.Equals(onlineDir, StringComparison.OrdinalIgnoreCase) ||
                norm.Equals(webDavDir, StringComparison.OrdinalIgnoreCase))
                continue;
            _watchedFolders.Add(norm);
        }
        TxtWatchedFoldersEmpty.Visibility = _watchedFolders.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SyncFavoriteStates()
    {
        foreach (var s in _allLibrarySongs)
            s.IsFavorite = _config.IsFavorite(s.FilePath);
        foreach (var it in _allOnlineMatches)
            it.IsFavorite = it.IsDownloaded && _config.IsFavorite(it.LocalPath);

        RefreshFavoritesList();
        if (_navMode is NavMode.LocalDefault or NavMode.Favorites or NavMode.CustomPlaylist)
            RebuildCurrentViewSongs();
        LstLibrary.Items.Refresh();
        LstOnline.Items.Refresh();
        UpdateCurrentFavoriteButton();
        UpdateSidebarVisuals();
    }

    private void UpdateCurrentFavoriteButton()
    {
        if (BtnFavoriteCurrent == null) return;
        bool hasSong = _currentSong != null && !string.IsNullOrWhiteSpace(_currentSong.FilePath);
        bool isFav = hasSong && _config.IsFavorite(_currentSong!.FilePath);
        BtnFavoriteCurrent.IsEnabled = hasSong;
        BtnFavoriteCurrent.Content = isFav ? "★" : "☆";
        BtnFavoriteCurrent.ToolTip = isFav ? "取消收藏当前曲谱" : "收藏当前曲谱";
        BtnFavoriteCurrent.Foreground = (Brush)FindResource(isFav ? "WarningBrush" : "TextSecondaryBrush");
    }

    private void ToggleFavoritePath(string path, string? displayTitle = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        bool nowFav = _config.ToggleFavorite(path);
        ConfigStore.Save(_config);
        SyncFavoriteStates();
        ScheduleAutoUploadFavorites();

        string title = string.IsNullOrWhiteSpace(displayTitle) ? Path.GetFileNameWithoutExtension(path) : displayTitle;
        SetStatus(nowFav
            ? $"已加入收藏夹：《{title}》（共 {_allFavoriteSongs.Count} 首收藏）"
            : $"已取消收藏：《{title}》", nowFav ? StatusLevel.Success : StatusLevel.Info);
    }

    // ---------------- WebDAV Auto & Manual Upload / Sync ----------------

    private void ScheduleAutoUploadFavorites()
    {
        if (!_config.WebDav.Enabled || !_config.WebDav.AutoUploadFavorites || !_config.WebDav.IsConfigured)
            return;

        _autoUploadCts?.Cancel();
        _autoUploadCts?.Dispose();
        _autoUploadCts = new CancellationTokenSource();
        var ct = _autoUploadCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(2000, ct);
                var res = await _webDavService.UploadFavoritesAsync(_config, ct);
                if (!ct.IsCancellationRequested && !_isClosing)
                {
                    await Dispatcher.BeginInvoke(() =>
                    {
                        SetStatus(res.Success ? $"☁ 自动上传成功：{res.Message}" : res.Message,
                            res.Success ? StatusLevel.Success : StatusLevel.Warning);
                    });
                }
            }
            catch (OperationCanceledException) { }
        }, ct);
    }

    private async void BtnUploadFavorites_Click(object sender, RoutedEventArgs e)
    {
        if (!_config.WebDav.IsConfigured)
        {
            SetStatus("请先在设置中配置 WebDAV 服务器与账号密码", StatusLevel.Warning);
            OpenSettingsDialog(initialTab: 3);
            return;
        }

        BtnUploadFavorites.IsEnabled = false;
        BtnSyncFavorites.IsEnabled = false;
        SetStatus("正在手动上传收藏夹到 WebDAV...", StatusLevel.Info);
        try
        {
            var res = await _webDavService.UploadFavoritesAsync(_config);
            SetStatus(res.Message, res.Success ? StatusLevel.Success : StatusLevel.Error);
        }
        finally
        {
            BtnUploadFavorites.IsEnabled = true;
            BtnSyncFavorites.IsEnabled = true;
        }
    }

    private async void BtnSyncFavorites_Click(object sender, RoutedEventArgs e)
    {
        if (!_config.WebDav.IsConfigured)
        {
            SetStatus("请先在设置中配置 WebDAV 服务器与账号密码", StatusLevel.Warning);
            OpenSettingsDialog(initialTab: 3);
            return;
        }

        await RunWebDavSyncAsync(isSilentStartup: false);
    }

    private async Task RunWebDavSyncAsync(bool isSilentStartup)
    {
        BtnUploadFavorites.IsEnabled = false;
        BtnSyncFavorites.IsEnabled = false;
        if (!isSilentStartup) SetStatus("正在与 WebDAV 双向同步收藏夹...", StatusLevel.Info);
        try
        {
            var knownPaths = _allLibrarySongs.Select(s => s.FilePath).ToList();
            var res = await _webDavService.SyncFavoritesAsync(_config, knownPaths);
            if (res.Success)
            {
                RefreshLibrary();
                if (_currentSong != null && _config.TryGetSongProfile(_currentSong.FilePath, out var syncedProf))
                {
                    _currentSpeed = syncedProf.Speed;
                    _transposeSemitones = syncedProf.TransposeSemitones;
                    _octaveShift = syncedProf.OctaveShift;
                    UpdateSongMetaText();
                    UpdateParamsSummary();
                    SyncFloatingBarSongInfo();
                }
                SetStatus(res.Message, StatusLevel.Success);
            }
            else if (!isSilentStartup)
            {
                SetStatus(res.Message, StatusLevel.Error);
            }
        }
        finally
        {
            BtnUploadFavorites.IsEnabled = true;
            BtnSyncFavorites.IsEnabled = true;
        }
    }

    // ---------------- Song Loading & Meta ----------------

    private bool LoadSongByPath(string filePath, bool autoSmartTranspose = false)
    {
        if (!File.Exists(filePath))
        {
            HandleRemovedCurrentSong(AppConfig.NormalizePath(filePath));
            RefreshLibrary();
            SetStatus($"本地文件已被删除，已自动从目录中清理：{Path.GetFileName(filePath)}", StatusLevel.Warning);
            return false;
        }

        try
        {
            var song = MidiParser.ParseFile(filePath);
            _currentSong = song;
            _engine.LoadSong(song);

            _currentTracks.Clear();
            foreach (var tr in song.Tracks) _currentTracks.Add(tr);
            TxtTracksEmpty.Visibility = _currentTracks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            if (_config.TryGetSongProfile(filePath, out var savedProfile))
            {
                _currentSpeed = savedProfile.Speed;
                _transposeSemitones = savedProfile.TransposeSemitones;
                _octaveShift = savedProfile.OctaveShift;
                _lastTransposeWasAuto = false;
            }
            else
            {
                _currentSpeed = 1.0;
                _transposeSemitones = 0;
                _octaveShift = 0;
                _lastTransposeWasAuto = false;

                if (autoSmartTranspose)
                    RunSmartTranspose(silent: true, isAuto: true);
                else if (_config.AutoSmartTransposeBelowThreshold)
                    TryAutoSmartTransposeIfBelowThreshold(silent: false);
            }

            TxtCurrentTitle.Text = _config.GetDisplayTitle(song.FilePath, song.Title);
            UpdateSongMetaText();
            UpdateParamsSummary();
            UpdateCurrentFavoriteButton();
            SyncFloatingBarSongInfo();
            HighlightCurrentInList(filePath);
            return true;
        }
        catch (Exception ex)
        {
            SetStatus($"解析 MIDI 失败：{ex.Message}", StatusLevel.Error);
            return false;
        }
    }

    private void HighlightCurrentInList(string filePath)
    {
        string norm = AppConfig.NormalizePath(filePath);
        bool prev = _isInitializing;
        _isInitializing = true;
        try
        {
            var libMatch = _filteredLibrary.FirstOrDefault(s => AppConfig.NormalizePath(s.FilePath).Equals(norm, StringComparison.OrdinalIgnoreCase));
            if (libMatch != null)
            {
                LstLibrary.SelectedItem = libMatch;
                if (PanelSongList.Visibility == Visibility.Visible) LstLibrary.ScrollIntoView(libMatch);
            }

            var onlineMatch = _onlineResults.FirstOrDefault(it => it.IsDownloaded && AppConfig.NormalizePath(it.LocalPath).Equals(norm, StringComparison.OrdinalIgnoreCase));
            if (onlineMatch != null)
            {
                LstOnline.SelectedItem = onlineMatch;
                if (PanelOnlineLibrary.Visibility == Visibility.Visible) LstOnline.ScrollIntoView(onlineMatch);
            }
        }
        finally
        {
            _isInitializing = prev;
        }
    }

    private void UpdateSongMetaText()
    {
        if (_currentSong == null)
        {
            TxtCurrentMeta.Text = "请在左侧曲库中选择一首 .mid 曲谱";
            if (HitRateBanner != null) HitRateBanner.Visibility = Visibility.Collapsed;
            return;
        }

        TxtCurrentMeta.Text = $"时长 {LibrarySongItem.FormatMs(_currentSong.DurationMs)} · BPM {_currentSong.InitialBpm:0.#} · {_currentSong.Tracks.Count} 轨";

        if (HitRateBanner == null) return;
        HitRateBanner.Visibility = Visibility.Visible;

        var opts = BuildPlaybackOptions();
        var eval = PitchMapper.EvaluateHitRate(_currentSong, _currentPreset, opts);
        var best = PitchMapper.FindBestTranspose(_currentSong, _currentPreset, opts);
        int threshold = Math.Clamp(_config.SmartTransposeThresholdPercent, 50, 99);

        bool belowThreshold = eval.ExactHitPercent < threshold;
        bool isTransposed = _transposeSemitones != 0 || _octaveShift != 0;
        bool canImprove = best.ExactHitPercent > eval.ExactHitPercent + 0.05
            && (best.TransposeSemitones != _transposeSemitones || best.OctaveShift != _octaveShift);

        TxtHitRatePercent.Text = $"{eval.ExactHitPercent:0.0}%";
        if (!belowThreshold)
            TxtHitRatePercent.Foreground = (Brush)FindResource("SuccessBrush");
        else if (eval.ExactHitPercent < Math.Max(60, threshold - 20))
            TxtHitRatePercent.Foreground = (Brush)FindResource("DangerBrush");
        else
            TxtHitRatePercent.Foreground = (Brush)FindResource("WarningBrush");

        HitRateBanner.ToolTip = _config.OutOfRange == OutOfRangePolicy.FoldOctave
            ? $"当前键位「{_currentPreset.Name}」精确命中率：{eval.ExactHitPercent:0.0}%（{eval.ExactHits}/{eval.TotalNotes} 音符）\n其中原音域直接命中：{eval.InRangeHitPercent:0.0}%（{eval.InRangeHits}），八度折返精确命中：{eval.FoldedHits}"
            : $"当前键位「{_currentPreset.Name}」原音域精确命中率：{eval.ExactHitPercent:0.0}%（{eval.ExactHits}/{eval.TotalNotes} 音符）";

        if (isTransposed)
        {
            string transLabel = (_transposeSemitones != 0, _octaveShift != 0) switch
            {
                (true, true) => $"移调 {_transposeSemitones:+#;-#;0} · 八度 {_octaveShift:+#;-#;0}",
                (true, false) => $"移调 {_transposeSemitones:+#;-#;0}",
                _ => $"八度 {_octaveShift:+#;-#;0}"
            };
            TxtTransposeState.Text = (_lastTransposeWasAuto ? "自动" : "") + transLabel;
            BadgeTransposeState.Visibility = Visibility.Visible;
            BtnResetTranspose.Visibility = Visibility.Visible;
        }
        else
        {
            BadgeTransposeState.Visibility = Visibility.Collapsed;
            BtnResetTranspose.Visibility = Visibility.Collapsed;
        }

        if (belowThreshold && canImprove)
        {
            HitRateBanner.Background = new SolidColorBrush(Color.FromArgb(28, 245, 158, 11));
            HitRateBanner.BorderBrush = (Brush)FindResource("WarningBrush");
            TxtHitRateSuggestion.Text = $"低于 {threshold}%，建议开启智能移调（可提至 {best.ExactHitPercent:0.0}%）";
            TxtHitRateSuggestion.Foreground = (Brush)FindResource("WarningBrush");
            TxtHitRateSuggestion.FontWeight = FontWeights.SemiBold;
            BtnQuickSmartTranspose.Style = (Style)FindResource("PrimaryButton");
            BtnQuickSmartTranspose.Visibility = Visibility.Visible;
        }
        else if (belowThreshold)
        {
            HitRateBanner.Background = new SolidColorBrush(Color.FromArgb(20, 245, 158, 11));
            HitRateBanner.BorderBrush = (Brush)FindResource("WarningBrush");
            TxtHitRateSuggestion.Text = isTransposed
                ? "已是当前键位最佳调性（建议换 C 调谱或 36 键）"
                : $"低于 {threshold}%（已是最佳调性，建议换 C 调谱或 36 键）";
            TxtHitRateSuggestion.Foreground = (Brush)FindResource(isTransposed ? "TextSecondaryBrush" : "WarningBrush");
            TxtHitRateSuggestion.FontWeight = FontWeights.Normal;
            BtnQuickSmartTranspose.Style = (Style)FindResource("GhostButton");
            BtnQuickSmartTranspose.Visibility = isTransposed ? Visibility.Collapsed : Visibility.Visible;
        }
        else
        {
            HitRateBanner.Background = (Brush)FindResource("SurfaceAltBrush");
            HitRateBanner.BorderBrush = (Brush)FindResource("BorderBrushSubtle");
            if (canImprove)
            {
                TxtHitRateSuggestion.Text = $"智能移调可提至 {best.ExactHitPercent:0.0}%";
                TxtHitRateSuggestion.Foreground = (Brush)FindResource("TextSecondaryBrush");
                TxtHitRateSuggestion.FontWeight = FontWeights.Normal;
                BtnQuickSmartTranspose.Style = (Style)FindResource("GhostButton");
                BtnQuickSmartTranspose.Visibility = Visibility.Visible;
            }
            else if (isTransposed)
            {
                TxtHitRateSuggestion.Text = "✓ 已优化至最佳调性";
                TxtHitRateSuggestion.Foreground = (Brush)FindResource("SuccessBrush");
                TxtHitRateSuggestion.FontWeight = FontWeights.Normal;
                BtnQuickSmartTranspose.Visibility = Visibility.Collapsed;
            }
            else
            {
                TxtHitRateSuggestion.Text = "✓ 调性匹配良好";
                TxtHitRateSuggestion.Foreground = (Brush)FindResource("SuccessBrush");
                TxtHitRateSuggestion.FontWeight = FontWeights.Normal;
                BtnQuickSmartTranspose.Style = (Style)FindResource("GhostButton");
                BtnQuickSmartTranspose.Visibility = Visibility.Visible;
            }
        }
    }

    private void SyncFloatingBarSongInfo()
    {
        string shortPreset = _currentPreset.Id switch
        {
            "genshin_21" => "原神 21键",
            "genshin_woyanisha_14" => "原神 沃雅妮莎(14键)",
            "naraka_21" => "永劫 古筝(21键)",
            "naraka_guzheng_master_36" => "永劫 古筝大师(36键)",
            "universal_36_keys" => "通用 36键",
            _ => _currentPreset.Name.Length > 12 ? _currentPreset.Name[..12] + "…" : _currentPreset.Name
        };
        string displayTitle = _currentSong == null
            ? "未选择曲谱"
            : (_config.GetCustomSongName(_currentSong.FilePath) is { Length: > 0 } cn ? cn : _currentSong.Title);
        _floatingBar.UpdateSong(displayTitle, shortPreset, _currentSpeed);
    }

    private PlaybackOptions BuildPlaybackOptions()
    {
        var enabledTracks = _currentTracks.Where(t => t.IsEnabled).Select(t => t.Index).ToHashSet();
        return new PlaybackOptions
        {
            Speed = _currentSpeed,
            TransposeSemitones = _transposeSemitones,
            OctaveShift = _octaveShift,
            CountdownSeconds = _config.CountdownSeconds,
            PressMode = _config.PressMode,
            OutOfRange = _config.OutOfRange,
            Semitone = _config.Semitone,
            TapDurationMs = _config.TapDurationMs,
            SkipDrums = _config.SkipDrums,
            OnlyWhenGameFocused = _config.OnlyWhenGameFocused,
            IgnoreSelfWindow = true,
            EnabledTrackIndices = enabledTracks
        };
    }

    // ---------------- Playback Actions ----------------

    private async void TogglePlayPause()
    {
        if (_currentSong == null)
        {
            if (_navMode == NavMode.Online && _onlineResults.Count > 0)
            {
                var firstOnline = LstOnline.SelectedItem as OnlineTrackItem ?? _onlineResults[0];
                if (!await DownloadAndLoadOnlineTrackAsync(firstOnline, null)) return;
            }
            else if (_filteredLibrary.Count > 0)
            {
                if (!LoadSongByPath(_filteredLibrary[0].FilePath)) return;
            }
            else if (_allLibrarySongs.Count > 0)
            {
                if (!LoadSongByPath(_allLibrarySongs[0].FilePath)) return;
            }
            else
            {
                SetStatus("请先在「添加曲谱」导入或从「在线曲库」下载 .mid 曲谱。", StatusLevel.Warning);
                return;
            }
        }

        _engine.PlayOrPause(_currentPreset, BuildPlaybackOptions());
    }

    private void EmergencyStop()
    {
        _engine.Stop();
        SetStatus("已紧急停止并释放所有按键", StatusLevel.Warning);
    }

    private async void PlayPrevSong() => await StepActiveListAsync(-1, autoStart: _engine.State == PlaybackState.Playing);
    private async void PlayNextSong() => await StepActiveListAsync(+1, autoStart: _engine.State == PlaybackState.Playing);

    private async Task StepActiveListAsync(int delta, bool autoStart)
    {
        if (_navMode == NavMode.Online && _allOnlineMatches.Count > 0)
        {
            int curIdx = -1;
            if (LstOnline.SelectedItem is OnlineTrackItem sel)
                curIdx = _allOnlineMatches.IndexOf(sel);
            if (curIdx < 0 && _currentSong != null)
            {
                string curNorm = AppConfig.NormalizePath(_currentSong.FilePath);
                for (int i = 0; i < _allOnlineMatches.Count; i++)
                {
                    if (_allOnlineMatches[i].IsDownloaded &&
                        AppConfig.NormalizePath(_allOnlineMatches[i].LocalPath).Equals(curNorm, StringComparison.OrdinalIgnoreCase))
                    {
                        curIdx = i;
                        break;
                    }
                }
            }

            int nextIdx = ComputeNextIndex(curIdx, _allOnlineMatches.Count, delta);
            var target = _allOnlineMatches[nextIdx];

            int pageSize = Math.Max(1, _onlinePageSize);
            int targetPage = (nextIdx / pageSize) + 1;
            if (targetPage != _onlinePage)
            {
                _onlinePage = targetPage;
                RenderOnlineCurrentPage();
            }

            bool prev = _isInitializing;
            _isInitializing = true;
            LstOnline.SelectedItem = target;
            _isInitializing = prev;

            if (await DownloadAndLoadOnlineTrackAsync(target, null))
            {
                if (autoStart)
                    _engine.StartFromBeginning(_currentPreset, BuildPlaybackOptions(), skipCountdown: true);
                else
                    SetStatus($"已切换曲目：{target.Title}");
            }
            return;
        }

        IReadOnlyList<LibrarySongItem> queue = _filteredLibrary.Count > 0
            ? _filteredLibrary
            : (_currentViewSourceSongs.Count > 0 ? _currentViewSourceSongs : _allLibrarySongs);

        if (queue.Count == 0)
        {
            SetStatus("当前曲库列表为空，无法切换曲目", StatusLevel.Warning);
            return;
        }

        int curLocalIdx = -1;
        if (_currentSong != null)
        {
            string curNorm = AppConfig.NormalizePath(_currentSong.FilePath);
            for (int i = 0; i < queue.Count; i++)
            {
                if (AppConfig.NormalizePath(queue[i].FilePath).Equals(curNorm, StringComparison.OrdinalIgnoreCase))
                {
                    curLocalIdx = i;
                    break;
                }
            }
        }

        int nextLocalIdx = ComputeNextIndex(curLocalIdx, queue.Count, delta);
        if (LoadSongByPath(queue[nextLocalIdx].FilePath))
        {
            if (autoStart)
                _engine.StartFromBeginning(_currentPreset, BuildPlaybackOptions(), skipCountdown: true);
            else
                SetStatus($"已切换曲目：{_currentSong?.Title}");
        }
    }

    private int ComputeNextIndex(int curIdx, int count, int delta)
    {
        if (count <= 1) return 0;
        if (_config.RepeatMode == RepeatPlayMode.Shuffle)
        {
            int next;
            do { next = _rng.Next(count); } while (next == curIdx);
            return next;
        }
        if (curIdx < 0) return delta >= 0 ? 0 : count - 1;
        return (curIdx + delta + count) % count;
    }

    private async void HandleSongCompleted()
    {
        if (_isClosing || _currentSong == null) return;

        switch (_config.RepeatMode)
        {
            case RepeatPlayMode.SingleOnce:
                SetStatus($"演奏完成：{_currentSong.Title}", StatusLevel.Success);
                break;
            case RepeatPlayMode.SingleLoop:
                _engine.StartFromBeginning(_currentPreset, BuildPlaybackOptions(), skipCountdown: true);
                break;
            case RepeatPlayMode.ListLoop:
            case RepeatPlayMode.Shuffle:
                await StepActiveListAsync(+1, autoStart: true);
                break;
        }
    }

    private bool TryAutoSmartTransposeIfBelowThreshold(bool silent = false)
    {
        if (_currentSong == null) return false;
        var baseOpts = BuildPlaybackOptions();
        var currentEval = PitchMapper.EvaluateHitRate(_currentSong, _currentPreset, baseOpts);
        int threshold = Math.Clamp(_config.SmartTransposeThresholdPercent, 50, 99);
        if (currentEval.ExactHitPercent >= threshold) return false;

        var best = PitchMapper.FindBestTranspose(_currentSong, _currentPreset, baseOpts);
        if (best.ExactHitPercent <= currentEval.ExactHitPercent + 0.05) return false;

        _transposeSemitones = Math.Clamp(best.TransposeSemitones, -12, 12);
        _octaveShift = Math.Clamp(best.OctaveShift, -2, 2);
        _lastTransposeWasAuto = true;
        if (!silent)
        {
            SetStatus($"精确命中率 {currentEval.ExactHitPercent:0.0}% 低于 {threshold}%，已自动智能移调至 {best.ExactHitPercent:0.0}%", StatusLevel.Success);
        }
        return true;
    }

    private void RunSmartTranspose(bool silent = false, bool isAuto = false)
    {
        if (_currentSong == null) return;
        var beforeEval = PitchMapper.EvaluateHitRate(_currentSong, _currentPreset, BuildPlaybackOptions());
        var res = PitchMapper.FindBestTranspose(_currentSong, _currentPreset, BuildPlaybackOptions());
        _transposeSemitones = Math.Clamp(res.TransposeSemitones, -12, 12);
        _octaveShift = Math.Clamp(res.OctaveShift, -2, 2);
        _lastTransposeWasAuto = isAuto;
        ApplyLiveTransposeIfPlaying();
        UpdateSongMetaText();
        UpdateParamsSummary();
        if (!silent)
        {
            bool changed = Math.Abs(res.ExactHitPercent - beforeEval.ExactHitPercent) >= 0.05;
            string detail = changed
                ? $"精确命中率 {beforeEval.ExactHitPercent:0.0}% → {res.ExactHitPercent:0.0}%"
                : $"当前已是最佳调性（精确命中率 {res.ExactHitPercent:0.0}%）";
            SetStatus($"智能移调完成：移调 {_transposeSemitones:+#;-#;0}，八度 {_octaveShift:+#;-#;0}，{detail}", StatusLevel.Success);
        }
    }

    private void ApplyLiveTransposeIfPlaying()
    {
        if (_currentSong != null && (_engine.State == PlaybackState.Playing || _engine.State == PlaybackState.CountingDown))
        {
            _engine.Seek(_engine.CurrentPositionMs, _currentPreset, BuildPlaybackOptions());
        }
    }

    private void BtnQuickSmartTranspose_Click(object sender, RoutedEventArgs e)
    {
        RunSmartTranspose(silent: false, isAuto: false);
        SaveCurrentSongProfile();
    }

    private void BtnResetTranspose_Click(object sender, RoutedEventArgs e)
    {
        _transposeSemitones = 0;
        _octaveShift = 0;
        _lastTransposeWasAuto = false;
        ApplyLiveTransposeIfPlaying();
        UpdateSongMetaText();
        UpdateParamsSummary();
        SaveCurrentSongProfile();
        SetStatus("已还原为原调（移调 0 · 八度 0）", StatusLevel.Info);
    }

    // ---------------- Add Score / Import Handlers ----------------

    private void BtnImportFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "选择包含 .mid / .midi 曲谱的文件夹" };
        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
        {
            if (!_config.LibraryFolders.Contains(dlg.FolderName, StringComparer.OrdinalIgnoreCase))
                _config.LibraryFolders.Add(dlg.FolderName);
            ConfigStore.Save(_config);
            RefreshLibrary();
            SwitchNav(NavMode.LocalDefault);
            SetStatus($"已导入曲库目录：{dlg.FolderName}（当前共 {_allLibrarySongs.Count} 首）", StatusLevel.Success);
        }
    }

    private void BtnRemoveFolder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string folder) return;
        string norm = AppConfig.NormalizePath(folder);
        _config.LibraryFolders.RemoveAll(f => AppConfig.NormalizePath(f).Equals(norm, StringComparison.OrdinalIgnoreCase));
        ConfigStore.Save(_config);
        RefreshLibrary();
        SetStatus($"已移除监听目录：{folder}");
    }

    private void BtnImportPdf_Click(object sender, RoutedEventArgs e) => OpenPdfImportDialog(null);

    private void OpenPdfImportDialog(string? initialPath)
    {
        var dlg = new PdfImportWindow(_config, initialPath) { Owner = this };
        if (dlg.ShowDialog() == true && dlg.ConvertedTracks.Count > 0)
        {
            foreach (var tr in dlg.ConvertedTracks)
                _config.UnexcludeFile(tr.MidiPath);
            ConfigStore.Save(_config);
            SwitchNav(NavMode.LocalDefault);
            RefreshLibrary();
            LoadSongByPath(dlg.ConvertedTracks[0].MidiPath);
            var first = dlg.ConvertedTracks[0];
            SetStatus($"PDF/乐谱转换入库成功：《{first.Title}》（{first.TrackCount} 轨 · {first.NoteCount} 音符）", StatusLevel.Success);
        }
    }

    private void BtnImportFiles_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择 MIDI / 五线谱 PDF / MusicXML 曲谱文件",
            Filter = "曲谱文件 (*.mid;*.midi;*.pdf;*.mxl;*.musicxml;*.xml)|*.mid;*.midi;*.pdf;*.mxl;*.musicxml;*.xml|MIDI 曲谱 (*.mid;*.midi)|*.mid;*.midi|五线谱 PDF / 图片 (*.pdf;*.png;*.jpg)|*.pdf;*.png;*.jpg;*.jpeg|所有文件 (*.*)|*.*",
            Multiselect = true
        };
        if (dlg.ShowDialog() == true)
            ImportDroppedPaths(dlg.FileNames);
    }

    private void ImportDroppedPaths(IEnumerable<string> paths)
    {
        int addedFiles = 0;
        string? firstAdded = null;
        string? firstPdfToConvert = null;
        var pdfConverter = new PdfSheetConverterService();

        foreach (var p in paths)
        {
            if (Directory.Exists(p))
            {
                if (!_config.LibraryFolders.Contains(p, StringComparer.OrdinalIgnoreCase))
                    _config.LibraryFolders.Add(p);
                addedFiles++;
            }
            else if (File.Exists(p))
            {
                string ext = Path.GetExtension(p);
                if (ext.Equals(".mid", StringComparison.OrdinalIgnoreCase) || ext.Equals(".midi", StringComparison.OrdinalIgnoreCase))
                {
                    _config.UnexcludeFile(p);
                    if (!_config.ImportedFiles.Contains(p, StringComparer.OrdinalIgnoreCase))
                        _config.ImportedFiles.Add(p);
                    firstAdded ??= p;
                    addedFiles++;
                }
                else if (PdfSheetConverterService.IsMusicXml(p))
                {
                    try
                    {
                        var conv = pdfConverter.ConvertMusicXmlToMidiFile(p, ConfigStore.PdfConvertedDirectory);
                        _config.UnexcludeFile(conv.MidiPath);
                        firstAdded ??= conv.MidiPath;
                        addedFiles++;
                    }
                    catch (Exception ex)
                    {
                        SetStatus($"MusicXML 转换失败：{ex.Message}", StatusLevel.Error);
                    }
                }
                else if (PdfSheetConverterService.IsPdfOrSheetImage(p))
                {
                    firstPdfToConvert ??= p;
                }
            }
        }

        if (addedFiles > 0)
        {
            ConfigStore.Save(_config);
            RefreshLibrary();
            if (_navMode == NavMode.AddScore) SwitchNav(NavMode.LocalDefault);
            if (firstAdded != null) LoadSongByPath(firstAdded);
            SetStatus($"导入完成，当前本地曲库共 {_allLibrarySongs.Count} 首", StatusLevel.Success);
        }

        if (firstPdfToConvert != null)
            OpenPdfImportDialog(firstPdfToConvert);
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] files)
            ImportDroppedPaths(files);
    }

    // ---------------- Unified Song List UI Handlers ----------------

    private void BtnRefreshLibrary_Click(object sender, RoutedEventArgs e)
    {
        RefreshLibrary();
        SetStatus($"已刷新本地曲库，共 {_allLibrarySongs.Count} 首");
    }

    private void TxtSearch_TextChanged(object sender, TextChangedEventArgs e) => ApplyLibraryFilter();

    private void LstLibrary_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing || _isBatchMode || LstLibrary.SelectedItems.Count > 1) return;
        if (LstLibrary.SelectedItem is LibrarySongItem item && _engine.State == PlaybackState.Stopped)
            LoadSongByPath(item.FilePath);
    }

    private void LstLibrary_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (LstLibrary.SelectedItem is LibrarySongItem item && LoadSongByPath(item.FilePath))
            _engine.StartFromBeginning(_currentPreset, BuildPlaybackOptions(), skipCountdown: false);
    }

    private void LstLibrary_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        // Populate "添加到列表" submenu dynamically
        MenuAddToPlaylist.Items.Clear();
        foreach (var pl in _config.Playlists)
        {
            var mi = new MenuItem { Header = $"📁 {pl.Name}", Tag = pl.Id };
            mi.Click += MenuAddSelectedToPlaylist_Click;
            MenuAddToPlaylist.Items.Add(mi);
        }
        if (_config.Playlists.Count > 0)
            MenuAddToPlaylist.Items.Add(new Separator());

        var newPlItem = new MenuItem { Header = "＋ 新建列表并添加..." };
        newPlItem.Click += MenuCreatePlaylistAndAddSelected_Click;
        MenuAddToPlaylist.Items.Add(newPlItem);

        // Show "从当前列表移除" only in Favorites or CustomPlaylist view
        if (_navMode == NavMode.CustomPlaylist)
        {
            MenuRemoveFromCurrentList.Header = "从此列表移除";
            MenuRemoveFromCurrentList.Visibility = Visibility.Visible;
        }
        else if (_navMode == NavMode.Favorites)
        {
            MenuRemoveFromCurrentList.Header = "取消收藏";
            MenuRemoveFromCurrentList.Visibility = Visibility.Visible;
        }
        else
        {
            MenuRemoveFromCurrentList.Visibility = Visibility.Collapsed;
        }
    }

    private void MenuAddSelectedToPlaylist_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem mi || mi.Tag is not string plId) return;
        var items = GetContextTargetLibraryItems();
        if (items.Count == 0) return;

        int added = 0;
        foreach (var it in items)
        {
            if (_config.AddSongToPlaylist(plId, it.FilePath)) added++;
        }
        ConfigStore.Save(_config);
        UpdateSidebarVisuals();
        if (_navMode == NavMode.CustomPlaylist && _activeCustomPlaylistId == plId)
            RebuildCurrentViewSongs();
        ScheduleAutoUploadFavorites();

        string plName = _config.Playlists.FirstOrDefault(p => p.Id == plId)?.Name ?? "列表";
        SetStatus(added > 0 ? $"已添加 {added} 首曲目到「{plName}」" : $"所选曲目已在「{plName}」中", StatusLevel.Success);
    }

    private void MenuCreatePlaylistAndAddSelected_Click(object sender, RoutedEventArgs e)
    {
        var items = GetContextTargetLibraryItems();
        var pl = CreateNewPlaylistInteractive();
        if (pl == null || items.Count == 0) return;

        foreach (var it in items)
            _config.AddSongToPlaylist(pl.Id, it.FilePath);
        ConfigStore.Save(_config);
        SwitchNav(NavMode.CustomPlaylist, pl.Id);
        ScheduleAutoUploadFavorites();
        SetStatus($"已创建「{pl.Name}」并添加 {items.Count} 首曲目", StatusLevel.Success);
    }

    private void MenuRemoveFromCurrentList_Click(object sender, RoutedEventArgs e)
    {
        var items = GetContextTargetLibraryItems();
        if (items.Count == 0) return;
        RemoveItemsFromCurrentList(items);
    }

    private void RemoveItemsFromCurrentList(List<LibrarySongItem> items)
    {
        if (_navMode == NavMode.Favorites)
        {
            foreach (var it in items) _config.RemoveFavorite(it.FilePath);
            ConfigStore.Save(_config);
            SyncFavoriteStates();
            ScheduleAutoUploadFavorites();
            SetStatus($"已取消收藏 {items.Count} 首曲目");
        }
        else if (_navMode == NavMode.CustomPlaylist && _activeCustomPlaylistId != null)
        {
            foreach (var it in items) _config.RemoveSongFromPlaylist(_activeCustomPlaylistId, it.FilePath);
            ConfigStore.Save(_config);
            RebuildCurrentViewSongs();
            UpdateSidebarVisuals();
            ScheduleAutoUploadFavorites();
            SetStatus($"已从当前列表移出 {items.Count} 首曲目");
        }
    }

    private void MenuLibraryPlay_Click(object sender, RoutedEventArgs e)
    {
        if (LstLibrary.SelectedItem is LibrarySongItem item && LoadSongByPath(item.FilePath))
            _engine.StartFromBeginning(_currentPreset, BuildPlaybackOptions(), skipCountdown: false);
    }

    private void MenuLibraryOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (LstLibrary.SelectedItem is LibrarySongItem item && File.Exists(item.FilePath))
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{item.FilePath}\"") { UseShellExecute = true });
    }

    private void SetBatchMode(bool on)
    {
        _isBatchMode = on;
        PanelBatchBar.Visibility = _isBatchMode ? Visibility.Visible : Visibility.Collapsed;
        BtnBatchMode.Content = _isBatchMode ? "完成" : "多选";
        BtnBatchMode.Style = (Style)FindResource(_isBatchMode ? "PrimaryButton" : "GhostButton");

        foreach (var item in _allLibrarySongs)
        {
            item.BatchCheckVisibility = _isBatchMode ? Visibility.Visible : Visibility.Collapsed;
            if (!_isBatchMode) item.IsBatchChecked = false;
        }
        foreach (var item in _filteredLibrary)
        {
            item.BatchCheckVisibility = _isBatchMode ? Visibility.Visible : Visibility.Collapsed;
            if (!_isBatchMode) item.IsBatchChecked = false;
        }
        LstLibrary.Items.Refresh();
        UpdateBatchCountText();
    }

    private void BtnBatchMode_Click(object sender, RoutedEventArgs e) => SetBatchMode(!_isBatchMode);
    private void BatchCheck_Changed(object sender, RoutedEventArgs e) => UpdateBatchCountText();

    private void UpdateBatchCountText()
    {
        int cnt = _filteredLibrary.Count(x => x.IsBatchChecked);
        TxtBatchCount.Text = $"已选 {cnt} 首";
    }

    private void BtnBatchSelectAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _filteredLibrary) item.IsBatchChecked = true;
        LstLibrary.Items.Refresh();
        UpdateBatchCountText();
    }

    private void BtnBatchInvert_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _filteredLibrary) item.IsBatchChecked = !item.IsBatchChecked;
        LstLibrary.Items.Refresh();
        UpdateBatchCountText();
    }

    private void BtnBatchRemove_Click(object sender, RoutedEventArgs e)
    {
        var items = _filteredLibrary.Where(x => x.IsBatchChecked).ToList();
        if (items.Count == 0)
        {
            SetStatus("请先勾选要移出的曲目", StatusLevel.Warning);
            return;
        }
        if (_navMode is NavMode.Favorites or NavMode.CustomPlaylist)
            RemoveItemsFromCurrentList(items);
        else
            RemoveLibraryItems(items);
    }

    private void BtnBatchDelete_Click(object sender, RoutedEventArgs e)
    {
        var items = _filteredLibrary.Where(x => x.IsBatchChecked).ToList();
        if (items.Count == 0)
        {
            SetStatus("请先勾选要删除的本地文件", StatusLevel.Warning);
            return;
        }
        DeleteLibraryFiles(items);
    }

    private List<LibrarySongItem> GetContextTargetLibraryItems()
    {
        if (_isBatchMode)
        {
            var checkedItems = _filteredLibrary.Where(x => x.IsBatchChecked).ToList();
            if (checkedItems.Count > 0) return checkedItems;
        }
        var selected = LstLibrary.SelectedItems.OfType<LibrarySongItem>().ToList();
        if (selected.Count > 0) return selected;
        return LstLibrary.SelectedItem is LibrarySongItem single ? [single] : new List<LibrarySongItem>();
    }

    private void MenuLibraryRemove_Click(object sender, RoutedEventArgs e)
    {
        var items = GetContextTargetLibraryItems();
        if (items.Count > 0) RemoveLibraryItems(items);
    }

    private void MenuLibraryDeleteFile_Click(object sender, RoutedEventArgs e)
    {
        var items = GetContextTargetLibraryItems();
        if (items.Count > 0) DeleteLibraryFiles(items);
    }

    private void RemoveLibraryItems(List<LibrarySongItem> items)
    {
        foreach (var item in items)
        {
            string norm = AppConfig.NormalizePath(item.FilePath);
            _config.ImportedFiles.RemoveAll(f => AppConfig.NormalizePath(f).Equals(norm, StringComparison.OrdinalIgnoreCase));
            _config.RemoveFavorite(norm);
            _config.RemoveSongFromAllPlaylists(norm);
            _config.ExcludeFile(norm);
            HandleRemovedCurrentSong(norm);
        }
        ConfigStore.Save(_config);
        RefreshLibrary();
        ScheduleAutoUploadFavorites();
        SetStatus(items.Count == 1
            ? $"已从曲库移除：《{items[0].Title}》（本地文件已保留）"
            : $"已批量从曲库移除 {items.Count} 首曲目（本地文件已保留）", StatusLevel.Success);
    }

    private void DeleteLibraryFiles(List<LibrarySongItem> items)
    {
        string preview = string.Join("\n", items.Take(6).Select(i => "• " + i.Title));
        if (items.Count > 6) preview += $"\n... 等共 {items.Count} 首";
        string prompt = items.Count == 1
            ? $"确定要永久删除本地 MIDI 文件吗？此操作无法撤销。\n\n曲目：{items[0].Title}\n路径：{items[0].FilePath}"
            : $"确定要永久删除以下 {items.Count} 个本地 MIDI 文件吗？此操作无法撤销。\n\n{preview}";

        if (MessageBox.Show(prompt, "确认删除本地文件", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        int deleted = 0;
        var failed = new List<string>();
        foreach (var item in items)
        {
            string norm = AppConfig.NormalizePath(item.FilePath);
            if (_currentSong != null && AppConfig.NormalizePath(_currentSong.FilePath).Equals(norm, StringComparison.OrdinalIgnoreCase))
                _engine.Stop();

            try
            {
                if (File.Exists(item.FilePath))
                    File.Delete(item.FilePath);
                deleted++;
            }
            catch (Exception ex)
            {
                failed.Add($"{item.Title}: {ex.Message}");
                continue;
            }

            _config.ImportedFiles.RemoveAll(f => AppConfig.NormalizePath(f).Equals(norm, StringComparison.OrdinalIgnoreCase));
            _config.RemoveFavorite(norm);
            _config.RemoveSongFromAllPlaylists(norm);
            _config.UnexcludeFile(norm);

            foreach (var it in _allOnlineMatches)
            {
                if (!string.IsNullOrEmpty(it.LocalPath) && AppConfig.NormalizePath(it.LocalPath).Equals(norm, StringComparison.OrdinalIgnoreCase))
                {
                    it.IsDownloaded = false;
                    it.IsFavorite = false;
                    it.LocalPath = string.Empty;
                }
            }
            HandleRemovedCurrentSong(norm);
        }

        ConfigStore.Save(_config);
        LstOnline.Items.Refresh();
        RefreshLibrary();
        ScheduleAutoUploadFavorites();

        if (failed.Count > 0)
        {
            MessageBox.Show($"成功删除 {deleted} 个，以下 {failed.Count} 个删除失败：\n" + string.Join("\n", failed.Take(5)),
                "部分删除失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        SetStatus(deleted == 1 && items.Count == 1
            ? $"已删除本地文件：《{items[0].Title}》"
            : $"已批量删除 {deleted} 个本地 MIDI 文件", StatusLevel.Success);
    }

    private void HandleRemovedCurrentSong(string removedNormalizedPath)
    {
        if (_currentSong == null || !AppConfig.NormalizePath(_currentSong.FilePath).Equals(removedNormalizedPath, StringComparison.OrdinalIgnoreCase))
            return;

        _engine.Stop();
        _currentSong = null;
        _currentTracks.Clear();
        TxtTracksEmpty.Visibility = Visibility.Visible;
        TxtCurrentTitle.Text = "未选择曲谱";
        TxtCurrentMeta.Text = "请在左侧曲库中选择一首 .mid 曲谱";
        HitRateBanner.Visibility = Visibility.Collapsed;
        TxtTimeCurrent.Text = "00:00";
        TxtTimeTotal.Text = "00:00";
        SldProgress.Value = 0;
        UpdateCurrentFavoriteButton();
        SyncFloatingBarSongInfo();
    }

    private void BtnToggleFavorite_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string path)
            ToggleFavoritePath(path);
    }

    private void BtnFavoriteCurrent_Click(object sender, RoutedEventArgs e)
    {
        if (_currentSong != null && !string.IsNullOrWhiteSpace(_currentSong.FilePath))
            ToggleFavoritePath(_currentSong.FilePath, _currentSong.Title);
    }

    private void MenuLibraryToggleFavorite_Click(object sender, RoutedEventArgs e)
    {
        if (LstLibrary.SelectedItem is LibrarySongItem item)
            ToggleFavoritePath(item.FilePath, item.Title);
    }

    private void MenuLibraryRename_Click(object sender, RoutedEventArgs e)
    {
        if (LstLibrary.SelectedItem is not LibrarySongItem item) return;

        string orig = string.IsNullOrWhiteSpace(item.OriginalTitle)
            ? Path.GetFileNameWithoutExtension(item.FilePath)
            : item.OriginalTitle;
        string existingCustom = _config.GetCustomSongName(item.FilePath);
        var dlg = new TextInputDialog(
            "自定义曲谱名称",
            $"输入自定义名称（将显示为「自定义名（{orig}）」），留空可恢复原名：",
            string.IsNullOrEmpty(existingCustom) ? orig : existingCustom)
        {
            Owner = this
        };
        if (dlg.ShowDialog() != true) return;

        string input = dlg.InputText.Trim();
        bool restore = string.IsNullOrEmpty(input) || input.Equals(orig, StringComparison.Ordinal);
        _config.SetCustomSongName(item.FilePath, restore ? null : input);
        ConfigStore.Save(_config);

        string newDisplay = _config.GetDisplayTitle(item.FilePath, orig);
        string norm = AppConfig.NormalizePath(item.FilePath);
        foreach (var s in _allLibrarySongs)
        {
            if (AppConfig.NormalizePath(s.FilePath).Equals(norm, StringComparison.OrdinalIgnoreCase))
                s.Title = newDisplay;
        }
        foreach (var s in _allFavoriteSongs)
        {
            if (AppConfig.NormalizePath(s.FilePath).Equals(norm, StringComparison.OrdinalIgnoreCase))
                s.Title = newDisplay;
        }
        LstLibrary.Items.Refresh();

        if (_currentSong != null && AppConfig.NormalizePath(_currentSong.FilePath).Equals(norm, StringComparison.OrdinalIgnoreCase))
        {
            TxtCurrentTitle.Text = newDisplay;
            SyncFloatingBarSongInfo();
        }

        ScheduleAutoUploadFavorites();
        SetStatus(restore ? $"已恢复原名：《{orig}》" : $"已自定义曲名：《{newDisplay}》", StatusLevel.Success);
    }

    private void BtnClearFavorites_Click(object sender, RoutedEventArgs e)
    {
        if (_config.FavoritePaths.Count == 0) return;
        if (MessageBox.Show($"确定清空全部 {_config.FavoritePaths.Count} 首收藏吗？（不会删除本地 MIDI 文件）",
                "清空收藏夹", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
        {
            _config.FavoritePaths.Clear();
            ConfigStore.Save(_config);
            SyncFavoriteStates();
            ScheduleAutoUploadFavorites();
            SetStatus("已清空收藏夹");
        }
    }

    // ---------------- Transport & Settings Handlers ----------------

    private void BtnPlayPause_Click(object sender, RoutedEventArgs e) => TogglePlayPause();
    private void BtnStop_Click(object sender, RoutedEventArgs e) => EmergencyStop();
    private void BtnPrev_Click(object sender, RoutedEventArgs e) => PlayPrevSong();
    private void BtnNext_Click(object sender, RoutedEventArgs e) => PlayNextSong();

    private void BtnRepeatMode_Click(object sender, RoutedEventArgs e)
    {
        _config.RepeatMode = (RepeatPlayMode)(((int)_config.RepeatMode + 1) % 4);
        UpdateRepeatButtonText();
        ConfigStore.Save(_config);
    }

    private void UpdateRepeatButtonText()
    {
        BtnRepeatMode.Content = _config.RepeatMode switch
        {
            RepeatPlayMode.SingleOnce => "① 单曲",
            RepeatPlayMode.SingleLoop => "↻ 单曲循环",
            RepeatPlayMode.ListLoop => "⟲ 列表循环",
            RepeatPlayMode.Shuffle => "⇄ 随机",
            _ => "⟲ 列表循环"
        };
    }

    private void SldProgress_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e) => _isDraggingProgress = true;

    private void SldProgress_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        _isDraggingProgress = false;
        _engine.Seek(SldProgress.Value, _currentPreset, BuildPlaybackOptions());
    }

    private void TrackCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitializing) UpdateSongMetaText();
    }

    private void BtnSoloHighTrack_Click(object sender, RoutedEventArgs e)
    {
        var melodic = _currentTracks.Where(t => !t.IsDrumOnly && t.NoteCount > 0).ToList();
        if (melodic.Count == 0) return;

        int maxNotes = melodic.Max(t => t.NoteCount);
        var candidates = melodic.Where(t => t.NoteCount >= Math.Max(15, maxNotes * 0.15)).ToList();
        var best = (candidates.Count > 0 ? candidates : melodic).OrderByDescending(t => t.AvgPitch).First();

        foreach (var t in _currentTracks) t.IsEnabled = t == best;
        LstTracks.Items.Refresh();
        UpdateSongMetaText();
        SetStatus($"已切换为仅主旋律/右手：{best.Name}", StatusLevel.Success);
    }

    private void BtnSelectAllTracks_Click(object sender, RoutedEventArgs e)
    {
        foreach (var t in _currentTracks) t.IsEnabled = !t.IsDrumOnly;
        LstTracks.Items.Refresh();
        UpdateSongMetaText();
    }

    private void BtnCheckAllTracks_Click(object sender, RoutedEventArgs e)
    {
        foreach (var t in _currentTracks) t.IsEnabled = true;
        LstTracks.Items.Refresh();
        UpdateSongMetaText();
    }

    private void CmbPreset_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing || CmbPreset.SelectedItem is not KeyMapPreset preset) return;
        _currentPreset = preset;
        _config.SelectedPresetId = preset.Id;
        _transposeSemitones = 0;
        _octaveShift = 0;
        _lastTransposeWasAuto = false;

        bool autoApplied = _config.AutoSmartTransposeBelowThreshold && TryAutoSmartTransposeIfBelowThreshold(silent: true);
        ApplyLiveTransposeIfPlaying();
        UpdateSongMetaText();
        UpdateParamsSummary();
        SyncFloatingBarSongInfo();
        ConfigStore.Save(_config);
        SetStatus(autoApplied
            ? $"已切换键位「{preset.Name}」并自动智能移调"
            : $"已切换键位方案：{preset.Name}");
    }

    private void BtnEditPreset_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new KeyMapEditorWindow(_currentPreset) { Owner = this };
        if (dlg.ShowDialog() == true && dlg.ResultPreset != null)
        {
            var p = dlg.ResultPreset;
            int idx = _config.CustomPresets.FindIndex(x => x.Id == p.Id);
            if (idx >= 0) _config.CustomPresets[idx] = p;
            else _config.CustomPresets.Add(p);

            _config.SelectedPresetId = p.Id;
            _isInitializing = true;
            InitPresets();
            _isInitializing = false;
            UpdateSongMetaText();
            SyncFloatingBarSongInfo();
            ConfigStore.Save(_config);
            SetStatus($"已保存自定义键位方案：{p.Name}", StatusLevel.Success);
        }
    }

    private void BtnSettings_Click(object sender, RoutedEventArgs e) => OpenSettingsDialog(initialTab: 0);

    private async void OpenSettingsDialog(int initialTab)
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
            if (_currentSong != null && _config.TryGetSongProfile(_currentSong.FilePath, out var syncedProf))
            {
                _currentSpeed = syncedProf.Speed;
                _transposeSemitones = syncedProf.TransposeSemitones;
                _octaveShift = syncedProf.OctaveShift;
                UpdateSongMetaText();
                UpdateParamsSummary();
                SyncFloatingBarSongInfo();
            }
        }
        if (dlg.OnlineSourcesChanged)
        {
            InitOnlineSources();
            if (PanelOnlineLibrary.Visibility == Visibility.Visible)
                await PerformOnlineSearchAsync(forceRefresh: true);
        }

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
            _config.FloatingBarOpacity = dlg.ResultFloatingBarOpacity;
            _floatingBar.SetBaseOpacity(_config.FloatingBarOpacity);
            _config.Hotkeys = dlg.ResultHotkeys;

            if (_config.AutoSmartTransposeBelowThreshold && _currentSong != null && !_config.TryGetSongProfile(_currentSong.FilePath, out _))
                TryAutoSmartTransposeIfBelowThreshold(silent: true);

            ApplyHotkeys();
            ApplyLiveTransposeIfPlaying();
            UpdateSongMetaText();
            UpdateParamsSummary();
            SyncFloatingBarSongInfo();
            ConfigStore.Save(_config);
            SetStatus("设置已保存生效", StatusLevel.Success);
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

    // ---------------- Online Library ----------------

    private void InitOnlineSources()
    {
        var prevId = (CmbOnlineSource.SelectedItem as OnlineSourceOption)?.Id;
        var opts = new List<OnlineSourceOption>
        {
            new() { Id = "all", DisplayName = "全网免费源聚合（推荐 · 全曲完整版）" },
            new() { Id = "chimomo", DisplayName = "Chimomo 云端曲库（华语流行/原神/逆水寒）" },
            new() { Id = "lyre", DisplayName = "Lyre 玩家共享库（原神/华语/ACG · 5000+）" },
            new() { Id = "pop909", DisplayName = "华语流行精选（POP909 · 909首钢琴）" },
            new() { Id = "github", DisplayName = $"GitHub 精选仓库（华语/东方/游戏 · {_config.Online.GitHubRepos.Count}库）" },
            new() { Id = "github_global", DisplayName = "GitHub 全站实时搜库（动态搜新仓库）" },
            new() { Id = "vgmusic", DisplayName = "VGMusic（免费游戏音乐 · 万首）" },
            new() { Id = "bitmidi", DisplayName = "BitMidi（国际流行/动漫 · 11万+）" },
            new() { Id = "midis101", DisplayName = "Midis101（免费流行/经典）" },
            new() { Id = "midiworld", DisplayName = "MidiWorld（免费古典/流行）" }
        };
        foreach (var custom in _config.Online.CustomSources)
        {
            string tag = custom.AuthType == OnlineAuthType.None ? "公开" : "已配登录";
            opts.Add(new OnlineSourceOption { Id = custom.Id, DisplayName = $"{custom.Name} ({tag})" });
        }

        bool prevInit = _isInitializing;
        _isInitializing = true;
        CmbOnlineSource.ItemsSource = opts;
        CmbOnlineSource.SelectedItem = opts.FirstOrDefault(o => o.Id == prevId) ?? opts[0];
        _isInitializing = prevInit;
    }

    private async void CmbOnlineSource_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing || PanelOnlineLibrary.Visibility != Visibility.Visible) return;
        await PerformOnlineSearchAsync(forceRefresh: false);
    }

    private void TxtOnlineSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        TxtOnlineSearchPlaceholder.Visibility = string.IsNullOrEmpty(TxtOnlineSearch.Text) ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void TxtOnlineSearch_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) await PerformOnlineSearchAsync(forceRefresh: false);
    }

    private async void BtnOnlineSearch_Click(object sender, RoutedEventArgs e) => await PerformOnlineSearchAsync(forceRefresh: false);
    private async void BtnOnlineRefresh_Click(object sender, RoutedEventArgs e) => await PerformOnlineSearchAsync(forceRefresh: true);

    private async Task PerformOnlineSearchAsync(bool forceRefresh)
    {
        if (CmbOnlineSource.SelectedItem is not OnlineSourceOption opt) return;

        _onlineSearchCts?.Cancel();
        _onlineSearchCts?.Dispose();
        _onlineSearchCts = new CancellationTokenSource();
        var ct = _onlineSearchCts.Token;

        string query = TxtOnlineSearch.Text.Trim();
        BtnOnlineSearch.IsEnabled = false;
        BtnOnlineRefresh.IsEnabled = false;

        _allOnlineMatches.Clear();
        _onlineResults.Clear();
        PanelOnlinePagination.Visibility = Visibility.Collapsed;
        ShowOnlineOverlay(
            string.IsNullOrEmpty(query) ? $"⏳ 正在加载「{opt.DisplayName}」..." : $"⏳ 正在搜索「{query}」...",
            "请稍候，首次加载后会自动缓存到本地，翻页与重搜均瞬时完成。",
            StatusLevel.Info,
            showSwitchAll: false,
            showFallbacks: false);
        SetStatus($"正在从「{opt.DisplayName}」加载在线曲库...", StatusLevel.Info);

        try
        {
            var items = await _onlineService.SearchAsync(opt.Id, query, forceRefresh, ct);
            if (ct.IsCancellationRequested) return;

            _allOnlineMatches.Clear();
            foreach (var it in items)
            {
                it.IsFavorite = it.IsDownloaded && _config.IsFavorite(it.LocalPath);
                _allOnlineMatches.Add(it);
            }
            _onlinePage = 1;
            RenderOnlineCurrentPage();
            TxtOnlineCount.Text = $"{_allOnlineMatches.Count} 首";

            if (_allOnlineMatches.Count == 0)
            {
                bool canSwitchAll = opt.Id != "all";
                string title = string.IsNullOrEmpty(query) ? "⚠ 当前曲库暂无曲谱" : $"⚠ 内置免费源未找到「{query}」";
                string desc = canSwitchAll
                    ? $"「{opt.DisplayName}」返回 0 首。可先一键切到「全网免费源聚合」，或直接去 B 站找 UP 主分享："
                    : "已搜完内置全网免费完整库仍无匹配，建议直接去 B 站搜索 UP 主免费分享的 .mid 合集：";
                ShowOnlineOverlay(title, desc, StatusLevel.Warning, showSwitchAll: canSwitchAll, showFallbacks: !string.IsNullOrEmpty(query));
                SetStatus($"未找到「{query}」相关曲谱（0 首）", StatusLevel.Warning);
            }
            else
            {
                PanelOnlineEmpty.Visibility = Visibility.Collapsed;
                SetStatus($"「{opt.DisplayName}」加载完成，共找到 {_allOnlineMatches.Count} 首曲谱", StatusLevel.Success);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _allOnlineMatches.Clear();
            _onlineResults.Clear();
            PanelOnlinePagination.Visibility = Visibility.Collapsed;
            TxtOnlineCount.Text = "0 首";
            ShowOnlineOverlay("⚠ 在线曲库查询失败", ex.Message, StatusLevel.Error, showSwitchAll: opt.Id != "all", showFallbacks: !string.IsNullOrEmpty(query));
            SetStatus($"在线曲库查询失败：{ex.Message}", StatusLevel.Error);
        }
        finally
        {
            BtnOnlineSearch.IsEnabled = true;
            BtnOnlineRefresh.IsEnabled = true;
        }
    }

    private void ShowOnlineOverlay(string title, string desc, StatusLevel level, bool showSwitchAll, bool showFallbacks)
    {
        TxtOnlineEmptyTitle.Text = title;
        TxtOnlineEmptyDesc.Text = desc;
        BtnOnlineSwitchAll.Visibility = showSwitchAll ? Visibility.Visible : Visibility.Collapsed;
        PanelEmptyFallbacks.Visibility = showFallbacks ? Visibility.Visible : Visibility.Collapsed;
        if (showFallbacks)
        {
            string q = TxtOnlineSearch.Text.Trim();
            BtnEmptyBilibili.Content = string.IsNullOrEmpty(q)
                ? "去 B 站搜 MIDI（免费 · UP 主分享）"
                : $"去 B 站搜「{q} midi」（免费）";
        }

        switch (level)
        {
            case StatusLevel.Error:
                PanelOnlineEmpty.Background = new SolidColorBrush(Color.FromArgb(30, 239, 68, 68));
                PanelOnlineEmpty.SetResourceReference(Border.BorderBrushProperty, "DangerBrush");
                TxtOnlineEmptyTitle.SetResourceReference(TextBlock.ForegroundProperty, "DangerBrush");
                break;
            case StatusLevel.Warning:
                PanelOnlineEmpty.Background = new SolidColorBrush(Color.FromArgb(32, 245, 158, 11));
                PanelOnlineEmpty.SetResourceReference(Border.BorderBrushProperty, "WarningBrush");
                TxtOnlineEmptyTitle.SetResourceReference(TextBlock.ForegroundProperty, "WarningBrush");
                break;
            default:
                PanelOnlineEmpty.Background = new SolidColorBrush(Color.FromArgb(26, 79, 140, 255));
                PanelOnlineEmpty.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
                TxtOnlineEmptyTitle.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
                break;
        }
        PanelOnlineEmpty.Visibility = Visibility.Visible;
    }

    private int ComputeOnlinePageSize()
    {
        double h = LstOnline.ActualHeight;
        if (h <= 60) return _onlinePageSize;
        return Math.Clamp((int)Math.Floor((h - 4) / 55.0), 4, 20);
    }

    private void RenderOnlineCurrentPage()
    {
        _onlinePageSize = ComputeOnlinePageSize();
        int total = _allOnlineMatches.Count;
        if (total == 0)
        {
            _onlineResults.Clear();
            PanelOnlinePagination.Visibility = Visibility.Collapsed;
            return;
        }

        int totalPages = Math.Max(1, (total + _onlinePageSize - 1) / _onlinePageSize);
        _onlinePage = Math.Clamp(_onlinePage, 1, totalPages);

        int start = (_onlinePage - 1) * _onlinePageSize;
        int take = Math.Min(_onlinePageSize, total - start);

        _onlineResults.Clear();
        for (int i = 0; i < take; i++)
            _onlineResults.Add(_allOnlineMatches[start + i]);

        PanelOnlinePagination.Visibility = Visibility.Visible;
        TxtOnlinePageInfo.Text = $"第 {_onlinePage} / {totalPages} 页";
        BtnOnlineFirst.IsEnabled = _onlinePage > 1;
        BtnOnlinePrev.IsEnabled = _onlinePage > 1;
        BtnOnlineNext.IsEnabled = _onlinePage < totalPages;
        BtnOnlineLast.IsEnabled = _onlinePage < totalPages;
    }

    private void LstOnline_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (PanelOnlineLibrary.Visibility != Visibility.Visible || _allOnlineMatches.Count == 0) return;
        int newSize = ComputeOnlinePageSize();
        if (newSize != _onlinePageSize) RenderOnlineCurrentPage();
    }

    private void BtnOnlineFirst_Click(object sender, RoutedEventArgs e) { _onlinePage = 1; RenderOnlineCurrentPage(); }
    private void BtnOnlinePrev_Click(object sender, RoutedEventArgs e) { if (_onlinePage > 1) { _onlinePage--; RenderOnlineCurrentPage(); } }
    private void BtnOnlineNext_Click(object sender, RoutedEventArgs e)
    {
        int totalPages = Math.Max(1, (_allOnlineMatches.Count + _onlinePageSize - 1) / _onlinePageSize);
        if (_onlinePage < totalPages) { _onlinePage++; RenderOnlineCurrentPage(); }
    }
    private void BtnOnlineLast_Click(object sender, RoutedEventArgs e)
    {
        _onlinePage = Math.Max(1, (_allOnlineMatches.Count + _onlinePageSize - 1) / _onlinePageSize);
        RenderOnlineCurrentPage();
    }

    private async void BtnOnlineSwitchAll_Click(object sender, RoutedEventArgs e)
    {
        if (CmbOnlineSource.ItemsSource is IEnumerable<OnlineSourceOption> opts)
        {
            var allOpt = opts.FirstOrDefault(o => o.Id == "all");
            if (allOpt != null)
            {
                _isInitializing = true;
                CmbOnlineSource.SelectedItem = allOpt;
                _isInitializing = false;
                await PerformOnlineSearchAsync(forceRefresh: false);
            }
        }
    }

    private async void BtnDownloadOnlineTrack_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is OnlineTrackItem item)
            await DownloadAndLoadOnlineTrackAsync(item, btn);
    }

    private async void BtnFavoriteOnlineTrack_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not OnlineTrackItem item) return;

        if (item.IsDownloaded && File.Exists(item.LocalPath))
        {
            ToggleFavoritePath(item.LocalPath, item.Title);
            return;
        }

        btn.IsEnabled = false;
        SetStatus($"正在下载并收藏《{item.Title}》...", StatusLevel.Info);
        try
        {
            string localPath = await _onlineService.DownloadTrackAsync(item);
            _config.UnexcludeFile(localPath);
            _config.AddFavorite(localPath);
            ConfigStore.Save(_config);
            RefreshLibrary();
            SyncFavoriteStates();
            ScheduleAutoUploadFavorites();
            SetStatus($"已下载并收藏：《{item.Title}》（可在左侧「★ 收藏夹」随时播放）", StatusLevel.Success);
        }
        catch (Exception ex)
        {
            SetStatus($"收藏失败：{ex.Message}", StatusLevel.Error);
            MessageBox.Show(ex.Message, "下载收藏失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            btn.IsEnabled = true;
        }
    }

    private async void LstOnline_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (LstOnline.SelectedItem is OnlineTrackItem item && await DownloadAndLoadOnlineTrackAsync(item, null))
            _engine.StartFromBeginning(_currentPreset, BuildPlaybackOptions(), skipCountdown: false);
    }

    private async Task<bool> DownloadAndLoadOnlineTrackAsync(OnlineTrackItem item, Button? triggerBtn)
    {
        if (item.IsDownloaded && File.Exists(item.LocalPath))
        {
            if (_config.ExcludedFiles.Any(p => AppConfig.NormalizePath(p).Equals(AppConfig.NormalizePath(item.LocalPath), StringComparison.OrdinalIgnoreCase)))
            {
                _config.UnexcludeFile(item.LocalPath);
                ConfigStore.Save(_config);
                RefreshLibrary();
            }
            bool ok = LoadSongByPath(item.LocalPath);
            if (ok) SetStatus($"已加载本地已下载曲谱：{item.Title}（按 {_config.Hotkeys.PlayPause} 开始演奏）", StatusLevel.Success);
            return ok;
        }

        if (triggerBtn != null)
        {
            triggerBtn.IsEnabled = false;
            triggerBtn.Content = "下载中";
        }
        SetStatus($"正在下载《{item.Title}》...", StatusLevel.Info);

        try
        {
            string localPath = await _onlineService.DownloadTrackAsync(item);
            _config.UnexcludeFile(localPath);
            ConfigStore.Save(_config);
            RefreshLibrary();
            bool ok = LoadSongByPath(localPath);
            LstOnline.Items.Refresh();
            if (ok) SetStatus($"下载成功并已入库：《{item.Title}》（按 {_config.Hotkeys.PlayPause} 开始演奏）", StatusLevel.Success);
            return ok;
        }
        catch (Exception ex)
        {
            SetStatus($"下载失败：{ex.Message}", StatusLevel.Error);
            MessageBox.Show(ex.Message, "在线下载失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        finally
        {
            if (triggerBtn != null)
            {
                triggerBtn.IsEnabled = true;
                triggerBtn.Content = item.ActionLabel;
            }
        }
    }

    private void BtnSearchBilibili_Click(object sender, RoutedEventArgs e)
    {
        string q = TxtOnlineSearch.Text.Trim();
        string kw = string.IsNullOrEmpty(q) ? "原神 永劫无间 midi" : $"{q} midi";
        string url = $"https://search.bilibili.com/all?keyword={Uri.EscapeDataString(kw)}";
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        SetStatus($"已在浏览器打开 B 站搜索「{kw}」（免费 · UP 主网盘分享）", StatusLevel.Info);
    }
}
