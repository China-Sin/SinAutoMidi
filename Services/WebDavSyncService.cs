using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MidiAutoPlayer.Core;

namespace MidiAutoPlayer.Services;

public sealed class WebDavFavoriteEntry
{
    public string Sha256 { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string RemoteFileName { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public double Speed { get; set; } = 1.0;
    public int TransposeSemitones { get; set; } = 0;
    public int OctaveShift { get; set; } = 0;
    public string UpdatedUtc { get; set; } = string.Empty;
}

public sealed class WebDavPlaylistEntry
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public List<string> SongSha256List { get; set; } = new();
}

public sealed class WebDavSyncManifest
{
    public int Version { get; set; } = 3;
    public string UpdatedUtc { get; set; } = string.Empty;
    public List<WebDavFavoriteEntry> Favorites { get; set; } = new();
    public List<WebDavPlaylistEntry> Playlists { get; set; } = new();
    public Dictionary<string, SongPlaybackProfile> SongProfiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, SongPlaybackProfile> SongPresetProfiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> RemovedFavoriteHashes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class WebDavSyncResult
{
    public bool Success { get; init; }
    public string Message { get; init; } = string.Empty;
    public int UploadedFiles { get; init; }
    public int DownloadedFiles { get; init; }
    public int TotalFavorites { get; init; }
}

/// <summary>
/// 轻量 WebDAV 同步服务：支持坚果云 / Alist / Nextcloud / NAS，实现跨设备上传与同步收藏夹及歌单。
/// </summary>
public sealed class WebDavSyncService : IDisposable
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private static readonly HttpMethod MethodMkcol = new("MKCOL");
    private static readonly HttpMethod MethodPropfind = new("PROPFIND");

    private readonly HttpClient _http;
    private readonly SemaphoreSlim _syncLock = new(1, 1);

    public WebDavSyncService()
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        _http = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("SinAutoMidi/1.0");
    }

    public async Task<WebDavSyncResult> TestConnectionAsync(WebDavConfig cfg, string? plainPasswordOverride = null, CancellationToken ct = default)
    {
        if (!TryBuildCredentials(cfg, plainPasswordOverride, out string baseUri, out AuthenticationHeaderValue auth, out string err))
            return new WebDavSyncResult { Success = false, Message = err };

        try
        {
            // Verify root endpoint via PROPFIND Depth: 0
            using var req = new HttpRequestMessage(MethodPropfind, baseUri);
            req.Headers.Authorization = auth;
            req.Headers.Add("Depth", "0");
            using var resp = await _http.SendAsync(req, ct);

            if (resp.StatusCode == HttpStatusCode.Unauthorized || resp.StatusCode == HttpStatusCode.Forbidden)
                return new WebDavSyncResult { Success = false, Message = "认证失败：请检查 WebDAV 账号或应用密码。" };

            if (!resp.IsSuccessStatusCode && (int)resp.StatusCode != 207)
                return new WebDavSyncResult { Success = false, Message = $"连接失败：HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}" };

            // Ensure remote folder and files subfolder exist
            string folderUri = CombineUri(baseUri, cfg.RemoteFolder);
            await EnsureCollectionAsync(folderUri, auth, ct);
            await EnsureCollectionAsync(CombineUri(folderUri, "files"), auth, ct);

            return new WebDavSyncResult { Success = true, Message = $"连接成功！远程目录「{SanitizeFolderSegment(cfg.RemoteFolder)}」已就绪。" };
        }
        catch (Exception ex)
        {
            return new WebDavSyncResult { Success = false, Message = $"连接异常：{ex.Message}" };
        }
    }

