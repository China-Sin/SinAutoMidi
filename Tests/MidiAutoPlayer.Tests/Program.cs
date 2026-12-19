using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using MidiAutoPlayer.Core;
using MidiAutoPlayer.Services;

int passed = 0;
int failed = 0;

void Assert(bool cond, string name)
{
    if (cond)
    {
        Console.WriteLine($"[PASS] {name}");
        passed++;
    }
    else
    {
        Console.WriteLine($"[FAIL] {name}");
        failed++;
    }
}

// 1. Built-in presets validation
var presets = KeyMapPreset.CreateBuiltInPresets();
Assert(presets.Count == 5, $"5 built-in presets loaded (got {presets.Count})");
Assert(presets.Single(p => p.Id == "genshin_21").Bindings.Count == 21, "genshin_21 has 21 bindings");
Assert(presets.Single(p => p.Id == "genshin_woyanisha_14").Bindings.Count == 14, "genshin_woyanisha_14 has 14 bindings");
Assert(presets.Single(p => p.Id == "naraka_21").Bindings.Count == 21, "naraka_21 (永劫古筝 21键) has 21 bindings");
var master36 = presets.Single(p => p.Id == "naraka_guzheng_master_36");
Assert(master36.Bindings.Count == 36, "naraka_guzheng_master_36 (永劫古筝大师 36键) has 36 bindings");
Assert(master36.Bindings.All(b => !b.Shift && !b.Ctrl && !b.Alt) && master36.Bindings.Select(b => b.VkCode).Distinct().Count() == 36,
    "naraka_guzheng_master_36 has 36 distinct modifier-free physical keys");
Assert(master36.TryGetBinding(48, out var m48) && m48.KeyName == "Z" &&
       master36.TryGetBinding(49, out var m49) && m49.KeyName == "S" &&
       master36.TryGetBinding(60, out var m60) && m60.KeyName == "," &&
       master36.TryGetBinding(61, out var m61) && m61.KeyName == "L" &&
       master36.TryGetBinding(63, out var m63) && m63.KeyName == ";" &&
       master36.TryGetBinding(64, out var m64) && m64.KeyName == "/" &&
       master36.TryGetBinding(65, out var m65) && m65.KeyName == "Q" &&
       master36.TryGetBinding(66, out var m66) && m66.KeyName == "2" &&
       master36.TryGetBinding(72, out var m72) && m72.KeyName == "T" &&
       master36.TryGetBinding(73, out var m73) && m73.KeyName == "6" &&
       master36.TryGetBinding(82, out var m82) && m82.KeyName == "-" &&
       master36.TryGetBinding(83, out var m83) && m83.KeyName == "[",
    "naraka_guzheng_master_36 matches all official Naraka Guzheng Master screenshot keys");
Assert(presets.Single(p => p.Id == "universal_36_keys").Bindings.Count == 36, "universal_36_keys has 36 bindings");
Assert(presets.All(p => p.Bindings.All(b => b.VkCode != 0)), "All preset bindings have valid non-zero VK codes");

// 2. KeySpec parsing
Assert(KeyBinding.TryParseKeySpec("Shift+q", out var vk1, out var s1, out var c1, out var a1, out var n1) && vk1 == 'Q' && s1 && !c1 && !a1 && n1 == "Shift+Q", "Parse Shift+q");
Assert(KeyBinding.TryParseKeySpec("ctrl+alt+h", out var vk2, out var s2, out var c2, out var a2, out var n2) && vk2 == 'H' && !s2 && c2 && a2 && n2 == "Ctrl+Alt+H", "Parse ctrl+alt+h");
Assert(!KeyBinding.TryParseKeySpec("BadMod+Q", out _, out _, out _, out _, out _), "Reject invalid modifier");

// 3. MIDI parser: sample MIDI generation & parsing
var midiBytes = SampleMidiGenerator.BuildSimpleMidi("TestCSharp", 120, [61, 63, 65, 66, 68, 70, 72, 73], 480);
var song = MidiParser.ParseBytes(midiBytes, "test.mid");
Assert(song.Notes.Count == 8, $"Parsed 8 notes (got {song.Notes.Count})");
Assert(Math.Abs(song.InitialBpm - 120.0) < 0.2, $"BPM is 120 (got {song.InitialBpm})");
Assert(Math.Abs(song.Notes[1].StartMs - 500.0) < 2.0, $"2nd quarter note at 500ms (got {song.Notes[1].StartMs})");

// 4. Smart Auto-Transpose: C# major (61,63,65,66,68,70,72,73) -> shift -1 -> C major (60,62,64,65,67,69,71,72) = 100% hit on 21-key!
var genshin21 = presets.Single(p => p.Id == "genshin_21");
var best = PitchMapper.FindBestTranspose(song, genshin21, new PlaybackOptions());
Assert(best.TransposeSemitones == -1 && best.OctaveShift == 0 && Math.Abs(best.ExactHitPercent - 100.0) < 0.1,
    $"Smart transpose C#->C yields -1 semitone, 100% hit (got trans={best.TransposeSemitones}, oct={best.OctaveShift}, pct={best.ExactHitPercent})");

// 5. Out-of-range mapping policies
var foldOpts = new PlaybackOptions { OutOfRange = OutOfRangePolicy.FoldOctave };
var mappedLow = PitchMapper.MapNote(36, genshin21, foldOpts); // C2 -> folds to C3 (48 -> Z)
Assert(mappedLow != null && mappedLow.KeyName == "Z", $"FoldOctave C2 -> Z (got {mappedLow?.KeyName})");
var ignoreOpts = new PlaybackOptions { OutOfRange = OutOfRangePolicy.Ignore };
Assert(PitchMapper.MapNote(36, genshin21, ignoreOpts) == null, "OutOfRange Ignore drops C2");

// 6. Custom Shift preset maps C#4 (61) -> Shift+A & non-blocking schedule emits both Down and Up
var customShiftPreset = new KeyMapPreset
{
    Id = "custom_shift_test",
    Name = "Custom Shift Test",
    Bindings =
    [
        new KeyBinding { MidiNote = 60, KeyName = "A" },
        new KeyBinding { MidiNote = 61, KeyName = "Shift+A" },
        new KeyBinding { MidiNote = 64, KeyName = "D" },
        new KeyBinding { MidiNote = 67, KeyName = "G" }
    ]
};
customShiftPreset.RebuildIndex();
var sharpMap = PitchMapper.MapNote(61, customShiftPreset, new PlaybackOptions());
Assert(sharpMap != null && sharpMap.Shift && sharpMap.KeyName == "Shift+A", $"Custom Shift preset C#4 -> Shift+A (got {sharpMap?.KeyName})");

