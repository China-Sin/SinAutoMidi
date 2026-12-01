using System.Diagnostics;

namespace MidiAutoPlayer.Core;

public sealed class PlaybackEngine : IDisposable
{
    private readonly record struct ScheduledAction(double TimeMs, bool IsDown, KeyBinding Binding);

    private readonly object _stateLock = new();
    private CancellationTokenSource? _cts;
    private Thread? _worker;
    private readonly int _selfPid = Environment.ProcessId;

    private MidiSongData? _currentSong;
    private KeyMapPreset? _currentPreset;
    private PlaybackOptions _options = new();
    private double _currentPositionMs;
    private PlaybackState _state = PlaybackState.Stopped;
    private bool _disposed;

    public PlaybackState State => _state;
    public double CurrentPositionMs => _currentPositionMs;
    public double TotalDurationMs => _currentSong?.DurationMs ?? 0;

    public event Action<PlaybackState>? StateChanged;
    public event Action<double, double>? ProgressUpdated;
    public event Action<int>? CountdownTick;
    public event Action<string>? ActiveKeysChanged;
    public event Action? SongCompleted;
    public event Action<string>? StatusMessage;

    public void LoadSong(MidiSongData song)
    {
        Stop();
        lock (_stateLock)
        {
            _currentSong = song;
            _currentPositionMs = 0;
        }
        ProgressUpdated?.Invoke(0, song.DurationMs);
    }

    public void UpdatePresetAndOptions(KeyMapPreset preset, PlaybackOptions options)
    {
        lock (_stateLock)
        {
            _currentPreset = preset;
            _options = options;
        }
    }

    public void PlayOrPause(KeyMapPreset preset, PlaybackOptions options)
    {
        if (_state == PlaybackState.Playing || _state == PlaybackState.CountingDown)
        {
            Pause();
            return;
        }

        StartInternal(preset, options, fromMs: _state == PlaybackState.Paused ? _currentPositionMs : 0, skipCountdown: false);
    }

    public void StartFromBeginning(KeyMapPreset preset, PlaybackOptions options, bool skipCountdown = false)
    {
        Stop();
        StartInternal(preset, options, fromMs: 0, skipCountdown: skipCountdown);
    }

    public void Seek(double targetMs, KeyMapPreset preset, PlaybackOptions options)
    {
        if (_currentSong == null) return;
        targetMs = Math.Clamp(targetMs, 0, _currentSong.DurationMs);

        bool wasPlaying = _state == PlaybackState.Playing;
        if (wasPlaying || _state == PlaybackState.CountingDown)
        {
            StopWorkerOnly();
            _currentPositionMs = targetMs;
            ProgressUpdated?.Invoke(targetMs, _currentSong.DurationMs);
            StartInternal(preset, options, fromMs: targetMs, skipCountdown: true);
        }
        else
        {
            _currentPositionMs = targetMs;
            ProgressUpdated?.Invoke(targetMs, _currentSong.DurationMs);
        }
    }

    public void Pause()
    {
        if (_state != PlaybackState.Playing && _state != PlaybackState.CountingDown) return;
        StopWorkerOnly();
        Win32Input.ReleaseAllKeys();
        ActiveKeysChanged?.Invoke(string.Empty);
        SetState(PlaybackState.Paused);
        StatusMessage?.Invoke("已暂停（所有按键已释放）");
    }

    public void Stop()
    {
        StopWorkerOnly();
        Win32Input.ReleaseAllKeys();
        _currentPositionMs = 0;
        ActiveKeysChanged?.Invoke(string.Empty);
        SetState(PlaybackState.Stopped);
        if (_currentSong != null)
            ProgressUpdated?.Invoke(0, _currentSong.DurationMs);
    }

