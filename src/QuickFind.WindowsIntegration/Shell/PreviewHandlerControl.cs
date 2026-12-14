using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace QuickFind.WindowsIntegration.Shell;

[ComImport]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("8895b1c6-b41f-4c1c-a562-0d564250836f")]
public interface IPreviewHandler
{
    void SetWindow(IntPtr hwnd, ref RECT rect);
    void SetRect(ref RECT rect);
    void DoPreview();
    void Unload();
    void SetFocus();
    void QueryFocus(out IntPtr phwnd);
    [PreserveSig]
    uint TranslateAccelerator(ref MSG pmsg);
}

[ComImport]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("b7d14566-0509-4cce-a71f-0a554233bd9b")]
public interface IInitializeWithFile
{
    void Initialize([MarshalAs(UnmanagedType.LPWStr)] string pszFilePath, uint grfMode);
}

[ComImport]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("b824b49d-22ac-4161-ac8a-9916e8fa3f7f")]
public interface IInitializeWithStream
{
    void Initialize(IStream pstream, uint grfMode);
}

[StructLayout(LayoutKind.Sequential)]
public struct RECT
{
    public int Left;
    public int Top;
    public int Right;
    public int Bottom;

    public RECT(int left, int top, int right, int bottom)
    {
        Left = left;
        Top = top;
        Right = right;
        Bottom = bottom;
    }
}

[StructLayout(LayoutKind.Sequential)]
public struct MSG
{
    public IntPtr hwnd;
    public uint message;
    public IntPtr wParam;
    public IntPtr lParam;
    public uint time;
    public int pt_x;
    public int pt_y;
}

public class PreviewHandlerControl : Control
{
    private IPreviewHandler? _previewHandler;
    private object? _currentHandlerInstance;
    private Stream? _currentStream;
    private string? _currentFilePath;
    private long _requestGeneration;

    private readonly object _staInitLock = new();
    private Thread? _staThread;
    private SynchronizationContext? _staContext;
    private ApplicationContext? _staAppContext;
    private bool _disposed;

