using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MidiAutoPlayer.Core;

/// <summary>
/// 原生解析社区流行 JSON 琴谱格式（.skysheet / .genshinsheet / .json）：
/// 1. Sky Studio / Genshin Music Nightly 经典格式（songNotes: [{ time, key: "1Key0" }]）
/// 2. Genshin / Sky Music Nightly v2+ Composed 格式（columns: [[tempoChanger, [[noteIdx, layerMask]]]]）
/// 3. Genshin / Sky Music Nightly v2+ Recorded 格式（notes: [[noteIdx, timeMs, layerMask]]）
/// 4. ToneJS MidiJSON 格式（tracks: [{ notes: [{ midi, time, duration }] }]）
/// </summary>
public static partial class CommunitySheetParser
{
    private static readonly int[] MajorScaleOffsets = [0, 2, 4, 5, 7, 9, 11];

    private static readonly Dictionary<string, int> PitchNameToSemitone = new(StringComparer.OrdinalIgnoreCase)
    {
        ["C"] = 0, ["C#"] = 1, ["Db"] = 1, ["D"] = 2, ["D#"] = 3, ["Eb"] = 3,
        ["E"] = 4, ["F"] = 5, ["F#"] = 6, ["Gb"] = 6, ["G"] = 7, ["G#"] = 8,
        ["Ab"] = 8, ["A"] = 9, ["A#"] = 10, ["Bb"] = 10, ["B"] = 11
    };

    private static readonly double[] ComposedTempoMultipliers = [1.0, 0.5, 0.25, 0.125];

    [GeneratedRegex(@"^(?:(?<layer>\d+))?[Kk]ey(?<idx>\d+)$")]
    private static partial Regex KeyTokenRegex();

