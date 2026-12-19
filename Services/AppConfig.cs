using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using MidiAutoPlayer.Core;

namespace MidiAutoPlayer.Services;

/// <summary>
/// 支持 O(1) 批量替换通知的 ObservableCollection，避免万级曲库搜索/刷新时触发上万次 UI 重绘。
/// </summary>
public sealed class BulkObservableCollection<T> : ObservableCollection<T>
{
    public void ReplaceAll(IEnumerable<T> items)
    {
        CheckReentrancy();
        Items.Clear();
        foreach (var item in items) Items.Add(item);
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}

public sealed class LibrarySongItem
{
    public string FilePath { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string OriginalTitle { get; set; } = string.Empty;
    public double DurationMs { get; set; }
    public int TrackCount { get; set; }
    public int NoteCount { get; set; }
    public double InitialBpm { get; set; }
    public bool IsFavorite { get; set; }
    public bool IsBatchChecked { get; set; }
    public Visibility BatchCheckVisibility { get; set; } = Visibility.Collapsed;

    public string DurationText => FormatMs(DurationMs);
    public string FavoriteIcon => IsFavorite ? "★" : "☆";
    public string FavoriteTooltip => IsFavorite ? "取消收藏" : "加入收藏夹";

    public static string FormatMs(double ms)
    {
        if (ms < 0) ms = 0;
        var ts = TimeSpan.FromMilliseconds(ms);
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{ts.Minutes:D2}:{ts.Seconds:D2}";
    }
}

public sealed class PlaylistModel
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "默认歌单";
    public List<string> SongPaths { get; set; } = new();

    public override string ToString() => Name;
}

public sealed class HotkeyConfig
{
    public string PlayPause { get; set; } = "F9";
    public string EmergencyStop { get; set; } = "F10";
    public string PrevSong { get; set; } = "F7";
    public string NextSong { get; set; } = "F8";
    public string ToggleFloatingBar { get; set; } = "Ctrl+Alt+H";
}

public sealed class SongPlaybackProfile
{
    public double Speed { get; set; } = 1.0;
    public int TransposeSemitones { get; set; } = 0;
    public int OctaveShift { get; set; } = 0;
    public List<int>? EnabledTrackIndices { get; set; }
    public double? LoopStartMs { get; set; }
    public double? LoopEndMs { get; set; }
}

public sealed class SavedWindowRect
{
    public double Left { get; set; } = double.NaN;
    public double Top { get; set; } = double.NaN;
    public double Width { get; set; } = double.NaN;
    public double Height { get; set; } = double.NaN;
}

public sealed class WebDavConfig
{
    public bool Enabled { get; set; } = false;
    public string ServerUrl { get; set; } = string.Empty;
    public string RemoteFolder { get; set; } = "SinAutoMidi";
    public string Username { get; set; } = string.Empty;
    public string EncryptedPassword { get; set; } = string.Empty;
    public bool AutoUploadFavorites { get; set; } = true;
    public int AutoSyncIntervalMinutes { get; set; } = 30; // 默认每 30 分钟检查一次（0=仅手动，-1=变动后立即）
    public bool AutoSyncOnStartup { get; set; } = false;
    public string LastSyncUtc { get; set; } = string.Empty;
    public bool HasPendingUpload { get; set; } = false;
    public Dictionary<string, string> RemovedFavoriteHashes { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(ServerUrl) &&
        !string.IsNullOrWhiteSpace(Username) &&
        !string.IsNullOrWhiteSpace(EncryptedPassword);
}

public sealed class AppConfig
{
    public bool IsDarkTheme { get; set; } = true;
    public string SelectedPresetId { get; set; } = "genshin_21";
    public List<KeyMapPreset> CustomPresets { get; set; } = new();
    public List<string> LibraryFolders { get; set; } = new();
    public List<string> ImportedFiles { get; set; } = new();
    public List<string> ExcludedFiles { get; set; } = new();
    public List<string> FavoritePaths { get; set; } = new();
    public Dictionary<string, string> CustomSongNames { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, SongPlaybackProfile> SongProfiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, SongPlaybackProfile> SongPresetProfiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<PlaylistModel> Playlists { get; set; } = new();
    public string ActivePlaylistId { get; set; } = string.Empty;
    public RepeatPlayMode RepeatMode { get; set; } = RepeatPlayMode.ListLoop;
    public double Speed { get; set; } = 1.0;
    public int CountdownSeconds { get; set; } = 3;
    public OutOfRangePolicy OutOfRange { get; set; } = OutOfRangePolicy.FoldOctave;
    public SemitonePolicy Semitone { get; set; } = SemitonePolicy.NearestNatural;
    public NotePressMode PressMode { get; set; } = NotePressMode.Tap;
    public int TapDurationMs { get; set; } = 35;
    public int ChordSpreadMs { get; set; } = 0;
    public int HumanizeMs { get; set; } = 0;
    public int SameKeyGapMs { get; set; } = 12;
    public bool SkipDrums { get; set; } = true;
    public bool OnlyWhenGameFocused { get; set; } = false;
    public bool AutoSmartTransposeBelowThreshold { get; set; } = false;
    public int SmartTransposeThresholdPercent { get; set; } = 85;
    public bool ShowFloatingBar { get; set; } = true;
    public bool FloatingBarLocked { get; set; } = false;
    public double FloatingBarOpacity { get; set; } = 0.92;
    public HotkeyConfig Hotkeys { get; set; } = new();
    public OnlineLibraryConfig Online { get; set; } = new();
    public WebDavConfig WebDav { get; set; } = new();
    public SavedWindowRect MainWindowRect { get; set; } = new();
    public SavedWindowRect FloatingBarRect { get; set; } = new();

    public static string NormalizePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        try { return Path.GetFullPath(path.Trim()); }
        catch { return path.Trim(); }
    }

