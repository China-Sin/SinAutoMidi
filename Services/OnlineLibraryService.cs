using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using MidiAutoPlayer.Core;

namespace MidiAutoPlayer.Services;

public sealed partial class OnlineLibraryService : IDisposable
{
    private const string BrowserUa = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36";

    private readonly HttpClient _http;
    private readonly HttpClient _tls12Http;
    private readonly OnlineLibraryConfig _onlineConfig;
    private readonly string _downloadRoot;
    private readonly string _cacheFile;
    private readonly string _vgCacheFile;
    private readonly string _pop909CacheFile;
    private readonly string _chimomoCacheFile;
    private readonly string _skySheetsCacheFile;

    private readonly object _githubCacheLock = new();
    private Dictionary<string, CachedGitHubRepo> _githubCache = new(StringComparer.OrdinalIgnoreCase);
    private CachedVgMusic? _vgCache;
    private CachedPop909? _pop909Cache;
    private CachedChimomo? _chimomoCache;
    private CachedSkySheets? _skySheetsCache;

    public int LastSearchTotalMatches { get; private set; }

    private sealed class CachedPop909Track
    {
        public string SongId { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Artist { get; set; } = string.Empty;
    }

    private sealed class CachedPop909
    {
        public DateTime CachedAtUtc { get; set; }
        public List<CachedPop909Track> Tracks { get; set; } = new();
    }

    private sealed class CachedGitHubRepo
    {
        public DateTime CachedAtUtc { get; set; }
        public List<string> MidiPaths { get; set; } = new();
    }

    private sealed class CachedVgTrack
    {
        public string Game { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string Platform { get; set; } = string.Empty;
        public string Url { get; set; } = string.Empty;
    }

    private sealed class CachedVgMusic
    {
        public DateTime CachedAtUtc { get; set; }
        public List<CachedVgTrack> Tracks { get; set; } = new();
    }

    private sealed class CachedChimomoTrack
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Uploader { get; set; } = string.Empty;
    }

    private sealed class CachedChimomo
    {
        public DateTime CachedAtUtc { get; set; }
        public List<CachedChimomoTrack> Tracks { get; set; } = new();
    }

    private sealed class CachedSkySheetTrack
    {
        public string Repo { get; set; } = string.Empty;
        public string Path { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string Category { get; set; } = string.Empty;
    }

    private sealed class CachedSkySheets
    {
        public DateTime CachedAtUtc { get; set; }
        public List<CachedSkySheetTrack> Tracks { get; set; } = new();
    }

    public OnlineLibraryService(OnlineLibraryConfig onlineConfig, string downloadRoot, string dataDir)
    {
        _onlineConfig = onlineConfig;
        _downloadRoot = downloadRoot;
        _cacheFile = Path.Combine(dataDir, "github_midi_cache.json");
        _vgCacheFile = Path.Combine(dataDir, "vgmusic_cache.json");
        _pop909CacheFile = Path.Combine(dataDir, "pop909_cache.json");
        _chimomoCacheFile = Path.Combine(dataDir, "chimomo_cache.json");
        _skySheetsCacheFile = Path.Combine(dataDir, "sky_sheets_cache.json");
        Directory.CreateDirectory(_downloadRoot);

        _http = CreateClient(forceTls12: false, disablePool: false);
        _tls12Http = CreateClient(forceTls12: true, disablePool: true);

        LoadGitHubCache();
        LoadVgCache();
        LoadPop909Cache();
        LoadChimomoCache();
        LoadSkySheetsCache();
    }

    private static HttpClient CreateClient(bool forceTls12, bool disablePool, IWebProxy? explicitProxy = null)
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            UseProxy = true,
            AllowAutoRedirect = true,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = disablePool ? TimeSpan.Zero : TimeSpan.FromSeconds(45),
            PooledConnectionIdleTimeout = disablePool ? TimeSpan.Zero : TimeSpan.FromSeconds(20),
            SslOptions = new SslClientAuthenticationOptions
            {
                EnabledSslProtocols = forceTls12 ? SslProtocols.Tls12 : (SslProtocols.Tls12 | SslProtocols.Tls13)
            }
        };
        if (explicitProxy != null)
        {
            handler.Proxy = explicitProxy;
        }

        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(20),
            DefaultRequestVersion = HttpVersion.Version11,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(BrowserUa);
        return client;
    }

