using System.IO;
using System.Text;

namespace MidiAutoPlayer.Core;

public static class MidiParser
{
    public static MidiSongData ParseFile(string filePath)
    {
        if (!File.Exists(filePath))
            throw new FileNotFoundException("找不到乐谱文件", filePath);

        if (CommunitySheetParser.IsCommunitySheetExtension(filePath))
            return CommunitySheetParser.ParseFile(filePath);

        var bytes = File.ReadAllBytes(filePath);
        return ParseBytes(bytes, filePath);
    }

    public static MidiSongData ParseBytes(byte[] data, string filePath = "")
    {
        if (data.Length < 14)
            throw new InvalidDataException("文件过小，不是有效的 MIDI 文件");

        int pos = 0;
        if (ReadAscii(data, ref pos, 4) != "MThd")
            throw new InvalidDataException("缺少 MThd 文件头，不是标准 MIDI 文件");

        int headerLen = (int)ReadUInt32BE(data, ref pos);
        if (headerLen < 6 || pos + headerLen > data.Length)
            throw new InvalidDataException("MIDI 文件头长度异常");

        int format = ReadUInt16BE(data, ref pos);
        int trackCount = ReadUInt16BE(data, ref pos);
        int division = ReadUInt16BE(data, ref pos);
        if (headerLen > 6) pos += headerLen - 6;

        int tpqn = (division & 0x8000) == 0 ? Math.Max(1, division) : 480;

        var rawTempos = new List<(long Tick, int UsPerQuarter)>();
        var allNotes = new List<MidiNoteEvent>();
        var tracks = new List<MidiTrackInfo>();
        var channelPrograms = new int[16];
        Array.Fill(channelPrograms, -1);

        int rawTrackIndex = 0;
        int nextVirtualTrackIndex = 0;

        while (pos + 8 <= data.Length && rawTrackIndex < Math.Max(trackCount, 128))
        {
            string chunkId = ReadAscii(data, ref pos, 4);
            int chunkLen = (int)ReadUInt32BE(data, ref pos);
            int chunkEnd = Math.Min(data.Length, pos + Math.Max(0, chunkLen));

            if (chunkId != "MTrk")
            {
                pos = chunkEnd;
                continue;
            }

            string rawTrackName = string.Empty;
            var trackNotes = new List<MidiNoteEvent>();
            var activeNotes = new Dictionary<(int Ch, int Pitch), Queue<(long StartTick, int Vel)>>();
            var sustainedNotes = new Dictionary<int, List<(int Pitch, long StartTick, int Vel)>>();
            var pedalDown = new bool[16];
            var trackChannelPrograms = new int[16];
            Array.Fill(trackChannelPrograms, -1);

            long currentTick = 0;
            byte runningStatus = 0;
            int p = pos;

            while (p < chunkEnd)
            {
                long delta = ReadVlq(data, ref p, chunkEnd);
                currentTick += delta;
                if (p >= chunkEnd) break;

                byte status = data[p];
                if (status < 0x80)
                {
                    if (runningStatus == 0) break;
                    status = runningStatus;
                }
                else
                {
                    p++;
                    if (status < 0xF0)
                        runningStatus = status;
                    else if (status == 0xF0 || status == 0xF7 || status == 0xFF)
                        runningStatus = 0;
                }

                if (status == 0xFF) // Meta event
                {
                    if (p >= chunkEnd) break;
                    byte metaType = data[p++];
                    int metaLen = (int)ReadVlq(data, ref p, chunkEnd);
                    int metaEnd = Math.Min(chunkEnd, p + Math.Max(0, metaLen));

                    if (metaType == 0x51 && metaEnd - p >= 3) // Set Tempo
                    {
                        int usPerQuarter = (data[p] << 16) | (data[p + 1] << 8) | data[p + 2];
                        if (usPerQuarter > 0)
                            rawTempos.Add((currentTick, usPerQuarter));
                    }
                    else if (metaType == 0x03 && metaEnd > p && string.IsNullOrEmpty(rawTrackName)) // Track Name
                    {
                        rawTrackName = DecodeMetaText(data, p, metaEnd - p);
                    }
                    else if (metaType == 0x2F) // End of Track
                    {
                        p = metaEnd;
                        break;
                    }

                    p = metaEnd;
                }
                else if (status == 0xF0 || status == 0xF7) // SysEx
                {
                    int sysLen = (int)ReadVlq(data, ref p, chunkEnd);
                    p = Math.Min(chunkEnd, p + Math.Max(0, sysLen));
                }
                else
                {
                    int cmd = status & 0xF0;
                    int ch = status & 0x0F;

                    if (cmd == 0xC0) // Program Change (1 data byte)
                    {
                        if (p >= chunkEnd) break;
                        int prog = data[p++];
                        if (trackChannelPrograms[ch] < 0) trackChannelPrograms[ch] = prog;
                        if (channelPrograms[ch] < 0) channelPrograms[ch] = prog;
                    }
                    else if (cmd == 0xD0) // Channel Pressure (1 data byte)
                    {
                        if (p >= chunkEnd) break;
                        p += 1;
                    }
                    else if (cmd == 0x80 || cmd == 0x90 || cmd == 0xA0 || cmd == 0xB0 || cmd == 0xE0) // 2 data bytes
                    {
                        if (p + 2 > chunkEnd) break;
                        byte d1 = data[p++];
                        byte d2 = data[p++];

                        if (cmd == 0x90 && d2 > 0) // Note On
                        {
                            var key = (ch, (int)d1);
                            if (!activeNotes.TryGetValue(key, out var q))
                            {
                                q = new Queue<(long, int)>();
                                activeNotes[key] = q;
                            }
                            q.Enqueue((currentTick, d2));
                        }
                        else if (cmd == 0x80 || (cmd == 0x90 && d2 == 0)) // Note Off
                        {
                            var key = (ch, (int)d1);
                            if (activeNotes.TryGetValue(key, out var q) && q.Count > 0)
                            {
                                var (startTick, vel) = q.Dequeue();
                                if (pedalDown[ch])
                                {
                                    if (!sustainedNotes.TryGetValue(ch, out var list))
                                    {
                                        list = new List<(int, long, int)>();
                                        sustainedNotes[ch] = list;
                                    }
                                    list.Add((d1, startTick, vel));
                                }
                                else
                                {
                                    trackNotes.Add(new MidiNoteEvent
                                    {
                                        Channel = ch,
                                        Pitch = d1,
                                        Velocity = vel,
                                        StartTick = startTick,
                                        EndTick = Math.Max(startTick + 1, currentTick)
                                    });
                                }
                            }
                        }
                        else if (cmd == 0xB0 && d1 == 64) // Sustain pedal CC64
                        {
                            bool isDown = d2 >= 64;
                            if (pedalDown[ch] && !isDown && sustainedNotes.TryGetValue(ch, out var list))
                            {
                                foreach (var (pitch, startTick, vel) in list)
                                {
                                    trackNotes.Add(new MidiNoteEvent
                                    {
                                        Channel = ch,
                                        Pitch = pitch,
                                        Velocity = vel,
                                        StartTick = startTick,
                                        EndTick = Math.Max(startTick + 1, currentTick)
                                    });
                                }
                                list.Clear();
                            }
                            pedalDown[ch] = isDown;
                        }
                    }
                    else
                    {
                        break;
                    }
                }
            }

            // Flush any dangling Note-Ons or sustained notes at track end
            foreach (var kvp in activeNotes)
            {
                while (kvp.Value.Count > 0)
                {
                    var (startTick, vel) = kvp.Value.Dequeue();
                    trackNotes.Add(new MidiNoteEvent
                    {
                        Channel = kvp.Key.Ch,
                        Pitch = kvp.Key.Pitch,
                        Velocity = vel,
                        StartTick = startTick,
                        EndTick = Math.Max(startTick + tpqn / 4, currentTick)
                    });
                }
            }
            foreach (var kvp in sustainedNotes)
            {
                foreach (var (pitch, startTick, vel) in kvp.Value)
                {
                    trackNotes.Add(new MidiNoteEvent
                    {
                        Channel = kvp.Key,
                        Pitch = pitch,
                        Velocity = vel,
                        StartTick = startTick,
                        EndTick = Math.Max(startTick + tpqn / 4, currentTick)
                    });
                }
            }

            if (trackNotes.Count > 0)
            {
                var groupsByChannel = trackNotes
                    .GroupBy(n => n.Channel)
                    .OrderBy(g => g.Key == 9 ? 99 : g.Key)
                    .ToList();

                if (groupsByChannel.Count >= 2)
                {
                    // Format 0 / multi-channel MTrk: automatically split by MIDI channel so each instrument/hand is selectable!
                    foreach (var grp in groupsByChannel)
                    {
                        int ch = grp.Key;
                        int vIdx = nextVirtualTrackIndex++;
                        var notesInCh = grp.ToList();
                        foreach (var n in notesInCh) n.TrackIndex = vIdx;
                        allNotes.AddRange(notesInCh);

                        int prog = trackChannelPrograms[ch] >= 0 ? trackChannelPrograms[ch] : channelPrograms[ch];
                        bool isDrum = ch == 9;
                        string name = isDrum
                            ? $"打击乐组 (Ch{ch + 1})"
                            : $"{GetGmInstrumentName(prog)} (Ch{ch + 1})";

                        tracks.Add(BuildTrackInfo(vIdx, name, ch, isDrum, notesInCh));
                    }
                }
                else
                {
                    int ch = groupsByChannel[0].Key;
                    int vIdx = nextVirtualTrackIndex++;
                    foreach (var n in trackNotes) n.TrackIndex = vIdx;
                    allNotes.AddRange(trackNotes);

                    int prog = trackChannelPrograms[ch] >= 0 ? trackChannelPrograms[ch] : channelPrograms[ch];
                    bool isDrum = ch == 9;
                    string cleanName = IsGenericTrackName(rawTrackName)
                        ? (isDrum ? $"打击乐组 (Ch{ch + 1})" : $"{GetGmInstrumentName(prog)} (Ch{ch + 1})")
                        : rawTrackName;

                    tracks.Add(BuildTrackInfo(vIdx, cleanName, ch, isDrum, trackNotes));
                }
            }

            pos = chunkEnd;
            rawTrackIndex++;
        }

        // Smart Hand Split:
        // Case A: Only 1 non-drum track exists, spanning wide piano range (>= 24 semitones across middle C4=60)
        // -> split into Right Hand (High >= C4) and Left Hand (Low < C4) so users can solo melody!
        var nonDrumTracks = tracks.Where(t => !t.IsDrumOnly).ToList();
        if (nonDrumTracks.Count == 1)
        {
            var single = nonDrumTracks[0];
            var singleNotes = allNotes.Where(n => n.TrackIndex == single.Index).ToList();
            if (single.MaxPitch - single.MinPitch >= 24)
            {
                var rightNotes = singleNotes.Where(n => n.Pitch >= 60).ToList();
                var leftNotes = singleNotes.Where(n => n.Pitch < 60).ToList();
                if (rightNotes.Count >= 16 && leftNotes.Count >= 16)
                {
                    int rightIdx = single.Index;
                    int leftIdx = nextVirtualTrackIndex++;
                    foreach (var n in rightNotes) n.TrackIndex = rightIdx;
                    foreach (var n in leftNotes) n.TrackIndex = leftIdx;

                    int listPos = tracks.IndexOf(single);
                    tracks[listPos] = BuildTrackInfo(rightIdx, "右手 / 高音区 (自动分轨 ≥C4)", single.PrimaryChannel, false, rightNotes);
                    tracks.Insert(listPos + 1, BuildTrackInfo(leftIdx, "左手 / 低音区 (自动分轨 <C4)", single.PrimaryChannel, false, leftNotes));
                }
            }
        }
        // Case B: Exactly 2 non-drum tracks with clear pitch separation (typical two-hand piano MIDI, e.g. Ch1 + Ch2)
        // -> annotate Higher track as 右手/高音 and Lower track as 左手/低音 if not already named left/right!
        else if (nonDrumTracks.Count == 2)
        {
            var a = nonDrumTracks[0];
            var b = nonDrumTracks[1];
            if (Math.Abs(a.AvgPitch - b.AvgPitch) >= 8.0)
            {
                var high = a.AvgPitch >= b.AvgPitch ? a : b;
                var low = a.AvgPitch >= b.AvgPitch ? b : a;
                if (!high.Name.Contains("右手") && !high.Name.Contains("高音") && !high.Name.Contains("Right", StringComparison.OrdinalIgnoreCase))
                    high.Name = $"右手/高音 · {high.Name}";
                if (!low.Name.Contains("左手") && !low.Name.Contains("低音") && !low.Name.Contains("Left", StringComparison.OrdinalIgnoreCase))
                    low.Name = $"左手/低音 · {low.Name}";

                // Put Right Hand (high) above Left Hand (low) for intuitive reading
                int hiPos = tracks.IndexOf(high);
                int loPos = tracks.IndexOf(low);
                if (hiPos > loPos)
                {
                    tracks[loPos] = high;
                    tracks[hiPos] = low;
                }
            }
        }

        // Build cumulative tempo map
        var tempoMap = BuildTempoMap(rawTempos, tpqn);
        double maxEndMs = 0;
        foreach (var note in allNotes)
        {
            note.StartMs = TickToMs(note.StartTick, tempoMap, tpqn);
            note.EndMs = TickToMs(note.EndTick, tempoMap, tpqn);
            if (note.EndMs > maxEndMs) maxEndMs = note.EndMs;
        }

        allNotes.Sort((a, b) =>
        {
            int c = a.StartMs.CompareTo(b.StartMs);
            return c != 0 ? c : a.Pitch.CompareTo(b.Pitch);
        });

        double initialBpm = tempoMap.Count > 0
            ? Math.Round(60_000_000.0 / tempoMap[0].MicrosecondsPerQuarter, 1)
            : 120.0;

        string title = string.IsNullOrEmpty(filePath)
            ? "未命名曲谱"
            : Path.GetFileNameWithoutExtension(filePath);

        return new MidiSongData
        {
            FilePath = filePath,
            Title = title,
            Format = format,
            TicksPerQuarterNote = tpqn,
            DurationMs = maxEndMs,
            InitialBpm = initialBpm,
            Tracks = tracks,
            Notes = allNotes,
            TempoMap = tempoMap
        };
    }