// 6a. PlaybackEngine.BuildSchedule: modified keys emit Up event, chord spread works, A-B loop filters window
var chordSong = new MidiSongData
{
    Title = "ChordAndModTest",
    DurationMs = 2000,
    Notes =
    [
        new MidiNoteEvent { TrackIndex = 0, Channel = 0, Pitch = 61, Velocity = 100, StartMs = 100, EndMs = 300 },
        new MidiNoteEvent { TrackIndex = 0, Channel = 0, Pitch = 64, Velocity = 100, StartMs = 100, EndMs = 300 },
        new MidiNoteEvent { TrackIndex = 0, Channel = 0, Pitch = 67, Velocity = 100, StartMs = 100, EndMs = 300 },
        new MidiNoteEvent { TrackIndex = 0, Channel = 0, Pitch = 60, Velocity = 100, StartMs = 1500, EndMs = 1700 }
    ]
};
var schedOpts = new PlaybackOptions { ChordSpreadMs = 6, LoopStartMs = 0, LoopEndMs = 1000, SameKeyGapMs = 18 };
var sched = PlaybackEngine.BuildSchedule(chordSong, customShiftPreset, schedOpts, 0);
Assert(sched.Any(a => a.Kind == PlaybackEngine.ActionKind.ModifiedKeyDown) &&
       sched.Any(a => a.Kind == PlaybackEngine.ActionKind.ModifiedKeyUp),
    "PlaybackEngine schedules both ModifiedKeyDown and ModifiedKeyUp (non-blocking & clears UI badge)");
var chordDowns = sched.Where(a => a.IsDown).OrderBy(a => a.TimeMs).ToList();
Assert(chordDowns.Count == 3 && Math.Abs((chordDowns[1].TimeMs - chordDowns[0].TimeMs) - 6.0) < 0.01 &&
       Math.Abs((chordDowns[2].TimeMs - chordDowns[1].TimeMs) - 6.0) < 0.01,
    $"ChordSpreadMs=6 spreads 3 simultaneous notes by 6ms each and A-B loop excludes 1500ms note (got {chordDowns.Count} downs)");

// 6a2. MidiPreviewEngine.BuildPreviewSchedule: Mapped vs Original
var previewMapped = MidiPreviewEngine.BuildPreviewSchedule(chordSong, genshin21, new PlaybackOptions(), MidiPreviewMode.Mapped, 0);
var previewOrig = MidiPreviewEngine.BuildPreviewSchedule(chordSong, genshin21, new PlaybackOptions(), MidiPreviewMode.Original, 0);
Assert(previewMapped.Any(a => a.IsNoteOn && a.Pitch == 60) && !previewMapped.Any(a => a.IsNoteOn && a.Pitch == 61),
    "MidiPreviewEngine Mapped mode snaps C#4(61) to C4(60) on 21-key preset");
Assert(previewOrig.Any(a => a.IsNoteOn && a.Pitch == 61),
    "MidiPreviewEngine Original mode preserves C#4(61)");

// 6a3. Preset-scoped SongPlaybackProfile + Track persistence + legacy fallback
var profCfg = new AppConfig();
profCfg.SetSongProfile(@"C:\Music\demo.mid", "genshin_21", 1.15, -2, 1, [0, 2]);
profCfg.SetSongProfile(@"C:\Music\demo.mid", "naraka_guzheng_master_36", 1.0, 0, 0, [0]);
Assert(profCfg.TryGetSongProfile(@"C:\Music\demo.mid", "genshin_21", out var pGen) &&
       Math.Abs(pGen.Speed - 1.15) < 0.001 && pGen.TransposeSemitones == -2 && pGen.OctaveShift == 1 &&
       pGen.EnabledTrackIndices != null && pGen.EnabledTrackIndices.SequenceEqual([0, 2]),
    "Preset-scoped SongPlaybackProfile saves speed/transpose/octave/tracks per preset");
Assert(profCfg.TryGetSongProfile(@"C:\Music\demo.mid", "naraka_guzheng_master_36", out var pNar) &&
       pNar.TransposeSemitones == 0 && pNar.EnabledTrackIndices != null && pNar.EnabledTrackIndices.SequenceEqual([0]),
    "Different preset stores independent SongPlaybackProfile for the same song");
profCfg.SetSongProfile(@"C:\Music\legacy.mid", 0.9, 3, -1);
Assert(profCfg.TryGetSongProfile(@"C:\Music\legacy.mid", "genshin_21", out var pLeg) && pLeg.TransposeSemitones == 3,
    "Preset-scoped lookup falls back cleanly to legacy SongProfiles");

// 6b. Unified EvaluateHitRate consistency with FindBestTranspose (FoldOctave & Ignore)
var mixedNotes = new[] { 39, 51, 63, 67, 70, 75 }; // Eb2, Eb3, Eb4, G4, Bb4, Eb5 -> transpose -3 => C2, C3, C4, E4, G4, C5 (100% under FoldOctave, 83.3% in-range)
var mixedSong = MidiParser.ParseBytes(SampleMidiGenerator.BuildSimpleMidi("EbBallad", 76, mixedNotes, 480), "eb.mid");
var foldBefore = PitchMapper.EvaluateHitRate(mixedSong, genshin21, foldOpts);
var foldBest = PitchMapper.FindBestTranspose(mixedSong, genshin21, foldOpts);
var foldAfter = PitchMapper.EvaluateHitRate(mixedSong, genshin21, foldOpts, foldBest.TransposeSemitones, foldBest.OctaveShift);
Assert(foldBefore.ExactHitPercent < 50.0 && Math.Abs(foldAfter.ExactHitPercent - foldBest.ExactHitPercent) < 0.01 && foldAfter.ExactHitPercent == 100.0,
    $"EvaluateHitRate & FindBestTranspose match identically under FoldOctave (before={foldBefore.ExactHitPercent}%, best={foldBest.ExactHitPercent}%, after={foldAfter.ExactHitPercent}%)");

var ignoreBest = PitchMapper.FindBestTranspose(mixedSong, genshin21, ignoreOpts);
var ignoreAfter = PitchMapper.EvaluateHitRate(mixedSong, genshin21, ignoreOpts, ignoreBest.TransposeSemitones, ignoreBest.OctaveShift);
Assert(Math.Abs(ignoreAfter.ExactHitPercent - ignoreBest.ExactHitPercent) < 0.01 && ignoreAfter.FoldedHits == 0,
    $"EvaluateHitRate & FindBestTranspose match identically under OutOfRange.Ignore (best={ignoreBest.ExactHitPercent}%, after={ignoreAfter.ExactHitPercent}%)");

// 6c. Regression: 14-key Woyanisha + 100% C-major song with low octave notes MUST NEVER lower hit rate to 96% G-major!
var woyanisha14 = presets.Single(p => p.Id == "genshin_woyanisha_14");
var ruuLikeNotes = new[] { 48, 50, 52, 53, 55, 57, 59, 60, 62, 64, 65, 67, 69, 71, 72, 74, 76, 77, 79, 81, 83 };
var ruuLikeSong = MidiParser.ParseBytes(SampleMidiGenerator.BuildSimpleMidi("RuuLike100", 71, ruuLikeNotes, 480), "ruu.mid");
var ruuOrig = PitchMapper.EvaluateHitRate(ruuLikeSong, woyanisha14, foldOpts, 0, 0);
var ruuBest = PitchMapper.FindBestTranspose(ruuLikeSong, woyanisha14, foldOpts);
Assert(ruuOrig.ExactHitPercent == 100.0 && ruuBest.ExactHitPercent == 100.0 && ruuBest.TransposeSemitones == 0,
    $"SmartTranspose on 14-key Woyanisha never degrades 100% C-major song (orig={ruuOrig.ExactHitPercent}%, best={ruuBest.ExactHitPercent}%, trans={ruuBest.TransposeSemitones}, oct={ruuBest.OctaveShift})");

