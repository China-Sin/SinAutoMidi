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

        GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0) return (0, string.Empty);

        try
        {
            using var proc = Process.GetProcessById((int)pid);
            return (pid, proc.ProcessName);
        }
        catch
        {
            return (pid, string.Empty);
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

    public static void SendModifiedTap(KeyBinding binding, int holdMs)
    {
        lock (LockObj)
        {
            if (binding.Ctrl) { SendSingleKey(VK_LCONTROL, false); PressedVks.Add(VK_LCONTROL); }
            if (binding.Alt) { SendSingleKey(VK_LMENU, false); PressedVks.Add(VK_LMENU); }
            if (binding.Shift) { SendSingleKey(VK_LSHIFT, false); PressedVks.Add(VK_LSHIFT); }
            if (binding.Ctrl || binding.Alt || binding.Shift) Thread.Sleep(4);

            SendSingleKey(binding.VkCode, false);
            PressedVks.Add(binding.VkCode);
        }

        if (holdMs > 0) Thread.Sleep(Math.Clamp(holdMs, 10, 120));

        lock (LockObj)
        {
            SendSingleKey(binding.VkCode, true);
            PressedVks.Remove(binding.VkCode);
            if (binding.Shift) { SendSingleKey(VK_LSHIFT, true); PressedVks.Remove(VK_LSHIFT); }
            if (binding.Alt) { SendSingleKey(VK_LMENU, true); PressedVks.Remove(VK_LMENU); }
            if (binding.Ctrl) { SendSingleKey(VK_LCONTROL, true); PressedVks.Remove(VK_LCONTROL); }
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
        ushort scan = (ushort)MapVirtualKeyW(vk, MAPVK_VK_TO_VSC);
        uint flags = KEYEVENTF_SCANCODE;
        if (keyUp) flags |= KEYEVENTF_KEYUP;
        if (IsExtendedKey(vk)) flags |= KEYEVENTF_EXTENDEDKEY;

        var input = new INPUT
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

        SendInput(1, [input], Marshal.SizeOf<INPUT>());
    }

    private static bool IsExtendedKey(ushort vk) =>
        vk is 0x21 or 0x22 or 0x23 or 0x24 or 0x25 or 0x26 or 0x27 or 0x28
            or 0x2D or 0x2E or 0xA3 or 0xA5;
}
