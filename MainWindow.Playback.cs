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
    private List<int>? GetCustomEnabledTrackSelection()
    {
        if (_currentTracks.Count == 0) return null;
        var enabled = _currentTracks.Where(t => t.IsEnabled).Select(t => t.Index).OrderBy(i => i).ToList();
        var defaultEnabled = _currentTracks.Where(t => !t.IsDrumOnly).Select(t => t.Index).OrderBy(i => i).ToList();
        return enabled.SequenceEqual(defaultEnabled) ? null : enabled;
    }

    private void ApplySavedTrackSelection(List<int>? savedTracks)
    {
        if (_currentTracks.Count == 0) return;
        bool prev = _isInitializing;
        _isInitializing = true;
        try
        {
            if (savedTracks == null)
            {
                foreach (var t in _currentTracks) t.IsEnabled = !t.IsDrumOnly;
            }
            else
            {
                var set = savedTracks.ToHashSet();
                foreach (var t in _currentTracks) t.IsEnabled = set.Contains(t.Index);
            }
            LstTracks.Items.Refresh();
        }
        finally
        {
            _isInitializing = prev;
        }
    }

    private void SaveCurrentSongProfile()
    {
        if (_currentSong == null || string.IsNullOrWhiteSpace(_currentSong.FilePath)) return;
        _config.SetSongProfile(
            _currentSong.FilePath,
            _currentPreset.Id,
            _currentSpeed,
            _transposeSemitones,
            _octaveShift,
            GetCustomEnabledTrackSelection(),
            _loopStartMs,
            _loopEndMs);
        ConfigStore.Save(_config);
        ScheduleAutoUploadFavorites();
    }

    private void ApplySavedLoopRange(double? loopStartMs, double? loopEndMs)
    {
        if (_currentSong == null || !loopStartMs.HasValue)
        {
            _loopStartMs = null;
            _loopEndMs = null;
            UpdateLoopVisuals();
            return;
        }

        double maxA = Math.Max(0, _currentSong.DurationMs - 300);
        _loopStartMs = Math.Clamp(loopStartMs.Value, 0, maxA);
        if (loopEndMs.HasValue && loopEndMs.Value > _loopStartMs.Value + 200)
        {
            _loopEndMs = Math.Clamp(loopEndMs.Value, _loopStartMs.Value + 200, _currentSong.DurationMs);
        }
        else
        {
            _loopEndMs = null;
        }
        UpdateLoopVisuals();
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
            _previewEngine.Stop();
            var song = MidiParser.ParseFile(filePath);
            _currentSong = song;
            _engine.LoadSong(song);

            _currentTracks.Clear();
            foreach (var tr in song.Tracks) _currentTracks.Add(tr);
            TxtTracksEmpty.Visibility = _currentTracks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            if (_config.TryGetSongProfile(filePath, _currentPreset.Id, out var savedProfile))
            {
                _currentSpeed = savedProfile.Speed;
                _transposeSemitones = savedProfile.TransposeSemitones;
                _octaveShift = savedProfile.OctaveShift;
                ApplySavedTrackSelection(savedProfile.EnabledTrackIndices);
                ApplySavedLoopRange(savedProfile.LoopStartMs, savedProfile.LoopEndMs);
                _lastTransposeWasAuto = false;
            }
            else
            {
                _currentSpeed = 1.0;
                _transposeSemitones = 0;
                _octaveShift = 0;
                ApplySavedTrackSelection(null);
                ApplySavedLoopRange(null, null);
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
            TxtCurrentMeta.Text = "请在左侧曲库中选择一首曲谱";
            if (HitRateBanner != null) HitRateBanner.Visibility = Visibility.Collapsed;
            if (HitRatePill != null) HitRatePill.Visibility = Visibility.Collapsed;
            if (BtnRightTabTracks != null) BtnRightTabTracks.Content = "🎹 音轨 (0)";
            return;
        }

        TxtCurrentMeta.Text = $"时长 {LibrarySongItem.FormatMs(_currentSong.DurationMs)} · BPM {_currentSong.InitialBpm:0.#} · {_currentSong.Tracks.Count} 轨";
        if (BtnRightTabTracks != null) BtnRightTabTracks.Content = $"🎹 音轨 ({_currentTracks.Count})";

        if (HitRateBanner == null) return;
        HitRateBanner.Visibility = Visibility.Visible;
        if (HitRatePill != null) HitRatePill.Visibility = Visibility.Visible;

        var opts = BuildPlaybackOptions();
        var eval = PitchMapper.EvaluateHitRate(_currentSong, _currentPreset, opts);
        var best = PitchMapper.FindBestTranspose(_currentSong, _currentPreset, opts);
        int threshold = Math.Clamp(_config.SmartTransposeThresholdPercent, 50, 99);

        bool belowThreshold = eval.ExactHitPercent < threshold;
        bool isTransposed = _transposeSemitones != 0 || _octaveShift != 0;
        bool canImprove = best.ExactHitPercent > eval.ExactHitPercent + 0.05
            && (best.TransposeSemitones != _transposeSemitones || best.OctaveShift != _octaveShift);

        TxtHitRatePercent.Text = $"{eval.ExactHitPercent:0.0}%";
        Brush hitBrush;
        Color pillBg;
        if (!belowThreshold)
        {
            hitBrush = (Brush)FindResource("SuccessBrush");
            pillBg = Color.FromArgb(34, 34, 197, 94);
        }
        else if (eval.ExactHitPercent < Math.Max(60, threshold - 20))
        {
            hitBrush = (Brush)FindResource("DangerBrush");
            pillBg = Color.FromArgb(34, 239, 68, 68);
        }
        else
        {
            hitBrush = (Brush)FindResource("WarningBrush");
            pillBg = Color.FromArgb(34, 245, 158, 11);
        }
        TxtHitRatePercent.Foreground = hitBrush;
        if (HitRatePill != null)
        {
            HitRatePill.BorderBrush = hitBrush;
            HitRatePill.Background = new SolidColorBrush(pillBg);
        }

        string hitTooltip = _config.OutOfRange == OutOfRangePolicy.FoldOctave
            ? $"当前键位「{_currentPreset.Name}」精确命中率：{eval.ExactHitPercent:0.0}%（{eval.ExactHits}/{eval.TotalNotes} 音符）\n其中原音域直接命中：{eval.InRangeHitPercent:0.0}%（{eval.InRangeHits}），八度折返精确命中：{eval.FoldedHits}"
            : $"当前键位「{_currentPreset.Name}」原音域精确命中率：{eval.ExactHitPercent:0.0}%（{eval.ExactHits}/{eval.TotalNotes} 音符）";
        HitRateBanner.ToolTip = hitTooltip;
        if (HitRatePill != null) HitRatePill.ToolTip = hitTooltip + "\n点击跳转到调音与移调面板";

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
            ChordSpreadMs = _config.ChordSpreadMs,
            HumanizeMs = _config.HumanizeMs,
            SameKeyGapMs = _config.SameKeyGapMs,
            LoopStartMs = _loopStartMs,
            LoopEndMs = _loopEndMs,
            SkipDrums = _config.SkipDrums,
            OnlyWhenGameFocused = _config.OnlyWhenGameFocused,
            IgnoreSelfWindow = true,
            EnabledTrackIndices = enabledTracks
        };
    }

    // ---------------- Playback Actions ----------------

    private void TryFocusGameWindowOnce()
    {
        try
        {
            if (Win32Input.TryFocusTargetGameWindow(_currentPreset.TargetProcessNames, out var procName))
            {
                SetStatus($"已自动切换至游戏窗口（{procName}）", StatusLevel.Info);
            }
        }
        catch { }
    }

    private async void TogglePlayPause()
    {
        try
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

            bool willStartOrResume = _engine.State is PlaybackState.Stopped or PlaybackState.Paused;
            _previewEngine.Stop();
            if (willStartOrResume)
                TryFocusGameWindowOnce();
            _engine.PlayOrPause(_currentPreset, BuildPlaybackOptions());
        }
        catch (Exception ex)
        {
            App.WriteCrashLog("TogglePlayPause", ex);
            SetStatus($"播放异常：{ex.Message}", StatusLevel.Error);
        }
    }

    private void EmergencyStop()
    {
        _previewEngine.Stop();
        _engine.Stop();
        SetStatus("已紧急停止并释放所有按键", StatusLevel.Warning);
    }

    private void StartActiveModeFromBeginning(bool skipCountdown)
    {
        if (_currentSong == null) return;
        if (_isLocalPreviewMode)
        {
            if (_engine.State != PlaybackState.Stopped) _engine.Stop();
            _previewEngine.Start(_currentSong, _currentPreset, BuildPlaybackOptions(), _previewMode, 0);
        }
        else
        {
            _previewEngine.Stop();
            if (!skipCountdown)
                TryFocusGameWindowOnce();
            _engine.StartFromBeginning(_currentPreset, BuildPlaybackOptions(), skipCountdown: skipCountdown);
        }
    }

    private async void PlayPrevSong()
    {
        try { await StepActiveListAsync(-1, autoStart: false); }
        catch (Exception ex) { SetStatus($"切换上一曲失败：{ex.Message}", StatusLevel.Error); }
    }

    private async void PlayNextSong()
    {
        try { await StepActiveListAsync(+1, autoStart: false); }
        catch (Exception ex) { SetStatus($"切换下一曲失败：{ex.Message}", StatusLevel.Error); }
    }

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
                    StartActiveModeFromBeginning(skipCountdown: true);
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
                StartActiveModeFromBeginning(skipCountdown: true);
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
        try
        {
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
        catch (Exception ex)
        {
            App.WriteCrashLog("HandleSongCompleted", ex);
            SetStatus($"自动切歌失败：{ex.Message}", StatusLevel.Error);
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
        if (_currentSong == null) return;
        var opts = BuildPlaybackOptions();
        if (_engine.State == PlaybackState.Playing || _engine.State == PlaybackState.CountingDown)
        {
            _engine.UpdatePresetAndOptions(_currentPreset, opts);
        }
        if (_previewEngine.IsPlaying)
        {
            _previewEngine.UpdateLiveOptions(_currentPreset, opts, _previewMode);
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


    // ---------------- Option B Mode Switcher & Right Tabs ----------------

    private void BtnModeGamePlay_Click(object sender, RoutedEventArgs e) => SetTransportMode(localPreview: false);
    private void BtnModeLocalPreview_Click(object sender, RoutedEventArgs e) => SetTransportMode(localPreview: true);

    private void SetTransportMode(bool localPreview)
    {
        if (_isLocalPreviewMode == localPreview) return;
        _isLocalPreviewMode = localPreview;

        if (_isLocalPreviewMode)
        {
            if (_engine.State == PlaybackState.Playing || _engine.State == PlaybackState.CountingDown)
                _engine.Stop();
            BtnModeGamePlay.Style = (Style)FindResource("GhostButton");
            BtnModeGamePlay.BorderThickness = new Thickness(0);
            BtnModeLocalPreview.Style = (Style)FindResource("PrimaryButton");
            BtnModeLocalPreview.BorderThickness = new Thickness(0);
            BtnPreviewMode.Visibility = Visibility.Visible;
            UpdatePreviewButtonVisual(_previewEngine.IsPlaying);
            SetStatus("已切换至「本地试听」模式（点击主按钮即可用系统 MIDI 音源试听）");
        }
        else
        {
            if (_previewEngine.IsPlaying) _previewEngine.Stop();
            BtnModeGamePlay.Style = (Style)FindResource("PrimaryButton");
            BtnModeGamePlay.BorderThickness = new Thickness(0);
            BtnModeLocalPreview.Style = (Style)FindResource("GhostButton");
            BtnModeLocalPreview.BorderThickness = new Thickness(0);
            BtnPreviewMode.Visibility = Visibility.Collapsed;
            BtnPlayPause.Content = _engine.State == PlaybackState.Paused ? "▶ 继续演奏" : "▶ 开始演奏";
            SetStatus("已切换至「游戏演奏」模式");
        }
    }

    private void BtnRightTabTuning_Click(object sender, RoutedEventArgs e) => SwitchRightTab(0);
    private void BtnRightTabTracks_Click(object sender, RoutedEventArgs e) => SwitchRightTab(1);
    private void HitRatePill_Click(object sender, MouseButtonEventArgs e) => SwitchRightTab(0);

    private void SwitchRightTab(int idx)
    {
        _rightTabIndex = idx;
        PanelTabTuning.Visibility = idx == 0 ? Visibility.Visible : Visibility.Collapsed;
        PanelTabTracks.Visibility = idx == 1 ? Visibility.Visible : Visibility.Collapsed;

        BtnRightTabTuning.Style = (Style)FindResource(idx == 0 ? "PrimaryButton" : "GhostButton");
        BtnRightTabTuning.BorderThickness = new Thickness(0);
        BtnRightTabTracks.Style = (Style)FindResource(idx == 1 ? "PrimaryButton" : "GhostButton");
        BtnRightTabTracks.BorderThickness = new Thickness(0);
    }

    // ---------------- Transport & Settings Handlers ----------------

    private void BtnPlayPause_Click(object sender, RoutedEventArgs e)
    {
        if (_isLocalPreviewMode)
            ToggleLocalPreview();
        else
            TogglePlayPause();
    }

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
        if (_previewEngine.IsPlaying)
            _previewEngine.Seek(SldProgress.Value);
        else
            _engine.Seek(SldProgress.Value, _currentPreset, BuildPlaybackOptions());
    }

    private void ToggleLocalPreview()
    {
        if (_previewEngine.IsPlaying)
        {
            _previewEngine.Stop();
            SetStatus("已停止本地试听", StatusLevel.Info);
            return;
        }

        if (_currentSong == null)
        {
            SetStatus("请先选择一首 MIDI 曲谱后再试听。", StatusLevel.Warning);
            return;
        }

        if (_engine.State == PlaybackState.Playing || _engine.State == PlaybackState.CountingDown)
        {
            _engine.Stop();
        }

        double startMs = SldProgress.Value;
        if (startMs >= _currentSong.DurationMs - 200) startMs = 0;
        _previewEngine.Start(_currentSong, _currentPreset, BuildPlaybackOptions(), _previewMode, startMs);
    }

    private void BtnPreviewMode_Click(object sender, RoutedEventArgs e)
    {
        _previewMode = _previewMode == MidiPreviewMode.Mapped
            ? MidiPreviewMode.Original
            : MidiPreviewMode.Mapped;
        BtnPreviewMode.Content = _previewMode == MidiPreviewMode.Mapped ? "映射效果" : "原曲音高";

        if (_previewEngine.IsPlaying && _currentSong != null)
        {
            _previewEngine.UpdateLiveOptions(_currentPreset, BuildPlaybackOptions(), _previewMode);
        }
        SetStatus(_previewMode == MidiPreviewMode.Mapped
            ? "试听模式：按当前游戏键位 + 移调映射后的实际效果"
            : "试听模式：曲谱原始音高（仅受勾选音轨与倍速影响）");
    }

    private void UpdatePreviewButtonVisual(bool playing)
    {
        if (BtnPlayPause == null || !_isLocalPreviewMode) return;
        BtnPlayPause.Content = playing ? "⏹ 停止试听" : "🔊 开始试听";
    }

    private void BtnSetLoopA_Click(object sender, RoutedEventArgs e)
    {
        if (_currentSong == null) return;
        double cur = GetCurrentActivePositionMs();
        _loopStartMs = Math.Clamp(cur, 0, Math.Max(0, _currentSong.DurationMs - 300));
        if (_loopEndMs.HasValue && _loopEndMs.Value <= _loopStartMs.Value + 200)
        {
            _loopEndMs = null;
        }
        UpdateLoopVisuals();
        ApplyLiveTransposeIfPlaying();
        SaveCurrentSongProfile();
        SetStatus($"已设 A 点：{LibrarySongItem.FormatMs(_loopStartMs.Value)}");
    }

    private void BtnSetLoopB_Click(object sender, RoutedEventArgs e)
    {
        if (_currentSong == null) return;
        double cur = GetCurrentActivePositionMs();
        if (!_loopStartMs.HasValue) _loopStartMs = 0;
        if (cur <= _loopStartMs.Value + 200)
        {
            SetStatus("B 点需要晚于 A 点至少 0.2 秒", StatusLevel.Warning);
            return;
        }
        _loopEndMs = Math.Clamp(cur, _loopStartMs.Value + 200, _currentSong.DurationMs);
        UpdateLoopVisuals();
        ApplyLiveTransposeIfPlaying();
        SaveCurrentSongProfile();
        SetStatus($"已启用 A-B 区间循环：{LibrarySongItem.FormatMs(_loopStartMs.Value)} ~ {LibrarySongItem.FormatMs(_loopEndMs.Value)}", StatusLevel.Success);
    }

    private void BtnClearLoop_Click(object sender, RoutedEventArgs e) => ClearLoopRange(notify: true);

    private void ClearLoopRange(bool notify)
    {
        _loopStartMs = null;
        _loopEndMs = null;
        UpdateLoopVisuals();
        ApplyLiveTransposeIfPlaying();
        if (notify)
        {
            SaveCurrentSongProfile();
            SetStatus("已清除 A-B 区间循环");
        }
    }

    private double GetCurrentActivePositionMs()
    {
        if (_engine.State == PlaybackState.Playing || _engine.State == PlaybackState.Paused)
            return _engine.CurrentPositionMs;
        if (_previewEngine.IsPlaying)
            return _previewEngine.CurrentPositionMs;
        return SldProgress.Value;
    }

    private void UpdateLoopVisuals()
    {
        if (TxtLoopRange == null || BtnClearLoop == null) return;
        if (_loopStartMs.HasValue && _loopEndMs.HasValue)
        {
            TxtLoopRange.Text = $"A-B {LibrarySongItem.FormatMs(_loopStartMs.Value)}~{LibrarySongItem.FormatMs(_loopEndMs.Value)}";
            BtnClearLoop.Visibility = Visibility.Visible;
        }
        else if (_loopStartMs.HasValue)
        {
            TxtLoopRange.Text = $"A: {LibrarySongItem.FormatMs(_loopStartMs.Value)}";
            BtnClearLoop.Visibility = Visibility.Visible;
        }
        else
        {
            TxtLoopRange.Text = string.Empty;
            BtnClearLoop.Visibility = Visibility.Collapsed;
        }
    }

    private void TrackCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        ApplyLiveTransposeIfPlaying();
        UpdateSongMetaText();
        SaveCurrentSongProfile();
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
        ApplyLiveTransposeIfPlaying();
        UpdateSongMetaText();
        SaveCurrentSongProfile();
        SetStatus($"已切换为仅主旋律/右手：{best.Name}", StatusLevel.Success);
    }

    private void BtnSelectAllTracks_Click(object sender, RoutedEventArgs e)
    {
        foreach (var t in _currentTracks) t.IsEnabled = !t.IsDrumOnly;
        LstTracks.Items.Refresh();
        ApplyLiveTransposeIfPlaying();
        UpdateSongMetaText();
        SaveCurrentSongProfile();
    }

    private void BtnCheckAllTracks_Click(object sender, RoutedEventArgs e)
    {
        foreach (var t in _currentTracks) t.IsEnabled = true;
        LstTracks.Items.Refresh();
        ApplyLiveTransposeIfPlaying();
        UpdateSongMetaText();
        SaveCurrentSongProfile();
    }

    private void CmbPreset_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing || CmbPreset.SelectedItem is not KeyMapPreset preset) return;
        _currentPreset = preset;
        _config.SelectedPresetId = preset.Id;
        _lastTransposeWasAuto = false;

        bool restoredProfile = false;
        bool autoApplied = false;
        if (_currentSong != null && _config.TryGetSongProfile(_currentSong.FilePath, preset.Id, out var savedProfile))
        {
            _currentSpeed = savedProfile.Speed;
            _transposeSemitones = savedProfile.TransposeSemitones;
            _octaveShift = savedProfile.OctaveShift;
            ApplySavedTrackSelection(savedProfile.EnabledTrackIndices);
            ApplySavedLoopRange(savedProfile.LoopStartMs, savedProfile.LoopEndMs);
            restoredProfile = true;
        }
        else
        {
            _currentSpeed = 1.0;
            _transposeSemitones = 0;
            _octaveShift = 0;
            ApplySavedTrackSelection(null);
            ApplySavedLoopRange(null, null);
            autoApplied = _config.AutoSmartTransposeBelowThreshold && TryAutoSmartTransposeIfBelowThreshold(silent: true);
        }

        ApplyLiveTransposeIfPlaying();
        UpdateSongMetaText();
        UpdateParamsSummary();
        SyncFloatingBarSongInfo();
        ConfigStore.Save(_config);
        SetStatus(restoredProfile
            ? $"已切换键位「{preset.Name}」并恢复该方案单曲配置"
            : autoApplied
                ? $"已切换键位「{preset.Name}」并自动智能移调"
                : $"已切换键位方案：{preset.Name}");
    }

    private void BtnEditPreset_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new KeyMapEditorWindow(_currentPreset, _config.IsDarkTheme) { Owner = this };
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

}