    private static MidiTrackInfo BuildTrackInfo(int index, string name, int primaryChannel, bool isDrumOnly, List<MidiNoteEvent> notes)
    {
        int minP = 127, maxP = 0;
        long sumP = 0;
        foreach (var n in notes)
        {
            if (n.Pitch < minP) minP = n.Pitch;
            if (n.Pitch > maxP) maxP = n.Pitch;
            sumP += n.Pitch;
        }
        return new MidiTrackInfo
        {
            Index = index,
            Name = name,
            NoteCount = notes.Count,
            PrimaryChannel = primaryChannel,
            IsDrumOnly = isDrumOnly,
            IsEnabled = !isDrumOnly,
            MinPitch = notes.Count > 0 ? minP : 0,
            MaxPitch = notes.Count > 0 ? maxP : 0,
            AvgPitch = notes.Count > 0 ? (double)sumP / notes.Count : 0
        };
    }

    private static bool IsGenericTrackName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return true;
        string s = name.Trim().ToLowerInvariant();
        return s is "untitled" or "unnamed" or "track" or "track 1" or "track 0" or "midi" or "piano" or "default";
    }

    private static string GetGmInstrumentName(int program)
    {
        if (program < 0 || program > 127) return "钢琴/通用音色";
        return program switch
        {
            >= 0 and <= 3 => "大钢琴",
            4 or 5 => "电钢琴",
            6 or 7 => "羽管键琴/古钢琴",
            >= 8 and <= 15 => "色彩打击乐/八音盒",
            >= 16 and <= 23 => "风琴/手风琴",
            >= 24 and <= 31 => "吉他",
            >= 32 and <= 39 => "贝斯",
            40 => "小提琴",
            41 => "中提琴",
            42 => "大提琴",
            43 => "低音提琴",
            >= 44 and <= 47 => "弦乐/竖琴",
            >= 48 and <= 51 => "弦乐合奏",
            >= 52 and <= 55 => "人声合唱",
            >= 56 and <= 63 => "铜管乐器",
            >= 64 and <= 71 => "萨克斯/簧管",
            >= 72 and <= 79 => "长笛/哨笛",
            >= 80 and <= 87 => "合成主音",
            >= 88 and <= 95 => "合成铺底",
            >= 96 and <= 103 => "合成音效",
            >= 104 and <= 111 => "民族拨弦/古筝",
            >= 112 and <= 119 => "打击乐器",
            _ => "特效音色"
        };
    }

    private static List<TempoPoint> BuildTempoMap(List<(long Tick, int UsPerQuarter)> rawTempos, int tpqn)
    {
        rawTempos.Sort((a, b) => a.Tick.CompareTo(b.Tick));
        var map = new List<TempoPoint>();

        int currentUs = 500_000; // Default 120 BPM
        long prevTick = 0;
        double cumMs = 0;

        if (rawTempos.Count == 0 || rawTempos[0].Tick > 0)
        {
            map.Add(new TempoPoint(0, currentUs, 0));
        }

        foreach (var (tick, us) in rawTempos)
        {
            if (tick == prevTick && map.Count > 0)
            {
                map[^1] = new TempoPoint(tick, us, cumMs);
                currentUs = us;
                continue;
            }
            cumMs += (tick - prevTick) * (currentUs / 1000.0) / tpqn;
            map.Add(new TempoPoint(tick, us, cumMs));
            prevTick = tick;
            currentUs = us;
        }

        return map;
    }

    private static double TickToMs(long tick, List<TempoPoint> tempoMap, int tpqn)
    {
        if (tempoMap.Count == 0)
            return tick * 500.0 / tpqn;

        int lo = 0, hi = tempoMap.Count - 1, idx = 0;
        while (lo <= hi)
        {
            int mid = (lo + hi) >> 1;
            if (tempoMap[mid].Tick <= tick)
            {
                idx = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        var tp = tempoMap[idx];
        return tp.CumulativeMs + (tick - tp.Tick) * (tp.MicrosecondsPerQuarter / 1000.0) / tpqn;
    }

    private static string DecodeMetaText(byte[] data, int offset, int length)
    {
        try
        {
            var utf8 = new UTF8Encoding(false, true);
            return utf8.GetString(data, offset, length).Trim('\0', ' ');
        }
        catch
        {
            return Encoding.Latin1.GetString(data, offset, length).Trim('\0', ' ');
        }
    }

    private static string ReadAscii(byte[] data, ref int pos, int count)
    {
        string s = Encoding.ASCII.GetString(data, pos, count);
        pos += count;
        return s;
    }

    private static ushort ReadUInt16BE(byte[] data, ref int pos)
    {
        ushort v = (ushort)((data[pos] << 8) | data[pos + 1]);
        pos += 2;
        return v;
    }

    private static uint ReadUInt32BE(byte[] data, ref int pos)
    {
        uint v = (uint)((data[pos] << 24) | (data[pos + 1] << 16) | (data[pos + 2] << 8) | data[pos + 3]);
        pos += 4;
        return v;
    }

    private static long ReadVlq(byte[] data, ref int pos, int limit)
    {
        long value = 0;
        for (int i = 0; i < 4 && pos < limit; i++)
        {
            byte b = data[pos++];
            value = (value << 7) | (uint)(b & 0x7F);
            if ((b & 0x80) == 0) break;
        }
        return value;
    }
}
