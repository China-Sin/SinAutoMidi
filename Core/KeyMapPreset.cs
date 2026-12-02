using System.Text.Json.Serialization;

namespace MidiAutoPlayer.Core;

public sealed class KeyBinding
{
    public int MidiNote { get; set; }
    public string KeyName { get; set; } = string.Empty;  // e.g. "Q", "Shift+Q", "Ctrl+W", "1"
    public ushort VkCode { get; set; }
    public bool Shift { get; set; }
    public bool Ctrl { get; set; }
    public bool Alt { get; set; }

    [JsonIgnore]
    public string NoteLabel => MidiNoteToName(MidiNote);

    public static string MidiNoteToName(int midiNote)
    {
        string[] names = ["C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B"];
        int oct = (midiNote / 12) - 1;
        int semi = ((midiNote % 12) + 12) % 12;
        return $"{names[semi]}{oct}";
    }

    public static bool TryParseKeySpec(string spec, out ushort vk, out bool shift, out bool ctrl, out bool alt, out string normalized)
    {
        vk = 0;
        shift = false;
        ctrl = false;
        alt = false;
        normalized = string.Empty;

        if (string.IsNullOrWhiteSpace(spec)) return false;

        var parts = spec.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return false;

        for (int i = 0; i < parts.Length - 1; i++)
        {
            string mod = parts[i].ToUpperInvariant();
            if (mod is "SHIFT" or "LSHIFT") shift = true;
            else if (mod is "CTRL" or "CONTROL" or "LCTRL") ctrl = true;
            else if (mod is "ALT" or "LALT") alt = true;
            else return false;
        }

        string keyPart = parts[^1].ToUpperInvariant();
        vk = KeyNameToVk(keyPart);
        if (vk == 0) return false;

        var prefix = new List<string>();
        if (ctrl) prefix.Add("Ctrl");
        if (alt) prefix.Add("Alt");
        if (shift) prefix.Add("Shift");
        prefix.Add(VkToDisplayName(vk));
        normalized = string.Join("+", prefix);
        return true;
    }

    public static ushort KeyNameToVk(string key)
    {
        key = key.Trim().ToUpperInvariant();
        if (key.Length == 1)
        {
            char c = key[0];
            if (c >= 'A' && c <= 'Z') return c;
            if (c >= '0' && c <= '9') return c;
            return c switch
            {
                ';' => 0xBA,
                '=' => 0xBB,
                ',' => 0xBC,
                '-' => 0xBD,
                '.' => 0xBE,
                '/' => 0xBF,
                '`' => 0xC0,
                '[' => 0xDB,
                '\\' => 0xDC,
                ']' => 0xDD,
                '\'' => 0xDE,
                _ => 0
            };
        }

        return key switch
        {
            "SPACE" => 0x20,
            "F1" => 0x70, "F2" => 0x71, "F3" => 0x72, "F4" => 0x73,
            "F5" => 0x74, "F6" => 0x75, "F7" => 0x76, "F8" => 0x77,
            "F9" => 0x78, "F10" => 0x79, "F11" => 0x7A, "F12" => 0x7B,
            "LEFT" => 0x25, "UP" => 0x26, "RIGHT" => 0x27, "DOWN" => 0x28,
            "OEM1" or "SEMICOLON" => 0xBA,
            "OEMPLUS" or "PLUS" => 0xBB,
            "OEMCOMMA" or "COMMA" => 0xBC,
            "OEMMINUS" or "MINUS" => 0xBD,
            "OEMPERIOD" or "PERIOD" => 0xBE,
            "OEM2" or "SLASH" => 0xBF,
            "OEM3" or "GRAVE" => 0xC0,
            "OEM4" or "LBRACKET" => 0xDB,
            "OEM5" or "BACKSLASH" => 0xDC,
            "OEM6" or "RBRACKET" => 0xDD,
            "OEM7" or "QUOTE" => 0xDE,
            _ => 0
        };
    }

