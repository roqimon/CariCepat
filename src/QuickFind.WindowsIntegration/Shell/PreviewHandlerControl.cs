using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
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
    private string? _currentFilePath;

    public PreviewHandlerControl()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint, false);
    }

    public static string? GetPreviewHandlerClsid(string filePath)
    {
        string ext = Path.GetExtension(filePath);
        if (string.IsNullOrEmpty(ext)) return null;

        try
        {
            // 1. HKCR\.ext\ShellEx\{8895b1c6-b41f-4c1c-a562-0d564250836f}
            using var extKey = Registry.ClassesRoot.OpenSubKey($@"{ext}\ShellEx\{{8895b1c6-b41f-4c1c-a562-0d564250836f}}");
            if (extKey?.GetValue(null) is string clsid && !string.IsNullOrWhiteSpace(clsid))
            {
                return clsid;
            }

            // 2. HKCR\ProgID\ShellEx\{8895b1c6-b41f-4c1c-a562-0d564250836f}
            using var progIdKey = Registry.ClassesRoot.OpenSubKey(ext);
            if (progIdKey?.GetValue(null) is string progId && !string.IsNullOrWhiteSpace(progId))
            {
                using var progKey = Registry.ClassesRoot.OpenSubKey($@"{progId}\ShellEx\{{8895b1c6-b41f-4c1c-a562-0d564250836f}}");
                if (progKey?.GetValue(null) is string progClsid && !string.IsNullOrWhiteSpace(progClsid))
                {
                    return progClsid;
                }
            }
        }
        catch
        {
            // Ignore registry read errors
        }

        return null;
    }

    public bool LoadFile(string filePath)
    {
        UnloadPreview();

        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return false;
        }

        string? clsidString = GetPreviewHandlerClsid(filePath);
        if (string.IsNullOrEmpty(clsidString))
        {
            return false;
        }

        try
        {
            Guid clsid = new Guid(clsidString);
            Type? comType = Type.GetTypeFromCLSID(clsid, true);
            if (comType == null) return false;

            _currentHandlerInstance = Activator.CreateInstance(comType);
            _previewHandler = _currentHandlerInstance as IPreviewHandler;

            if (_previewHandler == null)
            {
                UnloadPreview();
                return false;
            }

            // Try InitializeWithFile
            if (_currentHandlerInstance is IInitializeWithFile fileInit)
            {
                fileInit.Initialize(filePath, 0); // 0 = STGM_READ
            }
            else if (_currentHandlerInstance is IInitializeWithStream streamInit)
            {
                // Create COM IStream from file
                var comStream = new ComStreamWrapper(File.OpenRead(filePath));
                streamInit.Initialize(comStream, 0);
            }
            else
            {
                UnloadPreview();
                return false;
            }

            var rect = new RECT(0, 0, Width, Height);
            _previewHandler.SetWindow(Handle, ref rect);
            _previewHandler.SetRect(ref rect);
            _previewHandler.DoPreview();

            _currentFilePath = filePath;
            return true;
        }
        catch
        {
            UnloadPreview();
            return false;
        }
    }

    public void UnloadPreview()
    {
        if (_previewHandler != null)
        {
            try
            {
                _previewHandler.Unload();
            }
            catch { }
            finally
            {
                if (_currentHandlerInstance != null)
                {
                    Marshal.FinalReleaseComObject(_currentHandlerInstance);
                    _currentHandlerInstance = null;
                }
                _previewHandler = null;
                _currentFilePath = null;
            }
        }
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (_previewHandler != null)
        {
            try
            {
                var rect = new RECT(0, 0, Width, Height);
                _previewHandler.SetRect(ref rect);
            }
            catch { }
        }
    }

    protected override void Dispose(bool disposing)
    {
        UnloadPreview();
        base.Dispose(disposing);
    }

    // Helper wrapper IStream for stream-based preview handlers
    private class ComStreamWrapper : IStream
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
                type = 2, // STGTY_STREAM
                cbSize = _stream.Length
            };
        }
        public void Clone(out IStream ppstm) => throw new NotSupportedException();
    }
}
