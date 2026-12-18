using System.IO;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;
using MidiAutoPlayer.Services;

namespace MidiAutoPlayer.Dialogs;

public partial class PdfImportWindow : Window
{
    private readonly AppConfig _config;
    private readonly PdfSheetConverterService _converter = new();
    private CancellationTokenSource? _cts;
    private bool _isBusy;

    public List<PdfConvertedTrack> ConvertedTracks { get; } = new();

    public PdfImportWindow(AppConfig config, string? initialFilePath = null)
    {
        InitializeComponent();
        _config = config;

        SourceInitialized += (_, _) =>
        {
            WindowBoundsHelper.SetImmersiveDarkTitleBar(new WindowInteropHelper(this).Handle, _config.IsDarkTheme);
        };

        RefreshEngineStatus();

        if (!string.IsNullOrWhiteSpace(initialFilePath) && File.Exists(initialFilePath))
        {
            SetSelectedFile(initialFilePath);
            Loaded += (_, _) =>
            {
                if (PdfSheetConverterService.IsMusicXml(initialFilePath) || PdfSheetConverterService.IsAudiverisInstalled())
                {
                    _ = StartConvertAsync();
                }
            };
        }

        Closing += (_, _) =>
        {
            try { _cts?.Cancel(); } catch { }
        };
        Closed += (_, _) =>
        {
            try { _cts?.Dispose(); _cts = null; } catch { }
        };
    }

