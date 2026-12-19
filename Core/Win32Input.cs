using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace MidiAutoPlayer.Core;

public static class Win32Input
{
    private const uint INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_SCANCODE = 0x0008;
    private const uint MAPVK_VK_TO_VSC = 0;

    public const ushort VK_LSHIFT = 0xA0;
    public const ushort VK_LCONTROL = 0xA2;
    public const ushort VK_LMENU = 0xA4;

    private static readonly object LockObj = new();
    private static readonly HashSet<ushort> PressedVks = new();

    private static readonly object ForegroundCacheLock = new();
    private static IntPtr _cachedForegroundHwnd;
    private static uint _cachedForegroundPid;
    private static string _cachedForegroundProcName = string.Empty;
    private static long _cachedForegroundTickMs;

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion U;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamH;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKeyW(uint uCode, uint uMapType);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    private const int SW_RESTORE = 9;

    [DllImport("winmm.dll")]
    public static extern uint timeBeginPeriod(uint uPeriod);

    [DllImport("winmm.dll")]
    public static extern uint timeEndPeriod(uint uPeriod);

    public static bool IsRunningAsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public static (uint Pid, string ProcessName) GetForegroundProcessInfo()
    {
        IntPtr hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return (0, string.Empty);

        long now = Environment.TickCount64;
        lock (ForegroundCacheLock)
        {
            if (hwnd == _cachedForegroundHwnd && now - _cachedForegroundTickMs < 500)
            {
                return (_cachedForegroundPid, _cachedForegroundProcName);
            }
        }

        GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0) return (0, string.Empty);

        string procName = string.Empty;
        try
        {
            using var proc = Process.GetProcessById((int)pid);
            procName = proc.ProcessName;
        }
        catch
        {
            procName = string.Empty;
        }

        lock (ForegroundCacheLock)
        {
            _cachedForegroundHwnd = hwnd;
            _cachedForegroundPid = pid;
            _cachedForegroundProcName = procName;
            _cachedForegroundTickMs = now;
        }