var defaultAutoCfg = new AppConfig();
Assert(!defaultAutoCfg.AutoSmartTransposeBelowThreshold && defaultAutoCfg.SmartTransposeThresholdPercent == 85,
    $"AppConfig auto smart transpose defaults clean (enabled={defaultAutoCfg.AutoSmartTransposeBelowThreshold}, threshold={defaultAutoCfg.SmartTransposeThresholdPercent}%)");

// 7. Sustain pedal CC64 + Tempo change + Drum channel test
byte[] customMidi = BuildMultiFeatureMidi();
var s2Song = MidiParser.ParseBytes(customMidi, "multi.mid");
Assert(s2Song.Notes.Count == 3, $"Multi-feature MIDI parsed 3 notes (got {s2Song.Notes.Count})");
Assert(s2Song.Notes[0].DurationMs > 950, $"CC64 sustain extended note duration to ~1000ms (got {s2Song.Notes[0].DurationMs:F1}ms)");
// After beat 2 (tick 960, 1000ms at 120bpm), tempo switches to 60bpm (1000ms/beat), so beat 3 (tick 1440) starts at 2000ms!
Assert(Math.Abs(s2Song.Notes[1].StartMs - 2000.0) < 5.0, $"Mid-song tempo change (120->60 BPM) placed note at 2000ms (got {s2Song.Notes[1].StartMs:F1}ms)");
Assert(s2Song.Notes[2].IsDrum, "Channel 10 (index 9) detected as drum note");
Assert(s2Song.Tracks.Count == 2 && s2Song.Tracks.Any(t => t.IsDrumOnly && !t.IsEnabled),
    $"Format 0 multi-channel MIDI splits Ch0 & Ch10 drum into separate tracks (got {s2Song.Tracks.Count})");

// 7b. Single-channel wide-range piano auto L/R hand split
var wideNotes = new List<int>();
for (int i = 0; i < 20; i++) { wideNotes.Add(48 + (i % 7)); wideNotes.Add(72 + (i % 7)); }
var wideBytes = SampleMidiGenerator.BuildSimpleMidi("WidePiano", 120, wideNotes.ToArray(), 480);
var wideSong = MidiParser.ParseBytes(wideBytes, "wide.mid");
Assert(wideSong.Tracks.Count == 2 && wideSong.Tracks[0].Name.Contains("右手") && wideSong.Tracks[1].Name.Contains("左手"),
    $"Wide-range single-channel piano auto-splits into Right/Left hands (got {wideSong.Tracks.Count} tracks: {string.Join(" | ", wideSong.Tracks.Select(t => t.DisplayName))})");

// 8. CredentialVault DPAPI roundtrip
string sampleSecret = "ghp_TestSecretToken_1234567890";
string protectedSecret = CredentialVault.Protect(sampleSecret);
Assert(protectedSecret.StartsWith("dpapi:", StringComparison.Ordinal) && !protectedSecret.Contains(sampleSecret),
    "CredentialVault protects secret into dpapi:<base64> ciphertext");
Assert(CredentialVault.Unprotect(protectedSecret) == sampleSecret,
    "CredentialVault unprotects secret back to exact plaintext");
Assert(CredentialVault.Protect("") == "" && CredentialVault.Unprotect("") == "",
    "CredentialVault handles empty strings cleanly");

// 8b. Favorites persistence & path normalization tests
var favCfg = new AppConfig();
string fakeFavPath = Path.Combine(Path.GetTempPath(), "SubDir", "..", "FavSong.mid");
string fakeFavNorm = Path.GetFullPath(fakeFavPath);
Assert(!favCfg.IsFavorite(fakeFavPath), "Song is initially not favorited");
Assert(favCfg.ToggleFavorite(fakeFavPath) && favCfg.IsFavorite(fakeFavNorm.ToLowerInvariant()),
    "ToggleFavorite adds normalized path and matches case-insensitively");
Assert(!favCfg.AddFavorite(fakeFavNorm.ToUpperInvariant()) && favCfg.FavoritePaths.Count == 1,
    "AddFavorite prevents duplicate entries across path casing");
Assert(!favCfg.ToggleFavorite(fakeFavNorm) && !favCfg.IsFavorite(fakeFavPath) && favCfg.FavoritePaths.Count == 0,
    "ToggleFavorite removes song cleanly");

// 8b2. Pure Win32Clipboard roundtrip (verifying non-blocking zero-OLE copy/paste)
var swClip = System.Diagnostics.Stopwatch.StartNew();
bool clipSet = Win32Clipboard.SetText("林俊杰 - 修炼爱情 MIDI");
bool clipGot = Win32Clipboard.TryGetText(out var clipVal);
swClip.Stop();
Assert(clipSet && clipGot && clipVal == "林俊杰 - 修炼爱情 MIDI" && swClip.ElapsedMilliseconds < 500,
    $"Win32Clipboard roundtrip succeeded instantaneously ({swClip.ElapsedMilliseconds}ms, val='{clipVal}')");

// 8c. Library exclusion & disk deletion scan tests
string scanTmp = Path.Combine(Path.GetTempPath(), "MidiAutoPlayerScan_" + Guid.NewGuid().ToString("N")[..8]);
Directory.CreateDirectory(scanTmp);
try
{
    string f1 = Path.Combine(scanTmp, "a.mid");
    string f2 = Path.Combine(scanTmp, "b.mid");
    File.WriteAllBytes(f1, midiBytes);
    File.WriteAllBytes(f2, midiBytes);

    var scanCfg = new AppConfig();
    var beforeEx = ConfigStore.ScanMidiFiles([scanTmp], [], scanCfg.ExcludedFiles);
    Assert(beforeEx.Count == 2, $"ScanMidiFiles finds both folder MIDIs (got {beforeEx.Count})");

    scanCfg.ExcludeFile(f1);
    var afterEx = ConfigStore.ScanMidiFiles([scanTmp], [], scanCfg.ExcludedFiles);
    Assert(afterEx.Count == 1 && Path.GetFileName(afterEx[0]) == "b.mid",
        $"ExcludeFile hides folder-scanned MIDI cleanly (remaining: {afterEx.Count})");

    scanCfg.UnexcludeFile(f1);
    var afterUnex = ConfigStore.ScanMidiFiles([scanTmp], [], scanCfg.ExcludedFiles);
    Assert(afterUnex.Count == 2, $"UnexcludeFile restores MIDI on re-import (got {afterUnex.Count})");

    File.Delete(f2);
    var afterDel = ConfigStore.ScanMidiFiles([scanTmp], [], scanCfg.ExcludedFiles);
    Assert(afterDel.Count == 1 && Path.GetFileName(afterDel[0]) == "a.mid",
        $"Deleting file removes it from library scan (remaining: {afterDel.Count})");
}
finally
{
    try { Directory.Delete(scanTmp, recursive: true); } catch { }
}