    public static string VkToDisplayName(ushort vk)
    {
        if (vk >= 'A' && vk <= 'Z') return ((char)vk).ToString();
        if (vk >= '0' && vk <= '9') return ((char)vk).ToString();
        return vk switch
        {
            0x20 => "Space",
            >= 0x70 and <= 0x7B => $"F{vk - 0x6F}",
            0x25 => "Left", 0x26 => "Up", 0x27 => "Right", 0x28 => "Down",
            0xBA => ";", 0xBB => "=", 0xBC => ",", 0xBD => "-", 0xBE => ".", 0xBF => "/",
            0xC0 => "`", 0xDB => "[", 0xDC => "\\", 0xDD => "]", 0xDE => "'",
            _ => $"0x{vk:X2}"
        };
    }
}

public sealed class KeyMapPreset
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string[] TargetProcessNames { get; set; } = [];
    public bool IsBuiltIn { get; set; }
    public List<KeyBinding> Bindings { get; set; } = new();

    public override string ToString() => Name;

    private Dictionary<int, KeyBinding>? _lookup;

    [JsonIgnore]
    public int MinNote => Bindings.Count > 0 ? Bindings.Min(b => b.MidiNote) : 48;

    [JsonIgnore]
    public int MaxNote => Bindings.Count > 0 ? Bindings.Max(b => b.MidiNote) : 83;

    public void RebuildIndex()
    {
        _lookup = new Dictionary<int, KeyBinding>();
        foreach (var b in Bindings)
        {
            if (b.VkCode == 0 && KeyBinding.TryParseKeySpec(b.KeyName, out var vk, out var s, out var c, out var a, out var norm))
            {
                b.VkCode = vk;
                b.Shift = s;
                b.Ctrl = c;
                b.Alt = a;
                b.KeyName = norm;
            }
            if (b.VkCode != 0)
                _lookup[b.MidiNote] = b;
        }
    }

    public bool TryGetBinding(int midiNote, out KeyBinding binding)
    {
        if (_lookup == null) RebuildIndex();
        return _lookup!.TryGetValue(midiNote, out binding!);
    }

    public IReadOnlyCollection<int> AvailableNotes
    {
        get
        {
            if (_lookup == null) RebuildIndex();
            return _lookup!.Keys;
        }
    }

    public KeyMapPreset Clone(string newId, string newName)
    {
        var copy = new KeyMapPreset
        {
            Id = newId,
            Name = newName,
            Description = Description,
            TargetProcessNames = TargetProcessNames.ToArray(),
            IsBuiltIn = false,
            Bindings = Bindings.Select(b => new KeyBinding
            {
                MidiNote = b.MidiNote,
                KeyName = b.KeyName,
                VkCode = b.VkCode,
                Shift = b.Shift,
                Ctrl = b.Ctrl,
                Alt = b.Alt
            }).ToList()
        };
        copy.RebuildIndex();
        return copy;
    }

    public static List<KeyMapPreset> CreateBuiltInPresets()
    {
        var list = new List<KeyMapPreset>
        {
            Build21KeyPreset(
                "genshin_21",
                "原神 PC 版 (21键标准)",
                "风物之诗琴 / 老旧的诗琴 / 镜花之琴标准三行自然音阶 (Q-U / A-J / Z-M)",
                ["YuanShen", "GenshinImpact"]),

            Build14KeyTwoRowPreset(
                "genshin_woyanisha_14",
                "原神 · 沃雅妮莎 (14键两行)",
                "原神沃雅妮莎 14 键两行自然音阶 (高音 Q-U / 低音 A-J)",
                ["YuanShen", "GenshinImpact"]),

            Build21KeyPreset(
                "naraka_21",
                "永劫无间 · 古筝 (21键)",
                "永劫无间古筝标准 21 键三行自然音阶 (高音 Q-U / 中音 A-J / 低音 Z-M)",
                ["NarakaBladepoint"]),

            BuildNarakaGuzhengMaster36Preset(
                "naraka_guzheng_master_36",
                "永劫无间 · 古筝大师 (36键)",
                "永劫无间古筝大师 36 键全半音独立按键（无需 Shift/Ctrl：Z-M , . / + S D G H J L ; + Q-P [ + 2 3 4 6 7 9 0 -）",
                ["NarakaBladepoint"]),

            Build36KeyIndependentPreset(
                "universal_36_keys",
                "通用 36键独立按键 (可自定义)",
                "无组合键的 36 键独立键位，可在“编辑键位”中按你的游戏键位自由修改",
                ["YuanShen", "GenshinImpact", "NarakaBladepoint"])
        };

        foreach (var p in list) p.RebuildIndex();
        return list;
    }

    private static readonly int[] NaturalOffsets = [0, 2, 4, 5, 7, 9, 11];
    private static readonly (int Semi, int BaseIdx)[] SharpPairs = [(1, 0), (3, 1), (6, 3), (8, 4), (10, 5)];
    private static readonly (int Semi, int BaseIdx)[] FlatPairs = [(1, 1), (3, 2), (6, 4), (8, 5), (10, 6)];
    private static readonly string[][] Rows21 =
    [
        ["Z", "X", "C", "V", "B", "N", "M"], // C3..B3 (48..59)
        ["A", "S", "D", "F", "G", "H", "J"], // C4..B4 (60..71)
        ["Q", "W", "E", "R", "T", "Y", "U"], // C5..B5 (72..83)
    ];

    private static KeyMapPreset Build21KeyPreset(string id, string name, string desc, string[] procs)
    {
        var bindings = new List<KeyBinding>();
        for (int oct = 0; oct < 3; oct++)
        {
            int baseMidi = 48 + oct * 12;
            for (int i = 0; i < 7; i++)
            {
                bindings.Add(MakeBinding(baseMidi + NaturalOffsets[i], Rows21[oct][i]));
            }
        }
        return new KeyMapPreset { Id = id, Name = name, Description = desc, TargetProcessNames = procs, IsBuiltIn = true, Bindings = bindings };
    }

    private static KeyMapPreset Build14KeyTwoRowPreset(string id, string name, string desc, string[] procs)
    {
        var bindings = new List<KeyBinding>();
        for (int oct = 1; oct <= 2; oct++)
        {
            int baseMidi = 48 + oct * 12;
            for (int i = 0; i < 7; i++)
            {
                bindings.Add(MakeBinding(baseMidi + NaturalOffsets[i], Rows21[oct][i]));
            }
        }
        return new KeyMapPreset { Id = id, Name = name, Description = desc, TargetProcessNames = procs, IsBuiltIn = true, Bindings = bindings };
    }

    private static KeyMapPreset Build36KeyShiftPreset(string id, string name, string desc, string[] procs)
    {
        var preset = Build21KeyPreset(id, name, desc, procs);
        for (int oct = 0; oct < 3; oct++)
        {
            int baseMidi = 48 + oct * 12;
            foreach (var (semi, baseIdx) in SharpPairs)
            {
                preset.Bindings.Add(MakeBinding(baseMidi + semi, $"Shift+{Rows21[oct][baseIdx]}"));
            }
        }
        preset.Bindings.Sort((a, b) => a.MidiNote.CompareTo(b.MidiNote));
        return preset;
    }

    private static KeyMapPreset Build36KeyCtrlFlatPreset(string id, string name, string desc, string[] procs)
    {
        var preset = Build21KeyPreset(id, name, desc, procs);
        for (int oct = 0; oct < 3; oct++)
        {
            int baseMidi = 48 + oct * 12;
            foreach (var (semi, baseIdx) in FlatPairs)
            {
                preset.Bindings.Add(MakeBinding(baseMidi + semi, $"Ctrl+{Rows21[oct][baseIdx]}"));
            }
        }
        preset.Bindings.Sort((a, b) => a.MidiNote.CompareTo(b.MidiNote));
        return preset;
    }

    private static KeyMapPreset BuildNarakaGuzhengMaster36Preset(string id, string name, string desc, string[] procs)
    {
        // 永劫无间 · 古筝大师 36 键全半音官方布局 (C3=48 .. B5=83，无任何组合键)
        // 低音 1..7 + 中音 1..3 (C3..E4): 白键 Z X C V B N M , . /  | 黑键 S D G H J L ;
        // 中音 4..7 + 高音 1..7 (F4..B5): 白键 Q W E R T Y U I O P [ | 黑键 2 3 4 6 7 9 0 -
        string[] keys36 =
        [
            "Z", "S", "X", "D", "C", "V", "G", "B", "H", "N", "J", "M", // C3..B3 (48..59)
            ",", "L", ".", ";", "/", "Q", "2", "W", "3", "E", "4", "R", // C4..B4 (60..71)
            "T", "6", "Y", "7", "U", "I", "9", "O", "0", "P", "-", "["  // C5..B5 (72..83)
        ];
        var bindings = new List<KeyBinding>(36);
        for (int i = 0; i < 36; i++)
        {
            bindings.Add(MakeBinding(48 + i, keys36[i]));
        }
        return new KeyMapPreset { Id = id, Name = name, Description = desc, TargetProcessNames = procs, IsBuiltIn = true, Bindings = bindings };
    }

    private static KeyMapPreset Build36KeyIndependentPreset(string id, string name, string desc, string[] procs)
    {
        // 36 distinct physical keys (C3..B5)
        string[] keys36 =
        [
            "Z","1","X","2","C","V","3","B","4","N","5","M",
            "A","6","S","7","D","F","8","G","9","H","0","J",
            "Q","-","W","=","E","R","[","T","]","Y",";","U"
        ];
        var bindings = new List<KeyBinding>();
        for (int i = 0; i < 36; i++)
        {
            bindings.Add(MakeBinding(48 + i, keys36[i]));
        }
        return new KeyMapPreset { Id = id, Name = name, Description = desc, TargetProcessNames = procs, IsBuiltIn = true, Bindings = bindings };
    }

    private static KeyBinding MakeBinding(int midiNote, string spec)
    {
        KeyBinding.TryParseKeySpec(spec, out var vk, out var s, out var c, out var a, out var norm);
        return new KeyBinding
        {
            MidiNote = midiNote,
            KeyName = norm,
            VkCode = vk,
            Shift = s,
            Ctrl = c,
            Alt = a
        };
    }
}

