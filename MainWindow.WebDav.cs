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
    // ---------------- WebDAV Auto & Manual Upload / Sync ----------------

    private bool _webDavDirty;
    private System.Windows.Threading.DispatcherTimer? _webDavSyncTimer;

    private void UpdateWebDavSyncTimer()
    {
        if (_webDavSyncTimer == null)
        {
            _webDavSyncTimer = new System.Windows.Threading.DispatcherTimer();
            _webDavSyncTimer.Tick += (_, _) => _ = RunPeriodicWebDavUploadIfDirtyAsync();
        }

        _webDavSyncTimer.Stop();
        int mins = _config.WebDav.AutoSyncIntervalMinutes;
        if (_config.WebDav.Enabled && _config.WebDav.AutoUploadFavorites && _config.WebDav.IsConfigured && mins > 0)
        {
            _webDavSyncTimer.Interval = TimeSpan.FromMinutes(Math.Clamp(mins, 1, 1440));
            _webDavSyncTimer.Start();
        }
    }

    private async Task RunPeriodicWebDavUploadIfDirtyAsync()
    {
        if (_isClosing || !_webDavDirty) return;
        if (!_config.WebDav.Enabled || !_config.WebDav.AutoUploadFavorites || !_config.WebDav.IsConfigured)
            return;

        _webDavDirty = false;
        try
        {
            var res = await _webDavService.UploadFavoritesAsync(_config);
            if (!res.Success)
            {
                _webDavDirty = true;
            }
            if (!_isClosing)
            {
                SetStatus(res.Success ? $"☁ 定时同步成功：{res.Message}" : res.Message,
                    res.Success ? StatusLevel.Success : StatusLevel.Warning);
            }
        }
        catch
        {
            // Keep dirty for next scheduled check if transient error occurs
            _webDavDirty = true;
        }
    }

    private void ScheduleAutoUploadFavorites()
    {
        if (!_config.WebDav.Enabled || !_config.WebDav.AutoUploadFavorites || !_config.WebDav.IsConfigured)
            return;

        int intervalMins = _config.WebDav.AutoSyncIntervalMinutes;
        if (intervalMins == 0)
            return; // 仅手动上传

        if (intervalMins > 0)
        {
            // 定时检查模式（默认每 30 分钟）：标记有变动并持久化，关闭软件后下次启动自动补传
            _webDavDirty = true;
            if (!_config.WebDav.HasPendingUpload)
            {
                _config.WebDav.HasPendingUpload = true;
                ConfigStore.Save(_config);
            }
            if (_webDavSyncTimer == null || !_webDavSyncTimer.IsEnabled)
                UpdateWebDavSyncTimer();
            return;
        }

        // intervalMins < 0: 变动后立即上传（2 秒防抖）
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

}
