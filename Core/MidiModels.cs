namespace MidiAutoPlayer.Core;

public sealed class MidiNoteEvent
{
    public int TrackIndex { get; set; }
    public int Channel { get; init; }
    public int Pitch { get; init; }          // 0..127 (Middle C4 = 60)
    public int Velocity { get; init; }       // 1..127
    public long StartTick { get; init; }
    public long EndTick { get; init; }
    public double StartMs { get; set; }
    public double EndMs { get; set; }
    public double DurationMs => Math.Max(0, EndMs - StartMs);
    public bool IsDrum => Channel == 9;      // MIDI Channel 10 (0-based 9)
}

public sealed class MidiTrackInfo
{
    public int Index { get; set; }
    public string Name { get; set; } = string.Empty;
    public int NoteCount { get; set; }
    public bool IsDrumOnly { get; set; }
    public int PrimaryChannel { get; set; }
    public int MinPitch { get; set; }
    public int MaxPitch { get; set; }
    public double AvgPitch { get; set; }
    public bool IsEnabled { get; set; } = true;

    public string DisplayName
    {
        get
        {
            var baseName = string.IsNullOrWhiteSpace(Name) ? $"音轨 {Index + 1}" : Name.Trim();
            var drumTag = IsDrumOnly ? " [打击乐]" : "";
            var rangeTag = (!IsDrumOnly && NoteCount > 0 && MaxPitch >= MinPitch)
                ? $" · {PitchToName(MinPitch)}~{PitchToName(MaxPitch)}"
                : "";
            return $"{baseName}{drumTag} ({NoteCount} 音符{rangeTag})";
        }
    }

    public static string PitchToName(int pitch)
    {
        string[] names = ["C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B"];
        int p = Math.Clamp(pitch, 0, 127);
        int oct = (p / 12) - 1;
        return $"{names[p % 12]}{oct}";
    }
}

public readonly record struct TempoPoint(long Tick, int MicrosecondsPerQuarter, double CumulativeMs);

public sealed class MidiSongData
{
    public string FilePath { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public int Format { get; init; }
    public int TicksPerQuarterNote { get; init; } = 480;
    public double DurationMs { get; init; }
    public double InitialBpm { get; init; } = 120.0;
    public List<MidiTrackInfo> Tracks { get; init; } = new();
    public List<MidiNoteEvent> Notes { get; init; } = new();
    public List<TempoPoint> TempoMap { get; init; } = new();
}

public enum OutOfRangePolicy
{
    FoldOctave = 0,   // 超出音域按八度折返
    Clamp = 1,        // 吸附到最高/最低音
    Ignore = 2        // 忽略超音域音符
}

public enum SemitonePolicy
{
    NearestNatural = 0, // 21键遇到半音时吸附到最近自然音
    Ignore = 1          // 忽略无法映射的半音
}

public enum NotePressMode
{
    Tap = 0,          // 短按弹拨（适合古筝、风物之诗琴、琵琶等）
    FollowMidi = 1    // 跟随 MIDI 时长按住（适合笛子、二胡等延音乐器）
}

public enum RepeatPlayMode
{
    SingleOnce = 0,   // 单曲播放
    SingleLoop = 1,   // 单曲循环
    ListLoop = 2,     // 列表循环
    Shuffle = 3       // 随机播放
}

public enum PlaybackState
{
    Stopped,
    CountingDown,
    Playing,
    Paused
}

public sealed class PlaybackOptions
{
    public double Speed { get; set; } = 1.0;                      // 0.5 .. 2.0
    public int TransposeSemitones { get; set; } = 0;              // -12 .. +12
    public int OctaveShift { get; set; } = 0;                     // -2 .. +2
    public int CountdownSeconds { get; set; } = 3;                // 0 .. 10
    public OutOfRangePolicy OutOfRange { get; set; } = OutOfRangePolicy.FoldOctave;
    public SemitonePolicy Semitone { get; set; } = SemitonePolicy.NearestNatural;
    public NotePressMode PressMode { get; set; } = NotePressMode.Tap;
    public int TapDurationMs { get; set; } = 35;                  // 短按时长
    public int MaxHoldDurationMs { get; set; } = 1800;            // 延音上限，避免粘键
    public int ChordSpreadMs { get; set; } = 0;                   // 和弦微错峰 (0..25ms，防吞键/琶音感)
    public int HumanizeMs { get; set; } = 0;                      // 拟人化时值微扰 (0..15ms)
    public int SameKeyGapMs { get; set; } = 12;                   // 同键重按保护间隔 (4..50ms)
    public double? LoopStartMs { get; set; }                      // A-B 循环起点 (ms)
    public double? LoopEndMs { get; set; }                        // A-B 循环终点 (ms)
    public bool SkipDrums { get; set; } = true;
    public bool OnlyWhenGameFocused { get; set; } = false;
    public bool IgnoreSelfWindow { get; set; } = true;
    public HashSet<int>? EnabledTrackIndices { get; set; }

    public PlaybackOptions Clone() => new()
    {
        Speed = Speed,
        TransposeSemitones = TransposeSemitones,
        OctaveShift = OctaveShift,
        CountdownSeconds = CountdownSeconds,
        OutOfRange = OutOfRange,
        Semitone = Semitone,
        PressMode = PressMode,
        TapDurationMs = TapDurationMs,
        MaxHoldDurationMs = MaxHoldDurationMs,
        ChordSpreadMs = ChordSpreadMs,
        HumanizeMs = HumanizeMs,
        SameKeyGapMs = SameKeyGapMs,
        LoopStartMs = LoopStartMs,
        LoopEndMs = LoopEndMs,
        SkipDrums = SkipDrums,
        OnlyWhenGameFocused = OnlyWhenGameFocused,
        IgnoreSelfWindow = IgnoreSelfWindow,
        EnabledTrackIndices = EnabledTrackIndices != null ? new HashSet<int>(EnabledTrackIndices) : null
    };
}
