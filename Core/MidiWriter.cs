using System.IO;
using System.Text;
using System.Text.Json;

namespace MidiAutoPlayer.Core;

public sealed record MidiWriterNote(long StartTick, long DurationTicks, int Pitch, int Velocity = 96);

public sealed class MidiWriterTrack
{
    public string Name { get; set; } = string.Empty;
    public int Channel { get; set; }
    public int Program { get; set; }
    public List<MidiWriterNote> Notes { get; } = new();
}

/// <summary>
/// Standard binary SMF (.mid) writer supporting both ToneJS MidiJSON and MusicXML-to-MIDI conversion.
/// </summary>
public static class MidiWriter
{
    private readonly record struct RawMidiEvent(long Tick, int SortOrder, byte[] Data);

    public static byte[] WriteStandardMidi(
        int ppq,
        IReadOnlyList<(long Tick, double Bpm)> tempos,
        IReadOnlyList<MidiWriterTrack> tracks)
    {
        ppq = Math.Clamp(ppq, 24, 32767);
        var effectiveTempos = tempos.Count > 0 ? tempos : new List<(long, double)> { (0, 120.0) };

        var trackChunks = new List<byte[]>();

        // Track 0: tempo map
        var metaEvents = new List<RawMidiEvent>();
        var seenTempoTicks = new HashSet<long>();
        foreach (var (tick, bpmRaw) in effectiveTempos.OrderBy(x => x.Tick))
        {
            long t = Math.Max(0, tick);
            if (!seenTempoTicks.Add(t)) continue;
            double bpm = Math.Clamp(bpmRaw, 20.0, 360.0);
            int usPerQuarter = (int)Math.Round(60_000_000.0 / bpm);
            metaEvents.Add(new RawMidiEvent(t, 0, [
                0xFF, 0x51, 0x03,
                (byte)((usPerQuarter >> 16) & 0xFF),
                (byte)((usPerQuarter >> 8) & 0xFF),
                (byte)(usPerQuarter & 0xFF)
            ]));
        }
        trackChunks.Add(BuildTrackChunk(metaEvents));

        foreach (var tr in tracks)
        {
            if (tr.Notes.Count == 0) continue;
            int channel = Math.Clamp(tr.Channel, 0, 15);
            var evs = new List<RawMidiEvent>(tr.Notes.Count * 2 + 4);

            if (!string.IsNullOrWhiteSpace(tr.Name))
            {
                byte[] nameBytes = Encoding.UTF8.GetBytes(tr.Name.Trim());
                var meta = new List<byte> { 0xFF, 0x03 };
                WriteVlq(meta, nameBytes.Length);
                meta.AddRange(nameBytes);
                evs.Add(new RawMidiEvent(0, 0, meta.ToArray()));
            }

            if (channel != 9)
            {
                evs.Add(new RawMidiEvent(0, 1, [(byte)(0xC0 | channel), (byte)Math.Clamp(tr.Program, 0, 127)]));
            }

            foreach (var n in tr.Notes)
            {
                if (n.Pitch < 0 || n.Pitch > 127) continue;
                long start = Math.Max(0, n.StartTick);
                long dur = Math.Max(1, n.DurationTicks);
                int vel = Math.Clamp(n.Velocity, 1, 127);

                // NoteOff (2) precedes NoteOn (3) when ticks collide
                evs.Add(new RawMidiEvent(start, 3, [(byte)(0x90 | channel), (byte)n.Pitch, (byte)vel]));
                evs.Add(new RawMidiEvent(start + dur, 2, [(byte)(0x80 | channel), (byte)n.Pitch, 0]));
            }

            if (evs.Count > 0)
            {
                trackChunks.Add(BuildTrackChunk(evs));
            }
        }

        if (trackChunks.Count <= 1)
            throw new InvalidDataException("乐谱中未包含有效音符数据。");

        using var ms = new MemoryStream();
        ms.Write("MThd"u8);
        WriteBigEndianInt32(ms, 6);
        WriteBigEndianInt16(ms, 1);
        WriteBigEndianInt16(ms, (short)trackChunks.Count);
        WriteBigEndianInt16(ms, (short)ppq);

        foreach (var chunk in trackChunks)
        {
            ms.Write("MTrk"u8);
            WriteBigEndianInt32(ms, chunk.Length);
            ms.Write(chunk);
        }
        return ms.ToArray();
    }