public readonly record struct PitchHitRateResult(
    double ExactHitPercent,
    double InRangeHitPercent,
    int ExactHits,
    int InRangeHits,
    int FoldedHits,
    int TotalNotes);

public readonly record struct SmartTransposeResult(
    int TransposeSemitones,
    int OctaveShift,
    double ExactHitPercent,
    int MappedNotes,
    int TotalNotes);

public static class PitchMapper
{
    public static KeyBinding? MapNote(int midiNote, KeyMapPreset preset, PlaybackOptions options)
    {
        int n = midiNote + options.TransposeSemitones + options.OctaveShift * 12;
        int min = preset.MinNote;
        int max = preset.MaxNote;

        if (n < min || n > max)
        {
            switch (options.OutOfRange)
            {
                case OutOfRangePolicy.Ignore:
                    return null;
                case OutOfRangePolicy.Clamp:
                    n = Math.Clamp(n, min, max);
                    break;
                case OutOfRangePolicy.FoldOctave:
                    while (n < min) n += 12;
                    while (n > max) n -= 12;
                    if (n < min || n > max) n = Math.Clamp(n, min, max);
                    break;
            }
        }

        if (preset.TryGetBinding(n, out var exact))
            return exact;

        if (options.Semitone == SemitonePolicy.Ignore)
            return null;

        // Nearest available key (prefer downward -1 semitone on ties for cleaner musical phrasing)
        KeyBinding? best = null;
        int bestDist = int.MaxValue;
        foreach (var cand in preset.Bindings)
        {
            int d = Math.Abs(cand.MidiNote - n);
            if (d < bestDist || (d == bestDist && cand.MidiNote < n))
            {
                bestDist = d;
                best = cand;
            }
        }
        return best;
    }

