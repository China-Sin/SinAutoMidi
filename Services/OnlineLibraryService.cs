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

public enum OnlineAuthType
{
    None = 0,
    Basic = 1,
    BearerToken = 2,
    Cookie = 3
}

public sealed class CustomOnlineSource
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Name { get; set; } = string.Empty;
    public string IndexUrl { get; set; } = string.Empty;
    public OnlineAuthType AuthType { get; set; } = OnlineAuthType.None;
    public string Username { get; set; } = string.Empty;
    public string EncryptedSecret { get; set; } = string.Empty; // DPAPI 密文：密码 / Token / Cookie

    public override string ToString() => Name;
}

public sealed class OnlineLibraryConfig
{
    public const int LatestCuratedReposVersion = 5;

    public static readonly string[] DefaultCuratedGitHubRepos =
    [
        // 华语流行 / 原神 / 动漫 / 钢琴精选（含大量中文流行、周杰伦、仙剑、YOASOBI、吉卜力、Animenz、Theishter）
        "cymheart/tauMidi",
        "luern0313/WindSong-Lyre-Genshin-Impact",
        "GarthTB/Piano-MIDI",
        "callmeyyzx/midi",
        "3Tokisaki3/GenshinHarpAutoPlayer",
        "wfz2006/piano-scores",
        "wfz2006/jaychou-musicbox-scores",
        "Noxalus/Midiano-Database",
        "TTIIPP/genshin-midi",
        // 超大体量 & 持续更新钢琴/游戏原声 MIDI 曲库
        "Aushera/Video-game-midi-and-dls",
        "cheriell/ACPAS-dataset",
        "joejojoking-cloud/classical-midi",
        "fosfrancesco/asap-dataset",
        "MidiSlave/vgm-midi-dj",
        "Colin-Lv/chord-studio",
        "lucasnfe/vgmidi",
        "weaming/midi-collection",
        // 超大流行歌曲 + 游戏原声 + 东方 Project 综合库
        "thewildwestmidis/midis",
        "AyHa1810/touhou-midi-collection",
        "Toastaspiring/AutoPiano",
        "Vanilama-modded/Free-Midi-Files-for-Immersive-Melodies",
        "bytedance/GiantMIDI-Piano",
        // 游戏原声 & 动漫精选（塞尔达 / 马里奥 / 东方 / EVA / Angel Beats / DELTARUNE / 尼尔 / 宝可梦）
        "HunteRae1/midis",
        "Maikatura/MusicLibrary",
        "Bloopsdoob/BloopMidis",
        "MyAccount801/MidiFiles",
        "Nacian0/Midi",
        "Skarune/midi",
        // 欧美流行 / 摇滚 / 电音热单库
        "lukethemaker/MIDI-Collection",
        "finnofzoo/MIDI-collection",
        "NapolitanoZ/More-Midis",
        "StefanHeng/Symbolic-Music-Generation",
        "PatricioGuinle/CoffeMIDI",
        "0knotok/Dataset-Casos-de-Plagio-MIDI"
    ];

    public string EncryptedGitHubToken { get; set; } = string.Empty;
    public string GitHubUsername { get; set; } = string.Empty;
    public int CuratedReposVersion { get; set; } = 0;
    public List<string> GitHubRepos { get; set; } = [.. DefaultCuratedGitHubRepos];
    public List<CustomOnlineSource> CustomSources { get; set; } = new();
    public bool WatchBrowserDownloads { get; set; } = true;
}

public sealed class OnlineTrackItem
{
    public string Title { get; set; } = string.Empty;
    public string Subtitle { get; set; } = string.Empty;
    public string SourceId { get; set; } = string.Empty;      // "github", "bitmidi", "midiworld", or custom source Id
    public string SourceName { get; set; } = string.Empty;
    public string PageUrl { get; set; } = string.Empty;       // BitMidi detail page if needed
    public string DownloadUrl { get; set; } = string.Empty;   // Direct .mid URL if known
    public bool IsDownloaded { get; set; }
    public bool IsFavorite { get; set; }
    public string LocalPath { get; set; } = string.Empty;

    public string ActionLabel => IsDownloaded ? "已下载" : "下载";
    public string FavoriteIcon => IsFavorite ? "★" : "☆";
    public string FavoriteTooltip => IsFavorite ? "取消收藏" : (IsDownloaded ? "加入收藏夹" : "下载并收藏");
}

public sealed class GitHubAccountInfo
{
    public bool IsLoggedIn { get; set; }
    public string Username { get; set; } = string.Empty;
    public int RateLimitRemaining { get; set; }
    public int RateLimitTotal { get; set; }
}

public sealed class GitHubRepoSummary
{
    public string FullName { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public int Stars { get; set; }
    public override string ToString() => $"{FullName} (★{Stars})";
}

public sealed class OnlineLibraryService : IDisposable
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

