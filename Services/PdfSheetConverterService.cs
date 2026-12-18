using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Security.Authentication;
using System.Text;
using MidiAutoPlayer.Core;

namespace MidiAutoPlayer.Services;

public sealed class PdfConvertedTrack
{
    public string MidiPath { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public int TrackCount { get; init; }
    public int NoteCount { get; init; }
    public double DurationMs { get; init; }
}

/// <summary>
/// Converts five-line sheet music PDFs/images and MusicXML (.mxl/.xml) into standard multi-track .mid files.
/// Uses native C# MusicXML->MIDI for .mxl/.xml, and official open-source Audiveris 5.11 (bundled JRE) for PDF/image OMR.
/// </summary>
public sealed class PdfSheetConverterService
{
    public const string AudiverisVersion = "5.11.0";
    public const string AudiverisDownloadUrl =
        "https://github.com/Audiveris/audiveris/releases/download/5.11.0/Audiveris-5.11.0-windowsConsole-x86_64.msi";

    private static readonly string[] SheetImageOrPdfExts = [".pdf", ".png", ".jpg", ".jpeg", ".tif", ".tiff", ".bmp"];
    private static readonly string[] MusicXmlExts = [".mxl", ".musicxml", ".xml"];

    public static bool IsPdfOrSheetImage(string path)
    {
        string ext = Path.GetExtension(path);
        return SheetImageOrPdfExts.Contains(ext, StringComparer.OrdinalIgnoreCase);
    }

    public static bool IsMusicXml(string path)
    {
        string ext = Path.GetExtension(path);
        return MusicXmlExts.Contains(ext, StringComparer.OrdinalIgnoreCase);
    }

    public static string? FindAudiverisExecutable()
    {
        var roots = new[]
        {
            Path.Combine(ConfigStore.ToolsDirectory, "Audiveris"),
            Path.Combine(ConfigStore.DataDirectory, "Tools", "Audiveris"),
            @"C:\Program Files\Audiveris",
            @"C:\Program Files (x86)\Audiveris"
        };

        foreach (var root in roots)
        {
            if (!Directory.Exists(root)) continue;
            string direct = Path.Combine(root, "Audiveris.exe");
            if (File.Exists(direct)) return direct;

            try
            {
                var found = Directory.EnumerateFiles(root, "Audiveris.exe", SearchOption.AllDirectories).FirstOrDefault();
                if (!string.IsNullOrEmpty(found)) return found;
            }
            catch { }
        }
        return null;
    }

    public static bool IsAudiverisInstalled() => FindAudiverisExecutable() != null;

