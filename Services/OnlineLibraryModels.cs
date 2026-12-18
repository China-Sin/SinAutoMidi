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
    public const int LatestCuratedReposVersion = 6;

    public static readonly string[] DefaultCuratedGitHubRepos =
    [
        // 华语流行 / 原神 / 动漫 / 钢琴精选（含大量中文流行、周杰伦、五月天、林俊杰、仙剑、YOASOBI、吉卜力）
        "andy-yangz/midi_lyric_corpus",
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
