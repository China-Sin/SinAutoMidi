using System.Diagnostics;
using System.Runtime.InteropServices;

namespace MidiAutoPlayer.Core;

public enum MidiPreviewMode
{
    Mapped = 0,   // 按当前键位/移调/音域策略映射后的实际游戏效果试听
    Original = 1  // 曲谱原始音高试听（仅受音轨与倍速影响）
}

/// <summary>
/// 零依赖本地 MIDI 试听引擎：直接调用 Windows 内置 winmm.dll (Microsoft GS Wavetable Synth)，
/// 无需切入游戏即可在桌面试听原曲或当前键位映射后的实际演奏效果。
/// </summary>
public sealed class MidiPreviewEngine : IDisposable
{
    internal readonly record struct MidiAction(double TimeMs, bool IsNoteOn, int Channel, int Pitch, int Velocity);

    [DllImport("winmm.dll")]
    private static extern uint midiOutGetNumDevs();

    [DllImport("winmm.dll")]
    private static extern uint midiOutOpen(out IntPtr lphmo, uint uDeviceID, IntPtr dwCallback, IntPtr dwInstance, uint fdwOpen);

    [DllImport("winmm.dll")]
    private static extern uint midiOutShortMsg(IntPtr hmo, uint dwMsg);

    [DllImport("winmm.dll")]
    private static extern uint midiOutReset(IntPtr hmo);

    [DllImport("winmm.dll")]
    private static extern uint midiOutClose(IntPtr hmo);

    private const uint MIDI_MAPPER = 0xFFFFFFFF;

    private readonly object _lock = new();
    private CancellationTokenSource? _cts;
    private Thread? _worker;
    private volatile bool _isPlaying;
    private volatile bool _dirty;
    private MidiSongData? _song;
    private KeyMapPreset? _preset;
    private PlaybackOptions _options = new();
    private MidiPreviewMode _mode = MidiPreviewMode.Mapped;
    private double _currentPositionMs;
    private bool _disposed;

    public bool IsPlaying => _isPlaying;
    public MidiPreviewMode Mode => _mode;
    public double CurrentPositionMs => _currentPositionMs;

    public event Action<bool>? StateChanged;
    public event Action<double, double>? ProgressUpdated;
    public event Action? PreviewCompleted;
    public event Action<string>? StatusMessage;

    public static bool IsAudioDeviceAvailable()
    {
        try { return midiOutGetNumDevs() > 0; }
        catch { return false; }
    }

    public void Start(MidiSongData song, KeyMapPreset preset, PlaybackOptions options, MidiPreviewMode mode, double fromMs = 0)
    {
        Stop();

        lock (_lock)
        {
            _song = song;
            _preset = preset;
            _options = options.Clone();
            _mode = mode;
            _dirty = false;
        }

        if (HasValidLoop(options) && (fromMs < options.LoopStartMs!.Value || fromMs >= options.LoopEndMs!.Value))
        {
            fromMs = options.LoopStartMs!.Value;
        }
        fromMs = Math.Clamp(fromMs, 0, Math.Max(0, song.DurationMs));
        _currentPositionMs = fromMs;

        var cts = new CancellationTokenSource();
        _cts = cts;
        _isPlaying = true;
        StateChanged?.Invoke(true);

        var snapshot = options.Clone();
        _worker = new Thread(() => RunLoop(song, preset, snapshot, mode, fromMs, cts.Token))
        {
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal,
            Name = "MidiPreviewWorker"
        };
        _worker.Start();
    }

    public void UpdateLiveOptions(KeyMapPreset preset, PlaybackOptions options, MidiPreviewMode? mode = null)
    {
        lock (_lock)
        {
            _preset = preset;
            _options = options.Clone();
            if (mode.HasValue) _mode = mode.Value;
            if (_isPlaying) _dirty = true;
        }
    }

    public void Seek(double targetMs)
    {
        if (!_isPlaying) return;
        MidiSongData? song;
        KeyMapPreset? preset;
        PlaybackOptions opts;
        MidiPreviewMode mode;
        lock (_lock)
        {
            song = _song;
            preset = _preset;
            opts = _options.Clone();
            mode = _mode;
        }
        if (song == null || preset == null) return;
        Start(song, preset, opts, mode, targetMs);
    }

    public void Stop()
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

