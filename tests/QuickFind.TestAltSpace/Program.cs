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
        var win = new Window { Title = "TestAltSpace" };
        win.Loaded += (s, e) =>
        {
            var helper = new WindowInteropHelper(win);
            bool ok = RegisterHotKey(helper.Handle, 9002, 0x0001 | 0x4000, 0x20);
            int err = Marshal.GetLastWin32Error();
            Console.WriteLine($"Only with MOD_NOREPEAT: ok={ok}, err={err}");
            app.Shutdown();
        };
        app.Run(win);
    }
}
