using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace QuickFind.WindowsIntegration.Hotkeys;

public class HotkeyPoller : IDisposable
{
    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    private const int VK_MENU = 0x12;  // Alt
    private const int VK_LMENU = 0xA4;
    private const int VK_RMENU = 0xA5;
    private const int VK_SPACE = 0x20; // Space
    private const int VK_CONTROL = 0x11; // Ctrl
    private const int VK_OEM_3 = 0xC0; // Tilde ~

    private readonly Thread _thread;
    private volatile bool _running = true;
    private readonly Action _onTriggered;
    private bool _wasPressed = false;
    private volatile bool _enabled = true;

    private volatile int _targetVkCode = VK_SPACE;
    private volatile bool _requireAlt = true;
    private volatile bool _requireCtrl = false;
    private volatile bool _requireShift = false;
    private volatile bool _requireWin = false;

    public void UpdateHotkey(int vkCode, bool requireAlt, bool requireCtrl, bool requireShift, bool requireWin)
    {
        _targetVkCode = vkCode;
        _requireAlt = requireAlt;
        _requireCtrl = requireCtrl;
        _requireShift = requireShift;
        _requireWin = requireWin;
    }

    public void SetEnabled(bool enabled)
    {
        _enabled = enabled;
        if (!enabled) _wasPressed = false;
    }

    public HotkeyPoller(Action onTriggered)
    {
        _onTriggered = onTriggered;
        _thread = new Thread(PollLoop)
        {
            IsBackground = true,
            Name = "QuickFind.HotkeyPoller",
            Priority = ThreadPriority.AboveNormal
        };
        _thread.Start();
    }

    private void PollLoop()
    {
        while (_running)
        {
            try
            {
                if (!_enabled)
                {
                    Thread.Sleep(50);
                    continue;
                }
                bool altDown = ((((ushort)GetAsyncKeyState(VK_MENU)) |
                                 ((ushort)GetAsyncKeyState(VK_LMENU)) |
                                 ((ushort)GetAsyncKeyState(VK_RMENU))) & 0x8000) != 0;
                bool ctrlDown = (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0;
                bool shiftDown = (GetAsyncKeyState(0x10) & 0x8000) != 0;
                bool winDown = ((((ushort)GetAsyncKeyState(0x5B)) | ((ushort)GetAsyncKeyState(0x5C))) & 0x8000) != 0;
                bool keyDown = (GetAsyncKeyState(_targetVkCode) & 0x8000) != 0;

                bool isMatch = keyDown &&
                    (!_requireAlt || altDown) &&
                    (!_requireCtrl || ctrlDown) &&
                    (!_requireShift || shiftDown) &&
                    (!_requireWin || winDown);

                if (isMatch)
                {
                    if (!_wasPressed)
                    {
                        _wasPressed = true;
                        _onTriggered?.Invoke();
                    }
                }
                else
                {
                    _wasPressed = false;
                }
            }
            catch
            {
            }

            Thread.Sleep(20); // 20ms poll interval has virtually 0% CPU footprint and guarantees snappy sub-30ms response
        }
    }

    public void Dispose()
    {
        _running = false;
    }
}
