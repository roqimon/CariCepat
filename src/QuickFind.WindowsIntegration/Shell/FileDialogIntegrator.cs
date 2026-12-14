using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace QuickFind.WindowsIntegration.Shell;

/// <summary>
/// Detects standard Windows Open/Save Common File Dialogs (#32770) and injects a selected
/// folder or file path directly (ala Listary) using standard Win32 messages, without DLL injection.
/// </summary>
public static class FileDialogIntegrator
{
    private const int WM_SETTEXT = 0x000C;
    private const int WM_COMMAND = 0x0111;
    private const int BM_CLICK = 0x00F5;
    private const int IDOK = 1;
    private const int FileNameEditControlId = 0x047C; // edt1 / cmb13 -> Edit

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDlgItem(IntPtr hDlg, int nIDDlgItem);

    [DllImport("user32.dll")]
    private static extern int GetDlgCtrlID(IntPtr hwndCtl);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, string lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    public static bool IsStandardFileDialog(IntPtr hWnd)
    {
        if (hWnd == IntPtr.Zero || !IsWindow(hWnd) || !IsWindowVisible(hWnd)) return false;
        if (!GetWindowClassName(hWnd).Equals("#32770", StringComparison.Ordinal)) return false;

        return FindFileDialogEditControl(hWnd) != IntPtr.Zero && GetDlgItem(hWnd, IDOK) != IntPtr.Zero;
    }

    public static bool TryNavigateOrSelect(IntPtr dialogHwnd, string targetPath, bool navigateToParentFolderOnly)
    {
        if (string.IsNullOrWhiteSpace(targetPath) || !IsStandardFileDialog(dialogHwnd)) return false;

        string pathToSend = targetPath;
        if (navigateToParentFolderOnly && File.Exists(targetPath))
        {
            pathToSend = Path.GetDirectoryName(targetPath) ?? targetPath;
        }

        IntPtr editHwnd = FindFileDialogEditControl(dialogHwnd);
        IntPtr okBtn = GetDlgItem(dialogHwnd, IDOK);
        if (editHwnd == IntPtr.Zero || okBtn == IntPtr.Zero) return false;

        SetForegroundWindow(dialogHwnd);
        SendMessage(editHwnd, WM_SETTEXT, IntPtr.Zero, pathToSend);
        SendMessage(okBtn, BM_CLICK, IntPtr.Zero, IntPtr.Zero);
        return true;
    }

    private static IntPtr FindFileDialogEditControl(IntPtr dialogHwnd)
    {
        IntPtr direct = GetDlgItem(dialogHwnd, FileNameEditControlId);
        if (direct != IntPtr.Zero)
        {
            string cls = GetWindowClassName(direct);
            if (cls.Equals("Edit", StringComparison.OrdinalIgnoreCase)) return direct;
            IntPtr nestedEdit = FindFirstEditChild(direct);
            if (nestedEdit != IntPtr.Zero) return nestedEdit;
        }

        IntPtr found = IntPtr.Zero;
        EnumChildWindows(dialogHwnd, (child, _) =>
        {
            string cls = GetWindowClassName(child);
            if (cls.Equals("Edit", StringComparison.OrdinalIgnoreCase) && IsWindowVisible(child))
            {
                int ctrlId = GetDlgCtrlID(child);
                if (ctrlId == 0x03E9 || ctrlId == FileNameEditControlId || found == IntPtr.Zero)
                {
                    found = child;
                    if (ctrlId == 0x03E9 || ctrlId == FileNameEditControlId) return false;
                }
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    private static IntPtr FindFirstEditChild(IntPtr parent)
    {
        IntPtr edit = IntPtr.Zero;
        EnumChildWindows(parent, (child, _) =>
        {
            if (GetWindowClassName(child).Equals("Edit", StringComparison.OrdinalIgnoreCase))
            {
                edit = child;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return edit;
    }

    private static string GetWindowClassName(IntPtr hWnd)
    {
        var sb = new StringBuilder(128);
        int len = GetClassName(hWnd, sb, sb.Capacity);
        return len > 0 ? sb.ToString(0, len) : string.Empty;
    }
}
