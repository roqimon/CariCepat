using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Interop;

class Program
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    private static bool _triggered = false;

    [STAThread]
    static void Main()
    {
        var app = new Application();
        var win = new Window { Title = "LiveRegTest", Width = 300, Height = 200 };

        win.Loaded += (s, e) =>
        {
            var helper = new WindowInteropHelper(win);
            var src = HwndSource.FromHwnd(helper.Handle);
            src.AddHook((IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
            {
                if (msg == 0x0312 && wParam.ToInt32() == 9001)
                {
                    Console.WriteLine("WM_HOTKEY 9001 received!");
                    _triggered = true;
                    handled = true;
                }
                return IntPtr.Zero;
            });

            // Try registering Alt+Space
            bool ok = RegisterHotKey(helper.Handle, 9001, 0x0001, 0x20); // MOD_ALT, VK_SPACE
            int err = Marshal.GetLastWin32Error();
            Console.WriteLine($"RegisterHotKey Alt+Space: ok={ok}, err={err}");

            // Start thread to simulate
            var t = new Thread(() =>
            {
                Thread.Sleep(500);
                Console.WriteLine("Simulating Alt+Space keybd_event...");
                keybd_event(0x12, 0, 0, UIntPtr.Zero);
                keybd_event(0x20, 0, 0, UIntPtr.Zero);
                keybd_event(0x20, 0, 2, UIntPtr.Zero);
                keybd_event(0x12, 0, 2, UIntPtr.Zero);
                Thread.Sleep(500);
                app.Dispatcher.Invoke(() => app.Shutdown());
            });
            t.Start();
        };

        app.Run(win);
        Console.WriteLine("Finished. Triggered: " + _triggered);
    }
}
