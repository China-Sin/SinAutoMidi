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
}
