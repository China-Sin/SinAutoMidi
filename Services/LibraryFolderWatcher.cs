using System.IO;

namespace MidiAutoPlayer.Services;

/// <summary>
/// 监听曲库目录与导入文件所在目录的文件变更（删除、重命名、新增），带防抖通知主界面自动刷新。
/// </summary>
public sealed class LibraryFolderWatcher : IDisposable
{
    private readonly object _lock = new();
    private readonly List<FileSystemWatcher> _watchers = new();
    private System.Threading.Timer? _debounceTimer;
    private bool _disposed;

    public event Action? LibraryChanged;

    public void UpdateWatchedPaths(IEnumerable<string> folders, IEnumerable<string> importedFiles)
    {
        lock (_lock)
        {
            if (_disposed) return;
            ClearWatchersLocked();

            var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var folder in folders)
            {
                if (!string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder))
                {
                    try { dirs.Add(Path.GetFullPath(folder)); }
                    catch { }
                }
            }
            foreach (var file in importedFiles)
            {
                if (string.IsNullOrWhiteSpace(file)) continue;
                try
                {
                    string? parent = Path.GetDirectoryName(Path.GetFullPath(file));
                    if (!string.IsNullOrWhiteSpace(parent) && Directory.Exists(parent))
                        dirs.Add(parent);
                }
                catch { }
            }

            foreach (var dir in dirs)
            {
                try
                {
                    var fsw = new FileSystemWatcher(dir)
                    {
                        IncludeSubdirectories = true,
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite,
                        EnableRaisingEvents = true
                    };
                    fsw.Deleted += OnFsEvent;
                    fsw.Created += OnFsEvent;
                    fsw.Renamed += OnRenamedEvent;
                    _watchers.Add(fsw);
                }
                catch
                {
                    // Skip unreadable or network folders that disallow watchers
                }
            }
        }
    }

    private void OnFsEvent(object sender, FileSystemEventArgs e)
    {
        if (IsRelevantPath(e.FullPath) || e.ChangeType == WatcherChangeTypes.Deleted)
        {
            ScheduleNotify();
        }
    }

    private void OnRenamedEvent(object sender, RenamedEventArgs e)
    {
        if (IsRelevantPath(e.FullPath) || IsRelevantPath(e.OldFullPath))
        {
            ScheduleNotify();
        }
    }

    private static bool IsRelevantPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string ext = Path.GetExtension(path);
        return string.IsNullOrEmpty(ext)
            || ext.Equals(".mid", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".midi", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".skysheet", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".genshinsheet", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".json", StringComparison.OrdinalIgnoreCase);
    }

    private void ScheduleNotify()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _debounceTimer?.Dispose();
            _debounceTimer = new System.Threading.Timer(_ =>
            {
                if (!_disposed) LibraryChanged?.Invoke();
            }, null, 350, Timeout.Infinite);
        }
    }

    private void ClearWatchersLocked()
    {
        foreach (var w in _watchers)
        {
            try
            {
                w.EnableRaisingEvents = false;
                w.Dispose();
            }
            catch { }
        }
        _watchers.Clear();
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _debounceTimer?.Dispose();
            _debounceTimer = null;
            ClearWatchersLocked();
        }
    }
}
