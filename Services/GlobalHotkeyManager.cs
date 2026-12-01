using System.Runtime.InteropServices;
using System.Windows.Interop;
using MidiAutoPlayer.Core;

namespace MidiAutoPlayer.Services;

public enum HotkeyAction
{
    PlayPause = 1001,
    EmergencyStop = 1002,
    PrevSong = 1003,
    NextSong = 1004,
    ToggleFloatingBar = 1005
}

public sealed class GlobalHotkeyManager : IDisposable
{
    private const int WM_HOTKEY = 0x0312;
    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_SHIFT = 0x0004;
    private const uint MOD_NOREPEAT = 0x4000;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private HwndSource? _source;
    private IntPtr _hwnd;
    private readonly HashSet<int> _registeredIds = new();
    private bool _disposed;

    public event Action<HotkeyAction>? HotkeyPressed;

    public void Attach(IntPtr hwnd)
    {
        if (_source != null) return;
        _hwnd = hwnd;
        _source = HwndSource.FromHwnd(hwnd);
        _source?.AddHook(WndProc);
    }

    public List<string> ApplyConfig(HotkeyConfig config)
    {
        UnregisterAll();
        var warnings = new List<string>();

        if (_hwnd == IntPtr.Zero) return warnings;

        TryRegister(HotkeyAction.PlayPause, config.PlayPause, "播放/暂停", warnings);
        TryRegister(HotkeyAction.EmergencyStop, config.EmergencyStop, "急停释放按键", warnings);
        TryRegister(HotkeyAction.PrevSong, config.PrevSong, "上一首", warnings);
        TryRegister(HotkeyAction.NextSong, config.NextSong, "下一首", warnings);
        TryRegister(HotkeyAction.ToggleFloatingBar, config.ToggleFloatingBar, "显示/隐藏悬浮条", warnings);

        return warnings;
    }

    private void TryRegister(HotkeyAction action, string spec, string label, List<string> warnings)
    {
        if (string.IsNullOrWhiteSpace(spec)) return;
        if (!KeyBinding.TryParseKeySpec(spec, out ushort vk, out bool shift, out bool ctrl, out bool alt, out _))
        {
            warnings.Add($"{label} 热键格式无效：{spec}");
            return;
        }

        uint mod = MOD_NOREPEAT;
        if (shift) mod |= MOD_SHIFT;
        if (ctrl) mod |= MOD_CONTROL;
        if (alt) mod |= MOD_ALT;

        int id = (int)action;
        if (RegisterHotKey(_hwnd, id, mod, vk))
        {
            _registeredIds.Add(id);
        }
        else
        {
            warnings.Add($"{label} ({spec}) 已被其他程序占用");
        }
    }

    public void UnregisterAll()
    {
        if (_hwnd == IntPtr.Zero) return;
        foreach (int id in _registeredIds)
        {
            UnregisterHotKey(_hwnd, id);
        }
        _registeredIds.Clear();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY)
        {
            int id = wParam.ToInt32();
            if (Enum.IsDefined(typeof(HotkeyAction), id))
            {
                HotkeyPressed?.Invoke((HotkeyAction)id);
                handled = true;
            }
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        UnregisterAll();
        if (_source != null)
        {
            _source.RemoveHook(WndProc);
            _source = null;
        }
    }
}
