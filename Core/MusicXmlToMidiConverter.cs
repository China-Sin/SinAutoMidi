using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace MidiAutoPlayer.Core;

public sealed class MusicXmlConvertResult
{
    public byte[] MidiBytes { get; init; } = Array.Empty<byte>();
    public string Title { get; init; } = string.Empty;
    public int TrackCount { get; init; }
    public int NoteCount { get; init; }
    public double DetectedBpm { get; init; }
}

/// <summary>
/// Pure C# MusicXML (.mxl / .musicxml / .xml) -> Standard Format 1 MIDI (.mid) converter.
/// Preserves piano grand-staff Left/Right hand separation, chords, ties, voices (backup/forward),
/// dynamics, repeats, text/metronome tempo detection, and optional manual BPM override.
/// </summary>
public static class MusicXmlToMidiConverter
{
    private const int MidiPpq = 480;
    public const double DefaultFallbackBpm = 76.0;

    private sealed class MutableNote
    {
        public long StartTick;
        public long EndTick;
        public int Pitch;
        public int Velocity;
    }

    public static MusicXmlConvertResult ConvertFile(string filePath, double? overrideBpm = null)
    {
        if (!File.Exists(filePath))
            throw new FileNotFoundException("找不到 MusicXML 文件。", filePath);

        string ext = Path.GetExtension(filePath);
        string fallbackTitle = Path.GetFileNameWithoutExtension(filePath);
        if (ext.Equals(".mxl", StringComparison.OrdinalIgnoreCase))
        {
            using var fs = File.OpenRead(filePath);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Read);
            string xmlContent = ExtractXmlFromMxl(zip);
            return ConvertXml(xmlContent, fallbackTitle, overrideBpm);
        }

