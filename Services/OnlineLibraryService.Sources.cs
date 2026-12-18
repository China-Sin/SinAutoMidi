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

public sealed partial class OnlineLibraryService
{
    /// <summary>
    /// Searches GitHub repositories matching the query + "midi" and dynamically scans their git trees for real .mid files
    /// (GitHub's legacy REST /search/code API excludes binary .mid files, so repo+tree discovery works reliably!).
    /// </summary>
    public async Task<List<OnlineTrackItem>> SearchGitHubGlobalMidisAsync(string query, CancellationToken ct)
    {
        string effective = string.IsNullOrWhiteSpace(query) ? "piano" : query.Trim();
        var terms = ExpandSearchTerms(effective);
        var repoQueries = new List<string> { $"{effective} midi" };
        string intl = GetInternationalQuery(effective);
        if (!intl.Equals(effective, StringComparison.OrdinalIgnoreCase))
            repoQueries.Add($"{intl} midi");

        var candidateRepos = new List<(string FullName, bool RepoMatchesQuery)>();
        var seenRepos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rq in repoQueries)
        {
            string url = $"https://api.github.com/search/repositories?q={Uri.EscapeDataString(rq)}&sort=stars&per_page=8";
            using var req = CreateGitHubRequest(url);
            using var resp = await SendWithRetryAsync(req, ct);
            if (resp.StatusCode == HttpStatusCode.Unauthorized)
                throw new InvalidOperationException("GitHub 登录凭据已失效，请在「源/登录」中重新登录。");
            if (resp.StatusCode == HttpStatusCode.Forbidden || (int)resp.StatusCode == 429)
            {
                if (candidateRepos.Count > 0) break;
                throw new InvalidOperationException("GitHub 搜索频率受限，请在「源/登录」登录 GitHub 账号或稍后重试。");
            }
            if (!resp.IsSuccessStatusCode) continue;

            string json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("items", out var items)) continue;