    private static bool ContainsPath(List<string> list, string? path)
    {
        string norm = NormalizePath(path ?? string.Empty);
        return !string.IsNullOrEmpty(norm) && list.Any(p => NormalizePath(p).Equals(norm, StringComparison.OrdinalIgnoreCase));
    }

    private static bool AddPath(List<string> list, string path)
    {
        string norm = NormalizePath(path);
        if (string.IsNullOrEmpty(norm) || ContainsPath(list, norm)) return false;
        list.Add(norm);
        return true;
    }

    private static int RemovePath(List<string> list, string path)
    {
        string norm = NormalizePath(path);
        return string.IsNullOrEmpty(norm) ? 0 : list.RemoveAll(p => NormalizePath(p).Equals(norm, StringComparison.OrdinalIgnoreCase));
    }

    public bool IsFavorite(string? path) => ContainsPath(FavoritePaths, path);

    public bool AddFavorite(string path)
    {
        bool added = AddPath(FavoritePaths, path);
        if (added) ClearFavoriteTombstone(path);
        return added;
    }

    public bool RemoveFavorite(string path)
    {
        bool removed = RemovePath(FavoritePaths, path) > 0;
        if (removed) RecordFavoriteTombstone(path);
        return removed;
    }

    public bool ToggleFavorite(string path) => IsFavorite(path) ? !RemoveFavorite(path) : AddFavorite(path);

    private void RecordFavoriteTombstone(string path)
    {
        try
        {
            string norm = NormalizePath(path);
            if (string.IsNullOrEmpty(norm) || !File.Exists(norm)) return;
            string sha = WebDavSyncService.ComputeSha256(norm);
            WebDav.RemovedFavoriteHashes ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            WebDav.RemovedFavoriteHashes[sha] = DateTime.UtcNow.ToString("O");
            // Keep tombstone table bounded to 500 most recent entries
            if (WebDav.RemovedFavoriteHashes.Count > 500)
            {
                var oldest = WebDav.RemovedFavoriteHashes
                    .OrderBy(kv => kv.Value, StringComparer.Ordinal)
                    .Take(WebDav.RemovedFavoriteHashes.Count - 500)
                    .Select(kv => kv.Key)
                    .ToList();
                foreach (var k in oldest) WebDav.RemovedFavoriteHashes.Remove(k);
            }
        }
        catch { }
    }