    private Dictionary<string, CachedGitHubRepo> _githubCache = new(StringComparer.OrdinalIgnoreCase);
    private CachedVgMusic? _vgCache;
    private CachedPop909? _pop909Cache;
    private CachedChimomo? _chimomoCache;

    public int LastSearchTotalMatches { get; private set; }

    private static readonly (string Zh, string[] Aliases)[] BilingualAliases =
    [
        // 华语流行歌手
        ("五月天", ["Mayday"]),
        ("林俊杰", ["JJ Lin"]),
        ("周杰伦", ["Jay Chou"]),
        ("陈奕迅", ["Eason Chan"]),
        ("邓紫棋", ["G.E.M", "GEM"]),
        ("薛之谦", ["Joker Xue"]),
        ("王力宏", ["Leehom"]),
        ("陶喆", ["David Tao"]),
        ("孙燕姿", ["Stefanie Sun"]),
        ("梁静茹", ["Fish Leong"]),
        ("张学友", ["Jacky Cheung"]),
        ("蔡依林", ["Jolin"]),
        ("毛不易", ["Mao Buyi"]),
        ("许嵩", ["Vae"]),
        ("张杰", ["Jason Zhang"]),
        ("汪苏泷", ["Silence Wang"]),
        ("李荣浩", ["Li Ronghao"]),
        ("告五人", ["Accusefive"]),
        ("周深", ["Zhou Shen"]),
        // 原神 / 米哈游 OST 中英文曲名 & 角色地名映射
        ("阿瑠", ["Ruu", "Ruu's Melody", "Ruus Melody", "Tsurumi", "鹤观", "佚落迁忘之岛", "Islands of the Lost and Forgotten"]),
        ("原神", ["Genshin", "Genshin Impact", "HOYO-MiX", "Yu-Peng Chen"]),
        ("晨曦酒庄", ["Dawn Winery"]),
        ("神里绫华", ["Ayaka", "Shirasagi", "白鹭之舞"]),
        ("尘世闲游", ["Rex Incognito", "Zhongli", "钟离"]),
        ("璃月", ["Liyue"]),
        ("稻妻", ["Inazuma"]),
        ("蒙德", ["Mondstadt"]),
        ("须弥", ["Sumeru"]),
        ("枫丹", ["Fontaine"]),
        ("纳塔", ["Natlan"]),
        ("芙宁娜", ["Furina"]),
        ("雷电将军", ["Raiden", "Raiden Shogun"]),
        ("甘雨", ["Ganyu"]),
        ("刻晴", ["Keqing"]),
        ("可莉", ["Klee"]),
        ("优菈", ["Eula"]),
        ("胡桃", ["Hu Tao"]),
        ("温迪", ["Venti"]),
        ("散兵", ["Scaramouche", "Wanderer"]),
        ("崩坏", ["Honkai"]),
        ("星穹铁道", ["Star Rail", "Honkai Star Rail"]),
        ("知更鸟", ["Robin"]),
        // 热门游戏 / 动漫 / 钢琴曲
        ("永劫无间", ["Naraka", "Naraka Bladepoint"]),
        ("光遇", ["Sky", "Sky COTL"]),
        ("塞尔达", ["Zelda"]),
        ("马里奥", ["Mario"]),
        ("宝可梦", ["Pokemon"]),
        ("东方", ["Touhou"]),
        ("初音", ["Miku", "Hatsune Miku"]),
        ("久石让", ["Hisaishi", "Joe Hisaishi"]),
        ("宫崎骏", ["Ghibli"]),
        ("火影", ["Naruto"]),
        ("海贼王", ["One Piece"]),
        ("鬼灭", ["Demon Slayer", "Kimetsu"]),
        ("进击的巨人", ["Attack on Titan"]),
        ("刀剑神域", ["Sword Art Online"]),
        ("卡农", ["Canon"]),
        ("梦中的婚礼", ["Mariage"]),
        ("克罗地亚狂想曲", ["Croatian Rhapsody"]),
        ("千本樱", ["Senbonzakura"]),
        ("天空之城", ["Laputa", "Castle in the Sky"]),
        ("千与千寻", ["Spirited Away"]),
        ("起风了", ["Wind Rises"]),
        ("青花瓷", ["Blue and White Porcelain"]),
        ("夜曲", ["Nocturne"])
    ];

