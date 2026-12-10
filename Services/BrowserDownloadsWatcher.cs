using System.IO;
using MidiAutoPlayer.Core;

namespace MidiAutoPlayer.Services;

/// <summary>
/// 自动监听系统 Downloads 目录：当用户在浏览器中登录 MidiShow / 爱给网等站点下载 .mid 文件后，
/// 自动校验 MThd 文件头并复制到本地下载曲库目录，实现零拖拽自动入库。
/// </summary>
public sealed class BrowserDownloadsWatcher : IDisposable
{
    private FileSystemWatcher? _watcher;
    private readonly string _importDir;
    private readonly HashSet<string> _recent = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();

    public event Action<string>? MidiFileImported;

    public BrowserDownloadsWatcher(string onlineDownloadRoot)
    {
        _importDir = Path.Combine(onlineDownloadRoot, "浏览器下载");
    }

    public bool IsEnabled => _watcher?.EnableRaisingEvents == true;

    public void SetEnabled(bool enabled)
    {
        if (!enabled)
        {
            Stop();
            return;
        }
        if (_watcher != null)
        {
            _watcher.EnableRaisingEvents = true;
            return;
        }

        string downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        if (!Directory.Exists(downloads)) return;

        try
        {
            _watcher = new FileSystemWatcher(downloads)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size
            };
            _watcher.Created += OnFileEvent;
            _watcher.Renamed += OnFileEvent;
            _watcher.EnableRaisingEvents = true;
        }
        catch
        {
            Stop();
        }
    }

    private void OnFileEvent(object sender, FileSystemEventArgs e)
    {
        string path = e.FullPath;
        if (!CommunitySheetParser.IsSupportedScoreFile(path))
            return;

        lock (_lock)
        {
            if (!_recent.Add(path)) return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                bool isSheet = CommunitySheetParser.IsCommunitySheetExtension(path);
                // Wait for browser to finish writing and renaming from .crdownload/.tmp
                for (int i = 0; i < 10; i++)
                {
                    await Task.Delay(350);
                    if (!File.Exists(path)) return;
                    try
                    {
                        bool valid = false;
                        if (isSheet)
                        {
                            if (CommunitySheetParser.IsLikelySheetFile(path))
                            {
                                _ = CommunitySheetParser.ParseFile(path);
                                valid = true;
                            }
                        }
                        else
                        {
                            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                            if (fs.Length < 14) continue;
                            byte[] hdr = new byte[4];
                            valid = fs.Read(hdr, 0, 4) == 4 && hdr[0] == 'M' && hdr[1] == 'T' && hdr[2] == 'h' && hdr[3] == 'd';
                        }

                        if (valid)
                        {
                            Directory.CreateDirectory(_importDir);
                            string dest = Path.Combine(_importDir, Path.GetFileName(path));
                            File.Copy(path, dest, overwrite: true);
                            MidiFileImported?.Invoke(dest);
                            break;
                        }
                    }
                    catch (IOException)
                    {
                        // File still locked by browser
                    }
                    catch
                    {
                        // Not a valid community sheet JSON; stop retrying
                        if (isSheet) break;
                    }
                }
            }
            catch { }
            finally
            {
                await Task.Delay(3000);
                lock (_lock) _recent.Remove(path);
            }
        });
    }

    public void Stop()
    {
        if (_watcher != null)
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.Created -= OnFileEvent;
            _watcher.Renamed -= OnFileEvent;
            _watcher.Dispose();
            _watcher = null;
        }
    }

    public void Dispose() => Stop();
}