    private void ClearFavoriteTombstone(string path)
    {
        try
        {
            if (WebDav.RemovedFavoriteHashes == null || WebDav.RemovedFavoriteHashes.Count == 0) return;
            string norm = NormalizePath(path);
            if (string.IsNullOrEmpty(norm) || !File.Exists(norm)) return;
            string sha = WebDavSyncService.ComputeSha256(norm);
            WebDav.RemovedFavoriteHashes.Remove(sha);
        }
        catch { }
    }
    public void ExcludeFile(string path) => AddPath(ExcludedFiles, path);
    public void UnexcludeFile(string path) => RemovePath(ExcludedFiles, path);

    public bool AddSongToPlaylist(string playlistId, string path) =>
        Playlists.FirstOrDefault(p => p.Id == playlistId) is { } pl && AddPath(pl.SongPaths, path);

    public bool RemoveSongFromPlaylist(string playlistId, string path) =>
        Playlists.FirstOrDefault(p => p.Id == playlistId) is { } pl && RemovePath(pl.SongPaths, path) > 0;

    public int RemoveSongFromAllPlaylists(string path) =>
        Playlists.Sum(pl => RemovePath(pl.SongPaths, path));

    public string GetCustomSongName(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || CustomSongNames == null) return string.Empty;
        string norm = NormalizePath(filePath);
        if (CustomSongNames.TryGetValue(norm, out var custom) && !string.IsNullOrWhiteSpace(custom))
            return custom.Trim();
        foreach (var kv in CustomSongNames)
        {
            if (NormalizePath(kv.Key).Equals(norm, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(kv.Value))
                return kv.Value.Trim();
        }
        return string.Empty;
    }

    public string GetDisplayTitle(string? filePath, string fallbackTitle)
    {
        string custom = GetCustomSongName(filePath);
        if (string.IsNullOrWhiteSpace(custom)) return fallbackTitle;
        if (string.IsNullOrWhiteSpace(fallbackTitle) ||
            custom.Equals(fallbackTitle, StringComparison.OrdinalIgnoreCase) ||
            custom.Contains(fallbackTitle, StringComparison.OrdinalIgnoreCase))
            return custom;
        return $"{custom}（{fallbackTitle}）";
    }

    public void SetCustomSongName(string? filePath, string? customName)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;
        CustomSongNames ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string norm = NormalizePath(filePath);

        // Remove any case-variant keys first
        var existingKeys = CustomSongNames.Keys
            .Where(k => NormalizePath(k).Equals(norm, StringComparison.OrdinalIgnoreCase))
            .ToList();
        foreach (var k in existingKeys) CustomSongNames.Remove(k);

        string trimmed = (customName ?? string.Empty).Trim();
        if (!string.IsNullOrEmpty(trimmed))
        {
            CustomSongNames[norm] = trimmed;
        }
    }

    public static string MakeSongPresetKey(string filePath, string presetId) =>
        $"{NormalizePath(filePath)}|{(presetId ?? string.Empty).Trim()}";

    public bool TryGetSongProfile(string? filePath, out SongPlaybackProfile profile) =>
        TryGetSongProfile(filePath, null, out profile);

