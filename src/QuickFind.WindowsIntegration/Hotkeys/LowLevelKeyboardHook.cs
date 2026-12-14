using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace QuickFind.WindowsIntegration.Hotkeys;

public class LowLevelKeyboardHook : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int VK_SPACE = 0x20;
    private const int VK_MENU = 0x12; // Alt key
    private const int VK_LMENU = 0xA4;
    private const int VK_RMENU = 0xA5;

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public UIntPtr dwExtraInfo;
    }

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);
    private LowLevelKeyboardProc? _proc;
    private IntPtr _hookID = IntPtr.Zero;
    private Action? _onAltSpaceTriggered;
    private Action<char>? _onBufferedChar;
    private long _lastAltSpaceTimestamp = 0;

    private volatile int _targetVkCode = VK_SPACE;
    private volatile bool _requireAlt = true;
    private volatile bool _requireCtrl = false;
    private volatile bool _requireShift = false;
    private volatile bool _requireWin = false;
    private volatile bool _fallbackMode = true;

    public void UpdateHotkey(int vkCode, bool requireAlt, bool requireCtrl, bool requireShift, bool requireWin)
    {
        _targetVkCode = vkCode;
        _requireAlt = requireAlt;
        _requireCtrl = requireCtrl;
        _requireShift = requireShift;
        _requireWin = requireWin;
    }

    public void SetFallbackMode(bool enabled)
    {
        _fallbackMode = enabled;
    }
    private volatile bool _isWindowFocused = false;

    public void Install(Action onAltSpaceTriggered, Action<char>? onBufferedChar = null)
    {
        _onAltSpaceTriggered = onAltSpaceTriggered;
        _onBufferedChar = onBufferedChar;
        _proc = HookCallback;
        using var curProcess = Process.GetCurrentProcess();
        using var curModule = curProcess.MainModule;
        _hookID = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, GetModuleHandle(curModule?.ModuleName), 0);
    }

    public void MarkWindowFocused()
    {
        _isWindowFocused = true;
    }

    /// <summary>
    /// Mulai jendela buffering karakter pertama. Dipanggil setiap kali jendela
    /// ditampilkan lewat hotkey — termasuk jalur RegisterHotKey, yang sebelumnya
    /// tidak pernah mengisi timestamp sehingga ketikan pertama hilang.
    /// </summary>
    public void BeginCharBuffering()
    {
        _lastAltSpaceTimestamp = Stopwatch.GetTimestamp();
        _isWindowFocused = false;
    }

    public void MarkWindowHidden()
    {
        _isWindowFocused = false;
        _lastAltSpaceTimestamp = 0;
    }

    private bool IsBufferingActive()
    {
        if (_isWindowFocused) return false;
        long elapsed = Stopwatch.GetTimestamp() - _lastAltSpaceTimestamp;
        double elapsedMs = (elapsed * 1000.0) / Stopwatch.Frequency;
        return elapsedMs > 0 && elapsedMs < 1000; // Window 1000ms buffering window saat fokus berpindah dari app lain
    }

    [DllImport("user32.dll")]
    private static extern int ToUnicode(
        uint wVirtKey,
        uint wScanCode,
        byte[] lpKeyState,
        [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 4)] char[] pwszBuff,
        int cchBuff,
        uint wFlags);

    [DllImport("user32.dll")]
    private static extern bool GetKeyboardState(byte[] lpKeyState);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint uCode, uint uMapType);

    private static bool TryBufferChar(int vkCode, out char c)
    {
        c = '\0';
        try
        {
            byte[] keyState = new byte[256];
            GetKeyboardState(keyState);

            // Perbarui status Shift & CapsLock dari GetAsyncKeyState untuk akurasi realtime
            short shiftState = GetAsyncKeyState(0x10);
            if ((shiftState & 0x8000) != 0) keyState[0x10] = 0x80; else keyState[0x10] = 0;

            short capsState = GetAsyncKeyState(0x14);
            if ((capsState & 0x0001) != 0) keyState[0x14] = 0x01;

            // Pastikan Alt dan Control tidak aktif agar tidak menghasilkan kontrol karakter
            keyState[0x11] = 0; // Ctrl
            keyState[0x12] = 0; // Alt

            uint scanCode = MapVirtualKey((uint)vkCode, 0);
            char[] chars = new char[2];
            int result = ToUnicode((uint)vkCode, scanCode, keyState, chars, 2, 0);

            if (result == 1 && !char.IsControl(chars[0]))
            {
                c = chars[0];
                return true;
            }
        }
        catch { }

        // Fallback jika ToUnicode gagal
        if (vkCode >= 0x41 && vkCode <= 0x5A) // A-Z
        {
            short shiftState = GetAsyncKeyState(0x10);
            bool isShift = (shiftState & 0x8000) != 0;
            c = isShift ? (char)vkCode : char.ToLowerInvariant((char)vkCode);
            return true;
        }
        if (vkCode >= 0x30 && vkCode <= 0x39) // 0-9
        {
            c = (char)vkCode;
            return true;
        }
        if (vkCode == 0x20) // Space
        {
            c = ' ';
            return true;
        }
        if (vkCode == 0xBE || vkCode == 0x6E) // Dot '.'
        {
            c = '.';
            return true;
        }
        if (vkCode == 0xBF) // Slash '/'
        {
            c = '/';
            return true;
        }
        return false;
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var kbd = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            uint vkCode = kbd.vkCode;
            bool isAltContext = (kbd.flags & 0x20) != 0; // LLKHF_ALTDOWN flag in hook struct
            bool isAltDown = isAltContext || ((((ushort)GetAsyncKeyState(VK_MENU)) |
                                                ((ushort)GetAsyncKeyState(VK_LMENU)) |
                                                ((ushort)GetAsyncKeyState(VK_RMENU))) & 0x8000) != 0;
            bool isCtrlDown = (GetAsyncKeyState(0x11) & 0x8000) != 0;
            bool isShiftDown = (GetAsyncKeyState(0x10) & 0x8000) != 0;
            bool isWinDown = ((((ushort)GetAsyncKeyState(0x5B)) | ((ushort)GetAsyncKeyState(0x5C))) & 0x8000) != 0;

            bool modifiersMatch =
                (!_requireAlt || isAltDown) &&
                (!_requireCtrl || isCtrlDown) &&
                (!_requireShift || isShiftDown) &&
                (!_requireWin || isWinDown);

            if (_fallbackMode && vkCode == (uint)_targetVkCode && modifiersMatch)
            {
                if (wParam == (IntPtr)WM_KEYDOWN || wParam == (IntPtr)WM_SYSKEYDOWN)
                {
                    if (_requireAlt)
                    {
                        // Lepaskan state Alt secara virtual di Windows agar tidak memicu System Menu aplikasi aktif
                        keybd_event((byte)VK_MENU, 0, 2, UIntPtr.Zero); // KEYEVENTF_KEYUP
                    }
                    _lastAltSpaceTimestamp = Stopwatch.GetTimestamp();
                    _isWindowFocused = false;
                    _onAltSpaceTriggered?.Invoke();
                }
                return (IntPtr)1; // Telan tombol (Consume) agar tidak tembus ke OS atau aplikasi aktif
            }

            // Buffering: Jika window sedang dalam transisi aktivasi (< 1000ms sejak Alt+Space),
            // tangkap huruf pertama yang diketik sebelum fokus selesai pindah dari aplikasi lama!
            // Buffering tidak lagi bergantung pada mode fallback: jalur RegisterHotKey
            // juga butuh menangkap karakter pertama saat fokus masih di aplikasi lain.
            if ((wParam == (IntPtr)WM_KEYDOWN || wParam == (IntPtr)WM_SYSKEYDOWN) && IsBufferingActive())
            {
                if (TryBufferChar((int)vkCode, out char c))
                {
                    _onBufferedChar?.Invoke(c);
                    return (IntPtr)1; // Consume agar tidak masuk ke aplikasi lama
                }
            }
        }
        return CallNextHookEx(_hookID, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        if (_hookID != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_hookID);
            _hookID = IntPtr.Zero;
        }
    }
}
