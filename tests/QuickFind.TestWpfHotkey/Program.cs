using System;
using System.Windows;
using System.Windows.Interop;
using System.Runtime.InteropServices;

class TestWpf
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [STAThread]
    static void Main()
    {
        var app = new Application();
        var win = new Window { Title = "TestHotkeyWin", Width = 200, Height = 200 };
        win.Loaded += (s, e) =>
        {
            var handle = new WindowInteropHelper(win).Handle;
            Console.WriteLine($"Window Loaded handle: {handle}");
            bool ok = RegisterHotKey(handle, 9001, 0x0001 | 0x4000, 0x20); // Alt+Space
            int err = Marshal.GetLastWin32Error();
            Console.WriteLine($"RegisterHotKey on window handle: ok={ok}, err={err}");
            app.Shutdown();
        };
        app.Run(win);
    }
}