    public async Task<WebDavSyncResult> UploadFavoritesAsync(AppConfig config, CancellationToken ct = default)
    {
        await _syncLock.WaitAsync(ct);
        try
        {
            var cfg = config.WebDav;
            if (!TryBuildCredentials(cfg, null, out string baseUri, out AuthenticationHeaderValue auth, out string err))
                return new WebDavSyncResult { Success = false, Message = err };

            string folderUri = CombineUri(baseUri, cfg.RemoteFolder);
            string filesUri = CombineUri(folderUri, "files");
            await EnsureCollectionAsync(folderUri, auth, ct);
            await EnsureCollectionAsync(filesUri, auth, ct);

            // Collect all files referenced by Favorites + Custom Playlists
            var favoriteNorms = config.FavoritePaths
                .Select(AppConfig.NormalizePath)
                .Where(p => !string.IsNullOrEmpty(p) && File.Exists(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var manifest = new WebDavSyncManifest
            {
                Version = 3,
                UpdatedUtc = DateTime.UtcNow.ToString("O")
            };

            var pathToHash = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var uploadedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int uploadedFiles = 0;

            async Task<WebDavFavoriteEntry?> EnsureFileUploadedAsync(string localPath)
            {
                string hash = ComputeSha256(localPath);
                pathToHash[localPath] = hash;
                string fileName = Path.GetFileName(localPath);
                string remoteFileName = BuildRemoteFileName(hash, fileName);

                if (uploadedSet.Add(remoteFileName))
                {
                    string fileUrl = CombineUri(filesUri, remoteFileName);
                    if (!await RemoteFileExistsAsync(fileUrl, auth, ct))
                    {
                        byte[] bytes = await File.ReadAllBytesAsync(localPath, ct);
                        string contentType = CommunitySheetParser.IsCommunitySheetExtension(localPath)
                            ? "application/json"
                            : "audio/midi";
                        await PutBytesAsync(fileUrl, bytes, contentType, auth, ct);
                        uploadedFiles++;
                    }
                }

                config.TryGetSongProfile(localPath, config.SelectedPresetId, out var prof);
                string customName = config.GetCustomSongName(localPath);
                return new WebDavFavoriteEntry
                {
                    Sha256 = hash,
                    FileName = fileName,
                    RemoteFileName = remoteFileName,
                    Title = !string.IsNullOrEmpty(customName) ? customName : Path.GetFileNameWithoutExtension(fileName),
                    Speed = prof.Speed,
                    TransposeSemitones = prof.TransposeSemitones,
                    OctaveShift = prof.OctaveShift,
                    UpdatedUtc = DateTime.UtcNow.ToString("O")
                };
            }

            foreach (var favPath in favoriteNorms)
            {
                var entry = await EnsureFileUploadedAsync(favPath);
                if (entry != null) manifest.Favorites.Add(entry);
            }

            foreach (var pl in config.Playlists)
            {
                var plEntry = new WebDavPlaylistEntry { Id = pl.Id, Name = pl.Name };
                foreach (var sp in pl.SongPaths.Select(AppConfig.NormalizePath).Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (!pathToHash.TryGetValue(sp, out var hash))
                    {
                        var entry = await EnsureFileUploadedAsync(sp);
                        hash = entry?.Sha256 ?? string.Empty;
                    }
                    if (!string.IsNullOrEmpty(hash) && !plEntry.SongSha256List.Contains(hash, StringComparer.OrdinalIgnoreCase))
                        plEntry.SongSha256List.Add(hash);
                }
                manifest.Playlists.Add(plEntry);
            }

            // Export legacy SongProfiles, preset-scoped SongPresetProfiles (including track selection), and tombstones
            ExportProfilesToManifest(config, pathToHash, manifest);

            string manifestJson = JsonSerializer.Serialize(manifest, JsonOpts);
            await PutBytesAsync(CombineUri(folderUri, "favorites.json"), Encoding.UTF8.GetBytes(manifestJson), "application/json", auth, ct);

            cfg.LastSyncUtc = DateTime.UtcNow.ToString("O");
            cfg.HasPendingUpload = false;
            ConfigStore.Save(config);

            return new WebDavSyncResult
            {
                Success = true,
                UploadedFiles = uploadedFiles,
                TotalFavorites = manifest.Favorites.Count,
                Message = uploadedFiles > 0
                    ? $"收藏夹已上传至 WebDAV（共 {manifest.Favorites.Count} 首收藏，新上传 {uploadedFiles} 个 MIDI）"
                    : $"收藏夹已上传至 WebDAV（共 {manifest.Favorites.Count} 首收藏，文件均已最新）"
            };
        }
        catch (Exception ex)
        {
            return new WebDavSyncResult { Success = false, Message = $"WebDAV 上传失败：{ex.Message}" };
        }
        finally
        {
            _syncLock.Release();
        }
    }

    public async Task<WebDavSyncResult> SyncFavoritesAsync(AppConfig config, IEnumerable<string> knownLocalMidiPaths, CancellationToken ct = default)
    {
        await _syncLock.WaitAsync(ct);
        int downloadedFiles = 0;
        try
        {
            var cfg = config.WebDav;
            if (!TryBuildCredentials(cfg, null, out string baseUri, out AuthenticationHeaderValue auth, out string err))
                return new WebDavSyncResult { Success = false, Message = err };

            string folderUri = CombineUri(baseUri, cfg.RemoteFolder);
            string filesUri = CombineUri(folderUri, "files");
            await EnsureCollectionAsync(folderUri, auth, ct);
            await EnsureCollectionAsync(filesUri, auth, ct);

            // 1. Build local hash index so we reuse existing files without duplicating
            var hashToLocalPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in knownLocalMidiPaths.Concat(config.FavoritePaths))
            {
                if (string.IsNullOrWhiteSpace(p) || !File.Exists(p)) continue;
                try
                {
                    string norm = AppConfig.NormalizePath(p);
                    string h = ComputeSha256(norm);
                    hashToLocalPath.TryAdd(h, norm);
                }
                catch { }
            }

            // 2. Pull remote manifest if it exists
            WebDavSyncManifest? remoteManifest = await TryGetManifestAsync(CombineUri(folderUri, "favorites.json"), auth, ct);
            Directory.CreateDirectory(ConfigStore.WebDavSyncedDirectory);

            if (remoteManifest != null)
            {
                foreach (var entry in remoteManifest.Favorites)
                {
                    if (string.IsNullOrWhiteSpace(entry.Sha256)) continue;
                    if (IsTombstonedAfter(config.WebDav.RemovedFavoriteHashes, entry.Sha256, entry.UpdatedUtc))
                        continue;

                    string? localPath = null;
                    if (!hashToLocalPath.TryGetValue(entry.Sha256, out localPath) || !File.Exists(localPath))
                    {
                        string remoteName = string.IsNullOrWhiteSpace(entry.RemoteFileName)
                            ? BuildRemoteFileName(entry.Sha256, entry.FileName)
                            : entry.RemoteFileName;
                        byte[]? data = await TryGetBytesAsync(CombineUri(filesUri, remoteName), auth, ct);
                        if (data != null && data.Length > 0)
                        {
                            localPath = SaveSyncedMidiFile(entry.FileName, entry.Sha256, data);
                            hashToLocalPath[entry.Sha256] = localPath;
                            downloadedFiles++;
                        }
                    }

                    if (!string.IsNullOrEmpty(localPath) && File.Exists(localPath))
                    {
                        config.UnexcludeFile(localPath);
                        config.AddFavorite(localPath);
                        string defaultStem = Path.GetFileNameWithoutExtension(localPath);
                        if (!string.IsNullOrWhiteSpace(entry.Title) &&
                            !entry.Title.Equals(defaultStem, StringComparison.OrdinalIgnoreCase) &&
                            config.GetDisplayTitle(localPath, defaultStem).Equals(defaultStem, StringComparison.OrdinalIgnoreCase))
                        {
                            config.SetCustomSongName(localPath, entry.Title);
                        }
                        if (!config.TryGetSongProfile(localPath, out _))
                        {
                            double spd = entry.Speed > 0 ? entry.Speed : 1.0;
                            if (Math.Abs(spd - 1.0) >= 0.001 || entry.TransposeSemitones != 0 || entry.OctaveShift != 0)
                                config.SetSongProfile(localPath, spd, entry.TransposeSemitones, entry.OctaveShift);
                        }
                    }
                }

                // Merge remote tombstones, profiles (legacy + preset-scoped + track selection), and custom playlists
                MergeRemoteManifestIntoConfig(config, remoteManifest, hashToLocalPath);
            }
        }
        catch (Exception ex)
        {
            return new WebDavSyncResult { Success = false, Message = $"WebDAV 拉取失败：{ex.Message}" };
        }
        finally
        {
            _syncLock.Release();
        }

        // 3. Push merged state back up so both devices stay in sync
        var upRes = await UploadFavoritesAsync(config, ct);
        if (!upRes.Success) return upRes;

        return new WebDavSyncResult
        {
            Success = true,
            DownloadedFiles = downloadedFiles,
            UploadedFiles = upRes.UploadedFiles,
            TotalFavorites = upRes.TotalFavorites,
            Message = $"WebDAV 同步完成：拉取 {downloadedFiles} 首、上传 {upRes.UploadedFiles} 首，共 {upRes.TotalFavorites} 首收藏"
        };
    }

    public static string ResolveSyncedFileName(string? originalFileName, string sha256)
    {
        string prefix = sha256.Length >= 8 ? sha256[..8] : sha256;
        string safe = SanitizeFileName(string.IsNullOrWhiteSpace(originalFileName) ? $"song_{prefix}.mid" : originalFileName);
        if (!safe.EndsWith(".mid", StringComparison.OrdinalIgnoreCase) &&
            !safe.EndsWith(".midi", StringComparison.OrdinalIgnoreCase) &&
            !CommunitySheetParser.IsCommunitySheetExtension(safe))
        {
            safe += ".mid";
        }
        return safe;
    }

    public static void ExportProfilesToManifest(
        AppConfig config,
        IDictionary<string, string> pathToHash,
        WebDavSyncManifest manifest)
    {
        string GetOrComputeHash(string filePath)
        {
            string norm = AppConfig.NormalizePath(filePath);
            if (!pathToHash.TryGetValue(norm, out var sha))
            {
                sha = ComputeSha256(norm);
                pathToHash[norm] = sha;
            }
            return sha;
        }

        if (config.SongProfiles != null)
        {
            foreach (var kv in config.SongProfiles)
            {
                if (string.IsNullOrWhiteSpace(kv.Key) || !File.Exists(kv.Key) || kv.Value == null) continue;
                try
                {
                    string sha = GetOrComputeHash(kv.Key);
                    manifest.SongProfiles[sha] = new SongPlaybackProfile
                    {
                        Speed = kv.Value.Speed,
                        TransposeSemitones = kv.Value.TransposeSemitones,
                        OctaveShift = kv.Value.OctaveShift,
                        EnabledTrackIndices = kv.Value.EnabledTrackIndices != null ? new List<int>(kv.Value.EnabledTrackIndices) : null,
                        LoopStartMs = kv.Value.LoopStartMs,
                        LoopEndMs = kv.Value.LoopEndMs
                    };
                }
                catch { }
            }
        }

        if (config.SongPresetProfiles != null)
        {
            foreach (var kv in config.SongPresetProfiles)
            {
                if (string.IsNullOrWhiteSpace(kv.Key) || kv.Value == null) continue;
                int sep = kv.Key.LastIndexOf('|');
                if (sep <= 0 || sep >= kv.Key.Length - 1) continue;
                string filePath = kv.Key[..sep];
                string presetId = kv.Key[(sep + 1)..];
                if (!File.Exists(filePath)) continue;
                try
                {
                    string sha = GetOrComputeHash(filePath);
                    manifest.SongPresetProfiles[$"{sha}|{presetId}"] = new SongPlaybackProfile
                    {
                        Speed = kv.Value.Speed,
                        TransposeSemitones = kv.Value.TransposeSemitones,
                        OctaveShift = kv.Value.OctaveShift,
                        EnabledTrackIndices = kv.Value.EnabledTrackIndices != null ? new List<int>(kv.Value.EnabledTrackIndices) : null,
                        LoopStartMs = kv.Value.LoopStartMs,
                        LoopEndMs = kv.Value.LoopEndMs
                    };
                }
                catch { }
            }
        }

        if (config.WebDav.RemovedFavoriteHashes != null)
        {
            foreach (var kv in config.WebDav.RemovedFavoriteHashes)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                    manifest.RemovedFavoriteHashes[kv.Key] = kv.Value;
            }
        }
    }

