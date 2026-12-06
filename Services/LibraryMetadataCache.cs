using System.IO;
using System.Text.Json;
using MidiAutoPlayer.Core;

namespace MidiAutoPlayer.Services;

public sealed class CachedMidiMeta
{
    public long LastWriteUtcTicks { get; set; }
    public long FileLength { get; set; }
    public string Title { get; set; } = string.Empty;
    public double DurationMs { get; set; }
    public int TrackCount { get; set; }
    public int NoteCount { get; set; }
    public double InitialBpm { get; set; }
}

/// <summary>
/// 本地曲库 MIDI 元数据索引缓存：按「文件路径 + 修改时间 + 文件大小」命中缓存，
/// 避免每次启动或目录变动时全量重新解析所有 .mid 文件。
/// </summary>
public sealed class LibraryMetadataCache
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true
    };

    private readonly string _cachePath;
    private readonly object _lock = new();
    private Dictionary<string, CachedMidiMeta> _entries = new(StringComparer.OrdinalIgnoreCase);
    private bool _loaded;
    private bool _dirty;

    public LibraryMetadataCache(string cacheFilePath)
    {
        _cachePath = cacheFilePath;
    }

    public void EnsureLoaded()
    {
        lock (_lock)
        {
            if (_loaded) return;
            _loaded = true;
            try
            {
                if (File.Exists(_cachePath))
                {
                    string json = File.ReadAllText(_cachePath);
                    var dict = JsonSerializer.Deserialize<Dictionary<string, CachedMidiMeta>>(json, JsonOpts);
                    if (dict != null)
                    {
                        _entries = new Dictionary<string, CachedMidiMeta>(dict, StringComparer.OrdinalIgnoreCase);
                    }
                }
            }
            catch
            {
                _entries = new Dictionary<string, CachedMidiMeta>(StringComparer.OrdinalIgnoreCase);
            }
        }
    }

    public CachedMidiMeta? GetOrParse(string filePath)
    {
        EnsureLoaded();

        FileInfo fi;
        try
        {
            fi = new FileInfo(filePath);
            if (!fi.Exists) return null;
        }
        catch
        {
            return null;
        }

        string key = AppConfig.NormalizePath(filePath);
        long ticks = fi.LastWriteTimeUtc.Ticks;
        long len = fi.Length;

        lock (_lock)
        {
            if (_entries.TryGetValue(key, out var cached) &&
                cached.LastWriteUtcTicks == ticks &&
                cached.FileLength == len)
            {
                return cached;
            }
        }

        try
        {
            var song = MidiParser.ParseFile(filePath);
            var fresh = new CachedMidiMeta
            {
                LastWriteUtcTicks = ticks,
                FileLength = len,
                Title = song.Title,
                DurationMs = song.DurationMs,
                TrackCount = song.Tracks.Count,
                NoteCount = song.Notes.Count,
                InitialBpm = song.InitialBpm
            };

            lock (_lock)
            {
                _entries[key] = fresh;
                _dirty = true;
            }
            return fresh;
        }
        catch
        {
            return null;
        }
    }

    public void PruneAndSave(IEnumerable<string> activeFilePaths)
    {
        EnsureLoaded();

        var activeSet = new HashSet<string>(
            activeFilePaths.Select(AppConfig.NormalizePath),
            StringComparer.OrdinalIgnoreCase);

        Dictionary<string, CachedMidiMeta>? snapshot = null;
        lock (_lock)
        {
            var stale = _entries.Keys.Where(k => !activeSet.Contains(k)).ToList();
            if (stale.Count > 0)
            {
                foreach (var k in stale) _entries.Remove(k);
                _dirty = true;
            }

            if (_dirty)
            {
                snapshot = new Dictionary<string, CachedMidiMeta>(_entries, StringComparer.OrdinalIgnoreCase);
                _dirty = false;
            }
        }

        if (snapshot == null) return;

        try
        {
            string? dir = Path.GetDirectoryName(_cachePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmp = _cachePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(snapshot, JsonOpts));
            File.Move(tmp, _cachePath, overwrite: true);
        }
        catch
        {
            // Ignore cache write errors
        }
    }
}
