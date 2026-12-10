using System.Runtime.InteropServices;

namespace QuickFind.SearchProviders;

internal sealed class BackgroundWorkScope : IDisposable
{
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentThread();
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetThreadPriority(IntPtr thread, int priority);
    private readonly ThreadPriority _priority = Thread.CurrentThread.Priority;
    private readonly bool _background;
    public BackgroundWorkScope()
    {
        _background = OperatingSystem.IsWindows() && SetThreadPriority(GetCurrentThread(), 0x10000);
        Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
    }
    public void Dispose()
    {
        if (_background) SetThreadPriority(GetCurrentThread(), 0x20000);
        Thread.CurrentThread.Priority = _priority;
    }
}