    public bool TryGetSongProfile(string? filePath, string? presetId, out SongPlaybackProfile profile)
    {
        profile = new SongPlaybackProfile();
        if (string.IsNullOrWhiteSpace(filePath)) return false;
        string norm = NormalizePath(filePath);

        static SongPlaybackProfile Sanitize(SongPlaybackProfile src)
        {
            double? loopA = src.LoopStartMs.HasValue && src.LoopStartMs.Value >= 0 ? Math.Round(src.LoopStartMs.Value, 1) : null;
            double? loopB = src.LoopEndMs.HasValue && loopA.HasValue && src.LoopEndMs.Value > loopA.Value + 200
                ? Math.Round(src.LoopEndMs.Value, 1)
                : null;
            return new()
            {
                Speed = Math.Round(Math.Clamp(src.Speed, 0.5, 2.0), 2),
                TransposeSemitones = Math.Clamp(src.TransposeSemitones, -12, 12),
                OctaveShift = Math.Clamp(src.OctaveShift, -2, 2),
                EnabledTrackIndices = src.EnabledTrackIndices != null ? new List<int>(src.EnabledTrackIndices) : null,
                LoopStartMs = loopA,
                LoopEndMs = loopB
            };
        }

        // 1. Prefer preset-scoped profile: (FilePath + PresetId)
        if (!string.IsNullOrWhiteSpace(presetId) && SongPresetProfiles != null)
        {
            string scopedKey = MakeSongPresetKey(norm, presetId);
            if (SongPresetProfiles.TryGetValue(scopedKey, out var scopedFound) && scopedFound != null)
            {
                profile = Sanitize(scopedFound);
                return true;
            }
        }

        // 2. Fallback to legacy per-song profile (for backward compatibility)
        if (SongProfiles == null) return false;
        if (SongProfiles.TryGetValue(norm, out var found) && found != null)
        {
            profile = Sanitize(found);
            return true;
        }
        foreach (var kv in SongProfiles)
        {
            if (NormalizePath(kv.Key).Equals(norm, StringComparison.OrdinalIgnoreCase) && kv.Value != null)
            {
                profile = Sanitize(kv.Value);
                return true;
            }
        }
        return false;
    }

    public void SetSongProfile(string? filePath, double speed, int transposeSemitones, int octaveShift) =>
        SetSongProfile(filePath, null, speed, transposeSemitones, octaveShift, null, null, null);

    public void SetSongProfile(
        string? filePath,
        string? presetId,
        double speed,
        int transposeSemitones,
        int octaveShift,
        IEnumerable<int>? enabledTrackIndices = null,
        double? loopStartMs = null,
        double? loopEndMs = null)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;
        string norm = NormalizePath(filePath);

        double clampedSpeed = Math.Round(Math.Clamp(speed, 0.5, 2.0), 2);
        int clampedTrans = Math.Clamp(transposeSemitones, -12, 12);
        int clampedOct = Math.Clamp(octaveShift, -2, 2);
        var tracksList = enabledTrackIndices?.Distinct().OrderBy(i => i).ToList();
        double? cleanLoopA = loopStartMs.HasValue && loopStartMs.Value >= 0 ? Math.Round(loopStartMs.Value, 1) : null;
        double? cleanLoopB = loopEndMs.HasValue && cleanLoopA.HasValue && loopEndMs.Value > cleanLoopA.Value + 200
            ? Math.Round(loopEndMs.Value, 1)
            : null;
        bool isDefault = Math.Abs(clampedSpeed - 1.0) < 0.001
            && clampedTrans == 0
            && clampedOct == 0
            && tracksList == null
            && !cleanLoopA.HasValue
            && !cleanLoopB.HasValue;

        if (!string.IsNullOrWhiteSpace(presetId))
        {
            SongPresetProfiles ??= new Dictionary<string, SongPlaybackProfile>(StringComparer.OrdinalIgnoreCase);
            string scopedKey = MakeSongPresetKey(norm, presetId);
            SongPresetProfiles.Remove(scopedKey);
            bool hasLegacy = SongProfiles != null && SongProfiles.ContainsKey(norm);
            if (!isDefault || hasLegacy)
            {
                SongPresetProfiles[scopedKey] = new SongPlaybackProfile
                {
                    Speed = clampedSpeed,
                    TransposeSemitones = clampedTrans,
                    OctaveShift = clampedOct,
                    EnabledTrackIndices = tracksList,
                    LoopStartMs = cleanLoopA,
                    LoopEndMs = cleanLoopB
                };
            }
            return;
        }