    private void RefreshEngineStatus()
    {
        bool installed = PdfSheetConverterService.IsAudiverisInstalled();
        if (installed)
        {
            TxtEngineStatus.Text = $"✓ 开源识谱引擎 Audiveris {PdfSheetConverterService.AudiverisVersion} 已就绪";
            TxtEngineStatus.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "SuccessBrush");
            TxtEngineHint.Text = "完全离线运行，无需联网或安装 Java；导入 .mxl / .musicxml 更是直接秒转。";
            BtnInstallEngine.Visibility = Visibility.Collapsed;
        }
        else
        {
            TxtEngineStatus.Text = $"尚未下载五线谱 PDF 识谱引擎（Audiveris {PdfSheetConverterService.AudiverisVersion}）";
            TxtEngineStatus.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "WarningBrush");
            TxtEngineHint.Text = "首次转换 PDF/图片需下载官方开源引擎（约 81 MB，自带运行环境免装 Java，仅下一次）；.mxl/.musicxml 可直接免引擎秒转。";
            BtnInstallEngine.Visibility = Visibility.Visible;
        }
    }

    private void TxtOverrideBpm_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        TxtBpmPlaceholder.Visibility = string.IsNullOrWhiteSpace(TxtOverrideBpm.Text) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetSelectedFile(string path)
    {
        TxtFilePath.Text = path;
        TxtFilePlaceholder.Visibility = string.IsNullOrWhiteSpace(path) ? Visibility.Visible : Visibility.Collapsed;
        TxtProgressStatus.Text = $"已选择：{Path.GetFileName(path)}，点击「开始转换并入库」即可转换。";
    }

    private void SetBusy(bool busy)
    {
        _isBusy = busy;
        BtnBrowse.IsEnabled = !busy;
        BtnConvert.IsEnabled = !busy;
        BtnInstallEngine.IsEnabled = !busy;
        BtnCancelTask.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AppendLog(string line)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (TxtLog.Text.Length > 12000)
                TxtLog.Text = TxtLog.Text[^6000..];
            TxtLog.AppendText(line + Environment.NewLine);
            TxtLog.ScrollToEnd();
        });
    }

    private void BtnBrowse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择五线谱 PDF / 图片 / MusicXML 文件",
            Filter = "五线谱 PDF / 乐谱 (*.pdf;*.mxl;*.musicxml;*.xml;*.png;*.jpg;*.jpeg)|*.pdf;*.mxl;*.musicxml;*.xml;*.png;*.jpg;*.jpeg|所有文件 (*.*)|*.*"
        };
        if (dlg.ShowDialog() == true)
        {
            SetSelectedFile(dlg.FileName);
        }
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (_isBusy) return;
        if (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            string f = files[0];
            if (PdfSheetConverterService.IsPdfOrSheetImage(f) || PdfSheetConverterService.IsMusicXml(f))
            {
                SetSelectedFile(f);
            }
        }
    }

    private async void BtnInstallEngine_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        await EnsureEngineInstalledAsync();
    }

    private async Task<bool> EnsureEngineInstalledAsync()
    {
        if (PdfSheetConverterService.IsAudiverisInstalled()) return true;

        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        SetBusy(true);
        TxtLog.Clear();
        AppendLog($"开始下载官方开源引擎 Audiveris {PdfSheetConverterService.AudiverisVersion}...");

        var progress = new Progress<(double Percent, string Status)>(p =>
        {
            PbConvert.Value = Math.Clamp(p.Percent, 0, 100);
            TxtProgressStatus.Text = p.Status;
        });

        try
        {
            string exe = await _converter.InstallAudiverisAsync(progress, _cts.Token);
            AppendLog($"引擎安装就绪：{exe}");
            RefreshEngineStatus();
            return true;
        }
        catch (OperationCanceledException)
        {
            TxtProgressStatus.Text = "已取消下载。";
            AppendLog("用户取消了下载。");
            return false;
        }
        catch (Exception ex)
        {
            TxtProgressStatus.Text = $"引擎下载失败：{ex.Message}";
            AppendLog($"[错误] {ex.Message}");
            MessageBox.Show($"下载 Audiveris 引擎失败：\n{ex.Message}\n\n请检查网络或代理后重试。", "引擎下载失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void BtnConvert_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        await StartConvertAsync();
    }

    private async Task StartConvertAsync()
    {
        string path = TxtFilePath.Text.Trim();
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            TxtProgressStatus.Text = "请先选择一个五线谱 PDF、图片或 MusicXML 文件。";
            return;
        }

        double? overrideBpm = null;
        string bpmText = TxtOverrideBpm.Text.Trim();
        if (!string.IsNullOrEmpty(bpmText))
        {
            if (double.TryParse(bpmText, out double parsedBpm) && parsedBpm is >= 25 and <= 260)
            {
                overrideBpm = parsedBpm;
            }
            else
            {
                TxtProgressStatus.Text = "速度 BPM 请输入 25 ~ 260 之间的数字，或留空自动识别。";
                return;
            }
        }

        if (PdfSheetConverterService.IsPdfOrSheetImage(path) && !PdfSheetConverterService.IsAudiverisInstalled())
        {
            bool ok = await EnsureEngineInstalledAsync();
            if (!ok) return;
        }

        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        SetBusy(true);
        TxtLog.Clear();
        PbConvert.Value = 5;
        AppendLog($"输入文件：{path}");
        if (overrideBpm.HasValue) AppendLog($"已手动锁定速度：{overrideBpm.Value:0.#} BPM");

        var progress = new Progress<(double Percent, string Status)>(p =>
        {
            PbConvert.Value = Math.Clamp(p.Percent, 0, 100);
            TxtProgressStatus.Text = p.Status;
        });

        try
        {
            var results = await _converter.ConvertSheetToMidiAsync(
                path,
                ConfigStore.PdfConvertedDirectory,
                progress,
                AppendLog,
                _cts.Token,
                overrideBpm);

            ConvertedTracks.AddRange(results);
            foreach (var r in results)
            {
                AppendLog($"[成功] {r.Title} ({LibrarySongItem.FormatMs(r.DurationMs)} · {r.TrackCount} 轨 · {r.NoteCount} 音符) -> {r.MidiPath}");
            }
            DialogResult = true;
            Close();
        }
        catch (OperationCanceledException)
        {
            TxtProgressStatus.Text = "已取消转换。";
            AppendLog("用户已取消转换。");
        }
        catch (Exception ex)
        {
            TxtProgressStatus.Text = "转换失败，请查看下方日志说明。";
            AppendLog($"[失败] {ex.Message}");
            MessageBox.Show(ex.Message, "五线谱转换失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void BtnCancelTask_Click(object sender, RoutedEventArgs e)
    {
        try { _cts?.Cancel(); } catch { }
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy)
        {
            try { _cts?.Cancel(); } catch { }
        }
        Close();
    }
}