    public string DownloadRoot => _downloadRoot;

    public string GetGitHubToken() => CredentialVault.Unprotect(_onlineConfig.EncryptedGitHubToken);

    public async Task<GitHubAccountInfo> VerifyGitHubLoginAsync(string token, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(token))
            return new GitHubAccountInfo { IsLoggedIn = false };

        using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/user");
        req.Headers.UserAgent.ParseAdd("SinAutoMidi/1.0");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());
        req.Headers.Accept.ParseAdd("application/vnd.github+json");

        using var resp = await SendWithRetryAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"GitHub 登录验证失败（HTTP {(int)resp.StatusCode}），请检查 Token 是否有效。");
        }

        string json = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);
        string login = doc.RootElement.TryGetProperty("login", out var lp) ? lp.GetString() ?? "" : "";

        int rem = 0, limit = 5000;
        if (resp.Headers.TryGetValues("X-RateLimit-Remaining", out var rv) && int.TryParse(rv.FirstOrDefault(), out var r)) rem = r;
        if (resp.Headers.TryGetValues("X-RateLimit-Limit", out var lv) && int.TryParse(lv.FirstOrDefault(), out var l)) limit = l;

        return new GitHubAccountInfo
        {
            IsLoggedIn = !string.IsNullOrEmpty(login),
            Username = login,
            RateLimitRemaining = rem,
            RateLimitTotal = limit
        };
    }

    public async Task<List<GitHubRepoSummary>> SearchGitHubMidiReposAsync(string keyword, CancellationToken ct = default)
    {
        string q = string.IsNullOrWhiteSpace(keyword) ? "genshin midi" : $"{keyword.Trim()} midi";
        string url = $"https://api.github.com/search/repositories?q={Uri.EscapeDataString(q)}&sort=stars&per_page=12";

        using var req = CreateGitHubRequest(url);
        using var resp = await SendWithRetryAsync(req, ct);
        if (resp.StatusCode == HttpStatusCode.Forbidden)
            throw new InvalidOperationException("GitHub 匿名搜索已达每小时限流，请在「账号登录」中登录 GitHub 账号以解锁 5000 次/小时额度。");
        resp.EnsureSuccessStatusCode();

        string json = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);
        var list = new List<GitHubRepoSummary>();
        if (doc.RootElement.TryGetProperty("items", out var items))
        {
            foreach (var it in items.EnumerateArray())
            {
                list.Add(new GitHubRepoSummary
                {
                    FullName = it.TryGetProperty("full_name", out var fn) ? fn.GetString() ?? "" : "",
                    Description = it.TryGetProperty("description", out var ds) ? ds.GetString() ?? "" : "",
                    Stars = it.TryGetProperty("stargazers_count", out var st) ? st.GetInt32() : 0
                });
            }
        }
        return list;
    }

    public async Task<List<OnlineTrackItem>> SearchAsync(string sourceId, string query, bool forceRefresh = false, CancellationToken ct = default)
    {
        query = (query ?? string.Empty).Trim();
        List<OnlineTrackItem> results = sourceId switch
        {
            "all" => await SearchAllFreeSourcesAsync(query, forceRefresh, ct),
            "chimomo" => await SearchChimomoAsync(query, forceRefresh, ct),
            "sky1984" => await SearchSkyCommunitySheetsAsync(query, forceRefresh, ct),
            "lyre" => await SearchLyreHubAsync(query, ct),
            "github_global" => await SearchGitHubGlobalMidisAsync(query, ct),
            "pop909" => await SearchPop909Async(query, forceRefresh, ct),
            "github" => await SearchGitHubCuratedAsync(query, forceRefresh, ct),
            "vgmusic" => await SearchVgMusicAsync(query, forceRefresh, ct),
            "bitmidi" => await SearchBitMidiAsync(query, ct),
            "archive" => await SearchInternetArchiveMidiAsync(query, ct),
            "midis101" => await SearchMidis101Async(query, ct),
            "midiworld" => await SearchMidiWorldAsync(query, ct),
            _ => await SearchCustomSourceAsync(sourceId, query, ct)
        };

        if (!string.IsNullOrWhiteSpace(query))
        {
            results = FilterAndRankSearchResults(results, query);
        }

        LastSearchTotalMatches = results.Count;

        // Mark already-downloaded files
        foreach (var item in results)
        {
            string expectedPath = GetTargetFilePath(item);
            if (File.Exists(expectedPath))
            {
                item.IsDownloaded = true;
                item.LocalPath = expectedPath;
            }
        }
        return results;
    }

    private async Task<List<OnlineTrackItem>> SearchAllFreeSourcesAsync(string query, bool forceRefresh, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            // When browsing without keyword, blend POP909 + Chimomo + Lyre + curated GitHub repos + VGMusic (all 100% full-length songs!)
            var browseTasks = new List<Task<List<OnlineTrackItem>>>
            {
                SafeSearchAsync(() => SearchPop909Async("", forceRefresh: false, ct)),
                SafeSearchAsync(() => SearchChimomoAsync("", forceRefresh: false, ct)),
                SafeSearchAsync(() => SearchSkyCommunitySheetsAsync("", forceRefresh: false, ct)),
                SafeSearchAsync(() => SearchLyreHubAsync("", ct)),
                SafeSearchAsync(() => SearchGitHubCuratedOnlyAsync("", forceRefresh, ct)),
                SafeSearchAsync(() => SearchVgMusicAsync("", forceRefresh: false, ct))
            };
            var browseBatches = await Task.WhenAll(browseTasks);
            return DeduplicateOnlineItems(browseBatches);
        }

        // Parallel search across ALL full-length free Chinese Pop + Community Sheets + Game + Global MIDI providers!
        var tasks = new List<Task<List<OnlineTrackItem>>>
        {
            SafeSearchAsync(() => SearchPop909Async(query, forceRefresh: false, ct)),
            SafeSearchAsync(() => SearchChimomoAsync(query, forceRefresh, ct)),
            SafeSearchAsync(() => SearchSkyCommunitySheetsAsync(query, forceRefresh, ct)),
            SafeSearchAsync(() => SearchLyreHubAsync(query, ct)),
            SafeSearchAsync(() => SearchGitHubCuratedOnlyAsync(query, forceRefresh, ct)),
            SafeSearchAsync(async () =>
            {
                using var ghCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                ghCts.CancelAfter(TimeSpan.FromSeconds(5));
                return await SearchGitHubGlobalMidisAsync(query, ghCts.Token);
            }),
            SafeSearchAsync(() => SearchBitMidiAsync(query, ct)),
            SafeSearchAsync(() => SearchInternetArchiveMidiAsync(query, ct)),
            SafeSearchAsync(() => SearchMidis101Async(query, ct)),
            SafeSearchAsync(() => SearchMidiWorldAsync(query, ct)),
            SafeSearchAsync(() => SearchVgMusicAsync(query, forceRefresh: false, ct))
        };

        var batches = await Task.WhenAll(tasks);
        return DeduplicateOnlineItems(batches);
    }

    private static List<OnlineTrackItem> FilterAndRankSearchResults(List<OnlineTrackItem> items, string query)
    {
        if (items.Count == 0 || string.IsNullOrWhiteSpace(query)) return items;

        string trimmed = query.Trim();
        string normFull = NormalizeMatchKey(trimmed);
        string[] tokens = trimmed.Split([' ', '\t', '　'], StringSplitOptions.RemoveEmptyEntries);
        string[] normTokens = tokens.Select(NormalizeMatchKey).Where(t => t.Length > 0).ToArray();

        // Bilingual aliases & artist signature songs (excluding the raw query itself)
        var extraAliases = ExpandSearchTerms(trimmed)
            .Where(t => !t.Equals(trimmed, StringComparison.OrdinalIgnoreCase))
            .ToList();
        extraAliases.AddRange(ExpandArtistSignatureTerms(trimmed));

        static bool ContainsToken(string raw, string norm, string tok, string normTok)
        {
            if (raw.Contains(tok, StringComparison.OrdinalIgnoreCase)) return true;
            return normTok.Length >= 2 && norm.Contains(normTok, StringComparison.Ordinal);
        }

        static bool ContainsAllTokens(string raw, string norm, string[] toks, string[] normToks)
        {
            if (toks.Length == 0) return true;
            for (int i = 0; i < toks.Length; i++)
            {
                string nt = i < normToks.Length ? normToks[i] : NormalizeMatchKey(toks[i]);
                if (!ContainsToken(raw, norm, toks[i], nt)) return false;
            }
            return true;
        }

        var scored = new List<(OnlineTrackItem Item, int Score, int Order)>(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            string title = item.Title ?? string.Empty;
            string normTitle = NormalizeMatchKey(title);
            string haystack = $"{title} {item.Subtitle}";
            string normHaystack = NormalizeMatchKey(haystack);

            int score = 0;
            if (title.Equals(trimmed, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrEmpty(normFull) && normTitle.Equals(normFull, StringComparison.Ordinal)))
            {
                score = 100;
            }
            else if (title.StartsWith(trimmed, StringComparison.OrdinalIgnoreCase) ||
                     (!string.IsNullOrEmpty(normFull) && normTitle.StartsWith(normFull, StringComparison.Ordinal)))
            {
                score = 85;
            }
            else if (title.Contains(trimmed, StringComparison.OrdinalIgnoreCase) ||
                     (normFull.Length >= 2 && normTitle.Contains(normFull, StringComparison.Ordinal)))
            {
                score = 70;
            }
            else if (ContainsAllTokens(title, normTitle, tokens, normTokens))
            {
                score = 55;
            }
            else if (ContainsAllTokens(haystack, normHaystack, tokens, normTokens))
            {
                score = 40;
            }
            else if (extraAliases.Count > 0 && MatchesAnyTerm(title, extraAliases))
            {
                score = 30;
            }
            else if (extraAliases.Count > 0 && MatchesAnyTerm(haystack, extraAliases))
            {
                score = 15;
            }

            if (score > 0)
            {
                scored.Add((item, score, i));
            }
        }

        scored.Sort((a, b) =>
        {
            int cmp = b.Score.CompareTo(a.Score);
            return cmp != 0 ? cmp : a.Order.CompareTo(b.Order);
        });

        return scored.Select(x => x.Item).ToList();
    }

    private static List<OnlineTrackItem> DeduplicateOnlineItems(IEnumerable<List<OnlineTrackItem>> batches)
    {
        var merged = new List<OnlineTrackItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var batch in batches)
        {
            foreach (var item in batch)
            {
                string key = !string.IsNullOrEmpty(item.DownloadUrl)
                    ? item.DownloadUrl
                    : !string.IsNullOrEmpty(item.PageUrl)
                        ? item.PageUrl
                        : $"{item.SourceId}:{item.Title}";
                if (seen.Add(key))
                {
                    merged.Add(item);
                }
            }
        }
        return merged;
    }

    private static async Task<List<OnlineTrackItem>> SafeSearchAsync(Func<Task<List<OnlineTrackItem>>> action)
    {
        try { return await action(); }
        catch { return new List<OnlineTrackItem>(); }
    }


    public async Task<string> DownloadTrackAsync(OnlineTrackItem item, CancellationToken ct = default)
    {
        string dlUrl = item.DownloadUrl;
        if (string.IsNullOrWhiteSpace(dlUrl) && item.SourceId == "bitmidi" && !string.IsNullOrWhiteSpace(item.PageUrl))
        {
            string pageHtml = await GetStringWithRetryAsync(item.PageUrl, ct);
            var m = Regex.Match(pageHtml, @"/uploads/\d+\.mid", RegexOptions.IgnoreCase);
            if (!m.Success)
                throw new InvalidOperationException("无法从 BitMidi 页面解析下载地址。");
            dlUrl = "https://bitmidi.com" + m.Value;
            item.DownloadUrl = dlUrl;
        }
        else if (string.IsNullOrWhiteSpace(dlUrl) && item.SourceId == "archive" && !string.IsNullOrWhiteSpace(item.PageUrl))
        {
            string identifier = item.PageUrl.TrimEnd('/').Split('/').LastOrDefault() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(identifier))
                throw new InvalidOperationException("无法解析 Internet Archive 条目 ID。");
            string metaJson = await GetStringWithRetryAsync($"https://archive.org/metadata/{Uri.EscapeDataString(identifier)}/files", ct);
            using var metaDoc = JsonDocument.Parse(metaJson);
            if (metaDoc.RootElement.TryGetProperty("result", out var filesEl) && filesEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var f in filesEl.EnumerateArray())
                {
                    string fname = GetJsonStr(f, "name");
                    if (fname.EndsWith(".mid", StringComparison.OrdinalIgnoreCase) || fname.EndsWith(".midi", StringComparison.OrdinalIgnoreCase))
                    {
                        dlUrl = $"https://archive.org/download/{Uri.EscapeDataString(identifier)}/{Uri.EscapeDataString(fname)}";
                        item.DownloadUrl = dlUrl;
                        break;
                    }
                }
            }
            if (string.IsNullOrWhiteSpace(dlUrl))
                throw new InvalidOperationException("该 Internet Archive 条目中未找到 .mid 音频文件。");
        }

        if (string.IsNullOrWhiteSpace(dlUrl))
            throw new InvalidOperationException("该曲目缺少有效下载地址。");

        byte[] bytes;
        bool isCommunitySheet = item.SourceId == "sky1984";
        if (isCommunitySheet)
        {
            byte[] rawBytes = await DownloadGitHubBytesWithFallbacksAsync(dlUrl, verifyMidiHeader: false, ct);
            string sheetText = DecodeTextWithBom(rawBytes);
            // Validate with our native CommunitySheetParser before saving
            _ = CommunitySheetParser.ParseJson(sheetText, item.Title + ".skysheet");
            bytes = Encoding.UTF8.GetBytes(sheetText);
        }
        else if (item.SourceId == "chimomo")
        {
            string json = await GetStringWithRetryAsync(dlUrl, ct);
            bytes = MidiWriter.FromToneJsJson(json);
        }
        else if (item.SourceId is "github" or "pop909")
        {
            bytes = await DownloadGitHubBytesWithFallbacksAsync(dlUrl, verifyMidiHeader: true, ct);
        }
        else
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, dlUrl);
            if (!string.IsNullOrWhiteSpace(item.PageUrl))
                req.Headers.Referrer = new Uri(item.PageUrl);
            var custom = _onlineConfig.CustomSources.FirstOrDefault(s => s.Id == item.SourceId);
            if (custom != null) ApplyCustomAuth(req, custom);

            using var resp = await SendWithRetryAsync(req, ct);
            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new InvalidOperationException($"下载失败（HTTP {(int)resp.StatusCode}）：该曲库需要登录或登录凭据已过期。");
            resp.EnsureSuccessStatusCode();
            bytes = await resp.Content.ReadAsByteArrayAsync(ct);
        }

        if (!isCommunitySheet && (bytes.Length < 14 || bytes[0] != 'M' || bytes[1] != 'T' || bytes[2] != 'h' || bytes[3] != 'd'))
        {
            throw new InvalidDataException("下载到的不是有效 MIDI 文件（可能需要先登录该站点或链接已失效）。");
        }

        string targetPath = GetTargetFilePath(item);
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        await File.WriteAllBytesAsync(targetPath, bytes, ct);

        item.IsDownloaded = true;
        item.LocalPath = targetPath;
        return targetPath;
    }

    public static List<(string Url, bool IsGitHubApi, bool SendToken)> BuildGitHubDownloadCandidates(string rawUrl)
    {
        var list = new List<(string Url, bool IsGitHubApi, bool SendToken)> { (rawUrl, false, true) };
        var m = Regex.Match(rawUrl, @"^https://raw\.githubusercontent\.com/([^/]+/[^/]+)/([^/]+)/(.+)$", RegexOptions.IgnoreCase);
        if (m.Success)
        {
            string repo = m.Groups[1].Value;
            string branch = m.Groups[2].Value;
            string escapedPath = m.Groups[3].Value;
            list.Add(($"https://api.github.com/repos/{repo}/contents/{escapedPath}", true, true));
            list.Add(($"https://cdn.jsdelivr.net/gh/{repo}@{branch}/{escapedPath}", false, false));
        }
        return list;
    }

    private async Task<byte[]> DownloadGitHubBytesWithFallbacksAsync(string rawUrl, bool verifyMidiHeader, CancellationToken ct)
    {
        var candidates = BuildGitHubDownloadCandidates(rawUrl);
        string token = GetGitHubToken();
        Exception? lastEx = null;

        foreach (var (url, isApi, sendToken) in candidates)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                if (isApi)
                {
                    req.Headers.UserAgent.ParseAdd("SinAutoMidi/1.0");
                    req.Headers.Accept.ParseAdd("application/vnd.github.raw");
                }
                if (sendToken && !string.IsNullOrWhiteSpace(token))
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

                using var resp = await SendWithRetryAsync(req, ct);
                if (!resp.IsSuccessStatusCode)
                {
                    lastEx = new HttpRequestException($"HTTP {(int)resp.StatusCode} ({url})");
                    continue;
                }
                byte[] bytes = await resp.Content.ReadAsByteArrayAsync(ct);
                if (!verifyMidiHeader)
                {
                    if (bytes.Length > 100) return bytes;
                    lastEx = new InvalidDataException("返回数据为空");
                    continue;
                }
                if (bytes.Length >= 14 && bytes[0] == 'M' && bytes[1] == 'T' && bytes[2] == 'h' && bytes[3] == 'd')
                    return bytes;
                lastEx = new InvalidDataException("返回内容非有效 MIDI 文件");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastEx = ex;
            }
        }

        throw lastEx ?? new HttpRequestException("GitHub 多通道下载均失败，请检查网络连接或代理节点后重试。");
    }

    public string GetTargetFilePath(OnlineTrackItem item)
    {
        string folder = SanitizeFileName(string.IsNullOrWhiteSpace(item.SourceName) ? item.SourceId : item.SourceName);
        string file = SanitizeFileName(item.Title);
        if (file.Length > 90) file = file[..90].Trim();
        if (string.IsNullOrWhiteSpace(file)) file = "midi_track";
        string ext = item.SourceId == "sky1984" ? ".skysheet" : ".mid";
        return Path.Combine(_downloadRoot, folder, file + ext);
    }

    private static string DecodeTextWithBom(byte[] raw)
    {
        if (raw.Length >= 2 && raw[0] == 0xFF && raw[1] == 0xFE)
            return Encoding.Unicode.GetString(raw, 2, raw.Length - 2);
        if (raw.Length >= 2 && raw[0] == 0xFE && raw[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(raw, 2, raw.Length - 2);
        if (raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF)
            return Encoding.UTF8.GetString(raw, 3, raw.Length - 3);
        return Encoding.UTF8.GetString(raw);
    }

    private HttpRequestMessage CreateGitHubRequest(string url)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd("SinAutoMidi/1.0");
        req.Headers.Accept.ParseAdd("application/vnd.github+json");
        string token = GetGitHubToken();
        if (!string.IsNullOrWhiteSpace(token))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        return req;
    }

    private static void ApplyCustomAuth(HttpRequestMessage req, CustomOnlineSource src)
    {
        string secret = CredentialVault.Unprotect(src.EncryptedSecret);
        switch (src.AuthType)
        {
            case OnlineAuthType.Basic when !string.IsNullOrWhiteSpace(src.Username):
                string creds = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{src.Username}:{secret}"));
                req.Headers.Authorization = new AuthenticationHeaderValue("Basic", creds);
                break;
            case OnlineAuthType.BearerToken when !string.IsNullOrWhiteSpace(secret):
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
                break;
            case OnlineAuthType.Cookie when !string.IsNullOrWhiteSpace(secret):
                req.Headers.TryAddWithoutValidation("Cookie", secret);
                break;
        }
    }

    private async Task<string> GetStringWithRetryAsync(string url, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        using var resp = await SendWithRetryAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync(ct);
    }

    private async Task<HttpResponseMessage> SendWithRetryAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Exception? lastEx = null;
        for (int attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                using var clone = CloneRequest(request);
                if (attempt == 0)
                {
                    return await _http.SendAsync(clone, HttpCompletionOption.ResponseContentRead, ct);
                }
                if (attempt <= 2)
                {
                    // Fallback to fresh unpooled TLS 1.2 + HTTP/1.1 connection to bypass Clash/middlebox TLS 1.3 EOF drops
                    clone.Headers.ConnectionClose = true;
                    return await _tls12Http.SendAsync(clone, HttpCompletionOption.ResponseContentRead, ct);
                }

                // Final attempt: re-read current Windows system proxy dynamically in case proxy toggled after app startup
                clone.Headers.ConnectionClose = true;
                using var freshClient = CreateClient(forceTls12: true, disablePool: true, explicitProxy: WebRequest.GetSystemWebProxy());
                using var rawResp = await freshClient.SendAsync(clone, HttpCompletionOption.ResponseContentRead, ct);
                byte[] body = await rawResp.Content.ReadAsByteArrayAsync(ct);
                var detached = new HttpResponseMessage(rawResp.StatusCode)
                {
                    ReasonPhrase = rawResp.ReasonPhrase,
                    Content = new ByteArrayContent(body)
                };
                foreach (var h in rawResp.Headers) detached.Headers.TryAddWithoutValidation(h.Key, h.Value);
                foreach (var h in rawResp.Content.Headers) detached.Content.Headers.TryAddWithoutValidation(h.Key, h.Value);
                return detached;
            }
            catch (Exception ex) when (attempt < 3 && !ct.IsCancellationRequested && (ex is HttpRequestException || ex is IOException || ex is TaskCanceledException))
            {
                lastEx = ex;
                await Task.Delay(250 * (attempt + 1), ct);
            }
        }

        string detail = lastEx?.InnerException?.Message ?? lastEx?.Message ?? "连接被远端或代理断开";
        throw new HttpRequestException($"网络 SSL/TLS 连接失败（{detail}）。请检查网络或切换代理节点后重试。", lastEx);
    }

    private static HttpRequestMessage CloneRequest(HttpRequestMessage src)
    {
        var copy = new HttpRequestMessage(src.Method, src.RequestUri)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact
        };
        foreach (var h in src.Headers)
            copy.Headers.TryAddWithoutValidation(h.Key, h.Value);
        return copy;
    }

    private static string GetJsonStr(JsonElement el, params string[] keys)
    {
        foreach (var k in keys)
        {
            if (el.TryGetProperty(k, out var prop) && prop.ValueKind == JsonValueKind.String)
                return prop.GetString()?.Trim() ?? "";
        }
        return string.Empty;
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
        {
            sb.Append(invalid.Contains(c) ? '_' : c);
        }
        return sb.ToString().Trim(' ', '.');
    }

    private static T? LoadJsonCache<T>(string path) where T : class
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path)) : null; }
        catch { return null; }
    }

    private static void SaveJsonCache<T>(string path, T? value) where T : class
    {
        if (value == null) return;
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmp = $"{path}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(value));
            File.Move(tmp, path, overwrite: true);
        }
        catch { }
    }

    private void LoadGitHubCache()
    {
        var loaded = new Dictionary<string, CachedGitHubRepo>(
            LoadJsonCache<Dictionary<string, CachedGitHubRepo>>(_cacheFile) ?? new(),
            StringComparer.OrdinalIgnoreCase);
        lock (_githubCacheLock) { _githubCache = loaded; }
    }

    private void SaveGitHubCache()
    {
        Dictionary<string, CachedGitHubRepo> snapshot;
        lock (_githubCacheLock)
        {
            snapshot = new Dictionary<string, CachedGitHubRepo>(_githubCache, StringComparer.OrdinalIgnoreCase);
        }
        SaveJsonCache(_cacheFile, snapshot);
    }
    private void LoadVgCache() => _vgCache = LoadJsonCache<CachedVgMusic>(_vgCacheFile);
    private void SaveVgCache() => SaveJsonCache(_vgCacheFile, _vgCache);
    private void LoadPop909Cache() => _pop909Cache = LoadJsonCache<CachedPop909>(_pop909CacheFile);
    private void SavePop909Cache() => SaveJsonCache(_pop909CacheFile, _pop909Cache);
    private void LoadChimomoCache() => _chimomoCache = LoadJsonCache<CachedChimomo>(_chimomoCacheFile);
    private void SaveChimomoCache() => SaveJsonCache(_chimomoCacheFile, _chimomoCache);
    private void LoadSkySheetsCache() => _skySheetsCache = LoadJsonCache<CachedSkySheets>(_skySheetsCacheFile);
    private void SaveSkySheetsCache() => SaveJsonCache(_skySheetsCacheFile, _skySheetsCache);

    public void Dispose()
    {
        _http.Dispose();
        _tls12Http.Dispose();
    }
}
