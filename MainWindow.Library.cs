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

public partial class MainWindow
{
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
            NavMode.Favorites => "提示：单击选歌，右键可播放；点击右上角「☁ 上传收藏」或开启自动上传即可跨设备同步",
            NavMode.CustomPlaylist => "提示：在默认曲库右键曲目选择「添加到列表」即可往此列表添加歌曲",
            _ => "提示：单击选歌；右键曲目可播放、添加到自定义列表或删除本地文件"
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
        try
        {
            SwitchNav(NavMode.Online);
            if (!_onlineLoadedOnce)
            {
                _onlineLoadedOnce = true;
                await PerformOnlineSearchAsync(forceRefresh: false);
            }
        }
        catch (Exception ex)
        {
            App.WriteCrashLog("NavOnline_Click", ex);
            SetStatus($"打开在线曲库失败：{ex.Message}", StatusLevel.Error);
        }
    }

    private void NavAddScore_Click(object sender, RoutedEventArgs e) => SwitchNav(NavMode.AddScore);

    private void BtnNewPlaylist_Click(object sender, RoutedEventArgs e)
    {
        CreateNewPlaylistInteractive();
    }

    private PlaylistModel? CreateNewPlaylistInteractive()
    {
        var dlg = new TextInputDialog("新建曲库列表", "请输入新列表名称（例如：原神常弹、古筝曲目）：", "", _config.IsDarkTheme) { Owner = this };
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

        var dlg = new TextInputDialog("重命名列表", "请输入新的列表名称：", pl.Name, _config.IsDarkTheme) { Owner = this };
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
        _ = RefreshLibraryAsync();
    }

    private async Task RefreshLibraryAsync()
    {
        int version = System.Threading.Interlocked.Increment(ref _libraryRefreshVersion);

        // Snapshot config lists before entering background thread
        var folders = _config.LibraryFolders.ToList();
        var imported = _config.ImportedFiles.ToList();
        var excluded = _config.ExcludedFiles.ToList();

        var (files, parsedMeta) = await Task.Run(() =>
        {
            var scanned = ConfigStore.ScanMidiFiles(folders, imported, excluded);
            var slots = new CachedMidiMeta?[scanned.Count];
            if (scanned.Count >= 64)
            {
                Parallel.For(0, scanned.Count, i => slots[i] = _metaCache.GetOrParse(scanned[i]));
            }
            else
            {
                for (int i = 0; i < scanned.Count; i++) slots[i] = _metaCache.GetOrParse(scanned[i]);
            }
            var metas = new List<(string Path, CachedMidiMeta Meta)>(scanned.Count);
            for (int i = 0; i < scanned.Count; i++)
            {
                if (slots[i] != null) metas.Add((scanned[i], slots[i]!));
            }
            _metaCache.PruneAndSave(scanned);
            return (scanned, metas);
        });

        // Ignore stale scan if a newer refresh was triggered or window is closing
        if (_isClosing || version != _libraryRefreshVersion) return;

        bool pruned = _config.PruneMissingFiles();
        if (pruned) ConfigStore.Save(_config);

        _allLibrarySongs.Clear();
        foreach (var (path, meta) in parsedMeta)
        {
            _allLibrarySongs.Add(new LibrarySongItem
            {
                FilePath = path,
                OriginalTitle = meta.Title,
                Title = _config.GetDisplayTitle(path, meta.Title),
                DurationMs = meta.DurationMs,
                TrackCount = meta.TrackCount,
                NoteCount = meta.NoteCount,
                InitialBpm = meta.InitialBpm,
                IsFavorite = _config.IsFavorite(path),
                BatchCheckVisibility = _isBatchMode ? Visibility.Visible : Visibility.Collapsed
            });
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

        // On initial startup, auto-load the first song once the async scan finishes
        if (_currentSong == null && _filteredLibrary.Count > 0)
        {
            LoadSongByPath(_filteredLibrary[0].FilePath, autoSmartTranspose: false);
        }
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

        var matched = new List<LibrarySongItem>(_currentViewSourceSongs.Count);
        foreach (var item in _currentViewSourceSongs)
        {
            item.BatchCheckVisibility = _isBatchMode ? Visibility.Visible : Visibility.Collapsed;
            if (string.IsNullOrEmpty(q)
                || item.Title.Contains(q, StringComparison.OrdinalIgnoreCase)
                || item.OriginalTitle.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                matched.Add(item);
            }
        }
        _filteredLibrary.ReplaceAll(matched);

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


    // ---------------- Add Score / Import Handlers ----------------

    private void BtnImportFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "选择包含 .mid / .skysheet / .genshinsheet / .json 曲谱的文件夹" };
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
            Title = "选择 MIDI / 社区琴谱 (.skysheet/.genshinsheet/.json) / PDF / MusicXML",
            Filter = "全部支持曲谱 (*.mid;*.midi;*.skysheet;*.genshinsheet;*.json;*.pdf;*.mxl;*.musicxml;*.xml)|*.mid;*.midi;*.skysheet;*.genshinsheet;*.json;*.pdf;*.mxl;*.musicxml;*.xml|MIDI 曲谱 (*.mid;*.midi)|*.mid;*.midi|社区琴谱 (*.skysheet;*.genshinsheet;*.json)|*.skysheet;*.genshinsheet;*.json|五线谱 PDF / 图片 (*.pdf;*.png;*.jpg)|*.pdf;*.png;*.jpg;*.jpeg|所有文件 (*.*)|*.*",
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
                else if (CommunitySheetParser.IsCommunitySheetExtension(p))
                {
                    try
                    {
                        _ = CommunitySheetParser.ParseFile(p);
                        _config.UnexcludeFile(p);
                        if (!_config.ImportedFiles.Contains(p, StringComparer.OrdinalIgnoreCase))
                            _config.ImportedFiles.Add(p);
                        firstAdded ??= p;
                        addedFiles++;
                    }
                    catch (Exception ex)
                    {
                        SetStatus($"社区琴谱解析失败（{Path.GetFileName(p)}）：{ex.Message}", StatusLevel.Warning);
                    }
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

    private void TxtSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        TxtSearchPlaceholder.Visibility = string.IsNullOrEmpty(TxtSearch.Text) ? Visibility.Visible : Visibility.Collapsed;
        if (_currentViewSourceSongs.Count > 200)
        {
            _searchDebounceTimer.Stop();
            _searchDebounceTimer.Start();
        }
        else
        {
            ApplyLibraryFilter();
        }
    }

    private void LstLibrary_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing || _isBatchMode || LstLibrary.SelectedItems.Count > 1) return;
        if (LstLibrary.SelectedItem is LibrarySongItem item)
        {
            if (_currentSong != null &&
                AppConfig.NormalizePath(_currentSong.FilePath).Equals(AppConfig.NormalizePath(item.FilePath), StringComparison.OrdinalIgnoreCase))
                return;
            LoadSongByPath(item.FilePath);
        }
    }

    private static T? FindVisualParent<T>(DependencyObject? child) where T : DependencyObject
    {
        while (child != null)
        {
            if (child is T matched) return matched;
            child = child is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(child)
                : LogicalTreeHelper.GetParent(child);
        }
        return null;
    }

    private void LstLibrary_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        // Only open item context menu when right-clicking an actual song row, never on blank space
        if (FindVisualParent<ListBoxItem>(e.OriginalSource as DependencyObject) == null)
        {
            e.Handled = true;
            return;
        }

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
            StartActiveModeFromBeginning(skipCountdown: false);
    }

    private void MenuLibraryOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (LstLibrary.SelectedItem is LibrarySongItem item && File.Exists(item.FilePath))
        {
            try
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{item.FilePath}\"") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                SetStatus($"无法打开所在文件夹：{ex.Message}", StatusLevel.Warning);
            }
        }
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
            string.IsNullOrEmpty(existingCustom) ? orig : existingCustom,
            _config.IsDarkTheme)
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

}
