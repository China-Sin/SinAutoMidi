using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using MidiAutoPlayer.Core;
using MidiAutoPlayer.Services;

namespace MidiAutoPlayer;

public partial class App : Application
{
    private SingleInstanceGuard? _singleInstance;
    private MainWindow? _mainWindow;

    protected override void OnStartup(StartupEventArgs e)
    {
        // 使用 WPF 原生软件渲染，彻底杜绝 Win11 + NVIDIA 驱动/覆盖层导致的硬件合成白屏问题
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;

        // 任何未捕获异常先释放全部按键并落盘崩溃日志，避免游戏中卡键
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            Win32Input.ReleaseAllKeys();
            if (args.ExceptionObject is Exception ex)
                WriteCrashLog("AppDomain.UnhandledException", ex);
        };
        DispatcherUnhandledException += (_, args) =>
        {
            Win32Input.ReleaseAllKeys();
            WriteCrashLog("DispatcherUnhandledException", args.Exception);
            MessageBox.Show($"发生未处理异常：{args.Exception.Message}\n\n详细堆栈已写入 Data\\crash.log。", "SinAutoMidi", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };

        bool allowMulti = e.Args.Any(a => string.Equals(a, "--allow-multi", StringComparison.OrdinalIgnoreCase));
        if (!allowMulti)
        {
            _singleInstance = new SingleInstanceGuard();
            if (!_singleInstance.TryAcquireOrNotifyExisting())
            {
                Shutdown(0);
                return;
            }
        }

        // 修复 Win11 中文输入法（IME）开启时 WPF TextBox/PasswordBox 拦截 Ctrl+A/C/V/X/Z 快捷键的问题
        RegisterTextEditingShortcutFix();

        base.OnStartup(e);

        var config = ConfigStore.Load();
        ApplyTheme(config.IsDarkTheme);

        _mainWindow = new MainWindow(config);
        MainWindow = _mainWindow;

        if (_singleInstance != null)
        {
            _singleInstance.ActivateRequested += () =>
            {
                Dispatcher.BeginInvoke(() => _mainWindow?.RestoreAndActivate());
            };
        }

        _mainWindow.Show();
    }

    public void ApplyTheme(bool isDark)
    {
        var themeUri = new Uri(isDark ? "Themes/DarkTheme.xaml" : "Themes/LightTheme.xaml", UriKind.Relative);
        var dicts = Resources.MergedDictionaries;
        if (dicts.Count > 0)
        {
            dicts[0] = new ResourceDictionary { Source = themeUri };
        }
        else
        {
            dicts.Add(new ResourceDictionary { Source = themeUri });
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Win32Input.ReleaseAllKeys();
        _singleInstance?.Dispose();
        base.OnExit(e);
    }

    internal static void WriteCrashLog(string source, Exception ex)
    {
        try
        {
            Directory.CreateDirectory(ConfigStore.DataDirectory);
            string logPath = Path.Combine(ConfigStore.DataDirectory, "crash.log");
            string entry = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{source}] {ex}\r\n{new string('-', 60)}\r\n";
            // Cap log file size to ~512 KB
            if (File.Exists(logPath) && new FileInfo(logPath).Length > 512 * 1024)
            {
                string prev = File.ReadAllText(logPath);
                File.WriteAllText(logPath, prev.Length > 200_000 ? prev[^200_000..] : prev);
            }
            File.AppendAllText(logPath, entry);
        }
        catch { }
    }

    private static void RegisterTextEditingShortcutFix()
    {
        EventManager.RegisterClassHandler(typeof(TextBox), UIElement.PreviewKeyDownEvent, new KeyEventHandler(OnTextBoxPreviewKeyDown), handledEventsToo: false);
        EventManager.RegisterClassHandler(typeof(PasswordBox), UIElement.PreviewKeyDownEvent, new KeyEventHandler(OnPasswordBoxPreviewKeyDown), handledEventsToo: false);

        // 同时拦截右键菜单触发的 ApplicationCommands.Cut/Copy/Paste，避免 WPF 默认调用 OleFlushClipboard 导致 Win11 管理员进程卡死
        EventManager.RegisterClassHandler(typeof(TextBox), CommandManager.PreviewExecutedEvent, new ExecutedRoutedEventHandler(OnTextBoxPreviewExecuted), handledEventsToo: false);
    }

