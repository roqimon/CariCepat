using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

class Program
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [STAThread]
    static void Main()
    {
        var app = new Application();
        var win = new Window { Title = "MsgTest", Width = 200, Height = 200 };
        win.Loaded += (s, e) =>
        {
            var helper = new WindowInteropHelper(win);
            var src = HwndSource.FromHwnd(helper.Handle);
            src.AddHook((IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
            {
                if (msg == 0x0312) // WM_HOTKEY
                {
                    Console.WriteLine($"WM_HOTKEY: id={wParam}, lparam={lParam.ToInt64():X}");
                }
                return IntPtr.Zero;
            });

            // Register Hotkey 1: Alt + Space
            bool ok1 = RegisterHotKey(helper.Handle, 101, 0x0001, 0x20);
            int err1 = Marshal.GetLastWin32Error();
            Console.WriteLine($"Alt+Space: ok={ok1}, err={err1}");

            // Register Hotkey 2: Ctrl + Space
            bool ok2 = RegisterHotKey(helper.Handle, 102, 0x0002, 0x20);
            int err2 = Marshal.GetLastWin32Error();
            Console.WriteLine($"Ctrl+Space: ok={ok2}, err={err2}");

            // Register Hotkey 3: Alt + Q
            bool ok3 = RegisterHotKey(helper.Handle, 103, 0x0001, 0x51);
            int err3 = Marshal.GetLastWin32Error();
            Console.WriteLine($"Alt+Q: ok={ok3}, err={err3}");

            app.Shutdown();
        };
        app.Run(win);
    }
}
