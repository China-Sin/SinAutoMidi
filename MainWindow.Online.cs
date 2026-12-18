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
    // ---------------- Online Library ----------------

    private void InitOnlineSources()
    {
        var prevId = (CmbOnlineSource.SelectedItem as OnlineSourceOption)?.Id;
        var opts = new List<OnlineSourceOption>
        {
            new() { Id = "all", DisplayName = "全网免费源聚合（推荐 · 全曲完整版）" },
            new() { Id = "chimomo", DisplayName = "Chimomo 云端曲库（华语流行/原神/逆水寒）" },
            new() { Id = "sky1984", DisplayName = "社区琴谱库（华语/动漫/游戏 · 1.6万+）" },
            new() { Id = "lyre", DisplayName = "Lyre 玩家共享库（原神/华语/ACG · 5000+）" },
            new() { Id = "pop909", DisplayName = "华语流行精选（POP909 · 909首钢琴）" },
            new() { Id = "github", DisplayName = $"GitHub 精选仓库（华语/东方/游戏 · {_config.Online.GitHubRepos.Count}库）" },
            new() { Id = "github_global", DisplayName = "GitHub 全站实时搜库（动态搜新仓库）" },
            new() { Id = "vgmusic", DisplayName = "VGMusic（免费游戏音乐 · 万首）" },
            new() { Id = "bitmidi", DisplayName = "BitMidi（国际流行/动漫 · 11万+）" },
            new() { Id = "archive", DisplayName = "Internet Archive（开放 MIDI 典藏 · 10万+）" },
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
        var localCts = new CancellationTokenSource();
        _onlineSearchCts = localCts;
        var ct = localCts.Token;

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
            if (ReferenceEquals(_onlineSearchCts, localCts))
            {
                BtnOnlineSearch.IsEnabled = true;
                BtnOnlineRefresh.IsEnabled = true;
            }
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
        if (FindVisualParent<ListBoxItem>(e.OriginalSource as DependencyObject) == null) return;
        if (LstOnline.SelectedItem is OnlineTrackItem item)
            await DownloadAndLoadOnlineTrackAsync(item, null);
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
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            SetStatus($"已在浏览器打开 B 站搜索「{kw}」（免费 · UP 主网盘分享）", StatusLevel.Info);
        }
        catch (Exception ex)
        {
            SetStatus($"无法打开浏览器：{ex.Message}", StatusLevel.Warning);
        }
    }
}