        if (_isPlaying)
        {
            _isPlaying = false;
            StateChanged?.Invoke(false);
        }
    }

    private static bool HasValidLoop(PlaybackOptions options) =>
        options.LoopStartMs.HasValue &&
        options.LoopEndMs.HasValue &&
        options.LoopEndMs.Value > options.LoopStartMs.Value + 200;

    internal static List<MidiAction> BuildPreviewSchedule(
        MidiSongData song,
        KeyMapPreset preset,
        PlaybackOptions options,
        MidiPreviewMode mode,
        double fromMs)
    {
        double? loopEnd = HasValidLoop(options) ? options.LoopEndMs!.Value : null;
        int chordSpread = mode == MidiPreviewMode.Mapped ? Math.Clamp(options.ChordSpreadMs, 0, 25) : 0;

        var notes = new List<(double StartMs, double EndMs, int Pitch, int Vel, int Channel)>(song.Notes.Count);
        foreach (var n in song.Notes)
        {
            if (n.StartMs < fromMs - 1) continue;
            if (loopEnd.HasValue && n.StartMs >= loopEnd.Value) continue;
            if (options.SkipDrums && n.IsDrum) continue;
            if (options.EnabledTrackIndices != null && !options.EnabledTrackIndices.Contains(n.TrackIndex)) continue;

            int pitch;
            int channel;
            if (mode == MidiPreviewMode.Mapped)
            {
                var binding = PitchMapper.MapNote(n.Pitch, preset, options);
                if (binding == null) continue;
                pitch = binding.MidiNote;
                channel = 0; // Unified instrument channel for mapped preview
            }
            else
            {
                pitch = Math.Clamp(n.Pitch, 0, 127);
                channel = n.IsDrum ? 9 : 0;
            }

            double dur = Math.Clamp(n.DurationMs, 80, 2500);
            double end = n.StartMs + dur;
            if (loopEnd.HasValue && end > loopEnd.Value) end = Math.Max(n.StartMs + 40, loopEnd.Value - 2);
            int vel = Math.Clamp(n.Velocity > 0 ? n.Velocity : 96, 36, 120);
            notes.Add((n.StartMs, end, pitch, vel, channel));
        }

        notes.Sort((a, b) =>
        {
            int c = a.StartMs.CompareTo(b.StartMs);
            return c != 0 ? c : a.Pitch.CompareTo(b.Pitch);
        });

        var actions = new List<MidiAction>(notes.Count * 2);
        double chordAnchor = double.NegativeInfinity;
        int chordIdx = 0;

        foreach (var item in notes)
        {
            double start = item.StartMs;
            double end = item.EndMs;
            if (chordSpread > 0)
            {
                if (start - chordAnchor <= 2.0)
                {
                    chordIdx++;
                    double delta = chordIdx * chordSpread;
                    start += delta;
                    end += delta;
                }
                else
                {
                    chordAnchor = start;
                    chordIdx = 0;
                }
            }
            actions.Add(new MidiAction(start, true, item.Channel, item.Pitch, item.Vel));
            actions.Add(new MidiAction(end, false, item.Channel, item.Pitch, 0));
        }

        actions.Sort((a, b) =>
        {
            int c = a.TimeMs.CompareTo(b.TimeMs);
            if (c != 0) return c;
            return a.IsNoteOn.CompareTo(b.IsNoteOn); // NoteOff before NoteOn at same timestamp
        });
        return actions;
    }

    private void RunLoop(
        MidiSongData song,
        KeyMapPreset preset,
        PlaybackOptions options,
        MidiPreviewMode mode,
        double fromMs,
        CancellationToken ct)
    {
        IntPtr hMidiOut = IntPtr.Zero;
        uint openRes = midiOutOpen(out hMidiOut, MIDI_MAPPER, IntPtr.Zero, IntPtr.Zero, 0);
        if (openRes != 0 || hMidiOut == IntPtr.Zero)
        {
            _isPlaying = false;
            StateChanged?.Invoke(false);
            StatusMessage?.Invoke("无法打开系统 MIDI 音源设备（Microsoft GS Wavetable Synth）");
            return;
        }

        Win32Input.timeBeginPeriod(1);
        try
        {
            // Program Change Ch0: 0 = Acoustic Grand Piano (clean & loud for both mapped & original preview)
            SendProgramChange(hMidiOut, 0, 0);
            // Set channel volume (CC7) to 115
            SendControlChange(hMidiOut, 0, 7, 115);

            var actions = BuildPreviewSchedule(song, preset, options, mode, fromMs);
            double speed = Math.Clamp(options.Speed, 0.25, 3.0);
            var sw = Stopwatch.StartNew();
            double lastProgressEmit = -100;
            int idx = 0;

            string modeLabel = mode == MidiPreviewMode.Mapped ? "映射效果试听" : "原曲试听";
            StatusMessage?.Invoke($"🔊 正在{modeLabel}：{song.Title}");

            while (!ct.IsCancellationRequested)
            {
                double songPosMs = fromMs + sw.Elapsed.TotalMilliseconds * speed;
                _currentPositionMs = Math.Min(songPosMs, song.DurationMs);

                if (_dirty)
                {
                    lock (_lock)
                    {
                        if (_preset != null) preset = _preset;
                        options = _options.Clone();
                        mode = _mode;
                        _dirty = false;
                    }
                    midiOutReset(hMidiOut);
                    SendProgramChange(hMidiOut, 0, 0);
                    SendControlChange(hMidiOut, 0, 7, 115);

                    speed = Math.Clamp(options.Speed, 0.25, 3.0);
                    fromMs = _currentPositionMs;
                    if (HasValidLoop(options) && (fromMs < options.LoopStartMs!.Value || fromMs >= options.LoopEndMs!.Value))
                    {
                        fromMs = options.LoopStartMs!.Value;
                        _currentPositionMs = fromMs;
                    }
                    actions = BuildPreviewSchedule(song, preset, options, mode, fromMs);
                    idx = 0;
                    sw.Restart();
                    lastProgressEmit = -100;
                    continue;
                }

                if (HasValidLoop(options) && songPosMs >= options.LoopEndMs!.Value)
                {
                    midiOutReset(hMidiOut);
                    SendProgramChange(hMidiOut, 0, 0);
                    fromMs = options.LoopStartMs!.Value;
                    _currentPositionMs = fromMs;
                    actions = BuildPreviewSchedule(song, preset, options, mode, fromMs);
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

                double nextWallMs = (actions[idx].TimeMs - fromMs) / speed;
                double waitMs = nextWallMs - sw.Elapsed.TotalMilliseconds;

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
                    Thread.SpinWait(40);
                    continue;
                }

                while (idx < actions.Count && actions[idx].TimeMs <= songPosMs + 1.0)
                {
                    var act = actions[idx++];
                    if (act.IsNoteOn)
                        SendNoteOn(hMidiOut, act.Channel, act.Pitch, act.Velocity);
                    else
                        SendNoteOff(hMidiOut, act.Channel, act.Pitch);
                }
            }

            if (!ct.IsCancellationRequested)
            {
                _currentPositionMs = 0;
                _isPlaying = false;
                ProgressUpdated?.Invoke(0, song.DurationMs);
                StateChanged?.Invoke(false);
                PreviewCompleted?.Invoke();
            }
        }
        catch (Exception ex)
        {
            _isPlaying = false;
            StateChanged?.Invoke(false);
            StatusMessage?.Invoke($"本地试听出错：{ex.Message}");
        }
        finally
        {
            try
            {
                midiOutReset(hMidiOut);
                midiOutClose(hMidiOut);
            }
            catch { }
            Win32Input.timeEndPeriod(1);
        }
    }

    private static void SendNoteOn(IntPtr hMidiOut, int channel, int pitch, int velocity)
    {
        uint msg = (uint)((0x90 | (channel & 0x0F)) | ((pitch & 0x7F) << 8) | ((velocity & 0x7F) << 16));
        midiOutShortMsg(hMidiOut, msg);
    }

    private static void SendNoteOff(IntPtr hMidiOut, int channel, int pitch)
    {
        uint msg = (uint)((0x80 | (channel & 0x0F)) | ((pitch & 0x7F) << 8));
        midiOutShortMsg(hMidiOut, msg);
    }

    private static void SendProgramChange(IntPtr hMidiOut, int channel, int program)
    {
        uint msg = (uint)((0xC0 | (channel & 0x0F)) | ((program & 0x7F) << 8));
        midiOutShortMsg(hMidiOut, msg);
    }

    private static void SendControlChange(IntPtr hMidiOut, int channel, int controller, int value)
    {
        uint msg = (uint)((0xB0 | (channel & 0x0F)) | ((controller & 0x7F) << 8) | ((value & 0x7F) << 16));
        midiOutShortMsg(hMidiOut, msg);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}