    public static void MergeRemoteManifestIntoConfig(
        AppConfig config,
        WebDavSyncManifest remoteManifest,
        IReadOnlyDictionary<string, string> hashToLocalPath)
    {
        // 1. Merge remote favorite tombstones and remove locally-favorited items deleted on another device
        if (remoteManifest.RemovedFavoriteHashes != null && remoteManifest.RemovedFavoriteHashes.Count > 0)
        {
            config.WebDav.RemovedFavoriteHashes ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in remoteManifest.RemovedFavoriteHashes)
            {
                if (string.IsNullOrWhiteSpace(kv.Key) || string.IsNullOrWhiteSpace(kv.Value)) continue;
                if (!config.WebDav.RemovedFavoriteHashes.TryGetValue(kv.Key, out var existingUtc) ||
                    CompareUtcIso(kv.Value, existingUtc) > 0)
                {
                    config.WebDav.RemovedFavoriteHashes[kv.Key] = kv.Value;
                }

                // If remote removed this favorite and it's not actively re-favorited with a newer timestamp, remove locally
                var activeRemote = remoteManifest.Favorites.FirstOrDefault(f => f.Sha256.Equals(kv.Key, StringComparison.OrdinalIgnoreCase));
                bool activeNewer = activeRemote != null && CompareUtcIso(activeRemote.UpdatedUtc, kv.Value) > 0;
                if (!activeNewer && hashToLocalPath.TryGetValue(kv.Key, out var localFavPath))
                {
                    config.FavoritePaths.RemoveAll(p => AppConfig.NormalizePath(p).Equals(AppConfig.NormalizePath(localFavPath), StringComparison.OrdinalIgnoreCase));
                }
            }
        }