    private static readonly Dictionary<string, string[]> ArtistSignatureSongs = new(StringComparer.OrdinalIgnoreCase)
    {
        ["五月天"] = ["突然好想你", "恋爱ing", "后来的我们", "盛夏光年", "你不是真正的快乐", "我不愿让你一个人", "私奔到月球", "伤心的人别听慢歌", "离开地球表面", "入阵曲"],
        ["林俊杰"] = ["修炼爱情", "可惜没如果", "不为谁而作的歌", "背对背拥抱", "一千年以后", "醉赤壁", "手心的蔷薇", "飞云之下", "豆浆油条", "爱笑的眼睛", "我还想她"],
        ["周杰伦"] = ["青花瓷", "兰亭序", "七里香", "晴天", "稻香", "夜曲", "最长的电影", "告白气球", "不能说的秘密", "发如雪", "东风破", "菊花台", "珊瑚海", "蒲公英的约定", "说好的幸福呢", "花海", "一路向北"],
        ["原神"] = ["阿瑠之歌", "晨曦酒庄", "尘世闲游", "晚安，璃月", "甘雨PV", "神里绫华"]
    };

    private static string NormalizeMatchKey(string s)
    {
        if (string.IsNullOrEmpty(s)) return string.Empty;
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
        {
            if (c is '\'' or '’' or '‘' or '`' or '"' or '-' or '_' or '《' or '》' or '(' or ')' or '（' or '）')
                continue;
            sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    public static List<string> ExpandSearchTerms(string query)
    {
        var terms = new List<string>();
        if (string.IsNullOrWhiteSpace(query)) return terms;
        string q = query.Trim();
        string normQ = NormalizeMatchKey(q);
        terms.Add(q);

        void AddUnique(string v)
        {
            if (!string.IsNullOrWhiteSpace(v) && !terms.Contains(v, StringComparer.OrdinalIgnoreCase))
                terms.Add(v);
        }

        foreach (var (zh, aliases) in BilingualAliases)
        {
            bool matchedZh = q.Contains(zh, StringComparison.OrdinalIgnoreCase);
            bool matchedAlias = aliases.Any(a =>
            {
                string na = NormalizeMatchKey(a);
                return q.Equals(a, StringComparison.OrdinalIgnoreCase) ||
                       q.Contains(a, StringComparison.OrdinalIgnoreCase) ||
                       (normQ.Length >= 3 && na.Length >= 3 && (normQ.Contains(na) || na.Contains(normQ)));
            });

            if (matchedZh || matchedAlias)
            {
                AddUnique(zh);
                foreach (var a in aliases) AddUnique(a);
            }
        }
        return terms;
    }

    private static List<string> ExpandArtistSignatureTerms(string query)
    {
        var extra = new List<string>();
        if (string.IsNullOrWhiteSpace(query)) return extra;
        foreach (var kv in ArtistSignatureSongs)
        {
            if (query.Contains(kv.Key, StringComparison.OrdinalIgnoreCase))
            {
                extra.AddRange(kv.Value);
            }
        }
        return extra;
    }

    private static string GetInternationalQuery(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return string.Empty;
        bool hasNonAscii = query.Any(c => c > 127);
        if (!hasNonAscii) return query;
        var expanded = ExpandSearchTerms(query);
        var ascii = expanded.FirstOrDefault(t => t.All(c => c <= 127));
        return ascii ?? query;
    }

    private static bool MatchesAnyTerm(string text, List<string> terms)
    {
        if (terms.Count == 0) return true;
        string normText = NormalizeMatchKey(text);
        foreach (var t in terms)
        {
            if (text.Contains(t, StringComparison.OrdinalIgnoreCase)) return true;
            string nt = NormalizeMatchKey(t);
            if (nt.Length >= 2 && normText.Contains(nt, StringComparison.Ordinal)) return true;
        }
        return false;
    }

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

    public OnlineLibraryService(OnlineLibraryConfig onlineConfig, string downloadRoot, string dataDir)
    {
        _onlineConfig = onlineConfig;
        _downloadRoot = downloadRoot;
        _cacheFile = Path.Combine(dataDir, "github_midi_cache.json");
        _vgCacheFile = Path.Combine(dataDir, "vgmusic_cache.json");
        _pop909CacheFile = Path.Combine(dataDir, "pop909_cache.json");
        _chimomoCacheFile = Path.Combine(dataDir, "chimomo_cache.json");
        Directory.CreateDirectory(_downloadRoot);

        _http = CreateClient(forceTls12: false, disablePool: false);
        _tls12Http = CreateClient(forceTls12: true, disablePool: true);

        LoadGitHubCache();
        LoadVgCache();
        LoadPop909Cache();
        LoadChimomoCache();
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
            "lyre" => await SearchLyreHubAsync(query, ct),
            "github_global" => await SearchGitHubGlobalMidisAsync(query, ct),
            "pop909" => await SearchPop909Async(query, forceRefresh, ct),
            "github" => await SearchGitHubCuratedAsync(query, forceRefresh, ct),
            "vgmusic" => await SearchVgMusicAsync(query, forceRefresh, ct),
            "bitmidi" => await SearchBitMidiAsync(query, ct),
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
                SafeSearchAsync(() => SearchLyreHubAsync("", ct)),
                SafeSearchAsync(() => SearchGitHubCuratedOnlyAsync("", forceRefresh, ct)),
                SafeSearchAsync(() => SearchVgMusicAsync("", forceRefresh: false, ct))
            };
            var browseBatches = await Task.WhenAll(browseTasks);
            return DeduplicateOnlineItems(browseBatches);
        }

        // Parallel search across ALL full-length free Chinese Pop + Game + Global MIDI providers!
        var tasks = new List<Task<List<OnlineTrackItem>>>
        {
            SafeSearchAsync(() => SearchPop909Async(query, forceRefresh: false, ct)),
            SafeSearchAsync(() => SearchChimomoAsync(query, forceRefresh, ct)),
            SafeSearchAsync(() => SearchLyreHubAsync(query, ct)),
            SafeSearchAsync(() => SearchGitHubCuratedOnlyAsync(query, forceRefresh, ct)),
            SafeSearchAsync(() => SearchBitMidiAsync(query, ct)),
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
                lock (listLock)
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
                    lock (listLock)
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
                        totalPages = Math.Min(pc, 25);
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
            else if (_chimomoCache == null || _chimomoCache.Tracks.Count == 0)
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
        foreach (var sig in ExpandArtistSignatureTerms(query).Take(3))
        {
            if (!subQueries.Contains(sig, StringComparer.OrdinalIgnoreCase))
                subQueries.Add(sig);
        }

        var tasks = subQueries.Take(5).Select(sq =>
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
            lock (cacheLock)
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
                    lock (cacheLock)
                    {
                        _githubCache[repo] = new CachedGitHubRepo { CachedAtUtc = DateTime.UtcNow, MidiPaths = paths };
                        cacheDirty = true;
                    }
                }
                catch (Exception ex)
                {
                    lock (cacheLock)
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

        if (string.IsNullOrWhiteSpace(dlUrl))
            throw new InvalidOperationException("该曲目缺少有效下载地址。");

        byte[] bytes;
        if (item.SourceId == "chimomo")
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

        if (bytes.Length < 14 || bytes[0] != 'M' || bytes[1] != 'T' || bytes[2] != 'h' || bytes[3] != 'd')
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
        return Path.Combine(_downloadRoot, folder, file + ".mid");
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

    private void LoadGitHubCache()
    {
        try
        {
            if (File.Exists(_cacheFile))
            {
                var json = File.ReadAllText(_cacheFile);
                _githubCache = JsonSerializer.Deserialize<Dictionary<string, CachedGitHubRepo>>(json)
                    ?? new(StringComparer.OrdinalIgnoreCase);
            }
        }
        catch
        {
            _githubCache = new(StringComparer.OrdinalIgnoreCase);
        }
    }

    private void SaveGitHubCache()
    {
        try
        {
            File.WriteAllText(_cacheFile, JsonSerializer.Serialize(_githubCache));
        }
        catch { }
    }

    private void LoadVgCache()
    {
        try
        {
            if (File.Exists(_vgCacheFile))
            {
                _vgCache = JsonSerializer.Deserialize<CachedVgMusic>(File.ReadAllText(_vgCacheFile));
            }
        }
        catch { _vgCache = null; }
    }

    private void SaveVgCache()
    {
        try
        {
            if (_vgCache != null)
                File.WriteAllText(_vgCacheFile, JsonSerializer.Serialize(_vgCache));
        }
        catch { }
    }

    private void LoadPop909Cache()
    {
        try
        {
            if (File.Exists(_pop909CacheFile))
                _pop909Cache = JsonSerializer.Deserialize<CachedPop909>(File.ReadAllText(_pop909CacheFile));
        }
        catch { _pop909Cache = null; }
    }

    private void SavePop909Cache()
    {
        try
        {
            if (_pop909Cache != null)
                File.WriteAllText(_pop909CacheFile, JsonSerializer.Serialize(_pop909Cache));
        }
        catch { }
    }

    private void LoadChimomoCache()
    {
        try
        {
            if (File.Exists(_chimomoCacheFile))
                _chimomoCache = JsonSerializer.Deserialize<CachedChimomo>(File.ReadAllText(_chimomoCacheFile));
        }
        catch { _chimomoCache = null; }
    }

    private void SaveChimomoCache()
    {
        try
        {
            if (_chimomoCache != null)
                File.WriteAllText(_chimomoCacheFile, JsonSerializer.Serialize(_chimomoCache));
        }
        catch { }
    }

    public void Dispose()
    {
        _http.Dispose();
        _tls12Http.Dispose();
    }
}