        string rawXml = File.ReadAllText(filePath);
        return ConvertXml(rawXml, fallbackTitle, overrideBpm);
    }

    public static MusicXmlConvertResult ConvertXml(string xmlText, string fallbackTitle = "ConvertedScore", double? overrideBpm = null)
    {
        var doc = XDocument.Parse(xmlText, LoadOptions.None);
        var root = doc.Root ?? throw new InvalidDataException("无效的 MusicXML 文档。");

        string title = FindFirstValue(root, "movement-title");
        if (string.IsNullOrWhiteSpace(title)) title = FindFirstValue(root, "work-title");
        if (string.IsNullOrWhiteSpace(title)) title = fallbackTitle;

        // Also scan top-level <credit-words> for printed tempo markings like "♩=68" or "BPM 72"
        double? headerTextBpm = null;
        foreach (var cw in root.Descendants().Where(e => e.Name.LocalName == "credit-words"))
        {
            var found = TryParseTempoFromWords(cw.Value);
            if (found.HasValue) { headerTextBpm = found.Value; break; }
        }

        var partNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var partPrograms = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var partListEl = root.Elements().FirstOrDefault(e => e.Name.LocalName == "part-list");
        if (partListEl != null)
        {
            foreach (var sp in partListEl.Elements().Where(e => e.Name.LocalName == "score-part"))
            {
                string id = sp.Attribute("id")?.Value ?? "";
                if (string.IsNullOrEmpty(id)) continue;
                string name = sp.Elements().FirstOrDefault(e => e.Name.LocalName == "part-name")?.Value?.Trim() ?? "";
                if (!string.IsNullOrWhiteSpace(name)) partNames[id] = name;

                var midiInst = sp.Elements().FirstOrDefault(e => e.Name.LocalName == "midi-instrument");
                var progEl = midiInst?.Elements().FirstOrDefault(e => e.Name.LocalName == "midi-program");
                if (progEl != null && int.TryParse(progEl.Value.Trim(), out int prog1Based))
                {
                    partPrograms[id] = Math.Clamp(prog1Based - 1, 0, 127);
                }
            }
        }

        var tempos = new List<(long Tick, double Bpm)>();
        var trackBuckets = new Dictionary<(string PartId, int Staff), List<MutableNote>>();
        var partStavesCount = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var partEl in root.Elements().Where(e => e.Name.LocalName == "part"))
        {
            string partId = partEl.Attribute("id")?.Value ?? "P1";
            var rawMeasures = partEl.Elements().Where(e => e.Name.LocalName == "measure").ToList();
            var playMeasures = ExpandSimpleRepeats(rawMeasures);

            double divisions = 1.0;
            int timeBeats = 4;
            int timeBeatType = 4;
            long measureStartTick = 0;
            int velocity = 92;
            var activeTies = new Dictionary<(int Staff, int Pitch), MutableNote>();

            foreach (var measureEl in playMeasures)
            {
                long cursorTick = measureStartTick;
                long maxMeasureTick = measureStartTick;
                long lastNonChordStartTick = measureStartTick;

                foreach (var child in measureEl.Elements())
                {
                    string tag = child.Name.LocalName;
                    if (tag == "attributes")
                    {
                        var divEl = child.Elements().FirstOrDefault(e => e.Name.LocalName == "divisions");
                        if (divEl != null && double.TryParse(divEl.Value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double d) && d > 0)
                            divisions = d;

                        var stavesEl = child.Elements().FirstOrDefault(e => e.Name.LocalName == "staves");
                        if (stavesEl != null && int.TryParse(stavesEl.Value.Trim(), out int stv) && stv > 0)
                            partStavesCount[partId] = Math.Max(partStavesCount.GetValueOrDefault(partId, 1), stv);

                        var timeEl = child.Elements().FirstOrDefault(e => e.Name.LocalName == "time");
                        if (timeEl != null)
                        {
                            var bEl = timeEl.Elements().FirstOrDefault(e => e.Name.LocalName == "beats");
                            var btEl = timeEl.Elements().FirstOrDefault(e => e.Name.LocalName == "beat-type");
                            if (bEl != null && int.TryParse(bEl.Value.Trim(), out int tb) && tb > 0) timeBeats = tb;
                            if (btEl != null && int.TryParse(btEl.Value.Trim(), out int tbt) && tbt > 0) timeBeatType = tbt;
                        }
                    }
                    else if (tag == "sound")
                    {
                        TryAddTempoFromSound(child, cursorTick, tempos);
                    }
                    else if (tag == "direction")
                    {
                        int beforeTempos = tempos.Count;
                        var soundEl = child.Elements().FirstOrDefault(e => e.Name.LocalName == "sound");
                        if (soundEl != null) TryAddTempoFromSound(soundEl, cursorTick, tempos);
                        if (tempos.Count == beforeTempos) TryAddTempoFromMetronome(child, cursorTick, tempos);
                        if (tempos.Count == beforeTempos)
                        {
                            foreach (var w in child.Descendants().Where(e => e.Name.LocalName == "words"))
                            {
                                var wordBpm = TryParseTempoFromWords(w.Value);
                                if (wordBpm.HasValue)
                                {
                                    tempos.Add((cursorTick, wordBpm.Value));
                                    break;
                                }
                            }
                        }

                        int dynVel = TryParseDynamicVelocity(child);
                        if (dynVel > 0) velocity = dynVel;
                    }
                    else if (tag == "backup")
                    {
                        long delta = ParseXmlDurationTicks(child, divisions);
                        cursorTick = Math.Max(measureStartTick, cursorTick - delta);
                    }
                    else if (tag == "forward")
                    {
                        long delta = ParseXmlDurationTicks(child, divisions);
                        cursorTick += delta;
                        if (cursorTick > maxMeasureTick) maxMeasureTick = cursorTick;
                    }
                    else if (tag == "note")
                    {
                        bool isGrace = child.Elements().Any(e => e.Name.LocalName == "grace");
                        bool isChord = child.Elements().Any(e => e.Name.LocalName == "chord");
                        var restEl = child.Elements().FirstOrDefault(e => e.Name.LocalName == "rest");
                        bool isRest = restEl != null;
                        long durTicks = isGrace ? Math.Max(1, MidiPpq / 12) : ParseXmlDurationTicks(child, divisions);

                        // Whole-measure rest without explicit <duration>
                        if (isRest && durTicks <= 0 &&
                            string.Equals(restEl?.Attribute("measure")?.Value, "yes", StringComparison.OrdinalIgnoreCase))
                        {
                            durTicks = (long)Math.Round(timeBeats * (4.0 / Math.Max(1, timeBeatType)) * MidiPpq);
                        }

                        long noteStart = isChord ? lastNonChordStartTick : cursorTick;
                        if (!isGrace && !isChord)
                        {
                            lastNonChordStartTick = cursorTick;
                            cursorTick += durTicks;
                            if (cursorTick > maxMeasureTick) maxMeasureTick = cursorTick;
                        }

                        if (isRest) continue;

                        var pitchEl = child.Elements().FirstOrDefault(e => e.Name.LocalName == "pitch");
                        if (pitchEl == null) continue;

                        int midiPitch = ParseMidiPitch(pitchEl);
                        if (midiPitch < 0 || midiPitch > 127) continue;

                        int staff = 1;
                        var staffEl = child.Elements().FirstOrDefault(e => e.Name.LocalName == "staff");
                        if (staffEl != null && int.TryParse(staffEl.Value.Trim(), out int parsedStaff) && parsedStaff >= 1)
                            staff = parsedStaff;
                        partStavesCount[partId] = Math.Max(partStavesCount.GetValueOrDefault(partId, 1), staff);

                        bool tieStart = false, tieStop = false;
                        foreach (var tieEl in child.Elements().Where(e => e.Name.LocalName == "tie"))
                        {
                            string tType = tieEl.Attribute("type")?.Value ?? "";
                            if (tType.Equals("start", StringComparison.OrdinalIgnoreCase)) tieStart = true;
                            else if (tType.Equals("stop", StringComparison.OrdinalIgnoreCase)) tieStop = true;
                        }

                        long noteEnd = noteStart + Math.Max(1, durTicks);
                        var tieKey = (staff, midiPitch);

                        if (tieStop && activeTies.TryGetValue(tieKey, out var ongoing))
                        {
                            ongoing.EndTick = Math.Max(ongoing.EndTick, noteEnd);
                            if (!tieStart) activeTies.Remove(tieKey);
                            continue;
                        }

                        var noteObj = new MutableNote
                        {
                            StartTick = noteStart,
                            EndTick = noteEnd,
                            Pitch = midiPitch,
                            Velocity = velocity
                        };

                        var bucketKey = (partId, staff);
                        if (!trackBuckets.TryGetValue(bucketKey, out var bucket))
                        {
                            bucket = new List<MutableNote>();
                            trackBuckets[bucketKey] = bucket;
                        }
                        bucket.Add(noteObj);

                        if (tieStart) activeTies[tieKey] = noteObj;
                    }
                }

                measureStartTick = maxMeasureTick;
            }
        }

        // Apply manual BPM override if specified; otherwise use detected tempo -> header text BPM -> sensible piano default (76 BPM)
        if (overrideBpm is >= 20.0 and <= 360.0)
        {
            tempos.Clear();
            tempos.Add((0, overrideBpm.Value));
        }
        else if (tempos.Count == 0)
        {
            tempos.Add((0, headerTextBpm ?? DefaultFallbackBpm));
        }

        double primaryBpm = tempos.OrderBy(t => t.Tick).First().Bpm;

        var writerTracks = new List<MidiWriterTrack>();
        int nextChannel = 0;
        int totalNotes = 0;

        foreach (var kv in trackBuckets.OrderBy(k => k.Key.PartId, StringComparer.OrdinalIgnoreCase).ThenBy(k => k.Key.Staff))
        {
            if (kv.Value.Count == 0) continue;
            string partId = kv.Key.PartId;
            int staff = kv.Key.Staff;
            int totalStaves = partStavesCount.GetValueOrDefault(partId, 1);
            string basePartName = partNames.TryGetValue(partId, out var pn) ? pn : "Piano";
            string trackName = totalStaves >= 2
                ? (staff == 1 ? $"右手 / 高音谱 ({basePartName})" : staff == 2 ? $"左手 / 低音谱 ({basePartName})" : $"{basePartName} 谱表{staff}")
                : basePartName;

            int ch = nextChannel++;
            if (ch == 9) ch = nextChannel++;
            ch %= 16;

            var wt = new MidiWriterTrack
            {
                Name = trackName,
                Channel = ch,
                Program = partPrograms.GetValueOrDefault(partId, 0)
            };

            foreach (var mn in kv.Value)
            {
                long dur = Math.Max(1, mn.EndTick - mn.StartTick);
                wt.Notes.Add(new MidiWriterNote(mn.StartTick, dur, mn.Pitch, mn.Velocity));
                totalNotes++;
            }
            writerTracks.Add(wt);
        }

        byte[] midiBytes = MidiWriter.WriteStandardMidi(MidiPpq, tempos, writerTracks);
        return new MusicXmlConvertResult
        {
            MidiBytes = midiBytes,
            Title = title,
            TrackCount = writerTracks.Count,
            NoteCount = totalNotes,
            DetectedBpm = primaryBpm
        };
    }

    /// <summary>
    /// Safely expands standard MusicXML repeat barlines (|: ... :|) with optional 1st/2nd endings,
    /// capped so corrupted OMR repeat marks can never cause an infinite loop.
    /// </summary>
    private static List<XElement> ExpandSimpleRepeats(List<XElement> measures)
    {
        if (measures.Count == 0) return measures;
        bool hasAnyRepeat = measures.Any(m => m.Descendants().Any(e => e.Name.LocalName == "repeat"));
        if (!hasAnyRepeat) return measures;

        var result = new List<XElement>(measures.Count * 2);
        var repeatedBackwards = new HashSet<int>();
        int repeatStart = 0;
        int pass = 1;
        int safetyLimit = Math.Max(400, measures.Count * 3);

        for (int i = 0; i < measures.Count && result.Count < safetyLimit; i++)
        {
            var m = measures[i];
            bool hasForward = false;
            bool hasBackward = false;
            bool skipForPass2 = false;

            foreach (var bl in m.Elements().Where(e => e.Name.LocalName == "barline"))
            {
                foreach (var rep in bl.Elements().Where(e => e.Name.LocalName == "repeat"))
                {
                    string dir = rep.Attribute("direction")?.Value ?? "";
                    if (dir.Equals("forward", StringComparison.OrdinalIgnoreCase)) hasForward = true;
                    if (dir.Equals("backward", StringComparison.OrdinalIgnoreCase)) hasBackward = true;
                }
                foreach (var end in bl.Elements().Where(e => e.Name.LocalName == "ending"))
                {
                    string num = end.Attribute("number")?.Value ?? "";
                    string type = end.Attribute("type")?.Value ?? "";
                    if (pass >= 2 && type.Equals("start", StringComparison.OrdinalIgnoreCase) && num == "1")
                        skipForPass2 = true;
                }
            }

            if (hasForward && pass == 1)
                repeatStart = i;

            if (skipForPass2)
            {
                // Skip 1st-ending measures until 2nd ending starts
                while (i + 1 < measures.Count &&
                       !measures[i + 1].Descendants().Any(e => e.Name.LocalName == "ending" && e.Attribute("number")?.Value == "2"))
                {
                    i++;
                }
                continue;
            }

            result.Add(m);

            if (hasBackward && !repeatedBackwards.Contains(i))
            {
                repeatedBackwards.Add(i);
                pass = 2;
                i = repeatStart - 1;
            }
            else if (pass >= 2 && hasBackward)
            {
                pass = 1;
                repeatStart = i + 1;
            }
        }

        return result;
    }

    public static double? TryParseTempoFromWords(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string s = text.Trim();

        // Match explicit numeric markings: "♩=68", "q = 72", "BPM 68", "BPM: 70", "速度 66", "72 BPM", "= 68"
        var m = Regex.Match(s, @"(?:(?:BPM|tempo|速度|[♩♪♫♬qQ])\s*[:=：]?\s*|(?<=^|[\s\(（])=\s*)(\d{2,3})(?:\.\d+)?\b", RegexOptions.IgnoreCase);
        if (!m.Success)
            m = Regex.Match(s, @"\b(\d{2,3})(?:\.\d+)?\s*BPM\b", RegexOptions.IgnoreCase);

        if (m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double bpm) && bpm is >= 35 and <= 240)
        {
            return bpm;
        }

        // Standard Italian tempo words
        string lower = s.ToLowerInvariant();
        if (lower.Contains("largo") || lower.Contains("grave")) return 52;
        if (lower.Contains("adagio") || lower.Contains("lento")) return 64;
        if (lower.Contains("andantino")) return 80;
        if (lower.Contains("andante")) return 74;
        if (lower.Contains("moderato")) return 92;
        if (lower.Contains("allegretto")) return 104;
        if (lower.Contains("allegro")) return 118;
        if (lower.Contains("vivace")) return 134;
        if (lower.Contains("presto")) return 160;
        return null;
    }

    private static string ExtractXmlFromMxl(ZipArchive zip)
    {
        var containerEntry = zip.GetEntry("META-INF/container.xml");
        if (containerEntry != null)
        {
            using var cs = containerEntry.Open();
            var cDoc = XDocument.Load(cs);
            var rootfile = cDoc.Descendants().FirstOrDefault(e => e.Name.LocalName == "rootfile");
            string? fullPath = rootfile?.Attribute("full-path")?.Value?.TrimStart('/');
            if (!string.IsNullOrWhiteSpace(fullPath))
            {
                var target = zip.GetEntry(fullPath)
                    ?? zip.Entries.FirstOrDefault(e => e.FullName.Equals(fullPath, StringComparison.OrdinalIgnoreCase));
                if (target != null)
                {
                    using var sr = new StreamReader(target.Open());
                    return sr.ReadToEnd();
                }
            }
        }

        var fallback = zip.Entries.FirstOrDefault(e =>
            !e.FullName.StartsWith("META-INF/", StringComparison.OrdinalIgnoreCase) &&
            (e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) ||
             e.FullName.EndsWith(".musicxml", StringComparison.OrdinalIgnoreCase)));
        if (fallback == null)
            throw new InvalidDataException("MXL 压缩包中未找到有效的 MusicXML 乐谱文件。");

        using var reader = new StreamReader(fallback.Open());
        return reader.ReadToEnd();
    }

    private static string FindFirstValue(XElement root, string localName)
        => root.Descendants().FirstOrDefault(e => e.Name.LocalName == localName)?.Value?.Trim() ?? string.Empty;

    private static long ParseXmlDurationTicks(XElement parent, double divisions)
    {
        var durEl = parent.Elements().FirstOrDefault(e => e.Name.LocalName == "duration");
        if (durEl == null) return 0;
        if (!double.TryParse(durEl.Value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double d) || d <= 0)
            return 0;
        return Math.Max(1, (long)Math.Round(d * MidiPpq / Math.Max(1e-6, divisions)));
    }

    private static int ParseMidiPitch(XElement pitchEl)
    {
        string step = pitchEl.Elements().FirstOrDefault(e => e.Name.LocalName == "step")?.Value?.Trim().ToUpperInvariant() ?? "";
        var octEl = pitchEl.Elements().FirstOrDefault(e => e.Name.LocalName == "octave");
        if (string.IsNullOrEmpty(step) || octEl == null || !int.TryParse(octEl.Value.Trim(), out int octave))
            return -1;

        int semitone = step switch
        {
            "C" => 0,
            "D" => 2,
            "E" => 4,
            "F" => 5,
            "G" => 7,
            "A" => 9,
            "B" => 11,
            _ => -1
        };
        if (semitone < 0) return -1;

        int alter = 0;
        var alterEl = pitchEl.Elements().FirstOrDefault(e => e.Name.LocalName == "alter");
        if (alterEl != null && double.TryParse(alterEl.Value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double a))
            alter = (int)Math.Round(a);

        return (octave + 1) * 12 + semitone + alter;
    }

    private static void TryAddTempoFromSound(XElement soundEl, long tick, List<(long Tick, double Bpm)> tempos)
    {
        var attr = soundEl.Attribute("tempo");
        if (attr != null && double.TryParse(attr.Value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double bpm) && bpm > 10)
        {
            tempos.Add((tick, Math.Clamp(bpm, 20.0, 360.0)));
        }
    }

    private static void TryAddTempoFromMetronome(XElement directionEl, long tick, List<(long Tick, double Bpm)> tempos)
    {
        var metEl = directionEl.Descendants().FirstOrDefault(e => e.Name.LocalName == "metronome");
        if (metEl == null) return;
        var pmEl = metEl.Elements().FirstOrDefault(e => e.Name.LocalName == "per-minute");
        if (pmEl == null || !double.TryParse(pmEl.Value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double pm) || pm <= 10)
            return;

        string unit = metEl.Elements().FirstOrDefault(e => e.Name.LocalName == "beat-unit")?.Value?.Trim().ToLowerInvariant() ?? "quarter";
        double mult = unit switch
        {
            "whole" => 4.0,
            "half" => 2.0,
            "eighth" => 0.5,
            "16th" => 0.25,
            _ => 1.0
        };
        if (metEl.Elements().Any(e => e.Name.LocalName == "beat-unit-dot")) mult *= 1.5;
        tempos.Add((tick, Math.Clamp(pm * mult, 20.0, 360.0)));
    }

    private static int TryParseDynamicVelocity(XElement directionEl)
    {
        var dynEl = directionEl.Descendants().FirstOrDefault(e => e.Name.LocalName == "dynamics");
        string? mark = dynEl?.Elements().FirstOrDefault()?.Name.LocalName.ToLowerInvariant();
        return mark switch
        {
            "ppp" => 32,
            "pp" => 46,
            "p" => 60,
            "mp" => 74,
            "mf" => 88,
            "f" => 104,
            "ff" => 116,
            "fff" => 124,
            _ => 0
        };
    }
}