    private void StartInternal(KeyMapPreset preset, PlaybackOptions options, double fromMs, bool skipCountdown)
    {
        MidiSongData? song;
        lock (_stateLock)
        {
            song = _currentSong;
            _currentPreset = preset;
            _options = options;
        }
        if (song == null) return;

        StopWorkerOnly();
        var cts = new CancellationTokenSource();
        _cts = cts;

        var actions = BuildSchedule(song, preset, options, fromMs);
        var token = cts.Token;

        _worker = new Thread(() => RunLoop(song, preset, options, actions, fromMs, skipCountdown, token))
        {
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal,
            Name = "MidiPlaybackWorker"
        };
        _worker.Start();
    }

    private static List<ScheduledAction> BuildSchedule(MidiSongData song, KeyMapPreset preset, PlaybackOptions options, double fromMs)
    {
        var list = new List<ScheduledAction>(song.Notes.Count * 2);
        var lastUpByVk = new Dictionary<ushort, double>();
        int tapMs = Math.Clamp(options.TapDurationMs, 15, 150);
        int maxHold = Math.Clamp(options.MaxHoldDurationMs, 100, 5000);

        foreach (var note in song.Notes)
        {
            if (note.StartMs < fromMs - 1) continue;
            if (options.SkipDrums && note.IsDrum) continue;
            if (options.EnabledTrackIndices != null && !options.EnabledTrackIndices.Contains(note.TrackIndex)) continue;

            var binding = PitchMapper.MapNote(note.Pitch, preset, options);
            if (binding == null) continue;

            double start = note.StartMs;
            double end = options.PressMode == NotePressMode.Tap
                ? start + tapMs
                : start + Math.Clamp(note.DurationMs, 25, maxHold);

            // Prevent overlapping identical key (insert 12ms release gap before re-trigger)
            if (lastUpByVk.TryGetValue(binding.VkCode, out double prevUp) && prevUp > start - 12)
            {
                // Trim previous up event for this key so re-press registers cleanly
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    if (!list[i].IsDown && list[i].Binding.VkCode == binding.VkCode)
                    {
                        double newUp = Math.Max(list[i].TimeMs - 15, start - 12);
                        list[i] = list[i] with { TimeMs = Math.Max(0, newUp) };
                        break;
                    }
                }
            }

            list.Add(new ScheduledAction(start, true, binding));
            if (!binding.Shift && !binding.Ctrl && !binding.Alt)
            {
                list.Add(new ScheduledAction(end, false, binding));
            }
            lastUpByVk[binding.VkCode] = end;
        }