        SongProfiles ??= new Dictionary<string, SongPlaybackProfile>(StringComparer.OrdinalIgnoreCase);
        var existingKeys = SongProfiles.Keys
            .Where(k => NormalizePath(k).Equals(norm, StringComparison.OrdinalIgnoreCase))
            .ToList();
        foreach (var k in existingKeys) SongProfiles.Remove(k);

        if (isDefault) return;

        SongProfiles[norm] = new SongPlaybackProfile
        {
            Speed = clampedSpeed,
            TransposeSemitones = clampedTrans,
            OctaveShift = clampedOct,
            EnabledTrackIndices = tracksList,
            LoopStartMs = cleanLoopA,
            LoopEndMs = cleanLoopB
        };
    }

    /// <summary>
    /// 清理所有已被外部删除的本地文件与失效目录引用，返回是否有变动。
    /// </summary>
    public bool PruneMissingFiles()
    {
        bool changed = false;

        int impRemoved = ImportedFiles.RemoveAll(p => string.IsNullOrWhiteSpace(p) || !File.Exists(p));
        if (impRemoved > 0) changed = true;

        int favRemoved = FavoritePaths.RemoveAll(p => string.IsNullOrWhiteSpace(p) || !File.Exists(p));
        if (favRemoved > 0) changed = true;

        int exRemoved = ExcludedFiles.RemoveAll(p => string.IsNullOrWhiteSpace(p) || !File.Exists(p));
        if (exRemoved > 0) changed = true;

        if (CustomSongNames != null && CustomSongNames.Count > 0)
        {
            var deadNameKeys = CustomSongNames.Keys.Where(p => string.IsNullOrWhiteSpace(p) || !File.Exists(p)).ToList();
            foreach (var k in deadNameKeys)
            {
                CustomSongNames.Remove(k);
                changed = true;
            }
        }

        if (SongProfiles != null && SongProfiles.Count > 0)
        {
            var deadProfileKeys = SongProfiles.Keys.Where(p => string.IsNullOrWhiteSpace(p) || !File.Exists(p)).ToList();
            foreach (var k in deadProfileKeys)
            {
                SongProfiles.Remove(k);
                changed = true;
            }
        }

        if (SongPresetProfiles != null && SongPresetProfiles.Count > 0)
        {
            var deadScopedKeys = SongPresetProfiles.Keys.Where(k =>
            {
                int sep = k.LastIndexOf('|');
                string pathPart = sep > 0 ? k[..sep] : k;
                return string.IsNullOrWhiteSpace(pathPart) || !File.Exists(pathPart);
            }).ToList();
            foreach (var k in deadScopedKeys)
            {
                SongPresetProfiles.Remove(k);
                changed = true;
            }
        }

        foreach (var pl in Playlists)
        {
            pl.SongPaths ??= new List<string>();
            int plRemoved = pl.SongPaths.RemoveAll(p => string.IsNullOrWhiteSpace(p) || !File.Exists(p));
            if (plRemoved > 0) changed = true;
        }

        string onlineDir = NormalizePath(ConfigStore.OnlineDownloadsDirectory);
        string webDavDir = NormalizePath(ConfigStore.WebDavSyncedDirectory);
        int folderRemoved = LibraryFolders.RemoveAll(f =>
        {
            if (string.IsNullOrWhiteSpace(f)) return true;
            string norm = NormalizePath(f);
            if (norm.Equals(onlineDir, StringComparison.OrdinalIgnoreCase) ||
                norm.Equals(webDavDir, StringComparison.OrdinalIgnoreCase))
                return false;
            return !Directory.Exists(f);
        });
        if (folderRemoved > 0) changed = true;

        return changed;
    }
}