        return (pid, procName);
    }

    public static void InvalidateForegroundCache()
    {
        lock (ForegroundCacheLock)
        {
            _cachedForegroundHwnd = IntPtr.Zero;
            _cachedForegroundTickMs = 0;
        }
    }

    /// <summary>
    /// 尝试将当前键位方案对应的目标游戏窗口切换至前台一次。
    /// 若游戏已在前台则直接返回；若未运行目标游戏则静默返回 false。
    /// </summary>
    public static bool TryFocusTargetGameWindow(IReadOnlyList<string>? targetProcessNames, out string focusedProcessName)
    {
        focusedProcessName = string.Empty;
        if (targetProcessNames == null || targetProcessNames.Count == 0)
            return false;
        var targets = targetProcessNames;

        // Already focused on target game -> no-op
        var (_, fgProc) = GetForegroundProcessInfo();
        if (!string.IsNullOrEmpty(fgProc) &&
            targets.Any(t => string.Equals(t, fgProc, StringComparison.OrdinalIgnoreCase)))
        {
            focusedProcessName = fgProc;
            return false;
        }

        foreach (var targetName in targets)
        {
            if (string.IsNullOrWhiteSpace(targetName)) continue;
            Process[] procs;
            try { procs = Process.GetProcessesByName(targetName); }
            catch { continue; }

            try
            {
                foreach (var proc in procs)
                {
                    IntPtr hwnd = IntPtr.Zero;
                    try { hwnd = proc.MainWindowHandle; }
                    catch { continue; }

                    if (hwnd == IntPtr.Zero || !IsWindowVisible(hwnd)) continue;

                    if (IsIconic(hwnd))
                    {
                        ShowWindow(hwnd, SW_RESTORE);
                    }

                    bool ok = SetForegroundWindow(hwnd);
                    if (!ok || GetForegroundWindow() != hwnd)
                    {
                        uint curTid = GetCurrentThreadId();
                        uint targetTid = GetWindowThreadProcessId(hwnd, out _);
                        uint fgTid = GetWindowThreadProcessId(GetForegroundWindow(), out _);
                        bool attachedFg = false;
                        bool attachedTarget = false;
                        try
                        {
                            if (fgTid != 0 && fgTid != curTid)
                                attachedFg = AttachThreadInput(curTid, fgTid, true);
                            if (targetTid != 0 && targetTid != curTid && targetTid != fgTid)
                                attachedTarget = AttachThreadInput(curTid, targetTid, true);

                            BringWindowToTop(hwnd);
                            SetForegroundWindow(hwnd);
                        }
                        finally
                        {
                            if (attachedTarget) AttachThreadInput(curTid, targetTid, false);
                            if (attachedFg) AttachThreadInput(curTid, fgTid, false);
                        }
                    }

                    InvalidateForegroundCache();
                    focusedProcessName = proc.ProcessName;
                    return true;
                }
            }
            finally
            {
                foreach (var p in procs)
                {
                    try { p.Dispose(); } catch { }
                }
            }
        }

        return false;
    }

    public static void SendKeyEvents(IReadOnlyList<(ushort Vk, bool KeyUp)> events)
    {
        if (events == null || events.Count == 0) return;

        lock (LockObj)
        {
            var inputs = new INPUT[events.Count];
            for (int i = 0; i < events.Count; i++)
            {
                var (vk, keyUp) = events[i];
                inputs[i] = BuildKeyInput(vk, keyUp);
                if (keyUp) PressedVks.Remove(vk);
                else PressedVks.Add(vk);
            }

            SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        }
    }

    public static void SendKeyDown(ushort vk)
    {
        lock (LockObj)
        {
            SendSingleKey(vk, keyUp: false);
            PressedVks.Add(vk);
        }
    }

    public static void SendKeyUp(ushort vk)
    {
        lock (LockObj)
        {
            SendSingleKey(vk, keyUp: true);
            PressedVks.Remove(vk);
        }
    }

    public static void ReleaseAllKeys()
    {
        lock (LockObj)
        {
            foreach (var vk in PressedVks.ToArray())
            {
                SendSingleKey(vk, keyUp: true);
            }
            PressedVks.Clear();

            // Safety release of modifiers even if not tracked
            SendSingleKey(VK_LSHIFT, keyUp: true);
            SendSingleKey(VK_LCONTROL, keyUp: true);
            SendSingleKey(VK_LMENU, keyUp: true);
        }
    }

    private static void SendSingleKey(ushort vk, bool keyUp)
    {
        var input = BuildKeyInput(vk, keyUp);
        SendInput(1, [input], Marshal.SizeOf<INPUT>());
    }

    private static INPUT BuildKeyInput(ushort vk, bool keyUp)
    {
        ushort scan = (ushort)MapVirtualKeyW(vk, MAPVK_VK_TO_VSC);
        uint flags = KEYEVENTF_SCANCODE;
        if (keyUp) flags |= KEYEVENTF_KEYUP;
        if (IsExtendedKey(vk)) flags |= KEYEVENTF_EXTENDEDKEY;

        return new INPUT
        {
            type = INPUT_KEYBOARD,
            U = new InputUnion
            {
                ki = new KEYBDINPUT
                {
                    wVk = scan == 0 ? vk : (ushort)0,
                    wScan = scan,
                    dwFlags = scan == 0 ? (keyUp ? KEYEVENTF_KEYUP : 0u) : flags,
                    time = 0,
                    dwExtraInfo = IntPtr.Zero
                }
            }
        };
    }

    private static bool IsExtendedKey(ushort vk) =>
        vk is 0x21 or 0x22 or 0x23 or 0x24 or 0x25 or 0x26 or 0x27 or 0x28
            or 0x2D or 0x2E or 0xA3 or 0xA5;
}