            foreach (var it in items.EnumerateArray())
            {
                string fn = it.TryGetProperty("full_name", out var fnp) ? fnp.GetString() ?? "" : "";
                string desc = it.TryGetProperty("description", out var dp) ? dp.GetString() ?? "" : "";
                int sizeKb = it.TryGetProperty("size", out var sp) && sp.TryGetInt32(out int sz) ? sz : 0;
                if (string.IsNullOrWhiteSpace(fn) || sizeKb < 10 || !seenRepos.Add(fn)) continue;
                bool repoMatches = MatchesAnyTerm(fn + " " + desc, terms);
                candidateRepos.Add((fn, repoMatches));
                if (candidateRepos.Count >= 10) break;
            }
        }

        var list = new List<OnlineTrackItem>();
        var listLock = new object();
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var sem = new SemaphoreSlim(4);

        var scanTasks = candidateRepos.Select(async cand =>
        {
            await sem.WaitAsync(ct);
            try
            {
                List<string>? paths = null;
                lock (_githubCacheLock)
                {
                    if (_githubCache.TryGetValue(cand.FullName, out var cached) &&
                        DateTime.UtcNow - cached.CachedAtUtc < TimeSpan.FromHours(24))
                    {
                        paths = cached.MidiPaths;
                    }
                }
                if (paths == null)
                {
                    paths = await FetchGitHubRepoMidiPathsAsync(cand.FullName, ct);
                    lock (_githubCacheLock)
                    {
                        _githubCache[cand.FullName] = new CachedGitHubRepo { CachedAtUtc = DateTime.UtcNow, MidiPaths = paths };
                    }
                }

                var matched = new List<OnlineTrackItem>();
                foreach (var p in paths)
                {
                    string fileName = Path.GetFileNameWithoutExtension(p);
                    if (fileName.EndsWith(".mid", StringComparison.OrdinalIgnoreCase)) fileName = fileName[..^4];
                    if (!cand.RepoMatchesQuery && !MatchesAnyTerm(p, terms)) continue;

                    string escapedPath = string.Join("/", p.Split('/').Select(Uri.EscapeDataString));
                    string rawUrl = $"https://raw.githubusercontent.com/{cand.FullName}/HEAD/{escapedPath}";
                    matched.Add(new OnlineTrackItem
                    {
                        Title = string.IsNullOrWhiteSpace(fileName) ? Path.GetFileName(p) : fileName,
                        Subtitle = $"GitHub 全站 · {cand.FullName}",
                        SourceId = "github",
                        SourceName = "GitHub全站",
                        DownloadUrl = rawUrl
                    });
                    if (matched.Count >= 60) break;
                }

                lock (listLock)
                {
                    foreach (var it in matched)
                    {
                        if (seenUrls.Add(it.DownloadUrl)) list.Add(it);
                    }
                }
            }
            catch { }
            finally
            {
                sem.Release();
            }
        }).ToList();

        await Task.WhenAll(scanTasks);
        SaveGitHubCache();
        return list;
    }

    // ---------------- Chimomo 云端曲库 (autoplay.chimomo.cn · 完整全曲 · 本地全量索引) ----------------

    private async Task<List<OnlineTrackItem>> SearchChimomoAsync(string query, bool forceRefresh, CancellationToken ct)
    {
        if (forceRefresh || _chimomoCache == null || _chimomoCache.Tracks.Count == 0 ||
            DateTime.UtcNow - _chimomoCache.CachedAtUtc > TimeSpan.FromHours(24))
        {
            try
            {
                var allTracks = new List<CachedChimomoTrack>();
                var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                // Fetch page 1 first to learn exact pageCount, then fetch remaining pages in parallel!
                int totalPages = 1;
                string firstJson = await GetStringWithRetryAsync("https://autoplay.chimomo.cn/api/v1/song/list?pageNo=1&pageSize=100", ct);
                using (var doc = JsonDocument.Parse(firstJson))
                {
                    if (doc.RootElement.TryGetProperty("data", out var dataObj) && dataObj.ValueKind == JsonValueKind.Object)
                    {
                        if (dataObj.TryGetProperty("pageCount", out var pcEl) && pcEl.TryGetInt32(out int pc) && pc > 1)
                            totalPages = Math.Min(pc, 40);
                        AppendChimomoTracks(dataObj, allTracks, seenIds);
                    }
                }

                if (totalPages > 1)
                {
                    var listLock = new object();
                    using var sem = new SemaphoreSlim(4);
                    var pageTasks = Enumerable.Range(2, totalPages - 1).Select(async pg =>
                    {
                        await sem.WaitAsync(ct);
                        try
                        {
                            string pgJson = await GetStringWithRetryAsync($"https://autoplay.chimomo.cn/api/v1/song/list?pageNo={pg}&pageSize=100", ct);
                            using var pgDoc = JsonDocument.Parse(pgJson);
                            if (pgDoc.RootElement.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object)
                            {
                                lock (listLock) AppendChimomoTracks(d, allTracks, seenIds);
                            }
                        }
                        catch { }
                        finally { sem.Release(); }
                    }).ToList();
                    await Task.WhenAll(pageTasks);
                }

                if (allTracks.Count > 0)
                {
                    _chimomoCache = new CachedChimomo { CachedAtUtc = DateTime.UtcNow, Tracks = allTracks };
                    SaveChimomoCache();
                }
            }
            catch when (_chimomoCache != null && _chimomoCache.Tracks.Count > 0)
            {
                // Graceful fallback to existing local cache when Chimomo times out
            }

            if (_chimomoCache == null || _chimomoCache.Tracks.Count == 0)
            {
                throw new InvalidOperationException("Chimomo 云端曲库暂时无法连接，请稍后重试。");
            }
        }

        var terms = ExpandSearchTerms(query);
        terms.AddRange(ExpandArtistSignatureTerms(query));
        var list = new List<OnlineTrackItem>();

        foreach (var tr in _chimomoCache.Tracks)
        {
            if (terms.Count > 0 && !MatchesAnyTerm(tr.Name, terms) && !MatchesAnyTerm(tr.Uploader, terms))
                continue;

            list.Add(new OnlineTrackItem
            {
                Title = tr.Name,
                Subtitle = string.IsNullOrWhiteSpace(tr.Uploader) ? "Chimomo 云端 · 完整全曲" : $"Chimomo 云端 · 完整全曲 · {tr.Uploader}",
                SourceId = "chimomo",
                SourceName = "Chimomo云端",
                DownloadUrl = $"https://autoplay.chimomo.cn/api/v1/song/{tr.Id}"
            });
        }
        return list;
    }

    private static void AppendChimomoTracks(JsonElement dataObj, List<CachedChimomoTrack> target, HashSet<string> seenIds)
    {
        if (!dataObj.TryGetProperty("data", out var arr) || arr.ValueKind != JsonValueKind.Array) return;
        foreach (var el in arr.EnumerateArray())
        {
            string id = GetJsonStr(el, "id");
            string name = GetJsonStr(el, "name");
            string uploader = GetJsonStr(el, "uploader");
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name) || !seenIds.Add(id)) continue;

            if (name.EndsWith(".mid", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
            else if (name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)) name = name[..^4];

            target.Add(new CachedChimomoTrack { Id = id, Name = name.Trim(), Uploader = uploader });
        }
    }

    // ---------------- Lyre 玩家共享曲库 (byzp/lyre · 5000+ 首游戏/华语完整全曲) ----------------

    private async Task<List<OnlineTrackItem>> SearchLyreHubAsync(string query, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(8));

        if (string.IsNullOrWhiteSpace(query))
        {
            return await FetchLyreEndpointAsync("http://139.196.113.128:1200/latest_songs?page=1&page_size=60", timeoutCts.Token);
        }

        // Build bilingual + signature song sub-queries so English OST names (e.g. Ruu's Melody) and Chinese artists match community uploads!
        var subQueries = new List<string> { query.Trim() };
        var expanded = ExpandSearchTerms(query);
        foreach (var term in expanded)
        {
            if (term.Any(c => c > 127) && !subQueries.Contains(term, StringComparer.OrdinalIgnoreCase))
            {
                subQueries.Add(term);
                if (subQueries.Count >= 3) break;
            }
        }
        foreach (var sig in ExpandArtistSignatureTerms(query).Take(8))
        {
            if (!subQueries.Contains(sig, StringComparer.OrdinalIgnoreCase))
                subQueries.Add(sig);
        }

        var tasks = subQueries.Take(10).Select(sq =>
            SafeSearchAsync(() => FetchLyreEndpointAsync(
                $"http://139.196.113.128:1200/search?name={Uri.EscapeDataString(sq)}",
                timeoutCts.Token))).ToList();

        var batches = await Task.WhenAll(tasks);
        return DeduplicateOnlineItems(batches);
    }

    private async Task<List<OnlineTrackItem>> FetchLyreEndpointAsync(string url, CancellationToken ct)
    {
        string json = await GetStringWithRetryAsync(url, ct);
        using var doc = JsonDocument.Parse(json);

        JsonElement arr;
        if (doc.RootElement.TryGetProperty("results", out var resEl) && resEl.ValueKind == JsonValueKind.Array)
            arr = resEl;
        else if (doc.RootElement.TryGetProperty("midis", out var midEl) && midEl.ValueKind == JsonValueKind.Array)
            arr = midEl;
        else
            return new List<OnlineTrackItem>();

        var list = new List<OnlineTrackItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var el in arr.EnumerateArray())
        {
            string hash = GetJsonStr(el, "hash");
            string name = GetJsonStr(el, "name");
            string uploader = GetJsonStr(el, "upload_by");
            if (string.IsNullOrWhiteSpace(hash) || string.IsNullOrWhiteSpace(name) || !seen.Add(hash)) continue;

            if (name.EndsWith(".mid", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
            else if (name.EndsWith(".midi", StringComparison.OrdinalIgnoreCase)) name = name[..^5];

            list.Add(new OnlineTrackItem
            {
                Title = name.Trim(),
                Subtitle = string.IsNullOrWhiteSpace(uploader) ? "Lyre 玩家共享库 · 完整全曲" : $"Lyre 共享库 · 完整全曲 · {uploader}",
                SourceId = "lyre",
                SourceName = "Lyre共享库",
                DownloadUrl = $"http://139.196.113.128:1200/download?hash={Uri.EscapeDataString(hash)}"
            });
        }
        return list;
    }

    public static string ConvertGitHubBlobToRawUrl(string htmlUrl, string repo, string path)
    {
        if (!string.IsNullOrWhiteSpace(htmlUrl))
        {
            var m = Regex.Match(htmlUrl, @"^https://github\.com/([^/]+/[^/]+)/blob/(.+)$", RegexOptions.IgnoreCase);
            if (m.Success)
                return $"https://raw.githubusercontent.com/{m.Groups[1].Value}/{m.Groups[2].Value}";
        }
        string escapedPath = string.Join("/", path.Split('/').Select(Uri.EscapeDataString));
        return $"https://raw.githubusercontent.com/{repo}/HEAD/{escapedPath}";
    }

    private async Task<List<OnlineTrackItem>> SearchGitHubCuratedAsync(string query, bool forceRefresh, CancellationToken ct)
    {
        var results = new List<OnlineTrackItem>();

        // 同时融合 POP909 华语流行钢琴曲库（909 首周杰伦/林俊杰/陈奕迅/薛之谦等），让用户在 GitHub 精选里直接搜中文歌手也能命中！
        try
        {
            var popHits = await SearchPop909Async(query, forceRefresh: false, ct);
            results.AddRange(popHits);
        }
        catch { }

        var curated = await SearchGitHubCuratedOnlyAsync(query, forceRefresh, ct);
        results.AddRange(curated);
        return results;
    }

    private async Task<List<OnlineTrackItem>> SearchGitHubCuratedOnlyAsync(string query, bool forceRefresh, CancellationToken ct)
    {
        var repos = _onlineConfig.GitHubRepos.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var cacheLock = new object();
        bool cacheDirty = false;
        var errors = new List<string>();
        var perRepoResults = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        using var sem = new SemaphoreSlim(4);
        var tasks = repos.Select(async repo =>
        {
            List<string>? paths = null;
            lock (_githubCacheLock)
            {
                if (!forceRefresh &&
                    _githubCache.TryGetValue(repo, out var cached) &&
                    DateTime.UtcNow - cached.CachedAtUtc < TimeSpan.FromHours(24) &&
                    cached.MidiPaths.Count > 0)
                {
                    paths = cached.MidiPaths;
                }
            }

            if (paths == null)
            {
                await sem.WaitAsync(ct);
                try
                {
                    paths = await FetchGitHubRepoMidiPathsAsync(repo, ct);
                    lock (_githubCacheLock)
                    {
                        _githubCache[repo] = new CachedGitHubRepo { CachedAtUtc = DateTime.UtcNow, MidiPaths = paths };
                        cacheDirty = true;
                    }
                }
                catch (Exception ex)
                {
                    lock (_githubCacheLock)
                    {
                        if (_githubCache.TryGetValue(repo, out var stale) && stale.MidiPaths.Count > 0)
                            paths = stale.MidiPaths;
                        else
                            errors.Add($"{repo}: {ex.Message}");
                    }
                }
                finally
                {
                    sem.Release();
                }
            }

            if (paths != null)
            {
                lock (cacheLock) perRepoResults[repo] = paths;
            }
        }).ToList();

        await Task.WhenAll(tasks);

        if (cacheDirty) SaveGitHubCache();

        var results = new List<OnlineTrackItem>();
        var terms = ExpandSearchTerms(query);

        foreach (var repo in repos)
        {
            if (!perRepoResults.TryGetValue(repo, out var paths)) continue;
            foreach (var p in paths)
            {
                string fileName = Path.GetFileNameWithoutExtension(p);
                if (fileName.EndsWith(".mid", StringComparison.OrdinalIgnoreCase))
                    fileName = fileName[..^4];
                if (terms.Count > 0 &&
                    !MatchesAnyTerm(fileName, terms) &&
                    !MatchesAnyTerm(p, terms) &&
                    !MatchesAnyTerm(repo, terms))
                    continue;

                string escapedPath = string.Join("/", p.Split('/').Select(Uri.EscapeDataString));
                string rawUrl = $"https://raw.githubusercontent.com/{repo}/HEAD/{escapedPath}";
                string folder = Path.GetDirectoryName(p)?.Replace('\\', '/') ?? "";
                results.Add(new OnlineTrackItem
                {
                    Title = fileName,
                    Subtitle = string.IsNullOrEmpty(folder) ? $"GitHub · {repo}" : $"GitHub · {repo} / {folder}",
                    SourceId = "github",
                    SourceName = "GitHub",
                    DownloadUrl = rawUrl
                });
            }
        }

        if (results.Count == 0 && errors.Count > 0)
            throw new InvalidOperationException("GitHub 曲库读取失败：" + string.Join("；", errors.Take(3)));

        return results;
    }

    private async Task<List<string>> FetchGitHubRepoMidiPathsAsync(string repo, CancellationToken ct)
    {
        // Fast zero-rate-limit public index via jsDelivr first when not logged in; or GitHub API first when logged in
        bool hasToken = !string.IsNullOrWhiteSpace(GetGitHubToken());
        if (!hasToken)
        {
            var jsd = await TryFetchRepoPathsViaJsDelivrAsync(repo, ct);
            if (jsd != null) return jsd;
        }

        string url = $"https://api.github.com/repos/{repo}/git/trees/HEAD?recursive=1";
        using var req = CreateGitHubRequest(url);
        using var resp = await SendWithRetryAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
        {
            // Automatic fallback to jsDelivr flat index if GitHub API rate-limits or errors
            var fallback = await TryFetchRepoPathsViaJsDelivrAsync(repo, ct);
            if (fallback != null) return fallback;

            if (resp.StatusCode == HttpStatusCode.Forbidden)
                throw new InvalidOperationException("触发 GitHub 匿名限流，请登录 GitHub 账号解除限制");
            resp.EnsureSuccessStatusCode();
        }

        string json = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);
        var paths = new List<string>();
        if (doc.RootElement.TryGetProperty("tree", out var tree))
        {
            foreach (var item in tree.EnumerateArray())
            {
                if (item.TryGetProperty("path", out var pp))
                {
                    string path = pp.GetString() ?? "";
                    if (path.EndsWith(".mid", StringComparison.OrdinalIgnoreCase) ||
                        path.EndsWith(".midi", StringComparison.OrdinalIgnoreCase))
                    {
                        paths.Add(path);
                    }
                }
            }
        }
        return paths;
    }

    private async Task<List<string>?> TryFetchRepoPathsViaJsDelivrAsync(string repo, CancellationToken ct)
    {
        try
        {
            string url = $"https://data.jsdelivr.com/v1/packages/gh/{repo}@HEAD?structure=flat";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            using var resp = await SendWithRetryAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;

            string json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            var paths = new List<string>();
            if (doc.RootElement.TryGetProperty("files", out var files))
            {
                foreach (var f in files.EnumerateArray())
                {
                    if (f.TryGetProperty("name", out var np))
                    {
                        string p = (np.GetString() ?? "").TrimStart('/');
                        if (p.EndsWith(".mid", StringComparison.OrdinalIgnoreCase) ||
                            p.EndsWith(".midi", StringComparison.OrdinalIgnoreCase))
                        {
                            paths.Add(p);
                        }
                    }
                }
            }
            return paths;
        }
        catch
        {
            return null;
        }
    }

    private static readonly (string Platform, string Path)[] VgMusicSections =
    [
        ("PC", "computer/microsoft/windows/"),
        ("PS1", "console/sony/ps1/"),
        ("PS2", "console/sony/ps2/"),
        ("NDS", "console/nintendo/ds/"),
        ("GBA", "console/nintendo/gba/"),
        ("Wii", "console/nintendo/wii/"),
        ("N64", "console/nintendo/n64/"),
        ("SNES", "console/nintendo/snes/"),
        ("Switch", "console/nintendo/switch/")
    ];

    private async Task<List<OnlineTrackItem>> SearchVgMusicAsync(string query, bool forceRefresh, CancellationToken ct)
    {
        if (forceRefresh || _vgCache == null || _vgCache.Tracks.Count == 0 ||
            DateTime.UtcNow - _vgCache.CachedAtUtc > TimeSpan.FromHours(24))
        {
            var allTracks = new List<CachedVgTrack>();
            var listLock = new object();
            using var sem = new SemaphoreSlim(3);

            var tasks = VgMusicSections.Select(async sec =>
            {
                await sem.WaitAsync(ct);
                try
                {
                    string baseUrl = "https://www.vgmusic.com/music/" + sec.Path;
                    string html = await GetStringWithRetryAsync(baseUrl, ct);
                    var parsed = ParseVgMusicHtml(html, baseUrl, sec.Platform);
                    lock (listLock) allTracks.AddRange(parsed);
                }
                catch { }
                finally
                {
                    sem.Release();
                }
            }).ToList();

            await Task.WhenAll(tasks);

            if (allTracks.Count > 0)
            {
                _vgCache = new CachedVgMusic { CachedAtUtc = DateTime.UtcNow, Tracks = allTracks };
                SaveVgCache();
            }
            else if (_vgCache == null || _vgCache.Tracks.Count == 0)
            {
                throw new InvalidOperationException("VGMusic 游戏音乐库暂时无法连接，请检查网络后重试。");
            }
        }

        var results = new List<OnlineTrackItem>();
        var terms = ExpandSearchTerms(query);
        foreach (var t in _vgCache.Tracks)
        {
            if (terms.Count > 0 &&
                !MatchesAnyTerm(t.Game, terms) &&
                !MatchesAnyTerm(t.Title, terms) &&
                !MatchesAnyTerm(t.Platform, terms))
                continue;

            string displayTitle = string.IsNullOrWhiteSpace(t.Game) ? t.Title : $"{t.Game} - {t.Title}";
            results.Add(new OnlineTrackItem
            {
                Title = displayTitle,
                Subtitle = $"VGMusic 免费游戏库 · {t.Platform}",
                SourceId = "vgmusic",
                SourceName = "VGMusic",
                DownloadUrl = t.Url
            });
        }
        return results;
    }

    private static List<CachedVgTrack> ParseVgMusicHtml(string html, string baseUrl, string platform)
    {
        var list = new List<CachedVgTrack>();
        string currentGame = string.Empty;
        var tokenRx = new Regex(
            @"<tr\s+class=""gameheader""[^>]*>\s*<td[^>]*>(.*?)</td>|<a\s+href=""([^""]+\.mid)""[^>]*>(.*?)</a>",
            RegexOptions.Singleline | RegexOptions.IgnoreCase);

        foreach (Match m in tokenRx.Matches(html))
        {
            if (m.Groups[1].Success)
            {
                currentGame = WebUtility.HtmlDecode(Regex.Replace(m.Groups[1].Value, "<[^>]+>", "").Trim());
            }
            else if (m.Groups[2].Success)
            {
                string href = m.Groups[2].Value.Trim();
                string title = WebUtility.HtmlDecode(Regex.Replace(m.Groups[3].Value, "<[^>]+>", "").Trim());
                if (string.IsNullOrWhiteSpace(title)) title = Path.GetFileNameWithoutExtension(href);
                string fullUrl = href.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? href : baseUrl + href;
                list.Add(new CachedVgTrack
                {
                    Game = currentGame,
                    Title = title,
                    Platform = platform,
                    Url = fullUrl
                });
            }
        }
        return list;
    }

    private async Task<List<OnlineTrackItem>> SearchPop909Async(string query, bool forceRefresh, CancellationToken ct)
    {
        if (forceRefresh || _pop909Cache == null || _pop909Cache.Tracks.Count == 0 ||
            DateTime.UtcNow - _pop909Cache.CachedAtUtc > TimeSpan.FromDays(14))
        {
            string xlsxUrl = "https://raw.githubusercontent.com/music-x-lab/POP909-Dataset/master/POP909/index.xlsx";
            byte[] xlsxBytes = await DownloadGitHubBytesWithFallbacksAsync(xlsxUrl, verifyMidiHeader: false, ct);
            var parsed = ParsePop909IndexXlsx(xlsxBytes);
            if (parsed.Count > 0)
            {
                _pop909Cache = new CachedPop909 { CachedAtUtc = DateTime.UtcNow, Tracks = parsed };
                SavePop909Cache();
            }
            else if (_pop909Cache == null || _pop909Cache.Tracks.Count == 0)
            {
                throw new InvalidOperationException("无法解析 POP909 华语流行曲库目录。");
            }
        }

        var list = new List<OnlineTrackItem>();
        var terms = ExpandSearchTerms(query);
        foreach (var t in _pop909Cache.Tracks)
        {
            if (terms.Count > 0 &&
                !MatchesAnyTerm(t.Name, terms) &&
                !MatchesAnyTerm(t.Artist, terms) &&
                !MatchesAnyTerm(t.SongId, terms))
                continue;

            string title = string.IsNullOrWhiteSpace(t.Artist) ? t.Name : $"{t.Artist} - {t.Name}";
            list.Add(new OnlineTrackItem
            {
                Title = title,
                Subtitle = $"POP909 华语流行钢琴 · #{t.SongId}",
                SourceId = "pop909",
                SourceName = "华语流行POP909",
                DownloadUrl = $"https://raw.githubusercontent.com/music-x-lab/POP909-Dataset/master/POP909/{t.SongId}/{t.SongId}.mid"
            });
        }
        return list;
    }

    private static List<CachedPop909Track> ParsePop909IndexXlsx(byte[] xlsxBytes)
    {
        var list = new List<CachedPop909Track>();
        using var ms = new MemoryStream(xlsxBytes);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);

        XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        var sharedStrings = new List<string>();
        var ssEntry = zip.GetEntry("xl/sharedStrings.xml");
        if (ssEntry != null)
        {
            using var ssStream = ssEntry.Open();
            var ssDoc = XDocument.Load(ssStream);
            foreach (var si in ssDoc.Descendants(ns + "si"))
            {
                sharedStrings.Add(string.Concat(si.Descendants(ns + "t").Select(x => x.Value)));
            }
        }

        var sheetEntry = zip.GetEntry("xl/worksheets/sheet1.xml");
        if (sheetEntry == null) return list;

        using var sheetStream = sheetEntry.Open();
        var doc = XDocument.Load(sheetStream);
        bool firstRow = true;
        foreach (var row in doc.Descendants(ns + "sheetData").Elements(ns + "row"))
        {
            var vals = new List<string>();
            foreach (var c in row.Elements(ns + "c"))
            {
                string t = c.Attribute("t")?.Value ?? "";
                if (t == "inlineStr")
                {
                    vals.Add(string.Concat(c.Descendants(ns + "t").Select(x => x.Value)).Trim());
                }
                else
                {
                    string v = c.Element(ns + "v")?.Value ?? "";
                    if (t == "s" && int.TryParse(v, out int idx) && idx >= 0 && idx < sharedStrings.Count)
                        vals.Add(sharedStrings[idx].Trim());
                    else
                        vals.Add(v.Trim());
                }
            }
            if (firstRow) { firstRow = false; continue; }
            if (vals.Count >= 3 && !string.IsNullOrWhiteSpace(vals[0]) && !string.IsNullOrWhiteSpace(vals[1]))
            {
                string id = vals[0].PadLeft(3, '0');
                list.Add(new CachedPop909Track
                {
                    SongId = id,
                    Name = vals[1],
                    Artist = vals[2]
                });
            }
        }
        return list;
    }

    private async Task<List<OnlineTrackItem>> SearchMidis101Async(string query, CancellationToken ct)
    {
        string effective = string.IsNullOrEmpty(query) ? "piano" : GetInternationalQuery(query);
        var list = new List<OnlineTrackItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int pg = 1; pg <= 3; pg++)
        {
            string url = pg == 1
                ? $"https://www.midis101.com/search/{Uri.EscapeDataString(effective)}"
                : $"https://www.midis101.com/search/{Uri.EscapeDataString(effective)}/pg-{pg}";
            string html;
            try { html = await GetStringWithRetryAsync(url, ct); }
            catch { if (pg == 1) throw; break; }

            int addedOnPage = 0;
            var matches = Regex.Matches(html, @"href=""(/free-midi/([^""]+))""[^>]*>(.*?)</a>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
            foreach (Match m in matches)
            {
                string slug = m.Groups[2].Value.Trim();
                if (string.IsNullOrWhiteSpace(slug) || !seen.Add(slug)) continue;
                string title = WebUtility.HtmlDecode(Regex.Replace(m.Groups[3].Value, "<[^>]+>", "").Trim());
                if (string.IsNullOrWhiteSpace(title) || title.Length < 2) continue;

                list.Add(new OnlineTrackItem
                {
                    Title = title,
                    Subtitle = "Midis101 · 免费免登录",
                    SourceId = "midis101",
                    SourceName = "Midis101",
                    PageUrl = "https://www.midis101.com/free-midi/" + slug,
                    DownloadUrl = "https://www.midis101.com/download/" + slug
                });
                addedOnPage++;
            }
            if (addedOnPage < 15 || !html.Contains($"/pg-{pg + 1}", StringComparison.OrdinalIgnoreCase)) break;
        }
        return list;
    }

    private async Task<List<OnlineTrackItem>> SearchBitMidiAsync(string query, CancellationToken ct)
    {
        string effective = string.IsNullOrEmpty(query) ? string.Empty : GetInternationalQuery(query);
        var list = new List<OnlineTrackItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        int maxPages = string.IsNullOrEmpty(effective) ? 1 : 3;
        for (int page = 0; page < maxPages; page++)
        {
            string url = string.IsNullOrEmpty(effective)
                ? "https://bitmidi.com/"
                : (page == 0
                    ? $"https://bitmidi.com/search?q={Uri.EscapeDataString(effective)}"
                    : $"https://bitmidi.com/search?q={Uri.EscapeDataString(effective)}&page={page}");

            string html;
            try { html = await GetStringWithRetryAsync(url, ct); }
            catch { if (page == 0) throw; break; }

            int addedOnPage = 0;
            var matches = Regex.Matches(html, @"<a[^>]+href=""(/[a-z0-9-]+-mid)""[^>]*>(.*?)</a>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
            foreach (Match m in matches)
            {
                string href = m.Groups[1].Value;
                string rawTitle = Regex.Replace(m.Groups[2].Value, "<[^>]+>", "").Trim();
                string title = WebUtility.HtmlDecode(rawTitle);
                if (string.IsNullOrWhiteSpace(title) || !seen.Add(href)) continue;

                if (title.EndsWith(".mid", StringComparison.OrdinalIgnoreCase))
                    title = title[..^4];
                else if (title.EndsWith(".midi", StringComparison.OrdinalIgnoreCase))
                    title = title[..^5];

                list.Add(new OnlineTrackItem
                {
                    Title = title,
                    Subtitle = "BitMidi · 公开免登录",
                    SourceId = "bitmidi",
                    SourceName = "BitMidi",
                    PageUrl = "https://bitmidi.com" + href
                });
                addedOnPage++;
            }
            if (addedOnPage < 10) break;
        }
        return list;
    }

    private async Task<List<OnlineTrackItem>> SearchMidiWorldAsync(string query, CancellationToken ct)
    {
        string effectiveQuery = string.IsNullOrEmpty(query) ? "piano" : GetInternationalQuery(query);
        string url = $"https://www.midiworld.com/search/?q={Uri.EscapeDataString(effectiveQuery)}";

        string html = await GetStringWithRetryAsync(url, ct);
        var list = new List<OnlineTrackItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var matches = Regex.Matches(
            html,
            @"<li>\s*(.*?)\s*-\s*<a[^>]+href=""(https?://www\.midiworld\.com/download/\d+)""[^>]*>download</a>",
            RegexOptions.Singleline | RegexOptions.IgnoreCase);

        foreach (Match m in matches)
        {
            string dl = m.Groups[2].Value;
            if (!seen.Add(dl)) continue;
            string title = WebUtility.HtmlDecode(Regex.Replace(m.Groups[1].Value, "<[^>]+>", "").Trim());
            if (string.IsNullOrWhiteSpace(title)) title = "MidiWorld Track";

            list.Add(new OnlineTrackItem
            {
                Title = title,
                Subtitle = "MidiWorld · 公开免登录",
                SourceId = "midiworld",
                SourceName = "MidiWorld",
                DownloadUrl = dl
            });
            if (list.Count >= 50) break;
        }
        return list;
    }

    private async Task<List<OnlineTrackItem>> SearchCustomSourceAsync(string sourceId, string query, CancellationToken ct)
    {
        var src = _onlineConfig.CustomSources.FirstOrDefault(s => s.Id == sourceId)
            ?? throw new InvalidOperationException("找不到对应的自定义在线曲库源。");

        string url = src.IndexUrl.Contains("{query}", StringComparison.OrdinalIgnoreCase)
            ? src.IndexUrl.Replace("{query}", Uri.EscapeDataString(query), StringComparison.OrdinalIgnoreCase)
            : src.IndexUrl;

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        ApplyCustomAuth(req, src);

        using var resp = await SendWithRetryAsync(req, ct);
        if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new InvalidOperationException($"曲库《{src.Name}》需要登录或凭据已过期（HTTP {(int)resp.StatusCode}），请在「账号与曲库源」中更新登录信息。");
        resp.EnsureSuccessStatusCode();

        string json = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);

        JsonElement arrayEl = doc.RootElement;
        if (arrayEl.ValueKind == JsonValueKind.Object)
        {
            if (arrayEl.TryGetProperty("items", out var it)) arrayEl = it;
            else if (arrayEl.TryGetProperty("songs", out var sg)) arrayEl = sg;
            else if (arrayEl.TryGetProperty("tracks", out var tr)) arrayEl = tr;
            else if (arrayEl.TryGetProperty("data", out var dt) && dt.ValueKind == JsonValueKind.Array) arrayEl = dt;
        }

        if (arrayEl.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("自定义曲库 JSON 格式不正确，需返回曲目数组。");

        var list = new List<OnlineTrackItem>();
        foreach (var el in arrayEl.EnumerateArray())
        {
            string title = GetJsonStr(el, "title", "name", "songName");
            string dlUrl = GetJsonStr(el, "url", "downloadUrl", "midiUrl", "download");
            string artist = GetJsonStr(el, "artist", "singer", "author", "category");
            if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(dlUrl)) continue;

            if (!string.IsNullOrEmpty(query) &&
                !src.IndexUrl.Contains("{query}", StringComparison.OrdinalIgnoreCase) &&
                !title.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !artist.Contains(query, StringComparison.OrdinalIgnoreCase))
                continue;

            list.Add(new OnlineTrackItem
            {
                Title = title,
                Subtitle = string.IsNullOrEmpty(artist) ? $"自定义源 · {src.Name}" : $"{src.Name} · {artist}",
                SourceId = src.Id,
                SourceName = src.Name,
                DownloadUrl = dlUrl
            });
        }
        return list;
    }

    private static readonly string[] CommunitySheetRepos =
    [
        "Ai-Vonie/Sky1984-Sheets-Collection", // 16,098+ 首华语流行 / 动漫 / 游戏 / 流行社区琴谱
        "Liang2uv/sky"                        // 699+ 首华语/光遇社区琴谱
    ];

    private async Task<List<OnlineTrackItem>> SearchSkyCommunitySheetsAsync(string query, bool forceRefresh, CancellationToken ct)
    {
        if (forceRefresh || _skySheetsCache == null || _skySheetsCache.Tracks.Count == 0 ||
            DateTime.UtcNow - _skySheetsCache.CachedAtUtc > TimeSpan.FromDays(7))
        {
            try
            {
                var all = new List<CachedSkySheetTrack>(17000);
                foreach (var repo in CommunitySheetRepos)
                {
                    try
                    {
                        using var req = CreateGitHubRequest($"https://api.github.com/repos/{repo}/git/trees/HEAD?recursive=1");
                        using var resp = await SendWithRetryAsync(req, ct);
                        if (!resp.IsSuccessStatusCode) continue;

                        string json = await resp.Content.ReadAsStringAsync(ct);
                        using var doc = JsonDocument.Parse(json);
                        if (!doc.RootElement.TryGetProperty("tree", out var tree) || tree.ValueKind != JsonValueKind.Array)
                            continue;

                        foreach (var el in tree.EnumerateArray())
                        {
                            if (GetJsonStr(el, "type") != "blob") continue;
                            string path = GetJsonStr(el, "path");
                            if (string.IsNullOrWhiteSpace(path)) continue;

                            // Skip short preview clips (0-35s) and non-sheet config/readme files
                            if (path.Contains("/!0-", StringComparison.OrdinalIgnoreCase) ||
                                path.Contains("/!15-", StringComparison.OrdinalIgnoreCase) ||
                                path.Contains("/!25-", StringComparison.OrdinalIgnoreCase))
                                continue;

                            string ext = Path.GetExtension(path);
                            if (!ext.Equals(".txt", StringComparison.OrdinalIgnoreCase) &&
                                !ext.Equals(".skysheet", StringComparison.OrdinalIgnoreCase) &&
                                !ext.Equals(".genshinsheet", StringComparison.OrdinalIgnoreCase) &&
                                !ext.Equals(".json", StringComparison.OrdinalIgnoreCase))
                                continue;

                            string fname = Path.GetFileNameWithoutExtension(path);
                            if (string.IsNullOrWhiteSpace(fname) ||
                                fname.Equals("readme", StringComparison.OrdinalIgnoreCase) ||
                                fname.Equals("license", StringComparison.OrdinalIgnoreCase) ||
                                fname.Equals("requirements", StringComparison.OrdinalIgnoreCase) ||
                                fname.Contains("package", StringComparison.OrdinalIgnoreCase) ||
                                fname.Contains("config", StringComparison.OrdinalIgnoreCase))
                                continue;

                            var parts = path.Split('/');
                            string cat = parts.Length >= 2 ? parts[1] : repo;
                            all.Add(new CachedSkySheetTrack
                            {
                                Repo = repo,
                                Path = path,
                                Title = fname.Trim(),
                                Category = cat
                            });
                        }
                    }
                    catch { }
                }

                if (all.Count > 0)
                {
                    _skySheetsCache = new CachedSkySheets { CachedAtUtc = DateTime.UtcNow, Tracks = all };
                    SaveSkySheetsCache();
                }
            }
            catch when (_skySheetsCache != null && _skySheetsCache.Tracks.Count > 0)
            {
                // Graceful fallback to existing local cache
            }
        }

        if (_skySheetsCache == null || _skySheetsCache.Tracks.Count == 0)
            return new List<OnlineTrackItem>();

        var terms = ExpandSearchTerms(query);
        terms.AddRange(ExpandArtistSignatureTerms(query));
        var list = new List<OnlineTrackItem>();

        bool browseMode = string.IsNullOrWhiteSpace(query);
        foreach (var tr in _skySheetsCache.Tracks)
        {
            if (browseMode)
            {
                // When browsing with empty query, prioritize Chinese & Pop sheets (cap to 120 for snappy browse)
                if (!tr.Category.Equals("Chinese", StringComparison.OrdinalIgnoreCase) &&
                    !tr.Repo.Equals("Liang2uv/sky", StringComparison.OrdinalIgnoreCase))
                    continue;
            }
            else if (!MatchesAnyTerm(tr.Title, terms) && !MatchesAnyTerm(tr.Path, terms))
            {
                continue;
            }

            list.Add(new OnlineTrackItem
            {
                Title = tr.Title,
                Subtitle = $"社区琴谱库 · {tr.Category} · .skysheet",
                SourceId = "sky1984",
                SourceName = "社区琴谱库",
                DownloadUrl = ConvertGitHubBlobToRawUrl("", tr.Repo, tr.Path)
            });

            if (browseMode && list.Count >= 120) break;
            if (!browseMode && list.Count >= 200) break;
        }
        return list;
    }

    private async Task<List<OnlineTrackItem>> SearchInternetArchiveMidiAsync(string query, CancellationToken ct)
    {
        string intl = GetInternationalQuery(query);
        string q = string.IsNullOrWhiteSpace(intl)
            ? "format:(\"Standard MIDI\") AND mediatype:(audio)"
            : $"({intl}) AND format:(\"Standard MIDI\")";
        string url = $"https://archive.org/advancedsearch.php?q={Uri.EscapeDataString(q)}&fl[]=identifier&fl[]=title&fl[]=creator&rows=40&page=1&output=json";

        string json = await GetStringWithRetryAsync(url, ct);
        using var doc = JsonDocument.Parse(json);
        var list = new List<OnlineTrackItem>();
        if (!doc.RootElement.TryGetProperty("response", out var resp) ||
            !resp.TryGetProperty("docs", out var docs) ||
            docs.ValueKind != JsonValueKind.Array)
            return list;

        foreach (var el in docs.EnumerateArray())
        {
            string id = GetJsonStr(el, "identifier");
            if (string.IsNullOrWhiteSpace(id)) continue;
            string title = GetJsonStr(el, "title");
            if (string.IsNullOrWhiteSpace(title)) title = id;
            string creator = GetJsonStr(el, "creator");
            list.Add(new OnlineTrackItem
            {
                Title = title,
                Subtitle = string.IsNullOrWhiteSpace(creator) ? "Internet Archive · 开放 MIDI 典藏" : $"Internet Archive · {creator}",
                SourceId = "archive",
                SourceName = "Internet Archive",
                PageUrl = $"https://archive.org/details/{Uri.EscapeDataString(id)}"
            });
        }
        return list;
    }
}
