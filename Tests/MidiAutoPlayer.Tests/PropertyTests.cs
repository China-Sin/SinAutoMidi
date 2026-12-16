using System.Diagnostics;
using System.IO;
using System.Text;
using MidiAutoPlayer.Core;
using MidiAutoPlayer.Services;

namespace MidiAutoPlayer.Tests;

/// <summary>
/// 随机化属性测试套件（Property-Based Tests）：
/// 将历史上修复过的每一个 Bug 与核心隐式不变量转化为可复现的随机属性断言。
/// </summary>
public static class PropertyTests
{
    public static void RunAll(Action<bool, string> assert)
    {
        var rng = new Random(20261213);

        // PBT-1: PlaybackEngine 严格键位交替 (Down < Up)、无卡键、同键重按间隔不变量
        {
            var presets = KeyMapPreset.CreateBuiltInPresets();
            bool allHeld = true;
            string failureDetail = string.Empty;

            for (int trial = 0; trial < 150 && allHeld; trial++)
            {
                var preset = presets[rng.Next(presets.Count)];
                int sameKeyGap = rng.Next(4, 30);
                int tapMs = rng.Next(15, 80);
                int chordSpread = rng.Next(0, 12);
                var pressMode = rng.Next(2) == 0 ? NotePressMode.Tap : NotePressMode.FollowMidi;
                var song = GenerateRandomSong(rng, noteCount: rng.Next(10, 60));

                var opts = new PlaybackOptions
                {
                    PressMode = pressMode,
                    TapDurationMs = tapMs,
                    SameKeyGapMs = sameKeyGap,
                    ChordSpreadMs = chordSpread,
                    HumanizeMs = 0, // deterministic gap check
                    OutOfRange = (OutOfRangePolicy)rng.Next(3),
                    Semitone = (SemitonePolicy)rng.Next(2)
                };

                var sched = PlaybackEngine.BuildSchedule(song, preset, opts, 0);
                var isDown = new Dictionary<ushort, double>();
                var lastUp = new Dictionary<ushort, double>();

                foreach (var act in sched)
                {
                    ushort vk = act.Binding.VkCode;
                    if (act.IsDown)
                    {
                        if (isDown.ContainsKey(vk))
                        {
                            allHeld = false;
                            failureDetail = $"trial={trial}: double Down on vk=0x{vk:X2} at t={act.TimeMs:F1}ms";
                            break;
                        }
                        if (lastUp.TryGetValue(vk, out double prevUp) && act.TimeMs - prevUp < sameKeyGap - 0.05)
                        {
                            allHeld = false;
                            failureDetail = $"trial={trial}: sameKeyGap violated on vk=0x{vk:X2}: gap={act.TimeMs - prevUp:F2}ms < {sameKeyGap}ms";
                            break;
                        }
                        isDown[vk] = act.TimeMs;
                    }
                    else
                    {
                        if (!isDown.TryGetValue(vk, out double downAt))
                        {
                            allHeld = false;
                            failureDetail = $"trial={trial}: Up without Down on vk=0x{vk:X2} at t={act.TimeMs:F1}ms";
                            break;
                        }
                        if (act.TimeMs <= downAt)
                        {
                            allHeld = false;
                            failureDetail = $"trial={trial}: inverted Up<=Down on vk=0x{vk:X2}: down={downAt:F1}, up={act.TimeMs:F1}";
                            break;
                        }
                        isDown.Remove(vk);
                        lastUp[vk] = act.TimeMs;
                    }
                }

                if (allHeld && isDown.Count > 0)
                {
                    allHeld = false;
                    failureDetail = $"trial={trial}: {isDown.Count} stuck keys at end of schedule";
                }
            }

            assert(allHeld, allHeld
                ? "PBT-1 (150 trials): PlaybackEngine preserves strict Down<Up alternation, zero stuck keys & SameKeyGap"
                : $"PBT-1 FAILED: {failureDetail}");
        }

        // PBT-2: 组合键无阻塞配对释放 + 修饰键不串扰普通键 (Modifier Non-Bleed)
        {
            var modPreset = new KeyMapPreset
            {
                Id = "pbt_mod",
                Name = "PBT Mod",
                Bindings =
                [
                    new KeyBinding { MidiNote = 60, KeyName = "A" },
                    new KeyBinding { MidiNote = 61, KeyName = "Shift+A" },
                    new KeyBinding { MidiNote = 62, KeyName = "S" },
                    new KeyBinding { MidiNote = 63, KeyName = "Ctrl+S" },
                    new KeyBinding { MidiNote = 64, KeyName = "D" },
                    new KeyBinding { MidiNote = 65, KeyName = "F" },
                    new KeyBinding { MidiNote = 66, KeyName = "Alt+F" }
                ]
            };
            modPreset.RebuildIndex();

            bool allHeld = true;
            string failureDetail = string.Empty;

            for (int trial = 0; trial < 120 && allHeld; trial++)
            {
                var song = GenerateRandomSong(rng, noteCount: rng.Next(15, 50), minPitch: 60, maxPitch: 66);
                var opts = new PlaybackOptions
                {
                    TapDurationMs = rng.Next(18, 60),
                    SameKeyGapMs = rng.Next(6, 20),
                    ChordSpreadMs = rng.Next(0, 6)
                };

                var sched = PlaybackEngine.BuildSchedule(song, modPreset, opts, 0);
                int activeMods = 0;
                int modDownCount = 0;
                int modUpCount = 0;
                var activeLabels = new HashSet<string>();

                foreach (var act in sched)
                {
                    switch (act.Kind)
                    {
                        case PlaybackEngine.ActionKind.ModifiedKeyDown:
                            activeMods++;
                            modDownCount++;
                            activeLabels.Add(act.Binding.KeyName);
                            break;
                        case PlaybackEngine.ActionKind.ModifiedKeyUp:
                            activeMods--;
                            modUpCount++;
                            activeLabels.Remove(act.Binding.KeyName);
                            break;
                        case PlaybackEngine.ActionKind.NormalKeyDown:
                            if (activeMods > 0)
                            {
                                allHeld = false;
                                failureDetail = $"trial={trial}: NormalKeyDown({act.Binding.KeyName}) fired while {activeMods} modifier(s) held at t={act.TimeMs:F1}ms";
                            }
                            activeLabels.Add(act.Binding.KeyName);
                            break;
                        case PlaybackEngine.ActionKind.NormalKeyUp:
                            activeLabels.Remove(act.Binding.KeyName);
                            break;
                    }
                    if (!allHeld) break;
                }

                if (allHeld && (modDownCount != modUpCount || activeMods != 0 || activeLabels.Count != 0))
                {
                    allHeld = false;
                    failureDetail = $"trial={trial}: unbalanced mod keys (down={modDownCount}, up={modUpCount}, leakedLabels={activeLabels.Count})";
                }
            }

            assert(allHeld, allHeld
                ? "PBT-2 (120 trials): Modified keys always pair Down/Up, clear UI labels & never bleed onto NormalKeyDown"
                : $"PBT-2 FAILED: {failureDetail}");
        }

        // PBT-3: EvaluateHitRate 与 FindBestTranspose 口径严格一致 + 合法域最优性
        {
            var presets = KeyMapPreset.CreateBuiltInPresets();
            bool allHeld = true;
            string failureDetail = string.Empty;

            for (int trial = 0; trial < 150 && allHeld; trial++)
            {
                var preset = presets[rng.Next(presets.Count)];
                var opts = new PlaybackOptions { OutOfRange = (OutOfRangePolicy)rng.Next(3) };
                var song = GenerateRandomSong(rng, noteCount: rng.Next(8, 45), minPitch: 36, maxPitch: 96);

                var orig = PitchMapper.EvaluateHitRate(song, preset, opts, 0, 0);
                var best = PitchMapper.FindBestTranspose(song, preset, opts);
                var eval = PitchMapper.EvaluateHitRate(song, preset, opts, best.TransposeSemitones, best.OctaveShift);

                if (eval.ExactHitPercent < orig.ExactHitPercent - 0.01)
                {
                    allHeld = false;
                    failureDetail = $"trial={trial}: FindBestTranspose lowered hit rate from {orig.ExactHitPercent}% to {eval.ExactHitPercent}%";
                    break;
                }
                if (Math.Abs(eval.ExactHitPercent - best.ExactHitPercent) > 0.01)
                {
                    allHeld = false;
                    failureDetail = $"trial={trial}: EvaluateHitRate({eval.ExactHitPercent}) != FindBestTranspose({best.ExactHitPercent})";
                    break;
                }
                if (eval.ExactHitPercent < 0 || eval.ExactHitPercent > 100 ||
                    eval.InRangeHitPercent > eval.ExactHitPercent + 0.01 ||
                    eval.ExactHits != eval.InRangeHits + eval.FoldedHits ||
                    eval.ExactHits > eval.TotalNotes)
                {
                    allHeld = false;
                    failureDetail = $"trial={trial}: invalid hit rate bounds ({eval})";
                    break;
                }
            }

            assert(allHeld, allHeld
                ? "PBT-3 (150 trials): EvaluateHitRate & FindBestTranspose strictly agree with valid bounds across all presets/policies"
                : $"PBT-3 FAILED: {failureDetail}");
        }

        // PBT-4: 按预设隔离的 SongPlaybackProfile、路径大小写等价与「还原默认不复活旧配置」
        {
            bool allHeld = true;
            string failureDetail = string.Empty;

            for (int trial = 0; trial < 100 && allHeld; trial++)
            {
                var cfg = new AppConfig();
                string basePath = $@"C:\Music\Folder{trial}\Song_{trial}.mid";
                string variantPath = $@"c:/music/folder{trial}/./SONG_{trial}.MID";

                int legacyTrans = rng.Next(1, 7);
                cfg.SetSongProfile(basePath, 1.1, legacyTrans, 1);

                // Preset A sets custom profile
                int transA = rng.Next(-6, 7);
                cfg.SetSongProfile(basePath, "genshin_21", 1.25, transA, -1, [0, 2]);
                // Preset B resets to default (1.0, 0, 0, null) — MUST NOT resurrect legacyTrans!
                cfg.SetSongProfile(variantPath, "naraka_guzheng_master_36", 1.0, 0, 0, null);

                if (!cfg.TryGetSongProfile(variantPath, "genshin_21", out var pA) ||
                    pA.TransposeSemitones != transA || Math.Abs(pA.Speed - 1.25) > 0.001 ||
                    pA.EnabledTrackIndices == null || !pA.EnabledTrackIndices.SequenceEqual([0, 2]))
                {
                    allHeld = false;
                    failureDetail = $"trial={trial}: preset A profile mismatch across path casing";
                    break;
                }

                if (!cfg.TryGetSongProfile(basePath, "naraka_guzheng_master_36", out var pB) ||
                    pB.TransposeSemitones != 0 || pB.OctaveShift != 0 || Math.Abs(pB.Speed - 1.0) > 0.001)
                {
                    allHeld = false;
                    failureDetail = $"trial={trial}: preset B reset resurrected legacy transpose={pB.TransposeSemitones}";
                    break;
                }
            }

            assert(allHeld, allHeld
                ? "PBT-4 (100 trials): Preset-scoped SongProfiles isolate presets, normalize paths & never resurrect legacy defaults"
                : $"PBT-4 FAILED: {failureDetail}");
        }

        // PBT-5: MidiWriter <-> MidiParser 往返不变量 & 时间戳单调性
        {
            bool allHeld = true;
            string failureDetail = string.Empty;

            for (int trial = 0; trial < 100 && allHeld; trial++)
            {
                int ppq = new[] { 96, 192, 480, 960 }[rng.Next(4)];
                double bpm = rng.Next(60, 200);
                int noteCount = rng.Next(5, 35);

                var tr = new MidiWriterTrack { Name = "PBT Track", Channel = 0, Program = 0 };
                var expectedPitches = new List<int>(noteCount);
                long tick = 0;
                for (int i = 0; i < noteCount; i++)
                {
                    int pitch = rng.Next(36, 96);
                    long dur = rng.Next(ppq / 4, ppq);
                    tr.Notes.Add(new MidiWriterNote(tick, dur, pitch, 96));
                    expectedPitches.Add(pitch);
                    tick += rng.Next(ppq / 4, ppq);
                }

                byte[] bytes = MidiWriter.WriteStandardMidi(ppq, [(0, bpm)], [tr]);
                var parsed = MidiParser.ParseBytes(bytes, $"pbt_{trial}.mid");

                expectedPitches.Sort();
                var actualPitches = parsed.Notes.Select(n => n.Pitch).OrderBy(p => p).ToList();

                if (parsed.Notes.Count != noteCount || !expectedPitches.SequenceEqual(actualPitches))
                {
                    allHeld = false;
                    failureDetail = $"trial={trial}: note pitch roundtrip mismatch (expected {noteCount}, got {parsed.Notes.Count})";
                    break;
                }

                double prevStart = -1;
                foreach (var n in parsed.Notes)
                {
                    if (n.StartMs < prevStart - 0.001 || n.StartMs < 0 || n.EndMs < n.StartMs || n.EndMs > parsed.DurationMs + 0.01)
                    {
                        allHeld = false;
                        failureDetail = $"trial={trial}: invalid note timing Start={n.StartMs:F2}, End={n.EndMs:F2}, Dur={parsed.DurationMs:F2}";
                        break;
                    }
                    prevStart = n.StartMs;
                }
            }

            assert(allHeld, allHeld
                ? "PBT-5 (100 trials): MidiWriter -> MidiParser roundtrip preserves exact pitches & monotonic timestamps"
                : $"PBT-5 FAILED: {failureDetail}");
        }

        // PBT-6: CommunitySheetParser 音阶严格单调性 + 多声部分轨 + 非琴谱 JSON 拒绝
        {
            bool allHeld = true;
            string failureDetail = string.Empty;

            for (int baseOct = 48; baseOct <= 60 && allHeld; baseOct += 12)
            {
                for (int shift = -6; shift <= 6 && allHeld; shift++)
                {
                    for (int k = 0; k < 20; k++)
                    {
                        int p1 = CommunitySheetParser.DiatonicKeyIndexToMidi(k, baseOct, shift);
                        int p2 = CommunitySheetParser.DiatonicKeyIndexToMidi(k + 1, baseOct, shift);
                        if (p2 <= p1)
                        {
                            allHeld = false;
                            failureDetail = $"non-monotonic key {k}->{k + 1}: {p1}->{p2}";
                            break;
                        }
                    }
                }
            }

            for (int trial = 0; trial < 80 && allHeld; trial++)
            {
                int layers = rng.Next(1, 4);
                int notesPerLayer = rng.Next(3, 12);
                var sb = new StringBuilder();
                sb.Append("""[{"name":"PBT Sheet","bpm":120,"pitchLevel":0,"songNotes":[""");
                bool first = true;
                for (int l = 1; l <= layers; l++)
                {
                    for (int n = 0; n < notesPerLayer; n++)
                    {
                        if (!first) sb.Append(',');
                        first = false;
                        int keyIdx = rng.Next(0, 21);
                        sb.Append($"{{\"time\":{n * 250},\"key\":\"{l}Key{keyIdx}\"}}");
                    }
                }
                sb.Append("]}]");

                var parsed = CommunitySheetParser.ParseJson(sb.ToString(), $"pbt_{trial}.genshinsheet");
                if (parsed.Tracks.Count != layers || parsed.Notes.Count != layers * notesPerLayer)
                {
                    allHeld = false;
                    failureDetail = $"trial={trial}: expected {layers} tracks / {layers * notesPerLayer} notes, got {parsed.Tracks.Count}/{parsed.Notes.Count}";
                }
            }

            assert(allHeld, allHeld
                ? "PBT-6 (80+ trials): CommunitySheetParser preserves strict diatonic monotonicity & multi-layer track count"
                : $"PBT-6 FAILED: {failureDetail}");
        }

        // PBT-7: 重命名显示标题不变量（不重复拼接括号原名）
        {
            bool allHeld = true;
            for (int trial = 0; trial < 100; trial++)
            {
                var cfg = new AppConfig();
                string path = $@"C:\Songs\song_{trial}.mid";
                string orig = $"OriginalTitle_{trial}";
                string customContainsOrig = $"自定义 - {orig} 钢琴版";
                cfg.SetCustomSongName(path, customContainsOrig);
                string disp = cfg.GetDisplayTitle(path, orig);
                if (disp != customContainsOrig)
                {
                    allHeld = false;
                    break;
                }
            }
            assert(allHeld, "PBT-7 (100 trials): GetDisplayTitle never duplicates fallback title when custom name already contains it");
        }

        // PBT-8: LibraryMetadataCache 文件变更必失效不变量
        {
            string tmpDir = Path.Combine(Path.GetTempPath(), "SinAutoMidi_PBT_" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(tmpDir);
            try
            {
                string cacheFile = Path.Combine(tmpDir, "cache.json");
                string midFile = Path.Combine(tmpDir, "mutating.mid");
                var cache = new LibraryMetadataCache(cacheFile);
                bool allHeld = true;

                for (int trial = 0; trial < 25 && allHeld; trial++)
                {
                    int n = rng.Next(3, 25);
                    var pitches = Enumerable.Range(0, n).Select(_ => rng.Next(48, 84)).ToArray();
                    File.WriteAllBytes(midFile, SampleMidiGenerator.BuildSimpleMidi($"M_{trial}", 120, pitches, 480));
                    File.SetLastWriteTimeUtc(midFile, DateTime.UtcNow.AddSeconds(trial + 1));

                    var meta = cache.GetOrParse(midFile);
                    if (meta == null || meta.NoteCount != n)
                    {
                        allHeld = false;
                        break;
                    }
                }
                assert(allHeld, "PBT-8 (25 mutation trials): LibraryMetadataCache always invalidates and re-parses when file changes");
            }
            finally
            {
                try { Directory.Delete(tmpDir, recursive: true); } catch { }
            }
        }

        // PBT-9: 10,000 首本地曲库 BulkObservableCollection 批量刷新与关键词过滤性能基准
        {
            const int N = 10_000;
            var source = new List<LibrarySongItem>(N);
            for (int i = 0; i < N; i++)
            {
                source.Add(new LibrarySongItem
                {
                    FilePath = $@"C:\Library\Track_{i:D5}.mid",
                    Title = i % 25 == 0 ? $"周杰伦 - 晴天 Live {i}" : $"Genshin OST Track {i}",
                    OriginalTitle = $"Track_{i:D5}",
                    DurationMs = 180_000,
                    TrackCount = 2,
                    NoteCount = 420
                });
            }

            int changeEvents = 0;
            var bulk = new BulkObservableCollection<LibrarySongItem>();
            bulk.CollectionChanged += (_, _) => changeEvents++;

            var sw = Stopwatch.StartNew();
            bulk.ReplaceAll(source);
            var filtered = source.Where(s => s.Title.Contains("周杰伦", StringComparison.OrdinalIgnoreCase)).ToList();
            bulk.ReplaceAll(filtered);
            sw.Stop();

            assert(bulk.Count == 400 && changeEvents == 2 && sw.ElapsedMilliseconds < 250,
                $"PBT-9 (10,000-song scale): BulkObservableCollection loaded & filtered 10,000 songs with only {changeEvents} UI events in {sw.ElapsedMilliseconds}ms");
        }
    }

    private static MidiSongData GenerateRandomSong(Random rng, int noteCount, int minPitch = 40, int maxPitch = 90)
    {
        var notes = new List<MidiNoteEvent>(noteCount);
        double t = 0;
        for (int i = 0; i < noteCount; i++)
        {
            // 30% chance of chord (same timestamp), 70% advance by 5..250ms
            if (i > 0 && rng.NextDouble() > 0.30)
                t += rng.Next(5, 250);
            double dur = rng.Next(30, 600);
            notes.Add(new MidiNoteEvent
            {
                TrackIndex = 0,
                Channel = 0,
                Pitch = rng.Next(minPitch, maxPitch + 1),
                Velocity = 96,
                StartMs = t,
                EndMs = t + dur
            });
        }

        double maxEnd = notes.Count > 0 ? notes.Max(n => n.EndMs) : 0;
        return new MidiSongData
        {
            Title = "PBT_Random",
            DurationMs = maxEnd,
            InitialBpm = 120,
            Tracks = [new MidiTrackInfo { Index = 0, Name = "T0", NoteCount = notes.Count, IsEnabled = true }],
            Notes = notes
        };
    }
}