    private static void OnTextBoxPreviewExecuted(object sender, ExecutedRoutedEventArgs e)
    {
        if (sender is not TextBox tb) return;
        if (string.Equals(tb.Tag as string, "HotkeyCapture", StringComparison.Ordinal)) return;

        if (e.Command == ApplicationCommands.Copy)
        {
            if (!string.IsNullOrEmpty(tb.SelectedText))
                Win32Clipboard.SetText(tb.SelectedText);
            e.Handled = true;
        }
        else if (e.Command == ApplicationCommands.Cut)
        {
            if (!tb.IsReadOnly && !string.IsNullOrEmpty(tb.SelectedText))
            {
                string sel = tb.SelectedText;
                tb.SelectedText = string.Empty;
                Win32Clipboard.SetText(sel);
            }
            e.Handled = true;
        }
        else if (e.Command == ApplicationCommands.Paste)
        {
            if (!tb.IsReadOnly && Win32Clipboard.TryGetText(out string clipText) && !string.IsNullOrEmpty(clipText))
            {
                if (!tb.AcceptsReturn)
                    clipText = clipText.Replace("\r\n", " ").Replace("\n", " ").Replace("\r", " ");
                tb.SelectedText = clipText;
                tb.CaretIndex = tb.SelectionStart + clipText.Length;
                tb.SelectionLength = 0;
            }
            e.Handled = true;
        }
    }

    private static void OnTextBoxPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox tb) return;
        if (string.Equals(tb.Tag as string, "HotkeyCapture", StringComparison.Ordinal)) return;

        var mods = Keyboard.Modifiers;
        if ((mods & ModifierKeys.Control) == 0 || (mods & ModifierKeys.Alt) != 0) return;

        Key key = e.Key == Key.ImeProcessed ? e.ImeProcessedKey : (e.Key == Key.System ? e.SystemKey : e.Key);
        if (mods == ModifierKeys.Control)
        {
            switch (key)
            {
                case Key.A:
                    tb.SelectAll();
                    e.Handled = true;
                    break;
                case Key.C:
                    if (!string.IsNullOrEmpty(tb.SelectedText))
                        Win32Clipboard.SetText(tb.SelectedText);
                    e.Handled = true;
                    break;
                case Key.X:
                    if (!tb.IsReadOnly && !string.IsNullOrEmpty(tb.SelectedText))
                    {
                        string sel = tb.SelectedText;
                        tb.SelectedText = string.Empty;
                        Win32Clipboard.SetText(sel);
                    }
                    e.Handled = true;
                    break;
                case Key.V:
                    if (!tb.IsReadOnly && Win32Clipboard.TryGetText(out string clipText) && !string.IsNullOrEmpty(clipText))
                    {
                        if (!tb.AcceptsReturn)
                            clipText = clipText.Replace("\r\n", " ").Replace("\n", " ").Replace("\r", " ");
                        tb.SelectedText = clipText;
                        tb.CaretIndex = tb.SelectionStart + clipText.Length;
                        tb.SelectionLength = 0;
                    }
                    e.Handled = true;
                    break;
                case Key.Z:
                    if (!tb.IsReadOnly && tb.CanUndo) tb.Undo();
                    e.Handled = true;
                    break;
                case Key.Y:
                    if (!tb.IsReadOnly && tb.CanRedo) tb.Redo();
                    e.Handled = true;
                    break;
            }
        }
        else if (mods == (ModifierKeys.Control | ModifierKeys.Shift) && key == Key.Z)
        {
            if (!tb.IsReadOnly && tb.CanRedo) tb.Redo();
            e.Handled = true;
        }
    }

    private static void OnPasswordBoxPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not PasswordBox pb) return;
        if (Keyboard.Modifiers != ModifierKeys.Control) return;

        Key key = e.Key == Key.ImeProcessed ? e.ImeProcessedKey : e.Key;
        if (key == Key.V)
        {
            if (Win32Clipboard.TryGetText(out string clipText) && !string.IsNullOrEmpty(clipText))
            {
                pb.Password = clipText.Trim();
                e.Handled = true;
            }
        }
        else if (key == Key.A)
        {
            pb.SelectAll();
            e.Handled = true;
        }
    }
}