    public PreviewHandlerControl()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint, false);
        BackColor = System.Drawing.Color.White;
    }

    public static string? GetPreviewHandlerClsid(string filePath)
    {
        string ext = Path.GetExtension(filePath);
        if (string.IsNullOrEmpty(ext)) return null;

        try
        {
            using var extKey = Registry.ClassesRoot.OpenSubKey($@"{ext}\ShellEx\{{8895b1c6-b41f-4c1c-a562-0d564250836f}}");
            if (extKey?.GetValue(null) is string clsid && !string.IsNullOrWhiteSpace(clsid))
                return clsid;

            using var progIdKey = Registry.ClassesRoot.OpenSubKey(ext);
            if (progIdKey?.GetValue(null) is string progId && !string.IsNullOrWhiteSpace(progId))
            {
                using var progKey = Registry.ClassesRoot.OpenSubKey($@"{progId}\ShellEx\{{8895b1c6-b41f-4c1c-a562-0d564250836f}}");
                if (progKey?.GetValue(null) is string progClsid && !string.IsNullOrWhiteSpace(progClsid))
                    return progClsid;
            }
        }
        catch { }

        return null;
    }

    private void EnsureStaWorkerStarted()
    {
        if (_staContext != null || _disposed) return;
        lock (_staInitLock)
        {
            if (_staContext != null || _disposed) return;
            using var ready = new ManualResetEventSlim(false);
            _staThread = new Thread(() =>
            {
                var syncCtx = new WindowsFormsSynchronizationContext();
                SynchronizationContext.SetSynchronizationContext(syncCtx);
                _staContext = syncCtx;
                _staAppContext = new ApplicationContext();
                ready.Set();
                Application.Run(_staAppContext);
            })
            {
                IsBackground = true,
                Name = "QuickFind Office COM Preview STA"
            };
            _staThread.SetApartmentState(ApartmentState.STA);
            _staThread.Start();
            ready.Wait();
        }
    }

    private Task<T> RunOnStaAsync<T>(Func<T> work)
    {
        EnsureStaWorkerStarted();
        var ctx = _staContext;
        if (ctx == null || _disposed) return Task.FromResult(default(T)!);

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        ctx.Post(_ =>
        {
            try { tcs.TrySetResult(work()); }
            catch (Exception ex) { tcs.TrySetException(ex); }
        }, null);
        return tcs.Task;
    }

    /// <summary>
    /// Non-blocking COM preview load executed on a dedicated background STA worker with generation-based
    /// cancellation and a safety timeout so the WPF UI thread never freezes.
    /// </summary>
    public async Task<bool> LoadFileAsync(string filePath, CancellationToken cancellationToken = default, int timeoutMs = 5000, int? initialWidthPx = null, int? initialHeightPx = null)
    {
        if (_disposed || string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            UnloadPreview();
            return false;
        }

        string? clsidString = GetPreviewHandlerClsid(filePath);
        if (string.IsNullOrEmpty(clsidString))
        {
            UnloadPreview();
            return false;
        }

        long gen = Interlocked.Increment(ref _requestGeneration);
        if (!IsHandleCreated) CreateControl();
        IntPtr hostHandle = Handle;
        if (hostHandle == IntPtr.Zero) return false;
        int w = Math.Max(1, initialWidthPx ?? ClientSize.Width);
        int h = Math.Max(1, initialHeightPx ?? ClientSize.Height);
        var rect = new RECT(0, 0, w, h);

        var staTask = RunOnStaAsync(() => LoadCoreOnSta(filePath, clsidString, hostHandle, rect, gen, cancellationToken));
        try
        {
            var completed = await Task.WhenAny(staTask, Task.Delay(timeoutMs, cancellationToken)).ConfigureAwait(false);
            if (completed != staTask)
            {
                Interlocked.Increment(ref _requestGeneration);
                _ = RunOnStaAsync(() => { UnloadCoreOnSta(); return true; });
                return false;
            }
            return await staTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Interlocked.Increment(ref _requestGeneration);
            _ = RunOnStaAsync(() => { UnloadCoreOnSta(); return true; });
            return false;
        }
        catch
        {
            return false;
        }
    }

    public bool LoadFile(string filePath)
    {
        if (_disposed || string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            UnloadPreview();
            return false;
        }
        string? clsidString = GetPreviewHandlerClsid(filePath);
        if (string.IsNullOrEmpty(clsidString))
        {
            UnloadPreview();
            return false;
        }
        long gen = Interlocked.Increment(ref _requestGeneration);
        var rect = new RECT(0, 0, Math.Max(1, Width), Math.Max(1, Height));
        return LoadCoreOnSta(filePath, clsidString, Handle, rect, gen, CancellationToken.None);
    }

    private bool LoadCoreOnSta(string filePath, string clsidString, IntPtr hostHandle, RECT rect, long gen, CancellationToken token)
    {
        UnloadCoreOnSta();
        if (_disposed || token.IsCancellationRequested || gen != Volatile.Read(ref _requestGeneration))
            return false;

        try
        {
            Guid clsid = new Guid(clsidString);
            Type? comType = Type.GetTypeFromCLSID(clsid, true);
            if (comType == null) return false;

            object? instance = Activator.CreateInstance(comType);
            if (instance == null || token.IsCancellationRequested || gen != Volatile.Read(ref _requestGeneration))
            {
                if (instance != null && Marshal.IsComObject(instance))
                    Marshal.FinalReleaseComObject(instance);
                return false;
            }

            if (instance is not IPreviewHandler handler)
            {
                if (Marshal.IsComObject(instance)) Marshal.FinalReleaseComObject(instance);
                return false;
            }

            _currentHandlerInstance = instance;
            _previewHandler = handler;

            if (instance is IInitializeWithFile fileInit)
            {
                fileInit.Initialize(filePath, 0);
            }
            else if (instance is IInitializeWithStream streamInit)
            {
                _currentStream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                streamInit.Initialize(new ComStreamWrapper(_currentStream), 0);
            }
            else
            {
                UnloadCoreOnSta();
                return false;
            }

            if (_disposed || token.IsCancellationRequested || gen != Volatile.Read(ref _requestGeneration))
            {
                UnloadCoreOnSta();
                return false;
            }

            handler.SetWindow(hostHandle, ref rect);
            handler.SetRect(ref rect);
            handler.DoPreview();

            _currentFilePath = filePath;
            return true;
        }
        catch
        {
            UnloadCoreOnSta();
            return false;
        }
    }

    public void UnloadPreview()
    {
        Interlocked.Increment(ref _requestGeneration);
        if (_staContext != null && Thread.CurrentThread != _staThread)
        {
            _ = RunOnStaAsync(() => { UnloadCoreOnSta(); return true; });
        }
        else
        {
            UnloadCoreOnSta();
        }
    }

    private void UnloadCoreOnSta()
    {
        if (_previewHandler != null)
        {
            try { _previewHandler.Unload(); } catch { }
            finally
            {
                if (_currentHandlerInstance != null)
                {
                    try
                    {
                        if (Marshal.IsComObject(_currentHandlerInstance))
                            Marshal.FinalReleaseComObject(_currentHandlerInstance);
                    }
                    catch { }
                    _currentHandlerInstance = null;
                }
                _previewHandler = null;
                _currentFilePath = null;
            }
        }

        if (_currentStream != null)
        {
            try { _currentStream.Dispose(); } catch { }
            _currentStream = null;
        }
    }

    public void SyncRect()
    {
        if (_previewHandler == null || _disposed) return;
        int w = Math.Max(1, ClientSize.Width);
        int h = Math.Max(1, ClientSize.Height);
        var rect = new RECT(0, 0, w, h);
        if (_staContext != null && Thread.CurrentThread != _staThread)
        {
            _ = RunOnStaAsync(() =>
            {
                try { _previewHandler?.SetRect(ref rect); } catch { }
                return true;
            });
        }
        else
        {
            try { _previewHandler.SetRect(ref rect); } catch { }
        }
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        SyncRect();
    }

    protected override void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            _disposed = true;
            Interlocked.Increment(ref _requestGeneration);
            if (_staContext != null && Thread.CurrentThread != _staThread)
            {
                try
                {
                    var done = RunOnStaAsync(() =>
                    {
                        UnloadCoreOnSta();
                        _staAppContext?.ExitThread();
                        return true;
                    });
                    done.Wait(800);
                }
                catch { }
            }
            else
            {
                UnloadCoreOnSta();
            }
        }
        base.Dispose(disposing);
    }

    private sealed class ComStreamWrapper : IStream
    {
        private readonly Stream _stream;

        public ComStreamWrapper(Stream stream)
        {
            _stream = stream;
        }

        public void Read(byte[] pv, int cb, IntPtr pcbRead)
        {
            int read = _stream.Read(pv, 0, cb);
            if (pcbRead != IntPtr.Zero) Marshal.WriteInt32(pcbRead, read);
        }

        public void Write(byte[] pv, int cb, IntPtr pcbWritten) => throw new NotSupportedException();
        public void Seek(long dlibMove, int dwOrigin, IntPtr plibNewPosition)
        {
            long pos = _stream.Seek(dlibMove, (SeekOrigin)dwOrigin);
            if (plibNewPosition != IntPtr.Zero) Marshal.WriteInt64(plibNewPosition, pos);
        }
        public void SetSize(long libNewSize) => throw new NotSupportedException();
        public void CopyTo(IStream pstm, long cb, IntPtr pcbRead, IntPtr pcbWritten) => throw new NotSupportedException();
        public void Commit(int grfCommitFlags) => throw new NotSupportedException();
        public void Revert() => throw new NotSupportedException();
        public void LockRegion(long libOffset, long cb, int dwLockType) => throw new NotSupportedException();
        public void UnlockRegion(long libOffset, long cb, int dwLockType) => throw new NotSupportedException();
        public void Stat(out System.Runtime.InteropServices.ComTypes.STATSTG pstatstg, int grfStatFlag)
        {
            pstatstg = new System.Runtime.InteropServices.ComTypes.STATSTG
            {
                type = 2,
                cbSize = _stream.Length,
                grfMode = 0
            };
        }
        public void Clone(out IStream ppstm) => throw new NotSupportedException();
    }
}
