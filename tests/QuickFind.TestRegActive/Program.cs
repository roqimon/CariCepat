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
    private static extern uint SendInput(uint nInputs, [In] INPUT[] pInputs, int cbSize);

    [StructLayout(LayoutKind.Sequential)]
    struct INPUT
    {
        public uint type;
        public KEYBDINPUT ki;
        public uint padding1;
        public uint padding2;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public UIntPtr dwExtraInfo;
    }

    private const uint INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private static bool _triggered = false;

    [STAThread]
    static void Main()
    {
        var app = new Application();
        var win = new Window { Title = "ActiveRegTest", Width = 300, Height = 200 };

        win.Loaded += (s, e) =>
        {
            var helper = new WindowInteropHelper(win);
            var src = HwndSource.FromHwnd(helper.Handle);
            src.AddHook((IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
            {
                if (msg == 0x0312 && wParam.ToInt32() == 9001)
                {
                    Console.WriteLine("WM_HOTKEY 9001 triggered successfully!");
                    _triggered = true;
                    handled = true;
                }
                return IntPtr.Zero;
            });

            bool ok = RegisterHotKey(helper.Handle, 9001, 0x0001, 0x20); // MOD_ALT, VK_SPACE
            Console.WriteLine($"RegisterHotKey: {ok}");

            var t = new Thread(() =>
            {
                Thread.Sleep(500);
                Console.WriteLine("Sending SendInput Alt+Space...");

                var inputs = new INPUT[4];
                // Alt down
                inputs[0].type = INPUT_KEYBOARD;
                inputs[0].ki.wVk = 0x12;
                // Space down
                inputs[1].type = INPUT_KEYBOARD;
                inputs[1].ki.wVk = 0x20;
                // Space up
                inputs[2].type = INPUT_KEYBOARD;
                inputs[2].ki.wVk = 0x20;
                inputs[2].ki.dwFlags = KEYEVENTF_KEYUP;
                // Alt up
                inputs[3].type = INPUT_KEYBOARD;
                inputs[3].ki.wVk = 0x12;
                inputs[3].ki.dwFlags = KEYEVENTF_KEYUP;

                uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf(typeof(INPUT)));
                Console.WriteLine($"SendInput returned: {sent}");

                Thread.Sleep(500);
                app.Dispatcher.Invoke(() => app.Shutdown());
            });
            t.Start();
        };

        app.Run(win);
        Console.WriteLine("Finished. Triggered: " + _triggered);
    }
}