    public async Task<string> InstallAudiverisAsync(
        IProgress<(double Percent, string Status)>? progress = null,
        CancellationToken ct = default)
    {
        string? existing = FindAudiverisExecutable();
        if (existing != null) return existing;

        string targetDir = Path.Combine(ConfigStore.ToolsDirectory, "Audiveris");
        Directory.CreateDirectory(targetDir);

        string tempMsi = Path.Combine(Path.GetTempPath(), $"Audiveris-{AudiverisVersion}-{Guid.NewGuid():N}.msi");
        try
        {
            progress?.Report((2, $"正在连接 GitHub 下载开源识谱引擎 Audiveris {AudiverisVersion}（约 81 MB）..."));

            Exception? lastDlEx = null;
            bool downloaded = false;
            for (int attempt = 0; attempt < 3 && !downloaded; attempt++)
            {
                try
                {
                    using var handler = new SocketsHttpHandler
                    {
                        UseProxy = true,
                        Proxy = WebRequest.GetSystemWebProxy(),
                        AllowAutoRedirect = true,
                        ConnectTimeout = TimeSpan.FromSeconds(15),
                        PooledConnectionLifetime = TimeSpan.Zero,
                        SslOptions = new SslClientAuthenticationOptions
                        {
                            EnabledSslProtocols = attempt == 0 ? (SslProtocols.Tls12 | SslProtocols.Tls13) : SslProtocols.Tls12
                        }
                    };
                    using var http = new HttpClient(handler)
                    {
                        Timeout = TimeSpan.FromMinutes(10),
                        DefaultRequestVersion = HttpVersion.Version11,
                        DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact
                    };
                    http.DefaultRequestHeaders.UserAgent.ParseAdd("SinAutoMidi/1.0");

                    using var resp = await http.GetAsync(AudiverisDownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
                    resp.EnsureSuccessStatusCode();
                    long? totalBytes = resp.Content.Headers.ContentLength;
                    await using var netStream = await resp.Content.ReadAsStreamAsync(ct);
                    await using var fileStream = new FileStream(tempMsi, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);

                    var buffer = new byte[65536];
                    long received = 0;
                    var lastReport = DateTime.UtcNow;
                    int read;
                    while ((read = await netStream.ReadAsync(buffer, ct)) > 0)
                    {
                        await fileStream.WriteAsync(buffer.AsMemory(0, read), ct);
                        received += read;
                        if ((DateTime.UtcNow - lastReport).TotalMilliseconds >= 150)
                        {
                            lastReport = DateTime.UtcNow;
                            if (totalBytes is > 0)
                            {
                                double dlPct = Math.Min(1.0, (double)received / totalBytes.Value);
                                progress?.Report((5 + dlPct * 75,
                                    $"正在下载 Audiveris {AudiverisVersion}：{received / 1048576.0:0.1} MB / {totalBytes.Value / 1048576.0:0.1} MB ({dlPct * 100:0}%)"));
                            }
                            else
                            {
                                progress?.Report((40, $"正在下载 Audiveris {AudiverisVersion}：{received / 1048576.0:0.1} MB..."));
                            }
                        }
                    }
                    downloaded = true;
                }
                catch (Exception ex) when (attempt < 2 && !ct.IsCancellationRequested)
                {
                    lastDlEx = ex;
                    progress?.Report((3, $"下载连接波动，正在切换 TLS 1.2 自动重试（第 {attempt + 2} 次）..."));
                    await Task.Delay(500, ct);
                }
            }
            if (!downloaded) throw lastDlEx ?? new HttpRequestException("下载 Audiveris 失败。");

            progress?.Report((84, "下载完成，正在免安装解压 Audiveris 便携运行环境（无需安装 Java）..."));

            // Administrative MSI extraction: 100% portable, zero registry writes, zero Program Files pollution
            // Do not redirect stdout/stderr without draining, to avoid OS pipe buffer deadlocks.
            var psi = new ProcessStartInfo
            {
                FileName = "msiexec.exe",
                Arguments = $"/a \"{tempMsi}\" /qn TARGETDIR=\"{targetDir}\"",
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 msiexec 解压引擎。");
            using (ct.Register(() =>
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            }))
            {
                await proc.WaitForExitAsync(ct);
            }

            string? exe = FindAudiverisExecutable();
            if (exe == null)
                throw new InvalidOperationException($"引擎解压未找到 Audiveris.exe（msiexec 退出码 {proc.ExitCode}）。");

            // Remove copied .msi left inside TARGETDIR by msiexec /a to save ~81MB disk space
            foreach (var leftover in Directory.EnumerateFiles(targetDir, "*.msi", SearchOption.TopDirectoryOnly))
            {
                try { File.Delete(leftover); } catch { }
            }

            progress?.Report((100, "Audiveris 5.11 开源识谱引擎已就绪！"));
            return exe;
        }
        finally
        {
            try { if (File.Exists(tempMsi)) File.Delete(tempMsi); } catch { }
        }
    }

    public PdfConvertedTrack ConvertMusicXmlToMidiFile(string xmlOrMxlPath, string outputDir, string? overrideBaseName = null, double? overrideBpm = null)
    {
        Directory.CreateDirectory(outputDir);
        var res = MusicXmlToMidiConverter.ConvertFile(xmlOrMxlPath, overrideBpm);

        string baseName = !string.IsNullOrWhiteSpace(overrideBaseName)
            ? overrideBaseName
            : Path.GetFileNameWithoutExtension(xmlOrMxlPath);
        string safeName = SanitizeFileName(baseName);
        if (string.IsNullOrWhiteSpace(safeName)) safeName = "PDF转换曲谱";

        string outPath = Path.Combine(outputDir, safeName + ".mid");
        File.WriteAllBytes(outPath, res.MidiBytes);

        var parsed = MidiParser.ParseFile(outPath);
        return new PdfConvertedTrack
        {
            MidiPath = outPath,
            Title = parsed.Title,
            TrackCount = parsed.Tracks.Count,
            NoteCount = parsed.Notes.Count,
            DurationMs = parsed.DurationMs
        };
    }

    public async Task<List<PdfConvertedTrack>> ConvertSheetToMidiAsync(
        string inputPath,
        string outputDir,
        IProgress<(double Percent, string Status)>? progress = null,
        Action<string>? logLine = null,
        CancellationToken ct = default,
        double? overrideBpm = null)
    {
        if (!File.Exists(inputPath))
            throw new FileNotFoundException("找不到指定的乐谱文件。", inputPath);

        Directory.CreateDirectory(outputDir);

        if (IsMusicXml(inputPath))
        {
            progress?.Report((30, "正在解析 MusicXML 乐谱并转换为标准 MIDI..."));
            var single = ConvertMusicXmlToMidiFile(inputPath, outputDir, overrideBpm: overrideBpm);
            progress?.Report((100, $"转换完成：{single.Title}（{single.TrackCount} 轨 · {single.NoteCount} 音符）"));
            return [single];
        }

        string audiverisExe = FindAudiverisExecutable()
            ?? throw new InvalidOperationException("尚未安装 Audiveris 开源识谱引擎，请先点击「一键下载引擎」。");

        string workDir = Path.Combine(Path.GetTempPath(), "SinAutoMidi_OMR_" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(workDir);

        try
        {
            progress?.Report((10, "正在启动 Audiveris 识别五线谱（多页钢琴谱通常需 15~60 秒）..."));

            var psi = new ProcessStartInfo
            {
                FileName = audiverisExe,
                Arguments = $"-batch -export -output \"{workDir}\" -- \"{inputPath}\"",
                WorkingDirectory = Path.GetDirectoryName(audiverisExe) ?? workDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            using var proc = new Process { StartInfo = psi };
            var stderrTail = new List<string>();
            double currentPct = 12;

            void HandleLine(string? line)
            {
                if (string.IsNullOrWhiteSpace(line)) return;
                string trimmed = line.Trim();
                logLine?.Invoke(trimmed);
                lock (stderrTail)
                {
                    if (stderrTail.Count > 25) stderrTail.RemoveAt(0);
                    stderrTail.Add(trimmed);
                }

                if (trimmed.Contains("LOAD", StringComparison.OrdinalIgnoreCase))
                    currentPct = Math.Max(currentPct, 20);
                else if (trimmed.Contains("GRID", StringComparison.OrdinalIgnoreCase) || trimmed.Contains("SCALE", StringComparison.OrdinalIgnoreCase))
                    currentPct = Math.Max(currentPct, 35);
                else if (trimmed.Contains("HEADS", StringComparison.OrdinalIgnoreCase) || trimmed.Contains("STEMS", StringComparison.OrdinalIgnoreCase) || trimmed.Contains("REDUCTION", StringComparison.OrdinalIgnoreCase))
                    currentPct = Math.Max(currentPct, 55);
                else if (trimmed.Contains("RHYTHM", StringComparison.OrdinalIgnoreCase) || trimmed.Contains("PAGE", StringComparison.OrdinalIgnoreCase))
                    currentPct = Math.Max(currentPct, 72);
                else if (trimmed.Contains("EXPORT", StringComparison.OrdinalIgnoreCase) || trimmed.Contains(".mxl", StringComparison.OrdinalIgnoreCase))
                    currentPct = Math.Max(currentPct, 85);

                if (trimmed.Contains("WARN", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.Contains("INFO", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.Contains("SHEET", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.Contains("Exported", StringComparison.OrdinalIgnoreCase))
                {
                    string brief = trimmed.Length > 72 ? trimmed[..72] + "…" : trimmed;
                    progress?.Report((currentPct, $"五线谱识别中：{brief}"));
                }
            }

            proc.OutputDataReceived += (_, e) => HandleLine(e.Data);
            proc.ErrorDataReceived += (_, e) => HandleLine(e.Data);

            if (!proc.Start())
                throw new InvalidOperationException("无法启动 Audiveris 进程。");

            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            using (ct.Register(() =>
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            }))
            {
                await proc.WaitForExitAsync(ct);
            }

            var exportedFiles = Directory.EnumerateFiles(workDir, "*.mxl", SearchOption.AllDirectories)
                .Concat(Directory.EnumerateFiles(workDir, "*.musicxml", SearchOption.AllDirectories))
                .Concat(Directory.EnumerateFiles(workDir, "*.xml", SearchOption.AllDirectories))
                .Where(f => !Path.GetFileName(f).Equals("book.xml", StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (exportedFiles.Count == 0)
            {
                string hint = stderrTail.Count > 0 ? stderrTail.Last() : $"退出码 {proc.ExitCode}";
                throw new InvalidOperationException(
                    $"未识别出有效五线谱音符（{hint}）。\n\n提示：Audiveris 仅支持清晰的「五线谱」PDF/图片（如弹琴吧、MuseScore 导出的高清五线谱）；数字简谱、模糊拍照或低分辨率扫描件可能无法识别。");
            }

            progress?.Report((90, $"识谱完成，正在将 {exportedFiles.Count} 份 MusicXML 转为标准多轨 MIDI..."));

            string origBase = Path.GetFileNameWithoutExtension(inputPath);
            var converted = new List<PdfConvertedTrack>();
            for (int i = 0; i < exportedFiles.Count; i++)
            {
                string name = exportedFiles.Count == 1 ? origBase : $"{origBase}_第{i + 1}段";
                try
                {
                    var track = ConvertMusicXmlToMidiFile(exportedFiles[i], outputDir, name, overrideBpm);
                    if (track.NoteCount > 0) converted.Add(track);
                }
                catch (Exception ex)
                {
                    logLine?.Invoke($"跳过空乐段 {Path.GetFileName(exportedFiles[i])}: {ex.Message}");
                }
            }

            if (converted.Count == 0)
                throw new InvalidOperationException("识谱已生成乐谱结构，但其中未包含有效音符（可能该 PDF 为数字简谱或纯文字页）。");

            progress?.Report((100, $"转换成功！生成 {converted.Count} 个 MIDI 文件（共 {converted.Sum(c => c.NoteCount)} 音符）"));
            return converted;
        }
        finally
        {
            try { if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true); } catch { }
        }
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
            sb.Append(invalid.Contains(c) ? '_' : c);
        return sb.ToString().Trim(' ', '.');
    }
}
