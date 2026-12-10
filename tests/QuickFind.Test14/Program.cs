using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

class Program
{
    private const string DLL_NAME = "lib/everything_qf/Everything64.dll";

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

    [DllImport(DLL_NAME)]
    public static extern uint Everything_GetLastError();

    private const uint EVERYTHING_REQUEST_FILE_NAME = 0x00000001;
    private const uint EVERYTHING_REQUEST_PATH = 0x00000002;

    static void Main()
    {
        Console.WriteLine("Step 1: Starting Everything client without -startup");
        var psi = new ProcessStartInfo
        {
            FileName = @"C:\Program Files\Everything\Everything.exe",
            UseShellExecute = true
        };
        var p = Process.Start(psi);
        Thread.Sleep(2000);

        Console.WriteLine("Step 2: Checking processes");
        foreach (var proc in Process.GetProcessesByName("Everything"))
        {
            Console.WriteLine($"PID: {proc.Id}, Session: {proc.SessionId}, WindowHandle: {proc.MainWindowHandle}, Title: '{proc.MainWindowTitle}'");
        }

        Console.WriteLine("Step 3: Querying");
        Everything_SetSearchW("ST Agustus 2026");
        Everything_SetMax(10);
        Everything_SetRequestFlags(EVERYTHING_REQUEST_FILE_NAME | EVERYTHING_REQUEST_PATH);

        var sw = Stopwatch.StartNew();
        bool ok = Everything_QueryW(true);
        sw.Stop();

        Console.WriteLine($"Result: ok={ok}, err={Everything_GetLastError()}, num={Everything_GetNumResults()}, time={sw.ElapsedMilliseconds}ms");
        for (uint i = 0; i < Everything_GetNumResults(); i++)
        {
            string fileName = Marshal.PtrToStringUni(Everything_GetResultFileNameW(i)) ?? "";
            string path = Marshal.PtrToStringUni(Everything_GetResultPathW(i)) ?? "";
            Console.WriteLine($"[{i + 1}] {fileName} ({path})");
        }
    }
}
