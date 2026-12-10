using System;
using System.Windows;
using System.Windows.Interop;
using System.Runtime.InteropServices;

class TestHide
{
    [STAThread]
    static void Main()
    {
        var app = new Application();
        var win = new Window { Title = "TestHideWin" };
        win.Loaded += (s, e) =>
        {
            var h1 = new WindowInteropHelper(win).Handle;
            Console.WriteLine($"H1 before hide: {h1}");
            win.Hide();
            var h2 = new WindowInteropHelper(win).Handle;
            Console.WriteLine($"H2 after hide: {h2}");
            var src = HwndSource.FromHwnd(h2);
            Console.WriteLine($"HwndSource is null?: {src == null}");
            app.Shutdown();
        };
        app.Run(win);
    }
}