    public static bool IsCommunitySheetExtension(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return false;
        string ext = Path.GetExtension(filePath);
        return ext.Equals(".skysheet", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".genshinsheet", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".json", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsSupportedScoreFile(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return false;
        string ext = Path.GetExtension(filePath);
        return ext.Equals(".mid", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".midi", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".skysheet", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".genshinsheet", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".json", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 快速判定 .json 文件是否为社区琴谱（避免扫描到 config.json、缓存文件或其他普通 JSON）。
    /// </summary>
    public static bool IsLikelySheetFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return false;
        string ext = Path.GetExtension(filePath);
        if (ext.Equals(".skysheet", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".genshinsheet", StringComparison.OrdinalIgnoreCase))
            return true;

        if (!ext.Equals(".json", StringComparison.OrdinalIgnoreCase))
            return false;

        try
        {
            var fi = new FileInfo(filePath);
            if (fi.Length < 20 || fi.Length > 25 * 1024 * 1024) return false;

            // Read up to 32 KB to reliably detect sheet schema markers even with large metadata headers
            using var fs = File.OpenRead(filePath);
            int toRead = (int)Math.Min(32768, fi.Length);
            byte[] buf = new byte[toRead];
            int read = fs.Read(buf, 0, toRead);
            string head = System.Text.Encoding.UTF8.GetString(buf, 0, read);
            return head.Contains("\"songNotes\"", StringComparison.OrdinalIgnoreCase)
                || (head.Contains("\"columns\"", StringComparison.OrdinalIgnoreCase) && head.Contains("\"bpm\"", StringComparison.OrdinalIgnoreCase))
                || (head.Contains("\"notes\"", StringComparison.OrdinalIgnoreCase) && head.Contains("\"pitch\"", StringComparison.OrdinalIgnoreCase))
                || (head.Contains("\"pitchLevel\"", StringComparison.OrdinalIgnoreCase) && head.Contains("\"bpm\"", StringComparison.OrdinalIgnoreCase))
                || (head.Contains("\"tracks\"", StringComparison.OrdinalIgnoreCase) && head.Contains("\"midi\"", StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return false;
        }
    }

    public static MidiSongData ParseFile(string filePath)
    {
        if (!File.Exists(filePath))
            throw new FileNotFoundException("找不到琴谱文件", filePath);

        string json = File.ReadAllText(filePath);
        return ParseJson(json, filePath);
    }

    public static MidiSongData ParseJson(string json, string filePath = "")
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new InvalidDataException("琴谱文件内容为空。");

        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip
        });

        var root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.Array)
        {
            if (root.GetArrayLength() == 0)
                throw new InvalidDataException("琴谱 JSON 数组为空。");
            root = root[0];
        }

        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("不是有效的社区琴谱 JSON 对象。");

        if (TryGetBool(root, "isEncrypted") == true)
            throw new InvalidDataException("该琴谱文件已加密（isEncrypted=true），暂不支持直接解析。");

        // Format 1: Sky Studio / Genshin Music Nightly legacy songNotes
        if (root.TryGetProperty("songNotes", out var songNotesEl) && songNotesEl.ValueKind == JsonValueKind.Array)
        {
            return ParseSongNotesFormat(root, songNotesEl, filePath);
        }

        // Format 2: Genshin / Sky Music Nightly v2+ Composed (columns)
        if (root.TryGetProperty("columns", out var columnsEl) && columnsEl.ValueKind == JsonValueKind.Array)
        {
            return ParseComposedColumnsFormat(root, columnsEl, filePath);
        }

        // Format 3: Genshin / Sky Music Nightly v2+ Recorded (notes: [[idx, timeMs, layer]])
        if (root.TryGetProperty("notes", out var recNotesEl) && recNotesEl.ValueKind == JsonValueKind.Array)
        {
            return ParseRecordedNotesFormat(root, recNotesEl, filePath);
        }

        // Format 4: ToneJS MidiJSON (tracks)
        if (root.TryGetProperty("tracks", out _))
        {
            byte[] midiBytes = MidiWriter.FromToneJsJson(json);
            return MidiParser.ParseBytes(midiBytes, filePath);
        }

        throw new InvalidDataException("无法识别的 JSON 琴谱格式（未找到 songNotes / columns / notes / tracks 字段）。");
    }

    private static MidiSongData ParseSongNotesFormat(JsonElement root, JsonElement songNotesEl, string filePath)
    {
        string title = GetTitle(root, filePath);
        double bpm = GetBpm(root, 120.0);
        int pitchShift = GetPitchShift(root);
        bool isSky15Hint = DetectIsSky15(root, filePath);

        var rawEntries = new List<(double TimeMs, int Layer, int KeyIndex)>(songNotesEl.GetArrayLength());
        int maxKeyIndex = -1;

        foreach (var item in songNotesEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            if (!TryGetDouble(item, "time", out double timeMs)) continue;
            if (timeMs < 0) timeMs = 0;

            int layer = 1;
            int keyIdx = -1;

            if (item.TryGetProperty("key", out var keyEl))
            {
                if (keyEl.ValueKind == JsonValueKind.String)
                {
                    if (!TryParseKeyToken(keyEl.GetString(), out layer, out keyIdx))
                        continue;
                }
                else if (keyEl.ValueKind == JsonValueKind.Number && keyEl.TryGetInt32(out int numIdx))
                {
                    keyIdx = numIdx;
                }
            }

            if (keyIdx < 0 || keyIdx > 35) continue;
            if (keyIdx > maxKeyIndex) maxKeyIndex = keyIdx;
            rawEntries.Add((timeMs, layer, keyIdx));
        }

        if (rawEntries.Count == 0)
            throw new InvalidDataException("琴谱的 songNotes 中未包含有效音符。");

        // If any key index >= 15 appears, it is definitely a 21-key Genshin layout; otherwise respect hint.
        bool isSky15 = maxKeyIndex < 15 && isSky15Hint;
        int baseOctaveMidi = isSky15 ? 60 : 48; // Sky 15-key starts at C4 (60); Genshin 21-key starts at C3 (48)

        var instrumentNames = ExtractInstrumentNames(root);
        return BuildMidiSongData(title, filePath, bpm, pitchShift, baseOctaveMidi, rawEntries, instrumentNames);
    }

    private static MidiSongData ParseComposedColumnsFormat(JsonElement root, JsonElement columnsEl, string filePath)
    {
        string title = GetTitle(root, filePath);
        double bpm = GetBpm(root, 220.0);
        int pitchShift = GetPitchShift(root);
        bool isSky15Hint = DetectIsSky15(root, filePath);

        double baseStepMs = 60_000.0 / Math.Clamp(bpm, 20.0, 1200.0);
        double curTimeMs = 0.0;
        var rawEntries = new List<(double TimeMs, int Layer, int KeyIndex)>();
        int maxKeyIndex = -1;

        foreach (var col in columnsEl.EnumerateArray())
        {
            if (col.ValueKind != JsonValueKind.Array || col.GetArrayLength() < 2)
                continue;

            int tempoIdx = col[0].ValueKind == JsonValueKind.Number && col[0].TryGetInt32(out int ti) ? ti : 0;
            double mult = tempoIdx >= 0 && tempoIdx < ComposedTempoMultipliers.Length
                ? ComposedTempoMultipliers[tempoIdx]
                : 1.0;

            var notesArr = col[1];
            if (notesArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var noteEl in notesArr.EnumerateArray())
                {
                    if (noteEl.ValueKind != JsonValueKind.Array || noteEl.GetArrayLength() < 1)
                        continue;

                    if (!noteEl[0].TryGetInt32(out int keyIdx) || keyIdx < 0 || keyIdx > 35)
                        continue;

                    if (keyIdx > maxKeyIndex) maxKeyIndex = keyIdx;

                    var layers = noteEl.GetArrayLength() >= 2
                        ? ParseLayerMask(noteEl[1])
                        : [1];

                    foreach (int layer in layers)
                    {
                        rawEntries.Add((curTimeMs, layer, keyIdx));
                    }
                }
            }

            curTimeMs += baseStepMs * mult;
        }

        if (rawEntries.Count == 0)
            throw new InvalidDataException("琴谱的 columns 中未包含有效音符。");

        bool isSky15 = maxKeyIndex < 15 && isSky15Hint;
        int baseOctaveMidi = isSky15 ? 60 : 48;
        var instrumentNames = ExtractInstrumentNames(root);

        return BuildMidiSongData(title, filePath, bpm, pitchShift, baseOctaveMidi, rawEntries, instrumentNames);
    }