    /// <summary>
    /// 统一计算曲谱在当前键位与演奏参数下的精确命中率（主界面、设置弹窗与智能移调共用同一口径）。
    /// 当超音域策略为「八度折返」时，折返后精确落到自然/目标键位的音符也计入精确命中；
    /// 当超音域策略为「忽略」或「吸附边界」时，仅统计原音域内直接精确命中的音符。
    /// </summary>
    public static PitchHitRateResult EvaluateHitRate(
        MidiSongData song,
        KeyMapPreset preset,
        PlaybackOptions options,
        int? overrideTranspose = null,
        int? overrideOctave = null)
    {
        int trans = overrideTranspose ?? options.TransposeSemitones;
        int oct = overrideOctave ?? options.OctaveShift;
        int shift = trans + oct * 12;
        int min = preset.MinNote;
        int max = preset.MaxNote;
        bool countFolded = options.OutOfRange == OutOfRangePolicy.FoldOctave;

        int total = 0;
        int inRangeHits = 0;
        int foldedHits = 0;

        foreach (var note in song.Notes)
        {
            if (options.SkipDrums && note.IsDrum) continue;
            if (options.EnabledTrackIndices != null && !options.EnabledTrackIndices.Contains(note.TrackIndex)) continue;

            total++;
            int shifted = note.Pitch + shift;

            if (shifted >= min && shifted <= max)
            {
                if (preset.TryGetBinding(shifted, out _))
                    inRangeHits++;
            }
            else if (countFolded)
            {
                int folded = shifted;
                while (folded < min) folded += 12;
                while (folded > max) folded -= 12;
                if (folded >= min && folded <= max && preset.TryGetBinding(folded, out _))
                    foldedHits++;
            }
        }

        if (total == 0)
            return new PitchHitRateResult(100.0, 100.0, 0, 0, 0, 0);

        int exactHits = inRangeHits + foldedHits;
        double exactPct = Math.Round(100.0 * exactHits / total, 1);
        double inRangePct = Math.Round(100.0 * inRangeHits / total, 1);
        return new PitchHitRateResult(exactPct, inRangePct, exactHits, inRangeHits, foldedHits, total);
    }