// 9. OnlineLibraryService Custom Source with Bearer Token Auth (local loopback) + 401 check
string tempRoot = Path.Combine(Path.GetTempPath(), "MidiAutoPlayerTests_" + Guid.NewGuid().ToString("N")[..8]);
string dlDir = Path.Combine(tempRoot, "Downloads");
string dataDir = Path.Combine(tempRoot, "Data");
Directory.CreateDirectory(dlDir);
Directory.CreateDirectory(dataDir);

try
{
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    int port = ((IPEndPoint)listener.LocalEndpoint).Port;
    byte[] testMidiPayload = SampleMidiGenerator.BuildSimpleMidi("AuthSong", 120, [60, 62, 64, 65], 480);

    using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    var serverTask = Task.Run(async () =>
    {
        try
        {
            while (!serverCts.Token.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(serverCts.Token);
                _ = Task.Run(async () =>
                {
                    using (client)
                    using (var stream = client.GetStream())
                    {
                        var buf = new byte[4096];
                        int read = await stream.ReadAsync(buf, serverCts.Token);
                        string reqText = Encoding.UTF8.GetString(buf, 0, read);
                        string firstLine = reqText.Split("\r\n")[0];
                        bool authed = reqText.Contains("Authorization: Bearer my_secret_token", StringComparison.OrdinalIgnoreCase);

                        if (!authed)
                        {
                            byte[] unauth = Encoding.UTF8.GetBytes("HTTP/1.1 401 Unauthorized\r\nContent-Length: 12\r\nConnection: close\r\n\r\nUnauthorized");
                            await stream.WriteAsync(unauth, serverCts.Token);
                        }
                        else if (firstLine.Contains("/index.json"))
                        {
                            string json = $"[{{\"title\":\"Auth Song\",\"artist\":\"Tester\",\"url\":\"http://127.0.0.1:{port}/song.mid\"}}]";
                            byte[] body = Encoding.UTF8.GetBytes(json);
                            byte[] hdr = Encoding.UTF8.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                            await stream.WriteAsync(hdr, serverCts.Token);
                            await stream.WriteAsync(body, serverCts.Token);
                        }
                        else if (firstLine.Contains("/song.mid"))
                        {
                            byte[] hdr = Encoding.UTF8.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: audio/midi\r\nContent-Length: {testMidiPayload.Length}\r\nConnection: close\r\n\r\n");
                            await stream.WriteAsync(hdr, serverCts.Token);
                            await stream.WriteAsync(testMidiPayload, serverCts.Token);
                        }
                    }
                });
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    });

    var authConfig = new OnlineLibraryConfig();
    var validCustom = new CustomOnlineSource
    {
        Id = "custom_ok",
        Name = "MockAuthLib",
        IndexUrl = $"http://127.0.0.1:{port}/index.json",
        AuthType = OnlineAuthType.BearerToken,
        EncryptedSecret = CredentialVault.Protect("my_secret_token")
    };
    var badCustom = new CustomOnlineSource
    {
        Id = "custom_bad",
        Name = "MockBadAuthLib",
        IndexUrl = $"http://127.0.0.1:{port}/index.json",
        AuthType = OnlineAuthType.BearerToken,
        EncryptedSecret = CredentialVault.Protect("wrong_token")
    };
    authConfig.CustomSources.Add(validCustom);
    authConfig.CustomSources.Add(badCustom);

    using (var svc = new OnlineLibraryService(authConfig, dlDir, dataDir))
    {
        var customItems = await svc.SearchAsync("custom_ok", "");
        Assert(customItems.Count == 1 && customItems[0].Title == "Auth Song",
            $"Custom auth source returned 1 track with valid Bearer token (got {customItems.Count})");

        string downloadedAuthPath = await svc.DownloadTrackAsync(customItems[0]);
        var parsedAuth = MidiParser.ParseFile(downloadedAuthPath);
        Assert(File.Exists(downloadedAuthPath) && parsedAuth.Notes.Count == 4,
            $"Custom auth source downloaded & parsed 4-note MIDI (got {parsedAuth.Notes.Count})");

        bool threwAuthError = false;
        try
        {
            await svc.SearchAsync("custom_bad", "");
        }
        catch (InvalidOperationException ex)
        {
            threwAuthError = ex.Message.Contains("401") || ex.Message.Contains("登录");
        }
        Assert(threwAuthError, "Custom source throws clear login error on HTTP 401");

        // 10. Live Public Online Library Integration Tests (skipped when --unit is passed to avoid GitHub anonymous rate limits)
        bool runLive = !args.Contains("--unit", StringComparer.OrdinalIgnoreCase);
        if (runLive)
        {
        Console.WriteLine("\n--- Running Live Online Provider Integration Tests ---");

        // 10a. BitMidi
        var bitItems = await svc.SearchAsync("bitmidi", "canon");
        Assert(bitItems.Count > 0, $"Live BitMidi search 'canon' returned results (got {bitItems.Count})");
        if (bitItems.Count > 0)
        {
            string bitPath = await svc.DownloadTrackAsync(bitItems[0]);
            var bitSong = MidiParser.ParseFile(bitPath);
            Assert(File.Exists(bitPath) && bitSong.Notes.Count > 0,
                $"Live BitMidi download & parse succeeded ({bitItems[0].Title}, {bitSong.Notes.Count} notes)");
        }

        // 10b. MidiWorld
        var mwItems = await svc.SearchAsync("midiworld", "canon");
        Assert(mwItems.Count > 0, $"Live MidiWorld search 'canon' returned results (got {mwItems.Count})");
        if (mwItems.Count > 0)
        {
            string mwPath = await svc.DownloadTrackAsync(mwItems[0]);
            var mwSong = MidiParser.ParseFile(mwPath);
            Assert(File.Exists(mwPath) && mwSong.Notes.Count > 0,
                $"Live MidiWorld download & parse succeeded ({mwItems[0].Title}, {mwSong.Notes.Count} notes)");
        }

        // 10c. GitHub Curated Repos (16 repos, 2800+ pop/game/anime MIDIs) + 3-channel fallback check
        Assert(OnlineLibraryConfig.DefaultCuratedGitHubRepos.Length >= 15,
            $"Default curated GitHub repos expanded to >=15 repos (got {OnlineLibraryConfig.DefaultCuratedGitHubRepos.Length})");
        var ghCands = OnlineLibraryService.BuildGitHubDownloadCandidates("https://raw.githubusercontent.com/GarthTB/Piano-MIDI/HEAD/2017/Summer.mid");
        Assert(ghCands.Count == 3 &&
               ghCands[1].Url.Contains("api.github.com/repos/GarthTB/Piano-MIDI/contents/2017/Summer.mid") &&
               ghCands[2].Url.Contains("cdn.jsdelivr.net/gh/GarthTB/Piano-MIDI@HEAD/2017/Summer.mid") &&
               !ghCands[2].SendToken,
            "GitHub download builds 3 fallback channels (Raw -> API Raw -> jsDelivr CDN without leaking token)");
        var ghItems = await svc.SearchAsync("github", "");
        Assert(svc.LastSearchTotalMatches >= 1500, $"Live GitHub expanded curated repos indexed >=1500 MIDIs (got {svc.LastSearchTotalMatches})");
        Assert(File.Exists(Path.Combine(dataDir, "github_midi_cache.json")),
            "GitHub repo index cached locally to github_midi_cache.json");
        if (ghItems.Count > 0)
        {
            string ghPath = await svc.DownloadTrackAsync(ghItems[0]);
            var ghSong = MidiParser.ParseFile(ghPath);
            Assert(File.Exists(ghPath) && ghSong.Notes.Count > 0,
                $"Live GitHub raw download & parse succeeded ({ghItems[0].Title}, {ghSong.Notes.Count} notes)");
        }

        // 10d. Midis101 Free Provider
        var m101Items = await svc.SearchAsync("midis101", "canon");
        Assert(m101Items.Count > 0, $"Live Midis101 free search 'canon' returned results (got {m101Items.Count})");
        if (m101Items.Count > 0)
        {
            string m101Path = await svc.DownloadTrackAsync(m101Items[0]);
            var m101Song = MidiParser.ParseFile(m101Path);
            Assert(File.Exists(m101Path) && m101Song.Notes.Count > 0,
                $"Live Midis101 download & parse succeeded ({m101Items[0].Title}, {m101Song.Notes.Count} notes)");
        }

        // 10e. VGMusic Free Game Music Archive
        var vgItems = await svc.SearchAsync("vgmusic", "zelda");
        Assert(vgItems.Count > 0, $"Live VGMusic free game archive search 'zelda' returned results (got {vgItems.Count}, total={svc.LastSearchTotalMatches})");
        if (vgItems.Count > 0)
        {
            string vgPath = await svc.DownloadTrackAsync(vgItems[0]);
            var vgSong = MidiParser.ParseFile(vgPath);
            Assert(File.Exists(vgPath) && vgSong.Notes.Count > 0,
                $"Live VGMusic download & parse succeeded ({vgItems[0].Title}, {vgSong.Notes.Count} notes)");
        }

        // 10f. POP909 Chinese Pop Piano Library (909 C-Pop songs including 林俊杰 / 周杰伦)
        var jjPopItems = await svc.SearchAsync("pop909", "林俊杰");
        Assert(jjPopItems.Count >= 10, $"Live POP909 search '林俊杰' returned >=10 songs (got {jjPopItems.Count})");
        if (jjPopItems.Count > 0)
        {
            string jjPath = await svc.DownloadTrackAsync(jjPopItems[0]);
            var jjSong = MidiParser.ParseFile(jjPath);
            Assert(File.Exists(jjPath) && jjSong.Notes.Count > 0 && jjSong.Tracks.Count >= 2,
                $"Live POP909 JJ Lin download & multi-track parse succeeded ({jjPopItems[0].Title}, {jjSong.Tracks.Count} tracks, {jjSong.Notes.Count} notes)");
        }
        var jjInGithub = await svc.SearchAsync("github", "林俊杰");
        Assert(jjInGithub.Count >= 10, $"Default GitHub source search '林俊杰' also returns >=10 songs (got {jjInGithub.Count})");
        } // end if (runLive) 10a-10f

        // 10g. GitHub Blob->Raw URL converter, ToneJS MidiWriter, & Bilingual Genshin/C-Pop Aliases
        string blobConv = OnlineLibraryService.ConvertGitHubBlobToRawUrl(
            "https://github.com/user/repo/blob/main/dir/song.mid", "user/repo", "dir/song.mid");
        Assert(blobConv == "https://raw.githubusercontent.com/user/repo/main/dir/song.mid",
            $"ConvertGitHubBlobToRawUrl converts blob URL cleanly ({blobConv})");

        var mayAliases = OnlineLibraryService.ExpandSearchTerms("五月天");
        Assert(mayAliases.Contains("Mayday"), $"ExpandSearchTerms('五月天') includes 'Mayday'");
        var ruuAliases = OnlineLibraryService.ExpandSearchTerms("Ruu's Melody");
        Assert(ruuAliases.Contains("阿瑠"), $"ExpandSearchTerms(\"Ruu's Melody\") includes '阿瑠'");

        string sampleToneJs = """
        {"code":200,"data":{"header":{"ppq":96,"tempos":[{"bpm":120,"ticks":0}]},"tracks":[{"channel":0,"name":"Piano","instrument":{"number":0},"notes":[{"midi":60,"ticks":0,"durationTicks":96,"velocity":0.8},{"midi":64,"ticks":96,"durationTicks":96,"velocity":0.8},{"midi":67,"ticks":192,"durationTicks":192,"velocity":0.8}]}]}}
        """;
        byte[] writtenMid = MidiWriter.FromToneJsJson(sampleToneJs);
        var parsedWritten = MidiParser.ParseBytes(writtenMid, "ToneJsTest");
        Assert(parsedWritten.Notes.Count == 3 && Math.Abs(parsedWritten.InitialBpm - 120.0) < 0.5,
            $"MidiWriter converts ToneJS JSON to valid MIDI ({parsedWritten.Notes.Count} notes, BPM {parsedWritten.InitialBpm:0.#})");

        // 10g-2. Native C# MusicXML & compressed .mxl -> Multi-Track Grand Staff MIDI converter
        string sampleMusicXml = """
        <?xml version="1.0" encoding="UTF-8"?>
        <score-partwise version="4.0">
          <work><work-title>GrandStaffTest</work-title></work>
          <part-list>
            <score-part id="P1"><part-name>Piano</part-name></score-part>
          </part-list>
          <part id="P1">
            <measure number="1">
              <attributes><divisions>2</divisions><staves>2</staves></attributes>
              <direction><sound tempo="90"/></direction>
              <note><pitch><step>C</step><octave>5</octave></pitch><duration>2</duration><staff>1</staff><tie type="start"/></note>
              <note><chord/><pitch><step>F</step><alter>1</alter><octave>4</octave></pitch><duration>2</duration><staff>1</staff></note>
              <note><pitch><step>C</step><octave>5</octave></pitch><duration>2</duration><staff>1</staff><tie type="stop"/></note>
              <backup><duration>4</duration></backup>
              <note><pitch><step>C</step><octave>3</octave></pitch><duration>4</duration><staff>2</staff></note>
            </measure>
          </part>
        </score-partwise>
        """;
        var xmlRes = MusicXmlToMidiConverter.ConvertXml(sampleMusicXml, "GrandStaffTest");
        var xmlSong = MidiParser.ParseBytes(xmlRes.MidiBytes, "GrandStaffTest");
        Assert(xmlSong.Tracks.Count == 2 && xmlSong.Tracks[0].Name.Contains("右手") && xmlSong.Tracks[1].Name.Contains("左手"),
            $"MusicXmlToMidiConverter splits grand staff into Right/Left hand tracks ({string.Join(" | ", xmlSong.Tracks.Select(t => t.Name))})");
        Assert(xmlSong.Notes.Count == 3 && Math.Abs(xmlSong.InitialBpm - 90.0) < 0.5 && xmlSong.Notes.Any(n => n.Pitch == 66),
            $"MusicXmlToMidiConverter handles chords, ties, F#4 accidental & 90 BPM cleanly (notes={xmlSong.Notes.Count}, bpm={xmlSong.InitialBpm:0.#})");

        string mxlPath = Path.Combine(tempRoot, "grand_test.mxl");
        using (var mxlZip = System.IO.Compression.ZipFile.Open(mxlPath, System.IO.Compression.ZipArchiveMode.Create))
        {
            using (var cw = new StreamWriter(mxlZip.CreateEntry("META-INF/container.xml").Open()))
                cw.Write("""<?xml version="1.0"?><container><rootfiles><rootfile full-path="score.xml"/></rootfiles></container>""");
            using (var sw = new StreamWriter(mxlZip.CreateEntry("score.xml").Open()))
                sw.Write(sampleMusicXml);
        }
        var pdfSvc = new PdfSheetConverterService();
        var mxlConverted = pdfSvc.ConvertMusicXmlToMidiFile(mxlPath, Path.Combine(tempRoot, "pdf_out"));
        Assert(File.Exists(mxlConverted.MidiPath) && mxlConverted.TrackCount == 2 && mxlConverted.NoteCount == 3,
            $"Compressed .mxl converts end-to-end into valid 2-track .mid ({mxlConverted.Title}, {mxlConverted.NoteCount} notes)");

        // Verify tempo text parsing ("♩=68", "BPM 72", "Andante"), manual BPM override, and repeat barline expansion
        Assert(MusicXmlToMidiConverter.TryParseTempoFromWords("♩ = 68") == 68 &&
               MusicXmlToMidiConverter.TryParseTempoFromWords("BPM: 72") == 72 &&
               MusicXmlToMidiConverter.TryParseTempoFromWords("Andante") == 74,
            "MusicXmlToMidiConverter parses printed tempo markings (♩=68, BPM: 72, Andante)");

        string repeatXml = """
        <?xml version="1.0" encoding="UTF-8"?>
        <score-partwise version="4.0">
          <credit><credit-words>♩ = 68</credit-words></credit>
          <part-list><score-part id="P1"><part-name>Piano</part-name></score-part></part-list>
          <part id="P1">
            <measure number="1">
              <attributes><divisions>1</divisions></attributes>
              <barline location="left"><repeat direction="forward"/></barline>
              <note><pitch><step>C</step><octave>4</octave></pitch><duration>4</duration></note>
              <barline location="right"><repeat direction="backward"/></barline>
            </measure>
          </part>
        </score-partwise>
        """;
        var repRes = MusicXmlToMidiConverter.ConvertXml(repeatXml, "RepeatTest");
        var repSong = MidiParser.ParseBytes(repRes.MidiBytes, "RepeatTest");
        Assert(repSong.Notes.Count == 2 && Math.Abs(repSong.InitialBpm - 68.0) < 0.5,
            $"MusicXmlToMidiConverter expands repeat barlines & reads credit-words 68 BPM (notes={repSong.Notes.Count}, bpm={repSong.InitialBpm:0.#})");
        var ovRes = MusicXmlToMidiConverter.ConvertXml(repeatXml, "OverrideTest", overrideBpm: 62.0);
        var ovSong = MidiParser.ParseBytes(ovRes.MidiBytes, "OverrideTest");
        Assert(Math.Abs(ovSong.InitialBpm - 62.0) < 0.5,
            $"MusicXmlToMidiConverter respects manual overrideBpm=62 (got {ovSong.InitialBpm:0.#})");

        // If a real Audiveris-exported .mxl exists in %TEMP%, verify end-to-end real PDF->MXL->MIDI conversion too!
        string realAudMxl = Path.Combine(Path.GetTempPath(), "Audiveris_E2E_Out", "SchbAvMaSample.mxl");
        if (File.Exists(realAudMxl))
        {
            var realConv = pdfSvc.ConvertMusicXmlToMidiFile(realAudMxl, Path.Combine(tempRoot, "real_pdf_out"));
            Assert(File.Exists(realConv.MidiPath) && realConv.NoteCount >= 30 && realConv.TrackCount >= 2,
                $"REAL Audiveris PDF->MXL->MIDI succeeded ({realConv.Title}, {realConv.TrackCount} tracks, {realConv.NoteCount} notes, {LibrarySongItem.FormatMs(realConv.DurationMs)})");
        }

        // 10h. Live Full-Length Chinese Pop & Genshin OST Providers (ZERO 29s demos!)
        if (runLive)
        {
        var chiJay = await svc.SearchAsync("chimomo", "周杰伦");
        Assert(chiJay.Count >= 60, $"Live Chimomo full catalog search '周杰伦' returns >=60 full songs (got {chiJay.Count})");
        if (chiJay.Count > 0)
        {
            string chiPath = await svc.DownloadTrackAsync(chiJay[0]);
            var chiSong = MidiParser.ParseFile(chiPath);
            Assert(File.Exists(chiPath) && chiSong.Notes.Count > 0 && chiSong.DurationMs >= 60_000,
                $"Live Chimomo ToneJS->MIDI is FULL-LENGTH ({chiJay[0].Title}, {LibrarySongItem.FormatMs(chiSong.DurationMs)}, {chiSong.Notes.Count} notes)");
        }

        // Verify Ruu's Melody (Genshin OST) resolves to full-length 阿瑠之歌 (>= 60s, NOT 29s!)
        var allRuu = await svc.SearchAsync("all", "Ruu's Melody");
        Assert(allRuu.Count >= 1 && allRuu.Any(x => x.Title.Contains("阿瑠")),
            $"All-free-sources search \"Ruu's Melody\" finds 阿瑠之歌 (got {allRuu.Count}: {string.Join(", ", allRuu.Take(3).Select(x => x.Title))})");
        var ruuTrack = allRuu.FirstOrDefault(x => x.Title.Contains("阿瑠"));
        if (ruuTrack != null)
        {
            string ruuPath = await svc.DownloadTrackAsync(ruuTrack);
            var ruuSong = MidiParser.ParseFile(ruuPath);
            Assert(File.Exists(ruuPath) && ruuSong.DurationMs >= 60_000 && ruuSong.Notes.Count >= 100,
                $"Live Ruu's Melody (阿瑠之歌) download is FULL-LENGTH ({LibrarySongItem.FormatMs(ruuSong.DurationMs)}, {ruuSong.Notes.Count} notes)");
        }

        var lyreMay = await svc.SearchAsync("lyre", "五月天");
        Assert(lyreMay.Count >= 2, $"Live Lyre hub search '五月天' returns >=2 full songs (got {lyreMay.Count})");
        if (lyreMay.Count > 0)
        {
            string lyPath = await svc.DownloadTrackAsync(lyreMay[0]);
            var lySong = MidiParser.ParseFile(lyPath);
            Assert(File.Exists(lyPath) && lySong.Notes.Count > 0 && lySong.DurationMs >= 60_000,
                $"Live Lyre direct download is FULL-LENGTH ({lyreMay[0].Title}, {LibrarySongItem.FormatMs(lySong.DurationMs)}, {lySong.Notes.Count} notes)");
        }

        var allMayday = await svc.SearchAsync("all", "五月天");
        Assert(allMayday.Count >= 8, $"All-free-sources full-length search '五月天' returns >=8 full songs (got {allMayday.Count})");
        var allJj = await svc.SearchAsync("all", "林俊杰");
        Assert(allJj.Count >= 25, $"All-free-sources full-length search '林俊杰' returns >=25 full songs (got {allJj.Count})");
        var allJay = await svc.SearchAsync("all", "周杰伦");
        Assert(allJay.Count >= 90, $"All-free-sources full-length search '周杰伦' returns >=90 full songs (got {allJay.Count})");
        } // end if (runLive) 10h
    }

    // 10i. LibraryMetadataCache roundtrip
    string cacheJsonPath = Path.Combine(tempRoot, "meta_cache.json");
    string sampleMidPath = Path.Combine(tempRoot, "cache_sample.mid");
    File.WriteAllBytes(sampleMidPath, SampleMidiGenerator.BuildSimpleMidi("CacheSong", 110, [60, 62, 64, 65], 480));
    var metaCache1 = new LibraryMetadataCache(cacheJsonPath);
    var m1 = metaCache1.GetOrParse(sampleMidPath);
    metaCache1.PruneAndSave([sampleMidPath]);
    var metaCache2 = new LibraryMetadataCache(cacheJsonPath);
    var m2 = metaCache2.GetOrParse(sampleMidPath);
    Assert(m1 != null && m2 != null && File.Exists(cacheJsonPath) && m2.NoteCount == 4 && Math.Abs(m2.InitialBpm - 110.0) < 0.2,
        $"LibraryMetadataCache persists and reloads MIDI metadata (notes={m2?.NoteCount}, bpm={m2?.InitialBpm:0.0})");

    // 10j. CommunitySheetParser (.skysheet / .genshinsheet / .json)
    string sheetDir = Path.Combine(tempRoot, "sheets");
    Directory.CreateDirectory(sheetDir);

    // 1) Legacy Genshin 21-key multi-layer songNotes (.genshinsheet)
    string genshinSheetPath = Path.Combine(sheetDir, "lyre_demo.genshinsheet");
    string genshinJson = """
        [
          {
            "name": "风物之歌",
            "bpm": 120,
            "pitchLevel": 0,
            "isEncrypted": false,
            "songNotes": [
              { "time": 0, "key": "1Key0" },
              { "time": 500, "key": "1Key14" },
              { "time": 500, "key": "2Key7" },
              { "time": 1000, "key": "2Key20" }
            ]
          }
        ]
        """;
    File.WriteAllText(genshinSheetPath, genshinJson);
    var parsedGenshin = MidiParser.ParseFile(genshinSheetPath);
    Assert(parsedGenshin.Title == "风物之歌" && parsedGenshin.Tracks.Count == 2 && parsedGenshin.Notes.Count == 4 &&
           parsedGenshin.Notes.Any(n => n.Pitch == 48) && parsedGenshin.Notes.Any(n => n.Pitch == 83),
        $"CommunitySheetParser parses 21-key .genshinsheet with 2 layers and C3(48)..B5(83) range (tracks={parsedGenshin.Tracks.Count}, notes={parsedGenshin.Notes.Count})");

    // 2) Sky 15-key (.skysheet) with pitchLevel=+2 (D major)
    string skySheetPath = Path.Combine(sheetDir, "sky_demo.skysheet");
    string skyJson = """
        [
          {
            "name": "Sky Melody",
            "bpm": 100,
            "pitchLevel": 2,
            "songNotes": [
              { "time": 0, "key": "Key0" },
              { "time": 400, "key": "Key14" }
            ]
          }
        ]
        """;
    File.WriteAllText(skySheetPath, skyJson);
    var parsedSky = MidiParser.ParseFile(skySheetPath);
    Assert(parsedSky.Notes.Count == 2 && parsedSky.Notes[0].Pitch == 62 && parsedSky.Notes[1].Pitch == 86,
        $"CommunitySheetParser parses 15-key .skysheet with pitchLevel=+2 -> D4(62) & D6(86) (got {parsedSky.Notes[0].Pitch}, {parsedSky.Notes[1].Pitch})");

    // 3) Specy v2+ Composed columns format (.json) with binary string layer mask & tempoChanger
    string composedJsonPath = Path.Combine(sheetDir, "composed_demo.json");
    string composedJson = """
        {
          "name": "Composed Test",
          "bpm": 120,
          "pitch": "C",
          "data": { "appName": "Genshin", "isComposedVersion": true },
          "instruments": [{ "name": "Windsong Lyre" }, { "name": "Floral Zither" }],
          "columns": [
            [0, [[7, "10"], [0, "01"]]],
            [1, [[14, "11"]]]
          ]
        }
        """;
    File.WriteAllText(composedJsonPath, composedJson);
    var parsedComposed = MidiParser.ParseFile(composedJsonPath);
    Assert(parsedComposed.Tracks.Count == 2 && parsedComposed.Tracks[0].Name == "Windsong Lyre" &&
           parsedComposed.Tracks[1].Name == "Floral Zither" && parsedComposed.Notes.Count == 4 &&
           Math.Abs(parsedComposed.Notes.Max(n => n.StartMs) - 500.0) < 1.0,
        $"CommunitySheetParser parses Specy Composed columns with instrument names & binary layer masks (tracks={parsedComposed.Tracks.Count}, notes={parsedComposed.Notes.Count})");

    // 4) Non-sheet .json is ignored by ScanMidiFiles, while .skysheet/.genshinsheet/sheet .json are included
    string unrelatedJsonPath = Path.Combine(sheetDir, "config.json");
    File.WriteAllText(unrelatedJsonPath, """{"IsDarkTheme": true, "Speed": 1.0}""");
    var scannedSheets = ConfigStore.ScanMidiFiles([sheetDir], []);
    Assert(scannedSheets.Count == 3 && !scannedSheets.Any(p => p.EndsWith("config.json", StringComparison.OrdinalIgnoreCase)),
        $"ScanMidiFiles includes .genshinsheet/.skysheet/sheet .json and skips unrelated config.json (got {scannedSheets.Count})");

    // 5) Encrypted sheet throws clear InvalidDataException
    bool encryptedRejected = false;
    try
    {
        CommunitySheetParser.ParseJson("""[{"name":"Secret","isEncrypted":true,"songNotes":[]}]""");
    }
    catch (InvalidDataException)
    {
        encryptedRejected = true;
    }
    Assert(encryptedRejected, "CommunitySheetParser rejects encrypted sheets with InvalidDataException");

    // 11. Property-Based Tests & 10,000-song scale benchmark
    MidiAutoPlayer.Tests.PropertyTests.RunAll(Assert);

    // 12. WebDAV Sync Regression Tests (v1.8.1: community sheet extensions, preset profiles + tracks, tombstones)
    {
        Assert(WebDavSyncService.ResolveSyncedFileName("晴天.skysheet", "abcdef1234567890") == "晴天.skysheet",
            "WebDAV ResolveSyncedFileName preserves .skysheet");
        Assert(WebDavSyncService.ResolveSyncedFileName("花海.genshinsheet", "abcdef1234567890") == "花海.genshinsheet",
            "WebDAV ResolveSyncedFileName preserves .genshinsheet");
        Assert(WebDavSyncService.ResolveSyncedFileName("sky_song.json", "abcdef1234567890") == "sky_song.json",
            "WebDAV ResolveSyncedFileName preserves .json");
        Assert(WebDavSyncService.ResolveSyncedFileName("canon", "abcdef1234567890") == "canon.mid",
            "WebDAV ResolveSyncedFileName appends .mid when extension missing");

        string syncTestFile = Path.Combine(tempRoot, "webdav_test_song.mid");
        File.WriteAllBytes(syncTestFile, BuildMultiFeatureMidi());
        string sha = WebDavSyncService.ComputeSha256(syncTestFile);

        var cfgA = new AppConfig();
        cfgA.AddFavorite(syncTestFile);
        cfgA.SetSongProfile(syncTestFile, "genshin_21", 1.15, 2, -1, [0, 2], 12500.0, 48000.0);
        cfgA.SetSongProfile(syncTestFile, "naraka_36", 0.95, -3, 1, [1], 5000.0, 22000.0);

        var manifest = new WebDavSyncManifest { Version = 3, UpdatedUtc = DateTime.UtcNow.ToString("O") };
        var pathToHash = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [AppConfig.NormalizePath(syncTestFile)] = sha };
        WebDavSyncService.ExportProfilesToManifest(cfgA, pathToHash, manifest);

        Assert(manifest.SongPresetProfiles.ContainsKey($"{sha}|genshin_21") && manifest.SongPresetProfiles.ContainsKey($"{sha}|naraka_36"),
            "WebDAV ExportProfilesToManifest exports SongPresetProfiles");

        var cfgB = new AppConfig();
        var hashToPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [sha] = AppConfig.NormalizePath(syncTestFile) };
        WebDavSyncService.MergeRemoteManifestIntoConfig(cfgB, manifest, hashToPath);

        Assert(cfgB.TryGetSongProfile(syncTestFile, "genshin_21", out var profB21)
               && Math.Abs(profB21.Speed - 1.15) < 0.001
               && profB21.TransposeSemitones == 2
               && profB21.OctaveShift == -1
               && profB21.EnabledTrackIndices != null && profB21.EnabledTrackIndices.SequenceEqual([0, 2])
               && profB21.LoopStartMs == 12500.0 && profB21.LoopEndMs == 48000.0,
            "WebDAV MergeRemoteManifestIntoConfig restores SongPresetProfiles, EnabledTrackIndices & A-B Loop");

        // Tombstone propagation: unfavoriting on device A removes from device B on merge
        cfgB.AddFavorite(syncTestFile);
        cfgA.RemoveFavorite(syncTestFile);
        Assert(cfgA.WebDav.RemovedFavoriteHashes.ContainsKey(sha),
            "AppConfig RemoveFavorite records SHA-256 tombstone");

        var manifest2 = new WebDavSyncManifest { Version = 3, UpdatedUtc = DateTime.UtcNow.ToString("O") };
        WebDavSyncService.ExportProfilesToManifest(cfgA, pathToHash, manifest2);
        WebDavSyncService.MergeRemoteManifestIntoConfig(cfgB, manifest2, hashToPath);
        Assert(!cfgB.IsFavorite(syncTestFile),
            "WebDAV tombstone removes unfavorited song on peer device");

        // Re-favoriting clears tombstone
        cfgA.AddFavorite(syncTestFile);
        Assert(!cfgA.WebDav.RemovedFavoriteHashes.ContainsKey(sha),
            "AppConfig AddFavorite clears existing tombstone");
    }

    serverCts.Cancel();
    listener.Stop();
    await serverTask;
}
finally
{
    try { Directory.Delete(tempRoot, recursive: true); } catch { }
}