    private static MidiSongData ParseRecordedNotesFormat(JsonElement root, JsonElement notesEl, string filePath)
    {
        string title = GetTitle(root, filePath);
        double bpm = GetBpm(root, 120.0);
        int pitchShift = GetPitchShift(root);
        bool isSky15Hint = DetectIsSky15(root, filePath);

        var rawEntries = new List<(double TimeMs, int Layer, int KeyIndex)>();
        int maxKeyIndex = -1;

        foreach (var noteEl in notesEl.EnumerateArray())
        {
            if (noteEl.ValueKind != JsonValueKind.Array || noteEl.GetArrayLength() < 2)
                continue;

            if (!noteEl[0].TryGetInt32(out int keyIdx) || keyIdx < 0 || keyIdx > 35)
                continue;

            double timeMs = noteEl[1].ValueKind == JsonValueKind.Number ? noteEl[1].GetDouble() : 0;
            if (timeMs < 0) timeMs = 0;

            if (keyIdx > maxKeyIndex) maxKeyIndex = keyIdx;

            var layers = noteEl.GetArrayLength() >= 3
                ? ParseLayerMask(noteEl[2])
                : [1];

            foreach (int layer in layers)
            {
                rawEntries.Add((timeMs, layer, keyIdx));
            }
        }

        if (rawEntries.Count == 0)
            throw new InvalidDataException("琴谱的 notes 中未包含有效音符。");

        bool isSky15 = maxKeyIndex < 15 && isSky15Hint;
        int baseOctaveMidi = isSky15 ? 60 : 48;
        var instrumentNames = ExtractInstrumentNames(root);

        return BuildMidiSongData(title, filePath, bpm, pitchShift, baseOctaveMidi, rawEntries, instrumentNames);
    }