        // Sort: at equal timestamps, KeyUp runs before KeyDown
        list.Sort((a, b) =>
        {
            int c = a.TimeMs.CompareTo(b.TimeMs);
            if (c != 0) return c;
            return a.IsDown.CompareTo(b.IsDown);
        });
        return list;
    }

    private void RunLoop(
        MidiSongData song,
        KeyMapPreset preset,
        PlaybackOptions options,
        List<ScheduledAction> actions,
        double fromMs,
        bool skipCountdown,
        CancellationToken ct)
    {
        Win32Input.timeBeginPeriod(1);
        try
        {
            if (!skipCountdown && options.CountdownSeconds > 0)
            {
                SetState(PlaybackState.CountingDown);
                for (int sec = options.CountdownSeconds; sec >= 1; sec--)
                {
                    if (ct.IsCancellationRequested) return;
                    CountdownTick?.Invoke(sec);
                    StatusMessage?.Invoke($"请切回游戏窗口，{sec} 秒后开始演奏...");
                    WaitPrecise(1000, ct);
                }
                CountdownTick?.Invoke(0);
            }

            if (ct.IsCancellationRequested) return;
            SetState(PlaybackState.Playing);
            StatusMessage?.Invoke($"正在演奏：{song.Title}");

            double speed = Math.Clamp(options.Speed, 0.25, 3.0);
            var sw = Stopwatch.StartNew();
            double lastProgressEmit = -100;
            var activeKeyLabels = new HashSet<string>();

            int idx = 0;
            while (!ct.IsCancellationRequested)
            {
                double songPosMs = fromMs + sw.Elapsed.TotalMilliseconds * speed;
                _currentPositionMs = Math.Min(songPosMs, song.DurationMs);

                if (sw.Elapsed.TotalMilliseconds - lastProgressEmit >= 80)
                {
                    lastProgressEmit = sw.Elapsed.TotalMilliseconds;
                    ProgressUpdated?.Invoke(_currentPositionMs, song.DurationMs);
                }

                if (idx >= actions.Count)
                {
                    if (songPosMs >= song.DurationMs + 120)
                        break;
                    Thread.Sleep(15);
                    continue;
                }

                double nextEventWallMs = (actions[idx].TimeMs - fromMs) / speed;
                double waitMs = nextEventWallMs - sw.Elapsed.TotalMilliseconds;

                if (waitMs > 18)
                {
                    Thread.Sleep((int)Math.Min(waitMs - 8, 50));
                    continue;
                }
                if (waitMs > 2)
                {
                    Thread.Sleep(1);
                    continue;
                }
                if (waitMs > 0)
                {
                    Thread.SpinWait(60);
                    continue;
                }

                bool canSend = ShouldSendInput(preset, options);
                bool keysChanged = false;

                while (idx < actions.Count && actions[idx].TimeMs <= songPosMs + 1.0)
                {
                    var act = actions[idx++];
                    var b = act.Binding;

                    if (act.IsDown)
                    {
                        if (canSend)
                        {
                            if (b.Shift || b.Ctrl || b.Alt)
                            {
                                Win32Input.SendModifiedTap(b, Math.Clamp(options.TapDurationMs, 18, 60));
                            }
                            else
                            {
                                Win32Input.SendKeyDown(b.VkCode);
                            }
                        }
                        activeKeyLabels.Add(b.KeyName);
                        keysChanged = true;
                    }
                    else
                    {
                        Win32Input.SendKeyUp(b.VkCode);
                        activeKeyLabels.Remove(b.KeyName);
                        keysChanged = true;
                    }
                }

                if (keysChanged)
                {
                    ActiveKeysChanged?.Invoke(activeKeyLabels.Count > 0
                        ? string.Join(" ", activeKeyLabels.Take(8))
                        : string.Empty);
                }
            }

            Win32Input.ReleaseAllKeys();
            ActiveKeysChanged?.Invoke(string.Empty);

            if (!ct.IsCancellationRequested)
            {
                _currentPositionMs = song.DurationMs;
                ProgressUpdated?.Invoke(song.DurationMs, song.DurationMs);
                SetState(PlaybackState.Stopped);
                SongCompleted?.Invoke();
            }
        }
        catch (Exception ex)
        {
            Win32Input.ReleaseAllKeys();
            SetState(PlaybackState.Stopped);
            StatusMessage?.Invoke($"演奏出错：{ex.Message}");
        }
        finally
        {
            Win32Input.timeEndPeriod(1);
        }
    }

    private bool ShouldSendInput(KeyMapPreset preset, PlaybackOptions options)
    {
        if (!options.IgnoreSelfWindow && !options.OnlyWhenGameFocused)
            return true;

        var (pid, procName) = Win32Input.GetForegroundProcessInfo();
        if (options.IgnoreSelfWindow && pid == _selfPid)
            return false;

        if (options.OnlyWhenGameFocused && preset.TargetProcessNames.Length > 0)
        {
            return preset.TargetProcessNames.Any(t =>
                string.Equals(t, procName, StringComparison.OrdinalIgnoreCase));
        }

        return true;
    }

    private static void WaitPrecise(int ms, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (!ct.IsCancellationRequested && sw.ElapsedMilliseconds < ms)
        {
            int rem = ms - (int)sw.ElapsedMilliseconds;
            Thread.Sleep(Math.Min(rem, 40));
        }
    }

    private void StopWorkerOnly()
    {
        var cts = _cts;
        _cts = null;
        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
        var w = _worker;
        _worker = null;
        if (w != null && w.IsAlive && Thread.CurrentThread != w)
        {
            w.Join(400);
        }
    }

    private void SetState(PlaybackState next)
    {
        _state = next;
        StateChanged?.Invoke(next);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}
