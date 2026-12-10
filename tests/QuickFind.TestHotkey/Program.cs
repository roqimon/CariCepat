using System;
using System.Runtime.InteropServices;

class Program
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    static void Main()
    {
        uint MOD_ALT = 0x0001;
        uint MOD_NOREPEAT = 0x4000;
        uint VK_SPACE = 0x20;

        bool ok = RegisterHotKey(IntPtr.Zero, 1234, MOD_ALT | MOD_NOREPEAT, VK_SPACE);
        int err = Marshal.GetLastWin32Error();
        Console.WriteLine($"Register with IntPtr.Zero: ok={ok}, err={err}");

        if (ok) UnregisterHotKey(IntPtr.Zero, 1234);
    }
}