    private static MidiSongData BuildMidiSongData(
        string title,
        string filePath,
        double bpm,
        int pitchShift,
        int baseOctaveMidi,
        List<(double TimeMs, int Layer, int KeyIndex)> rawEntries,
        List<string> instrumentNames)
    {
        rawEntries.Sort((a, b) =>
        {
            int c = a.TimeMs.CompareTo(b.TimeMs);
            if (c != 0) return c;
            c = a.Layer.CompareTo(b.Layer);
            return c != 0 ? c : a.KeyIndex.CompareTo(b.KeyIndex);
        });

        // Normalize leading silence if all timestamps are offset (keep <= 500ms lead-in as-is)
        double minTime = rawEntries[0].TimeMs;
        double timeOffset = minTime > 1500 ? minTime : 0;

        var layerGroups = rawEntries.GroupBy(e => e.Layer).OrderBy(g => g.Key).ToList();
        var tracks = new List<MidiTrackInfo>(layerGroups.Count);
        var allNotes = new List<MidiNoteEvent>(rawEntries.Count);

        const int tpqn = 480;
        double clampedBpm = Math.Clamp(bpm, 20.0, 400.0);
        int usPerQuarter = (int)Math.Round(60_000_000.0 / clampedBpm);
        double msPerTick = (usPerQuarter / 1000.0) / tpqn;

        int trackIndex = 0;
        foreach (var grp in layerGroups)
        {
            int layerNum = grp.Key;
            int channel = Math.Clamp(trackIndex, 0, 15);
            if (channel == 9) channel = 10; // Avoid GM drum channel

            var items = grp.ToList();
            var trackNotes = new List<MidiNoteEvent>(items.Count);

            for (int i = 0; i < items.Count; i++)
            {
                double startMs = Math.Max(0, items[i].TimeMs - timeOffset);
                // Estimate note duration up to next note in same layer (clamped to 120..800ms)
                double nextTimeMs = startMs + 350.0;
                for (int j = i + 1; j < items.Count; j++)
                {
                    double candidate = Math.Max(0, items[j].TimeMs - timeOffset);
                    if (candidate > startMs + 10.0)
                    {
                        nextTimeMs = candidate;
                        break;
                    }
                }
                double durMs = Math.Clamp(nextTimeMs - startMs, 120.0, 800.0);
                double endMs = startMs + durMs;

                int pitch = DiatonicKeyIndexToMidi(items[i].KeyIndex, baseOctaveMidi, pitchShift);
                long startTick = (long)Math.Round(startMs / msPerTick);
                long endTick = Math.Max(startTick + 1, (long)Math.Round(endMs / msPerTick));

                trackNotes.Add(new MidiNoteEvent
                {
                    TrackIndex = trackIndex,
                    Channel = channel,
                    Pitch = pitch,
                    Velocity = 96,
                    StartTick = startTick,
                    EndTick = endTick,
                    StartMs = startMs,
                    EndMs = endMs
                });
            }

            allNotes.AddRange(trackNotes);

            string instName = layerNum >= 1 && layerNum <= instrumentNames.Count && !string.IsNullOrWhiteSpace(instrumentNames[layerNum - 1])
                ? instrumentNames[layerNum - 1]
                : $"声部 {layerNum}";

            tracks.Add(new MidiTrackInfo
            {
                Index = trackIndex,
                Name = instName,
                NoteCount = trackNotes.Count,
                IsDrumOnly = false,
                PrimaryChannel = channel,
                MinPitch = trackNotes.Min(n => n.Pitch),
                MaxPitch = trackNotes.Max(n => n.Pitch),
                AvgPitch = trackNotes.Average(n => n.Pitch),
                IsEnabled = true
            });

            trackIndex++;
        }

        allNotes.Sort((a, b) =>
        {
            int c = a.StartMs.CompareTo(b.StartMs);
            return c != 0 ? c : a.Pitch.CompareTo(b.Pitch);
        });

        double durationMs = allNotes.Count > 0 ? allNotes.Max(n => n.EndMs) : 0;

        return new MidiSongData
        {
            FilePath = filePath,
            Title = title,
            Format = 1,
            TicksPerQuarterNote = tpqn,
            DurationMs = durationMs,
            InitialBpm = clampedBpm,
            Tracks = tracks,
            Notes = allNotes,
            TempoMap = [new TempoPoint(0, usPerQuarter, 0)]
        };
    }

    internal static int DiatonicKeyIndexToMidi(int keyIndex, int baseOctaveMidi, int pitchShift)
    {
        int oct = keyIndex / 7;
        int deg = keyIndex % 7;
        int midi = baseOctaveMidi + oct * 12 + MajorScaleOffsets[deg] + pitchShift;
        return Math.Clamp(midi, 0, 127);
    }

    private static bool TryParseKeyToken(string? token, out int layer, out int keyIndex)
    {
        layer = 1;
        keyIndex = -1;
        if (string.IsNullOrWhiteSpace(token)) return false;

        var m = KeyTokenRegex().Match(token.Trim());
        if (!m.Success) return false;

        if (m.Groups["layer"].Success && int.TryParse(m.Groups["layer"].Value, out int parsedLayer) && parsedLayer >= 1)
        {
            layer = parsedLayer;
        }
        return int.TryParse(m.Groups["idx"].Value, out keyIndex);
    }

