using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace QuickFind.WindowsIntegration.Hotkeys;

public sealed class GlobalHotkeyManager : IDisposable
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private const int HotkeyId = 9001;
    private const uint ModNoRepeat = 0x4000;
    private const int WmHotkey = 0x0312;

    private IntPtr _windowHandle;
    private HwndSource? _source;
    private Action? _onHotkeyPressed;
    private bool _registered;

    public bool Register(Window window, int vkCode, bool alt, bool ctrl, bool shift, bool win, Action onHotkeyPressed)
    {
        _onHotkeyPressed = onHotkeyPressed;
        var helper = new WindowInteropHelper(window);
        _windowHandle = helper.Handle;

        if (_windowHandle == IntPtr.Zero)
        {
            window.SourceInitialized += (_, _) => RegisterNow(vkCode, alt, ctrl, shift, win);
            return false;
        }

        return RegisterNow(vkCode, alt, ctrl, shift, win);
    }

    public bool Reconfigure(int vkCode, bool alt, bool ctrl, bool shift, bool win)
    {
        if (_windowHandle == IntPtr.Zero) return false;
        Unregister();
        return RegisterNow(vkCode, alt, ctrl, shift, win);
    }

    private bool RegisterNow(int vkCode, bool alt, bool ctrl, bool shift, bool win)
    {
        if (_windowHandle == IntPtr.Zero) return false;

        _source ??= HwndSource.FromHwnd(_windowHandle);
        _source?.AddHook(HwndHook);

        uint modifiers = ModNoRepeat;
        if (alt) modifiers |= 0x0001;
        if (ctrl) modifiers |= 0x0002;
        if (shift) modifiers |= 0x0004;
        if (win) modifiers |= 0x0008;

        _registered = RegisterHotKey(_windowHandle, HotkeyId, modifiers, (uint)vkCode);
        if (!_registered)
        {
            _source?.RemoveHook(HwndHook);
        }
        return _registered;
    }

    private IntPtr HwndHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey && wParam.ToInt32() == HotkeyId)
        {
            _onHotkeyPressed?.Invoke();
            handled = true;
        }
        return IntPtr.Zero;
    }

    public void Unregister()
    {
        if (_registered && _windowHandle != IntPtr.Zero)
        {
            UnregisterHotKey(_windowHandle, HotkeyId);
            _registered = false;
        }
        _source?.RemoveHook(HwndHook);
    }

    public void Dispose()
    {
        Unregister();
        _source = null;
        GC.SuppressFinalize(this);
    }
}