        // 2. Merge legacy per-song playback profiles by SHA-256
        if (remoteManifest.SongProfiles != null)
        {
            foreach (var kv in remoteManifest.SongProfiles)
            {
                if (kv.Value == null) continue;
                if (hashToLocalPath.TryGetValue(kv.Key, out var lp) && File.Exists(lp) && !config.TryGetSongProfile(lp, out _))
                {
                    double spd = kv.Value.Speed > 0 ? kv.Value.Speed : 1.0;
                    config.SetSongProfile(lp, null, spd, kv.Value.TransposeSemitones, kv.Value.OctaveShift, kv.Value.EnabledTrackIndices, kv.Value.LoopStartMs, kv.Value.LoopEndMs);
                }
            }
        }

        // 3. Merge preset-scoped playback profiles ("{sha256}|{presetId}") including EnabledTrackIndices
        if (remoteManifest.SongPresetProfiles != null)
        {
            foreach (var kv in remoteManifest.SongPresetProfiles)
            {
                if (string.IsNullOrWhiteSpace(kv.Key) || kv.Value == null) continue;
                int sep = kv.Key.LastIndexOf('|');
                if (sep <= 0 || sep >= kv.Key.Length - 1) continue;
                string sha = kv.Key[..sep];
                string presetId = kv.Key[(sep + 1)..];
                if (!hashToLocalPath.TryGetValue(sha, out var lp) || !File.Exists(lp)) continue;

                string localScopedKey = AppConfig.MakeSongPresetKey(lp, presetId);
                bool hasLocalScoped = config.SongPresetProfiles != null && config.SongPresetProfiles.ContainsKey(localScopedKey);
                if (!hasLocalScoped)
                {
                    double spd = kv.Value.Speed > 0 ? kv.Value.Speed : 1.0;
                    config.SetSongProfile(lp, presetId, spd, kv.Value.TransposeSemitones, kv.Value.OctaveShift, kv.Value.EnabledTrackIndices, kv.Value.LoopStartMs, kv.Value.LoopEndMs);
                }
            }
        }