    public static SmartTransposeResult FindBestTranspose(MidiSongData song, KeyMapPreset preset, PlaybackOptions options)
    {
        var eligible = song.Notes.Where(n =>
            (!options.SkipDrums || !n.IsDrum) &&
            (options.EnabledTrackIndices == null || options.EnabledTrackIndices.Contains(n.TrackIndex))).ToList();

        if (eligible.Count == 0)
            return new SmartTransposeResult(0, 0, 100.0, 0, 0);

        int min = preset.MinNote;
        int max = preset.MaxNote;
        double targetCenter = (min + max) / 2.0;
        bool countFolded = options.OutOfRange == OutOfRangePolicy.FoldOctave;

        double bestScore = double.NegativeInfinity;
        int bestTrans = 0;
        int bestOct = 0;
        int bestExact = 0;

        for (int oct = -2; oct <= 2; oct++)
        {
            for (int trans = -6; trans <= 6; trans++)
            {
                int shift = trans + oct * 12;
                int exactInRange = 0;
                int exactFolded = 0;
                double distSum = 0;

                foreach (var note in eligible)
                {
                    int shifted = note.Pitch + shift;
                    distSum += Math.Abs(shifted - targetCenter);

                    if (shifted >= min && shifted <= max)
                    {
                        if (preset.TryGetBinding(shifted, out _))
                            exactInRange++;
                    }
                    else if (countFolded)
                    {
                        int folded = shifted;
                        while (folded < min) folded += 12;
                        while (folded > max) folded -= 12;
                        if (folded >= min && folded <= max && preset.TryGetBinding(folded, out _))
                            exactFolded++;
                    }
                }

                // Strongly prefer exact in-range hits, then folded exact hits (when FoldOctave is active), then smaller transposition
                double score = exactInRange * 3.0 + exactFolded * 1.4 - (distSum / eligible.Count) * 0.05 - Math.Abs(trans) * 0.02 - Math.Abs(oct) * 0.01;
                if (score > bestScore)
                {
                    bestScore = score;
                    bestTrans = trans;
                    bestOct = oct;
                    bestExact = exactInRange + exactFolded;
                }
            }
        }

        double pct = Math.Round(100.0 * bestExact / eligible.Count, 1);
        return new SmartTransposeResult(bestTrans, bestOct, pct, bestExact, eligible.Count);
    }
}
