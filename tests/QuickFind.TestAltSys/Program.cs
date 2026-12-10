using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

class Program
{
    [DllImport(" user32.dll\, SetLastError = true)]
 private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

 [STAThread]
 static void Main()
 {
 var app = new Application();
 var win = new Window { Title = \TestAltSys\, WindowStyle = WindowStyle.None };
 win.Loaded += (s, e) =>
 {
 var helper = new WindowInteropHelper(win);
 var src = HwndSource.FromHwnd(helper.Handle);
 src.AddHook((IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
 {
 if (msg == 0x0112) // WM_SYSCOMMAND
 {
 Console.WriteLine(\WM_SYSCOMMAND intercepted: wParam=\ + wParam.ToInt64().ToString(\X\));
 }
 return IntPtr.Zero;
 });
 bool ok = RegisterHotKey(helper.Handle, 9001, 0x0001 | 0x4000, 0x20);
 Console.WriteLine(\Registered: \ + ok);
 app.Shutdown();
 };
 app.Run(win);
 }
}