        // 4. Merge remote custom playlists
        foreach (var rpl in remoteManifest.Playlists)
        {
            if (string.IsNullOrWhiteSpace(rpl.Name)) continue;
            var localPl = config.Playlists.FirstOrDefault(p => p.Id == rpl.Id)
                ?? config.Playlists.FirstOrDefault(p => p.Name.Equals(rpl.Name, StringComparison.OrdinalIgnoreCase));
            if (localPl == null)
            {
                localPl = new PlaylistModel { Id = string.IsNullOrWhiteSpace(rpl.Id) ? Guid.NewGuid().ToString("N") : rpl.Id, Name = rpl.Name };
                config.Playlists.Add(localPl);
            }
            foreach (var sha in rpl.SongSha256List)
            {
                if (hashToLocalPath.TryGetValue(sha, out var lp) && File.Exists(lp))
                {
                    config.AddSongToPlaylist(localPl.Id, lp);
                }
            }
        }
    }

    private static bool IsTombstonedAfter(Dictionary<string, string>? tombstones, string sha256, string entryUpdatedUtc)
    {
        if (tombstones == null || string.IsNullOrWhiteSpace(sha256)) return false;
        if (!tombstones.TryGetValue(sha256, out var removedUtc) || string.IsNullOrWhiteSpace(removedUtc)) return false;
        return CompareUtcIso(removedUtc, entryUpdatedUtc) >= 0;
    }

    private static int CompareUtcIso(string? a, string? b)
    {
        bool okA = DateTimeOffset.TryParse(a, out var dtA);
        bool okB = DateTimeOffset.TryParse(b, out var dtB);
        if (okA && okB) return dtA.CompareTo(dtB);
        if (okA) return 1;
        if (okB) return -1;
        return 0;
    }

    private static string SaveSyncedMidiFile(string originalFileName, string sha256, byte[] data)
    {
        string safe = ResolveSyncedFileName(originalFileName, sha256);

        string target = Path.Combine(ConfigStore.WebDavSyncedDirectory, safe);
        if (File.Exists(target))
        {
            try
            {
                if (ComputeSha256(target).Equals(sha256, StringComparison.OrdinalIgnoreCase))
                    return Path.GetFullPath(target);
            }
            catch { }

            string stem = Path.GetFileNameWithoutExtension(safe);
            string ext = Path.GetExtension(safe);
            target = Path.Combine(ConfigStore.WebDavSyncedDirectory, $"{stem}_{sha256[..6]}{ext}");
        }

        File.WriteAllBytes(target, data);
        return Path.GetFullPath(target);
    }

    private async Task EnsureCollectionAsync(string collectionUri, AuthenticationHeaderValue auth, CancellationToken ct)
    {
        string dirUrl = collectionUri.EndsWith('/') ? collectionUri : collectionUri + "/";
        using var req = new HttpRequestMessage(MethodMkcol, dirUrl);
        req.Headers.Authorization = auth;
        using var resp = await _http.SendAsync(req, ct);
        // 201 Created, 405 Method Not Allowed (already exists), 301/302/409 (already exists on some servers)
        if (resp.StatusCode == HttpStatusCode.Unauthorized || resp.StatusCode == HttpStatusCode.Forbidden)
            throw new InvalidOperationException("WebDAV 认证失败，请检查账号和密码。");
    }

    private async Task<bool> RemoteFileExistsAsync(string fileUrl, AuthenticationHeaderValue auth, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Head, fileUrl);
        req.Headers.Authorization = auth;
        using var resp = await _http.SendAsync(req, ct);
        return resp.IsSuccessStatusCode;
    }

    private async Task PutBytesAsync(string url, byte[] data, string contentType, AuthenticationHeaderValue auth, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Put, url);
        req.Headers.Authorization = auth;
        req.Content = new ByteArrayContent(data);
        req.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        using var resp = await _http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"PUT 失败：HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}");
    }

    private async Task<byte[]?> TryGetBytesAsync(string url, AuthenticationHeaderValue auth, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = auth;
        using var resp = await _http.SendAsync(req, ct);
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"GET 失败：HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}");
        return await resp.Content.ReadAsByteArrayAsync(ct);
    }

    private async Task<WebDavSyncManifest?> TryGetManifestAsync(string url, AuthenticationHeaderValue auth, CancellationToken ct)
    {
        byte[]? bytes = await TryGetBytesAsync(url, auth, ct);
        if (bytes == null || bytes.Length == 0) return null;
        return JsonSerializer.Deserialize<WebDavSyncManifest>(Encoding.UTF8.GetString(bytes), JsonOpts);
    }

    private static bool TryBuildCredentials(
        WebDavConfig cfg,
        string? plainPasswordOverride,
        out string baseUri,
        out AuthenticationHeaderValue auth,
        out string error)
    {
        baseUri = string.Empty;
        auth = new AuthenticationHeaderValue("Basic", string.Empty);
        error = string.Empty;

        string rawUrl = (cfg.ServerUrl ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(rawUrl) || !Uri.TryCreate(rawUrl, UriKind.Absolute, out var parsed) ||
            (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps))
        {
            error = "请先填写有效的 WebDAV 服务器地址（如 https://dav.jianguoyun.com/dav/）。";
            return false;
        }

        string user = (cfg.Username ?? string.Empty).Trim();
        string pass = plainPasswordOverride ?? CredentialVault.Unprotect(cfg.EncryptedPassword);
        if (string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(pass))
        {
            error = "请先填写 WebDAV 账号与应用密码。";
            return false;
        }

        baseUri = rawUrl.TrimEnd('/') + "/";
        string token = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{pass}"));
        auth = new AuthenticationHeaderValue("Basic", token);
        return true;
    }

    private static string CombineUri(string baseUrl, string segment)
    {
        string cleanBase = baseUrl.TrimEnd('/');
        string cleanSeg = SanitizeFolderSegment(segment);
        return $"{cleanBase}/{Uri.EscapeDataString(cleanSeg)}";
    }

    private static string SanitizeFolderSegment(string? segment)
    {
        string s = (segment ?? string.Empty).Trim().Trim('/');
        return string.IsNullOrWhiteSpace(s) ? "SinAutoMidi" : s;
    }

    private static string BuildRemoteFileName(string sha256, string originalFileName)
    {
        string prefix = sha256.Length >= 8 ? sha256[..8] : sha256;
        string safe = SanitizeFileName(originalFileName);
        if (safe.Length > 80)
        {
            string ext = Path.GetExtension(safe);
            safe = safe[..(80 - ext.Length)] + ext;
        }
        return $"{prefix}_{safe}";
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
        {
            sb.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
        }
        string result = sb.ToString().Trim();
        return string.IsNullOrWhiteSpace(result) ? "song.mid" : result;
    }

    public static string ComputeSha256(string filePath)
    {
        using var sha = SHA256.Create();
        using var fs = File.OpenRead(filePath);
        byte[] hash = sha.ComputeHash(fs);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public void Dispose()
    {
        _http.Dispose();
        _syncLock.Dispose();
    }
}