public static class ConfigStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private static string? _resolvedDataDirectory;

    public static string DataDirectory
    {
        get
        {
            if (_resolvedDataDirectory != null) return _resolvedDataDirectory;

            string baseDir = AppContext.BaseDirectory;
            string portable = Path.Combine(baseDir, "Data");
            try
            {
                Directory.CreateDirectory(portable);
                string probe = Path.Combine(portable, ".write-probe");
                File.WriteAllText(probe, "");
                File.Delete(probe);
                _resolvedDataDirectory = portable;
                return portable;
            }
            catch
            {
                string roaming = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "SinAutoMidi");
                Directory.CreateDirectory(roaming);
                _resolvedDataDirectory = roaming;
                return roaming;
            }
        }
    }

    public static string ConfigPath => Path.Combine(DataDirectory, "config.json");
    public static string LibraryMetaCachePath => Path.Combine(DataDirectory, "library_meta_cache.json");
    public static string SampleMidiDirectory => Path.Combine(DataDirectory, "SampleMidis");
    public static string OnlineDownloadsDirectory => Path.Combine(DataDirectory, "OnlineDownloads");
    public static string WebDavSyncedDirectory => Path.Combine(DataDirectory, "WebDavSynced");
    public static string PdfConvertedDirectory => Path.Combine(OnlineDownloadsDirectory, "PDF转换");
    public static string ToolsDirectory => Path.Combine(AppContext.BaseDirectory, "Tools");

    public static AppConfig Load()
    {
        AppConfig cfg;
        try
        {
            if (File.Exists(ConfigPath))
            {
                string json = File.ReadAllText(ConfigPath);
                cfg = JsonSerializer.Deserialize<AppConfig>(json, JsonOpts) ?? new AppConfig();
            }
            else
            {
                cfg = new AppConfig();
            }
        }
        catch
        {
            cfg = new AppConfig();
        }

        cfg.Hotkeys ??= new HotkeyConfig();
        cfg.Online ??= new OnlineLibraryConfig();
        cfg.WebDav ??= new WebDavConfig();
        cfg.Online.GitHubRepos ??= new List<string>();
        cfg.Online.CustomSources ??= new List<CustomOnlineSource>();
        if (cfg.Online.CuratedReposVersion < OnlineLibraryConfig.LatestCuratedReposVersion)
        {
            cfg.Online.GitHubRepos.RemoveAll(r => r.Equals("weixiansen574/Genshin-Lyre-midi-player", StringComparison.OrdinalIgnoreCase));
            foreach (var repo in OnlineLibraryConfig.DefaultCuratedGitHubRepos)
            {
                if (!cfg.Online.GitHubRepos.Contains(repo, StringComparer.OrdinalIgnoreCase))
                    cfg.Online.GitHubRepos.Add(repo);
            }
            cfg.Online.CuratedReposVersion = OnlineLibraryConfig.LatestCuratedReposVersion;
        }
        cfg.Playlists ??= new List<PlaylistModel>();
        cfg.CustomPresets ??= new List<KeyMapPreset>();
        cfg.LibraryFolders ??= new List<string>();
        cfg.ImportedFiles ??= new List<string>();
        cfg.ExcludedFiles ??= new List<string>();
        cfg.FavoritePaths ??= new List<string>();
        cfg.CustomSongNames = cfg.CustomSongNames == null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(cfg.CustomSongNames, StringComparer.OrdinalIgnoreCase);
        cfg.SongProfiles = cfg.SongProfiles == null
            ? new Dictionary<string, SongPlaybackProfile>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, SongPlaybackProfile>(cfg.SongProfiles, StringComparer.OrdinalIgnoreCase);
        cfg.SongPresetProfiles = cfg.SongPresetProfiles == null
            ? new Dictionary<string, SongPlaybackProfile>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, SongPlaybackProfile>(cfg.SongPresetProfiles, StringComparer.OrdinalIgnoreCase);
        cfg.ChordSpreadMs = Math.Clamp(cfg.ChordSpreadMs, 0, 25);
        cfg.HumanizeMs = Math.Clamp(cfg.HumanizeMs, 0, 15);
        cfg.SameKeyGapMs = Math.Clamp(cfg.SameKeyGapMs, 4, 50);
        cfg.MainWindowRect ??= new SavedWindowRect();
        cfg.FloatingBarRect ??= new SavedWindowRect();
        cfg.SmartTransposeThresholdPercent = Math.Clamp(cfg.SmartTransposeThresholdPercent, 50, 99);

        Directory.CreateDirectory(OnlineDownloadsDirectory);
        if (!cfg.LibraryFolders.Contains(OnlineDownloadsDirectory, StringComparer.OrdinalIgnoreCase))
        {
            cfg.LibraryFolders.Add(OnlineDownloadsDirectory);
        }

        Directory.CreateDirectory(WebDavSyncedDirectory);
        if (!cfg.LibraryFolders.Contains(WebDavSyncedDirectory, StringComparer.OrdinalIgnoreCase))
        {
            cfg.LibraryFolders.Add(WebDavSyncedDirectory);
        }

        // Remove legacy auto-generated placeholder "默认歌单" if it was never populated with user songs
        cfg.Playlists.RemoveAll(p => string.Equals(p.Name, "默认歌单", StringComparison.Ordinal) && (p.SongPaths == null || p.SongPaths.Count == 0));

        // First-time sample MIDIs if user has no folders/files yet (excluding auto-added OnlineDownloads / WebDavSynced)
        bool hasUserFolders = cfg.LibraryFolders.Any(f =>
            !f.Equals(OnlineDownloadsDirectory, StringComparison.OrdinalIgnoreCase) &&
            !f.Equals(WebDavSyncedDirectory, StringComparison.OrdinalIgnoreCase));
        if (!hasUserFolders && cfg.ImportedFiles.Count == 0)
        {
            SampleMidiGenerator.EnsureSamples(SampleMidiDirectory);
            cfg.LibraryFolders.Add(SampleMidiDirectory);
        }

        cfg.PruneMissingFiles();
        foreach (var p in cfg.CustomPresets) p.RebuildIndex();
        return cfg;
    }

    public static void Save(AppConfig config)
    {
        try
        {
            string dir = Path.GetDirectoryName(ConfigPath)!;
            Directory.CreateDirectory(dir);
            string tmp = ConfigPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(config, JsonOpts));
            File.Move(tmp, ConfigPath, overwrite: true);
        }
        catch
        {
            // Ignore write race on exit
        }
    }

    public static List<string> ScanMidiFiles(
        IEnumerable<string> folders,
        IEnumerable<string> explicitFiles,
        IEnumerable<string>? excludedFiles = null)
    {
        var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (excludedFiles != null)
        {
            foreach (var ex in excludedFiles)
            {
                string norm = AppConfig.NormalizePath(ex);
                if (!string.IsNullOrEmpty(norm)) excluded.Add(norm);
            }
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();

        void TryAdd(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            string ext = Path.GetExtension(path);
            bool isMidi = ext.Equals(".mid", StringComparison.OrdinalIgnoreCase)
                       || ext.Equals(".midi", StringComparison.OrdinalIgnoreCase);
            bool isSheet = !isMidi && CommunitySheetParser.IsCommunitySheetExtension(path);
            if (!isMidi && !isSheet)
                return;
            if (!File.Exists(path)) return;
            string full = Path.GetFullPath(path);
            if (excluded.Contains(full)) return;
            if (isSheet && !CommunitySheetParser.IsLikelySheetFile(full)) return;
            if (seen.Add(full)) result.Add(full);
        }

        string[] patterns = ["*.mid*", "*.skysheet", "*.genshinsheet", "*.json"];
        foreach (var folder in folders)
        {
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) continue;
            try
            {
                foreach (var pattern in patterns)
                {
                    foreach (var f in Directory.EnumerateFiles(folder, pattern, SearchOption.AllDirectories))
                    {
                        TryAdd(f);
                    }
                }
            }
            catch { }
        }

        foreach (var file in explicitFiles)
        {
            TryAdd(file);
        }

        result.Sort((a, b) => string.Compare(Path.GetFileName(a), Path.GetFileName(b), StringComparison.CurrentCultureIgnoreCase));
        return result;
    }
}

