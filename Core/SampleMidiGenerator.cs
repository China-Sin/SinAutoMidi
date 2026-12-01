using System.IO;
using System.Text;

namespace MidiAutoPlayer.Core;

/// <summary>
/// 生成两首公共领域内置示例 MIDI，方便首次启动立即体验与验证。
/// </summary>
public static class SampleMidiGenerator
{
    public static List<string> EnsureSamples(string targetFolder)
    {
        Directory.CreateDirectory(targetFolder);
        var created = new List<string>();

        string twinklePath = Path.Combine(targetFolder, "示例 - 小星星 (C大调).mid");
        if (!File.Exists(twinklePath))
        {
            int[] notes =
            [
                60,60,67,67,69,69,67, -1,
                65,65,64,64,62,62,60, -1,
                67,67,65,65,64,64,62, -1,
                67,67,65,65,64,64,62, -1,
                60,60,67,67,69,69,67, -1,
                65,65,64,64,62,62,60, -1
            ];
            File.WriteAllBytes(twinklePath, BuildSimpleMidi("Twinkle", 116, notes, 480));
        }
        created.Add(twinklePath);

        string canonPath = Path.Combine(targetFolder, "示例 - 卡农片段 (C大调).mid");
        if (!File.Exists(canonPath))
        {
            var events = new List<(int Pitch, int StartBeat, int DurBeats)>
            {
                // Bass progression (C G Am Em F C F G)
                (48, 0, 2), (55, 2, 2), (57, 4, 2), (52, 6, 2),
                (53, 8, 2), (48, 10, 2), (53, 12, 2), (55, 14, 2),
                // Melody
                (76, 0, 2), (74, 2, 2), (72, 4, 2), (71, 6, 2),
                (69, 8, 2), (67, 10, 2), (69, 12, 2), (71, 14, 2),
                // Variation
                (72, 16, 1), (76, 17, 1), (79, 18, 1), (74, 19, 1),
                (72, 20, 1), (76, 21, 1), (71, 22, 1), (74, 23, 1),
                (69, 24, 1), (72, 25, 1), (67, 26, 1), (72, 27, 1),
                (69, 28, 1), (77, 29, 1), (74, 30, 2),
                (48, 16, 2), (55, 18, 2), (57, 20, 2), (52, 22, 2),
                (53, 24, 2), (48, 26, 2), (53, 28, 2), (55, 30, 2),
                (72, 32, 4), (60, 32, 4), (48, 32, 4)
            };
            File.WriteAllBytes(canonPath, BuildPolyMidi("Canon Demo", 100, events, 480));
        }
        created.Add(canonPath);

        return created;
    }

    public static byte[] BuildSimpleMidi(string trackName, int bpm, int[] notes, int tpqn)
    {
        var evs = new List<(int Pitch, int StartBeat, int DurBeats)>();
        for (int i = 0; i < notes.Length; i++)
        {
            if (notes[i] >= 0) evs.Add((notes[i], i, 1));
        }
        return BuildPolyMidi(trackName, bpm, evs, tpqn);
    }

    public static byte[] BuildPolyMidi(string trackName, int bpm, List<(int Pitch, int StartBeat, int DurBeats)> notes, int tpqn)
    {
        var trackEvents = new List<(long Tick, byte[] Data)>();
        int usPerQuarter = 60_000_000 / Math.Max(20, bpm);

        // Track name
        var nameBytes = Encoding.UTF8.GetBytes(trackName);
        var nameMeta = new List<byte> { 0xFF, 0x03 };
        WriteVlq(nameMeta, nameBytes.Length);
        nameMeta.AddRange(nameBytes);
        trackEvents.Add((0, nameMeta.ToArray()));

        // Tempo
        trackEvents.Add((0, [0xFF, 0x51, 0x03, (byte)((usPerQuarter >> 16) & 0xFF), (byte)((usPerQuarter >> 8) & 0xFF), (byte)(usPerQuarter & 0xFF)]));

        foreach (var (pitch, startBeat, durBeats) in notes)
        {
            long sTick = (long)startBeat * tpqn;
            long eTick = sTick + Math.Max(1, durBeats) * tpqn - 20;
            trackEvents.Add((sTick, [0x90, (byte)pitch, 96]));
            trackEvents.Add((eTick, [0x80, (byte)pitch, 0]));
        }

        trackEvents.Sort((a, b) => a.Tick.CompareTo(b.Tick));

        var trackBytes = new List<byte>();
        long lastTick = 0;
        foreach (var (tick, bytes) in trackEvents)
        {
            WriteVlq(trackBytes, tick - lastTick);
            trackBytes.AddRange(bytes);
            lastTick = tick;
        }
        WriteVlq(trackBytes, 0);
        trackBytes.AddRange([0xFF, 0x2F, 0x00]);

        using var ms = new MemoryStream();
        ms.Write("MThd"u8);
        WriteUInt32BE(ms, 6);
        WriteUInt16BE(ms, 0);
        WriteUInt16BE(ms, 1);
        WriteUInt16BE(ms, (ushort)tpqn);

        ms.Write("MTrk"u8);
        WriteUInt32BE(ms, (uint)trackBytes.Count);
        ms.Write(trackBytes.ToArray());
        return ms.ToArray();
    }

    private static void WriteVlq(List<byte> buf, long value)
    {
        if (value < 0) value = 0;
        var tmp = new byte[4];
        int n = 0;
        tmp[n++] = (byte)(value & 0x7F);
        value >>= 7;
        while (value > 0 && n < 4)
        {
            tmp[n++] = (byte)((value & 0x7F) | 0x80);
            value >>= 7;
        }
        for (int i = n - 1; i >= 0; i--) buf.Add(tmp[i]);
    }

    private static void WriteUInt16BE(Stream s, ushort v)
    {
        s.WriteByte((byte)(v >> 8));
        s.WriteByte((byte)(v & 0xFF));
    }

    private static void WriteUInt32BE(Stream s, uint v)
    {
        s.WriteByte((byte)((v >> 24) & 0xFF));
        s.WriteByte((byte)((v >> 16) & 0xFF));
        s.WriteByte((byte)((v >> 8) & 0xFF));
        s.WriteByte((byte)(v & 0xFF));
    }
}