Console.WriteLine($"\nTOTAL: {passed} passed, {failed} failed.");
return failed == 0 ? 0 : 1;

static byte[] BuildMultiFeatureMidi()
{
    var trk = new List<byte>();
    void Vlq(int v)
    {
        if (v < 0x80) { trk.Add((byte)v); return; }
        var st = new Stack<byte>();
        st.Push((byte)(v & 0x7F));
        v >>= 7;
        while (v > 0) { st.Push((byte)((v & 0x7F) | 0x80)); v >>= 7; }
        while (st.Count > 0) trk.Add(st.Pop());
    }

    // t=0: Tempo 120 BPM (500000 us)
    Vlq(0); trk.AddRange([0xFF, 0x51, 0x03, 0x07, 0xA1, 0x20]);
    // t=0: CC64 sustain down on ch0
    Vlq(0); trk.AddRange([0xB0, 64, 127]);
    // t=0: NoteOn C4 ch0
    Vlq(0); trk.AddRange([0x90, 60, 100]);
    // t=240 (250ms): NoteOff C4 ch0 (held by sustain!)
    Vlq(240); trk.AddRange([0x80, 60, 0]);
    // t=960 (1000ms): CC64 sustain up -> C4 ends at 1000ms; Tempo changes to 60 BPM (1000000 us = 0x0F4240)
    Vlq(720); trk.AddRange([0xB0, 64, 0]);
    Vlq(0); trk.AddRange([0xFF, 0x51, 0x03, 0x0F, 0x42, 0x40]);
    // t=1440 (+480 ticks at 60 BPM = +1000ms -> 2000ms): NoteOn E4 ch0
    Vlq(480); trk.AddRange([0x90, 64, 100]);
    // Running status NoteOff E4 (vel=0) at t=1680
    Vlq(240); trk.AddRange([64, 0]);
    // Drum note on channel 9 (0x99) at t=1680..1920
    Vlq(0); trk.AddRange([0x99, 36, 100]);
    Vlq(240); trk.AddRange([0x89, 36, 0]);
    // End of track
    Vlq(0); trk.AddRange([0xFF, 0x2F, 0x00]);

    var ms = new MemoryStream();
    ms.Write("MThd"u8);
    ms.Write([0,0,0,6, 0,0, 0,1, 0x01,0xE0]); // tpqn = 480
    ms.Write("MTrk"u8);
    int len = trk.Count;
    ms.Write([(byte)(len>>24), (byte)(len>>16), (byte)(len>>8), (byte)len]);
    ms.Write(trk.ToArray());
    return ms.ToArray();
}
