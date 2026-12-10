using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

class Program
{
    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    static void Main()
    {
        Console.WriteLine("Testing CPU usage of 20ms polling loop...");
        var sw = Stopwatch.StartNew();
        int iterations = 0;
        var startCpu = Process.GetCurrentProcess().TotalProcessorTime;

        while (sw.ElapsedMilliseconds < 2000)
        {
            short alt = GetAsyncKeyState(0x12);
            short space = GetAsyncKeyState(0x20);
            iterations++;
            Thread.Sleep(20);
        }

        var endCpu = Process.GetCurrentProcess().TotalProcessorTime;
        var cpuUsedMs = (endCpu - startCpu).TotalMilliseconds;
        Console.WriteLine($"Ran {iterations} iterations in {sw.ElapsedMilliseconds}ms. Total CPU time: {cpuUsedMs:F2}ms ({(cpuUsedMs / sw.ElapsedMilliseconds) * 100:F2}%)");
    }
}