/// <summary>
/// 防止窗口被还原到已断开副屏或屏幕外坐标，彻底杜绝“窗口在屏外点不开”。
/// </summary>
public static class WindowBoundsHelper
{
    public static void ApplySafePlacement(Window window, SavedWindowRect saved, double defaultWidth, double defaultHeight, bool centerIfInvalid = true)
    {
        double w = !double.IsNaN(saved.Width) && saved.Width >= 240 && saved.Width <= SystemParameters.VirtualScreenWidth
            ? saved.Width
            : defaultWidth;
        double h = !double.IsNaN(saved.Height) && saved.Height >= 54 && saved.Height <= SystemParameters.VirtualScreenHeight
            ? saved.Height
            : defaultHeight;

        if (window.ResizeMode != ResizeMode.NoResize)
        {
            window.Width = w;
            window.Height = h;
        }

        double vx = SystemParameters.VirtualScreenLeft;
        double vy = SystemParameters.VirtualScreenTop;
        double vw = SystemParameters.VirtualScreenWidth;
        double vh = SystemParameters.VirtualScreenHeight;

        bool validPos = !double.IsNaN(saved.Left) && !double.IsNaN(saved.Top)
            && saved.Left >= vx - 40
            && saved.Top >= vy - 10
            && saved.Left + 80 <= vx + vw
            && saved.Top + 40 <= vy + vh;

        if (validPos)
        {
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = saved.Left;
            window.Top = saved.Top;
        }
        else if (centerIfInvalid)
        {
            var wa = SystemParameters.WorkArea;
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = Math.Max(wa.Left, wa.Left + (wa.Width - w) / 2);
            window.Top = Math.Max(wa.Top, wa.Top + (wa.Height - h) / 2);
        }
    }

