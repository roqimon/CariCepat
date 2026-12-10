using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

class Program
{
    private const string DLL_NAME = "lib/everything_qf/Everything64.dll";

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport(DLL_NAME, CharSet = CharSet.Unicode)]
    public static extern uint Everything_SetSearchW(string lpSearchString);

    [DllImport(DLL_NAME)]
    public static extern void Everything_SetMax(uint dwMax);

    [DllImport(DLL_NAME)]
    public static extern void Everything_SetRequestFlags(uint dwRequestFlags);

    [DllImport(DLL_NAME)]
    public static extern bool Everything_QueryW(bool bWait);

    [DllImport(DLL_NAME)]
    public static extern uint Everything_GetNumResults();

    [DllImport(DLL_NAME, CharSet = CharSet.Unicode)]
    public static extern IntPtr Everything_GetResultFileNameW(uint nIndex);

    [DllImport(DLL_NAME, CharSet = CharSet.Unicode)]
    public static extern IntPtr Everything_GetResultPathW(uint nIndex);

    private const uint EVERYTHING_REQUEST_FILE_NAME = 0x00000001;
    private const uint EVERYTHING_REQUEST_PATH = 0x00000002;
    private const int SW_HIDE = 0;

    static void Main()
    {
        Console.WriteLine("Step 1: Launch Everything client with -startup");
        var psi = new ProcessStartInfo
        {
            FileName = @"C:\Program Files\Everything\Everything.exe",
            Arguments = "-startup",
            UseShellExecute = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        var proc = Process.Start(psi);

        // Hide any window immediately if one pops up
        for (int i = 0; i < 10; i++)
        {
            Thread.Sleep(200);
            foreach (var p in Process.GetProcessesByName("Everything"))
            {
                if (p.SessionId != 0 && p.MainWindowHandle != IntPtr.Zero)
                {
                    ShowWindow(p.MainWindowHandle, SW_HIDE);
                    Console.WriteLine($"Hidden window {p.MainWindowHandle} for PID {p.Id}");
                }
            }
        }

        Console.WriteLine("Step 2: Checking query results for 'ST Agustus 2026'");
        Everything_SetSearchW("ST Agustus 2026");
        Everything_SetMax(10);
        Everything_SetRequestFlags(EVERYTHING_REQUEST_FILE_NAME | EVERYTHING_REQUEST_PATH);

        var sw = Stopwatch.StartNew();
        bool ok = Everything_QueryW(true);
        sw.Stop();

        uint num = Everything_GetNumResults();
        Console.WriteLine($"Query ok={ok}, num={num}, time={sw.ElapsedMilliseconds}ms");
        for (uint i = 0; i < num; i++)
        {
            string fileName = Marshal.PtrToStringUni(Everything_GetResultFileNameW(i)) ?? "";
            string path = Marshal.PtrToStringUni(Everything_GetResultPathW(i)) ?? "";
            Console.WriteLine($"[{i + 1}] {fileName} ({path})");
        }
    }
}