    public static byte[] FromToneJsJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var dataEl) && dataEl.ValueKind == JsonValueKind.Object)
        {
            root = dataEl;
        }

        int ppq = 480;
        var tempoEvents = new List<(long Tick, double Bpm)>();
        if (root.TryGetProperty("header", out var header) && header.ValueKind == JsonValueKind.Object)
        {
            if (header.TryGetProperty("ppq", out var ppqEl) && ppqEl.TryGetInt32(out int parsedPpq) && parsedPpq > 0)
                ppq = Math.Clamp(parsedPpq, 24, 32767);

            if (header.TryGetProperty("tempos", out var temposEl) && temposEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var t in temposEl.EnumerateArray())
                {
                    double bpm = t.TryGetProperty("bpm", out var bpmEl) && bpmEl.TryGetDouble(out var b) ? b : 120.0;
                    long tick = t.TryGetProperty("ticks", out var tkEl) && tkEl.TryGetInt64(out var tk) ? Math.Max(0, tk) : 0;
                    tempoEvents.Add((tick, Math.Clamp(bpm, 20.0, 360.0)));
                }
            }
        }
        if (tempoEvents.Count == 0) tempoEvents.Add((0, 120.0));
        double defaultBpm = tempoEvents[0].Bpm;

        var tracks = new List<MidiWriterTrack>();
        if (root.TryGetProperty("tracks", out var tracksEl) && tracksEl.ValueKind == JsonValueKind.Array)
        {
            int fallbackCh = 0;
            foreach (var tr in tracksEl.EnumerateArray())
            {
                if (!tr.TryGetProperty("notes", out var notesEl) || notesEl.ValueKind != JsonValueKind.Array)
                    continue;

                int channel = tr.TryGetProperty("channel", out var chEl) && chEl.TryGetInt32(out int ch)
                    ? Math.Clamp(ch, 0, 15)
                    : (fallbackCh % 15 == 9 ? (++fallbackCh % 15) : fallbackCh++ % 15);

                string name = tr.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String
                    ? (nameEl.GetString() ?? "").Trim()
                    : string.Empty;

                int prog = tr.TryGetProperty("instrument", out var instEl) && instEl.ValueKind == JsonValueKind.Object &&
                           instEl.TryGetProperty("number", out var progEl) && progEl.TryGetInt32(out int p)
                    ? Math.Clamp(p, 0, 127)
                    : 0;

                var writerTrack = new MidiWriterTrack { Name = name, Channel = channel, Program = prog };

                foreach (var n in notesEl.EnumerateArray())
                {
                    int pitch = n.TryGetProperty("midi", out var midiEl) && midiEl.TryGetInt32(out int m) ? m : -1;
                    if (pitch < 0 || pitch > 127) continue;

                    long startTick;
                    if (n.TryGetProperty("ticks", out var stEl) && stEl.TryGetInt64(out long st))
                        startTick = Math.Max(0, st);
                    else if (n.TryGetProperty("time", out var tmEl) && tmEl.TryGetDouble(out double tm))
                        startTick = Math.Max(0, (long)Math.Round(tm * defaultBpm / 60.0 * ppq));
                    else
                        continue;

                    long durTicks;
                    if (n.TryGetProperty("durationTicks", out var dtEl) && dtEl.TryGetInt64(out long dt) && dt > 0)
                        durTicks = dt;
                    else if (n.TryGetProperty("duration", out var dEl) && dEl.TryGetDouble(out double d) && d > 0)
                        durTicks = Math.Max(1, (long)Math.Round(d * defaultBpm / 60.0 * ppq));
                    else
                        durTicks = Math.Max(1, ppq / 4);

                    int velocity = 96;
                    if (n.TryGetProperty("velocity", out var vEl) && vEl.TryGetDouble(out double v))
                    {
                        velocity = v <= 1.0
                            ? Math.Clamp((int)Math.Round(v * 127.0), 1, 127)
                            : Math.Clamp((int)Math.Round(v), 1, 127);
                    }

                    writerTrack.Notes.Add(new MidiWriterNote(startTick, durTicks, pitch, velocity));
                }

                if (writerTrack.Notes.Count > 0) tracks.Add(writerTrack);
            }
        }

        return WriteStandardMidi(ppq, tempoEvents, tracks);
    }

    private static byte[] BuildTrackChunk(List<RawMidiEvent> events)
    {
        events.Sort((a, b) =>
        {
            int cmp = a.Tick.CompareTo(b.Tick);
            return cmp != 0 ? cmp : a.SortOrder.CompareTo(b.SortOrder);
        });

        var buf = new List<byte>(events.Count * 5 + 8);
        long prevTick = 0;
        foreach (var ev in events)
        {
            long delta = Math.Max(0, ev.Tick - prevTick);
            prevTick = ev.Tick;
            WriteVlq(buf, delta);
            buf.AddRange(ev.Data);
        }
        WriteVlq(buf, 0);
        buf.Add(0xFF);
        buf.Add(0x2F);
        buf.Add(0x00);
        return buf.ToArray();
    }

    private static void WriteVlq(List<byte> target, long value)
    {
        if (value < 0) value = 0;
        Span<byte> tmp = stackalloc byte[8];
        int count = 0;
        tmp[count++] = (byte)(value & 0x7F);
        value >>= 7;
        while (value > 0)
        {
            tmp[count++] = (byte)((value & 0x7F) | 0x80);
            value >>= 7;
        }
        for (int i = count - 1; i >= 0; i--)
            target.Add(tmp[i]);
    }

    private static void WriteBigEndianInt32(Stream s, int v)
    {
        s.WriteByte((byte)((v >> 24) & 0xFF));
        s.WriteByte((byte)((v >> 16) & 0xFF));
        s.WriteByte((byte)((v >> 8) & 0xFF));
        s.WriteByte((byte)(v & 0xFF));
    }

    private static void WriteBigEndianInt16(Stream s, short v)
    {
        s.WriteByte((byte)((v >> 8) & 0xFF));
        s.WriteByte((byte)(v & 0xFF));
    }
}