    public static void EnsureOnScreen(Window window)
    {
        double vx = SystemParameters.VirtualScreenLeft;
        double vy = SystemParameters.VirtualScreenTop;
        double vw = SystemParameters.VirtualScreenWidth;
        double vh = SystemParameters.VirtualScreenHeight;

        bool offScreen = double.IsNaN(window.Left) || double.IsNaN(window.Top)
            || window.Left + 80 > vx + vw || window.Left < vx - 40
            || window.Top + 40 > vy + vh || window.Top < vy - 10;

        if (offScreen)
        {
            var wa = SystemParameters.WorkArea;
            window.Left = Math.Max(wa.Left, wa.Left + (wa.Width - window.ActualWidth) / 2);
            window.Top = Math.Max(wa.Top, wa.Top + (wa.Height - window.ActualHeight) / 2);
        }
    }

    public static SavedWindowRect Capture(Window window)
    {
        var rect = window.WindowState == WindowState.Normal
            ? new Rect(window.Left, window.Top, window.Width, window.Height)
            : window.RestoreBounds;

        return new SavedWindowRect
        {
            Left = rect.Left,
            Top = rect.Top,
            Width = rect.Width,
            Height = rect.Height
        };
    }

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public static void SetImmersiveDarkTitleBar(IntPtr hwnd, bool isDark)
    {
        if (hwnd == IntPtr.Zero) return;
        int val = isDark ? 1 : 0;
        _ = DwmSetWindowAttribute(hwnd, 20, ref val, sizeof(int));
    }

    public static void SetNoActivateToolWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        int ex = GetWindowLong(hwnd, GWL_EXSTYLE);
        SetWindowLong(hwnd, GWL_EXSTYLE, ex | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);
    }
}
