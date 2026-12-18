using System.Diagnostics;

namespace MidiAutoPlayer.Core;

public sealed class PlaybackEngine : IDisposable
{
    internal enum ActionKind
    {
        ModifiedKeyUp = 0,
        NormalKeyUp = 1,
        NormalKeyDown = 2,
        ModifiedKeyDown = 3
    }

    internal readonly record struct ScheduledAction(double TimeMs, bool IsDown, KeyBinding Binding, ActionKind Kind);

    private readonly object _stateLock = new();
    private CancellationTokenSource? _cts;
    private Thread? _worker;
    private readonly int _selfPid = Environment.ProcessId;

    private MidiSongData? _currentSong;
    private KeyMapPreset? _currentPreset;
    private PlaybackOptions _options = new();
    private volatile bool _scheduleDirty;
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
            _scheduleDirty = false;
        }
        ProgressUpdated?.Invoke(0, song.DurationMs);
    }

    public void UpdatePresetAndOptions(KeyMapPreset preset, PlaybackOptions options)
    {
        lock (_stateLock)
        {
            _currentPreset = preset;
            _options = options.Clone();
            if (_state == PlaybackState.Playing || _state == PlaybackState.CountingDown)
            {
                _scheduleDirty = true;
            }
        }
    }

    public void PlayOrPause(KeyMapPreset preset, PlaybackOptions options)
    {
        if (_state == PlaybackState.Playing || _state == PlaybackState.CountingDown)
        {
            Pause();
            return;
        }

        double startAt = _state == PlaybackState.Paused ? _currentPositionMs : 0;
        if (_state != PlaybackState.Paused && HasValidLoop(options))
        {
            startAt = options.LoopStartMs!.Value;
        }
        StartInternal(preset, options, fromMs: startAt, skipCountdown: false);
    }

    public void StartFromBeginning(KeyMapPreset preset, PlaybackOptions options, bool skipCountdown = false)
    {
        Stop();
        double startAt = HasValidLoop(options) ? options.LoopStartMs!.Value : 0;
        StartInternal(preset, options, fromMs: startAt, skipCountdown: skipCountdown);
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
        _scheduleDirty = false;
        ActiveKeysChanged?.Invoke(string.Empty);
        SetState(PlaybackState.Stopped);
        if (_currentSong != null)
            ProgressUpdated?.Invoke(0, _currentSong.DurationMs);
    }

    private static bool HasValidLoop(PlaybackOptions options) =>
        options.LoopStartMs.HasValue &&
        options.LoopEndMs.HasValue &&
        options.LoopEndMs.Value > options.LoopStartMs.Value + 200;

    private void StartInternal(KeyMapPreset preset, PlaybackOptions options, double fromMs, bool skipCountdown)
    {
        MidiSongData? song;
        PlaybackOptions snapshot;
        lock (_stateLock)
        {
            song = _currentSong;
            _currentPreset = preset;
            snapshot = options.Clone();
            _options = snapshot;
            _scheduleDirty = false;
        }
        if (song == null) return;

        StopWorkerOnly();
        var cts = new CancellationTokenSource();
        _cts = cts;

        var actions = BuildSchedule(song, preset, snapshot, fromMs);
        var token = cts.Token;

        _worker = new Thread(() => RunLoop(song, preset, snapshot, actions, fromMs, skipCountdown, token))
        {
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal,
            Name = "MidiPlaybackWorker"
        };
        _worker.Start();
    }

    internal static List<ScheduledAction> BuildSchedule(
        MidiSongData song,
        KeyMapPreset preset,
        PlaybackOptions options,
        double fromMs)
    {
        int tapMs = Math.Clamp(options.TapDurationMs, 15, 150);
        int maxHold = Math.Clamp(options.MaxHoldDurationMs, 100, 5000);
        int chordSpread = Math.Clamp(options.ChordSpreadMs, 0, 25);
        int humanize = Math.Clamp(options.HumanizeMs, 0, 15);
        int sameKeyGap = Math.Clamp(options.SameKeyGapMs, 4, 50);

        double? loopEnd = HasValidLoop(options) ? options.LoopEndMs!.Value : null;

        // 1. Collect mapped notes in time window
        var mapped = new List<(MidiNoteEvent Note, KeyBinding Binding)>(song.Notes.Count);
        foreach (var note in song.Notes)
        {
            if (note.StartMs < fromMs - 1) continue;
            if (loopEnd.HasValue && note.StartMs >= loopEnd.Value) continue;
            if (options.SkipDrums && note.IsDrum) continue;
            if (options.EnabledTrackIndices != null && !options.EnabledTrackIndices.Contains(note.TrackIndex)) continue;

            var binding = PitchMapper.MapNote(note.Pitch, preset, options);
            if (binding == null) continue;
            mapped.Add((note, binding));
        }

        // Sort by StartMs, then Pitch ascending so chord spread naturally rolls low -> high
        mapped.Sort((a, b) =>
        {
            int c = a.Note.StartMs.CompareTo(b.Note.StartMs);
            return c != 0 ? c : a.Note.Pitch.CompareTo(b.Note.Pitch);
        });

        // 2. Compute adjusted start/end timestamps (chord spread + humanize), then re-sort by final start
        //    so subsequent SameKeyGap (I1) and Modifier Non-Bleed (I2) passes operate on strictly monotonic starts.
        var rng = humanize > 0 ? new Random(1337) : null;
        var timed = new List<(double StartMs, double EndMs, KeyBinding Binding)>(mapped.Count);
        int chordIndex = 0;
        double chordAnchorMs = double.NegativeInfinity;

        for (int m = 0; m < mapped.Count; m++)
        {
            var (note, binding) = mapped[m];
            double start = note.StartMs;

            if (chordSpread > 0)
            {
                if (start - chordAnchorMs <= 2.0)
                {
                    chordIndex++;
                    start += chordIndex * chordSpread;
                }
                else
                {
                    chordAnchorMs = start;
                    chordIndex = 0;
                }
            }

            if (rng != null && humanize > 0)
            {
                double jitter = (rng.NextDouble() * 2.0 - 1.0) * humanize;
                start = Math.Max(fromMs, start + jitter);
            }

            bool hasMod = binding.Shift || binding.Ctrl || binding.Alt;
            double end = hasMod
                ? start + Math.Clamp(tapMs, 18, 60)
                : options.PressMode == NotePressMode.Tap
                    ? start + tapMs
                    : start + Math.Clamp(note.DurationMs, 25, maxHold);

            if (loopEnd.HasValue && end > loopEnd.Value)
                end = Math.Max(start + 12, loopEnd.Value - 2);
            if (end <= start) end = start + 1;

            timed.Add((start, end, binding));
        }

        // Re-sort by final adjusted StartMs (normal keys before modified keys at equal timestamps)
        timed.Sort((a, b) =>
        {
            int c = a.StartMs.CompareTo(b.StartMs);
            if (c != 0) return c;
            bool aMod = a.Binding.Shift || a.Binding.Ctrl || a.Binding.Alt;
            bool bMod = b.Binding.Shift || b.Binding.Ctrl || b.Binding.Alt;
            return aMod.CompareTo(bMod);
        });

        var list = new List<ScheduledAction>(timed.Count * 2);
        var lastKeyByVk = new Dictionary<ushort, (double StartMs, int UpIndex)>();
        var activeModUps = new List<(double StartMs, int UpIndex)>();

        for (int m = 0; m < timed.Count; m++)
        {
            var (start, end, binding) = timed[m];
            bool hasMod = binding.Shift || binding.Ctrl || binding.Alt;

            // Invariant I1 (Strict Key Alternation & Same-Key Gap):
            // Never emit overlapping Down/Down on the same VK, and guarantee prevStart < prevUp <= start - sameKeyGap < start.
            if (lastKeyByVk.TryGetValue(binding.VkCode, out var prevKey))
            {
                if (start - prevKey.StartMs <= sameKeyGap)
                {
                    // Physically impossible to release and re-press the same key within sameKeyGap;
                    // merge normal keys by extending duration (never extend modified keys retroactively past normal keys).
                    if (!hasMod && list[prevKey.UpIndex].Kind == ActionKind.NormalKeyUp && end > list[prevKey.UpIndex].TimeMs)
                    {
                        list[prevKey.UpIndex] = list[prevKey.UpIndex] with { TimeMs = end };
                    }
                    continue;
                }

                double prevUp = list[prevKey.UpIndex].TimeMs;
                if (prevUp > start - sameKeyGap)
                {
                    double newUp = Math.Clamp(start - sameKeyGap, prevKey.StartMs + 1.0, prevUp);
                    list[prevKey.UpIndex] = list[prevKey.UpIndex] with { TimeMs = newUp };
                }
            }

            // Invariant I2 (Modifier Non-Bleed):
            // Before pressing any normal key at `start`, ensure all earlier active modified keys release strictly before `start`.
            if (!hasMod && activeModUps.Count > 0)
            {
                for (int i = activeModUps.Count - 1; i >= 0; i--)
                {
                    var (modStart, modUpIdx) = activeModUps[i];
                    double modEnd = list[modUpIdx].TimeMs;
                    if (modEnd < start)
                    {
                        activeModUps.RemoveAt(i);
                        continue;
                    }
                    if (modStart < start && modEnd >= start)
                    {
                        double trimmed = Math.Min(start, Math.Max(modStart + 0.1, start - 1.0));
                        list[modUpIdx] = list[modUpIdx] with { TimeMs = trimmed };
                        activeModUps.RemoveAt(i);
                    }
                }
            }

            if (hasMod)
            {
                list.Add(new ScheduledAction(start, true, binding, ActionKind.ModifiedKeyDown));
                list.Add(new ScheduledAction(end, false, binding, ActionKind.ModifiedKeyUp));
                int upIdx = list.Count - 1;
                activeModUps.Add((start, upIdx));
                lastKeyByVk[binding.VkCode] = (start, upIdx);
            }
            else
            {
                list.Add(new ScheduledAction(start, true, binding, ActionKind.NormalKeyDown));
                list.Add(new ScheduledAction(end, false, binding, ActionKind.NormalKeyUp));
                lastKeyByVk[binding.VkCode] = (start, list.Count - 1);
            }
        }

        // Sort: at equal timestamps -> ModifiedKeyUp, NormalKeyUp, NormalKeyDown, ModifiedKeyDown
        list.Sort((a, b) =>
        {
            int c = a.TimeMs.CompareTo(b.TimeMs);
            if (c != 0) return c;
            return ((int)a.Kind).CompareTo((int)b.Kind);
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

            // Pick up any option changes made during countdown
            if (_scheduleDirty)
            {
                lock (_stateLock)
                {
                    if (_currentPreset != null) preset = _currentPreset;
                    options = _options.Clone();
                    _scheduleDirty = false;
                }
                actions = BuildSchedule(song, preset, options, fromMs);
            }

            SetState(PlaybackState.Playing);
            StatusMessage?.Invoke($"正在演奏：{song.Title}");

            double speed = Math.Clamp(options.Speed, 0.25, 3.0);
            var sw = Stopwatch.StartNew();
            double lastProgressEmit = -100;
            var activeKeyLabels = new HashSet<string>();
            var batchBuffer = new List<(ushort Vk, bool KeyUp)>(16);

            int idx = 0;
            while (!ct.IsCancellationRequested)
            {
                double songPosMs = fromMs + sw.Elapsed.TotalMilliseconds * speed;
                _currentPositionMs = Math.Min(songPosMs, song.DurationMs);

                // Live hot-reload of speed / transpose / octave / tracks / preset / A-B loop during playback
                if (_scheduleDirty)
                {
                    lock (_stateLock)
                    {
                        if (_currentPreset != null) preset = _currentPreset;
                        options = _options.Clone();
                        _scheduleDirty = false;
                    }
                    Win32Input.ReleaseAllKeys();
                    if (activeKeyLabels.Count > 0)
                    {
                        activeKeyLabels.Clear();
                        ActiveKeysChanged?.Invoke(string.Empty);
                    }
                    speed = Math.Clamp(options.Speed, 0.25, 3.0);
                    fromMs = _currentPositionMs;
                    if (HasValidLoop(options) && (fromMs < options.LoopStartMs!.Value || fromMs >= options.LoopEndMs!.Value))
                    {
                        fromMs = options.LoopStartMs!.Value;
                        _currentPositionMs = fromMs;
                    }
                    actions = BuildSchedule(song, preset, options, fromMs);
                    idx = 0;
                    sw.Restart();
                    lastProgressEmit = -100;
                    continue;
                }

                // A-B Loop boundary check
                if (HasValidLoop(options) && songPosMs >= options.LoopEndMs!.Value)
                {
                    Win32Input.ReleaseAllKeys();
                    if (activeKeyLabels.Count > 0)
                    {
                        activeKeyLabels.Clear();
                        ActiveKeysChanged?.Invoke(string.Empty);
                    }
                    fromMs = options.LoopStartMs!.Value;
                    _currentPositionMs = fromMs;
                    actions = BuildSchedule(song, preset, options, fromMs);
                    idx = 0;
                    sw.Restart();
                    lastProgressEmit = -100;
                    ProgressUpdated?.Invoke(fromMs, song.DurationMs);
                    continue;
                }

                if (sw.Elapsed.TotalMilliseconds - lastProgressEmit >= 80)
                {
                    lastProgressEmit = sw.Elapsed.TotalMilliseconds;
                    ProgressUpdated?.Invoke(_currentPositionMs, song.DurationMs);
                }

                if (idx >= actions.Count)
                {
                    if (HasValidLoop(options))
                    {
                        Thread.Sleep(10);
                        continue;
                    }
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
                batchBuffer.Clear();

                while (idx < actions.Count && actions[idx].TimeMs <= songPosMs + 1.0)
                {
                    var act = actions[idx++];
                    var b = act.Binding;

                    switch (act.Kind)
                    {
                        case ActionKind.NormalKeyDown:
                            if (canSend) batchBuffer.Add((b.VkCode, false));
                            activeKeyLabels.Add(b.KeyName);
                            keysChanged = true;
                            break;

                        case ActionKind.NormalKeyUp:
                            batchBuffer.Add((b.VkCode, true));
                            activeKeyLabels.Remove(b.KeyName);
                            keysChanged = true;
                            break;

                        case ActionKind.ModifiedKeyDown:
                            if (canSend)
                            {
                                if (b.Ctrl) batchBuffer.Add((Win32Input.VK_LCONTROL, false));
                                if (b.Alt) batchBuffer.Add((Win32Input.VK_LMENU, false));
                                if (b.Shift) batchBuffer.Add((Win32Input.VK_LSHIFT, false));
                                batchBuffer.Add((b.VkCode, false));
                            }
                            activeKeyLabels.Add(b.KeyName);
                            keysChanged = true;
                            break;

                        case ActionKind.ModifiedKeyUp:
                            batchBuffer.Add((b.VkCode, true));
                            if (b.Shift) batchBuffer.Add((Win32Input.VK_LSHIFT, true));
                            if (b.Alt) batchBuffer.Add((Win32Input.VK_LMENU, true));
                            if (b.Ctrl) batchBuffer.Add((Win32Input.VK_LCONTROL, true));
                            activeKeyLabels.Remove(b.KeyName);
                            keysChanged = true;
                            break;
                    }
                }

                if (batchBuffer.Count > 0)
                {
                    Win32Input.SendKeyEvents(batchBuffer);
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
        }
        var w = _worker;
        _worker = null;
        if (w != null && w.IsAlive && Thread.CurrentThread != w)
        {
            w.Join(400);
        }
        try { cts?.Dispose(); } catch { }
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