    private static List<int> ParseLayerMask(JsonElement el)
    {
        var layers = new List<int>();
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int mask))
        {
            if (mask <= 0) return [1];
            for (int bit = 0; bit < 16; bit++)
            {
                if ((mask & (1 << bit)) != 0)
                    layers.Add(bit + 1);
            }
        }
        else if (el.ValueKind == JsonValueKind.String)
        {
            string s = el.GetString() ?? string.Empty;
            // Binary layer string in Specy v3+, e.g. "100" -> layer 1, "010" -> layer 2, "110" -> layers 1 & 2
            for (int i = 0; i < s.Length; i++)
            {
                if (s[i] == '1') layers.Add(i + 1);
            }
        }
        return layers.Count > 0 ? layers : [1];
    }

    private static string GetTitle(JsonElement root, string filePath)
    {
        if (root.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String)
        {
            string? s = n.GetString()?.Trim();
            if (!string.IsNullOrEmpty(s)) return s;
        }
        return string.IsNullOrEmpty(filePath) ? "未命名社区琴谱" : Path.GetFileNameWithoutExtension(filePath);
    }

    private static double GetBpm(JsonElement root, double fallback)
    {
        if (TryGetDouble(root, "bpm", out double bpm) && bpm > 0)
            return bpm;
        return fallback;
    }

    private static int GetPitchShift(JsonElement root)
    {
        if (root.TryGetProperty("pitchLevel", out var pl) && pl.ValueKind == JsonValueKind.Number && pl.TryGetInt32(out int lvl))
            return Math.Clamp(lvl, -12, 12);

        if (root.TryGetProperty("pitch", out var p))
        {
            if (p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out int pNum))
                return Math.Clamp(pNum, -12, 12);
            if (p.ValueKind == JsonValueKind.String)
            {
                string s = (p.GetString() ?? string.Empty).Trim();
                if (PitchNameToSemitone.TryGetValue(s, out int semi))
                    return semi;
            }
        }
        return 0;
    }

    private static bool DetectIsSky15(JsonElement root, string filePath)
    {
        if (root.TryGetProperty("data", out var dataEl) && dataEl.ValueKind == JsonValueKind.Object &&
            dataEl.TryGetProperty("appName", out var appEl) && appEl.ValueKind == JsonValueKind.String)
        {
            string app = appEl.GetString() ?? string.Empty;
            if (app.Contains("genshin", StringComparison.OrdinalIgnoreCase)) return false;
            if (app.Contains("sky", StringComparison.OrdinalIgnoreCase)) return true;
        }

        string ext = Path.GetExtension(filePath);
        if (ext.Equals(".genshinsheet", StringComparison.OrdinalIgnoreCase)) return false;
        if (ext.Equals(".skysheet", StringComparison.OrdinalIgnoreCase)) return true;

        return false; // Default to 21-key Genshin C3..B5 for generic .json
    }

    private static List<string> ExtractInstrumentNames(JsonElement root)
    {
        var names = new List<string>();
        if (root.TryGetProperty("instruments", out var insts) && insts.ValueKind == JsonValueKind.Array)
        {
            foreach (var inst in insts.EnumerateArray())
            {
                if (inst.ValueKind == JsonValueKind.String)
                {
                    names.Add(inst.GetString() ?? string.Empty);
                }
                else if (inst.ValueKind == JsonValueKind.Object)
                {
                    if (inst.TryGetProperty("alias", out var alias) && alias.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(alias.GetString()))
                        names.Add(alias.GetString()!.Trim());
                    else if (inst.TryGetProperty("name", out var nm) && nm.ValueKind == JsonValueKind.String)
                        names.Add(nm.GetString()!.Trim());
                    else
                        names.Add(string.Empty);
                }
            }
        }
        return names;
    }

    private static bool? TryGetBool(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v)) return null;
        return v.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null
        };
    }

    private static bool TryGetDouble(JsonElement el, string prop, out double val)
    {
        val = 0;
        if (!el.TryGetProperty(prop, out var v)) return false;
        if (v.ValueKind == JsonValueKind.Number) return v.TryGetDouble(out val);
        if (v.ValueKind == JsonValueKind.String) return double.TryParse(v.GetString(), out val);
        return false;
    }
}
