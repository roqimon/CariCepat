using System;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace QuickFind.Presentation;

public static class ThemeManager
{
    private const string RegistryKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const string RegistryValueName = "AppsUseLightTheme";

    [DllImport("dwmapi.dll", PreserveSig = false)]
    private static extern void DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;

    public static bool IsSystemInDarkMode()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryKeyPath);
            var registryValueObject = key?.GetValue(RegistryValueName);
            if (registryValueObject == null) return true; // Default dark
            return (int)registryValueObject == 0;
        }
        catch
        {
            return true;
        }
    }

    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;

    /// <summary>
    /// Matikan garis tepi, backdrop, dan bayangan sistem. Tanpa ini Windows masih
    /// menggambar bingkai abu-abu mengikuti kotak jendela sehingga sudut membulat
    /// tetap terlihat "kotak".
    /// </summary>
    public static void ApplyBorderlessChrome(IntPtr hWnd)
    {
        try
        {
            if (hWnd == IntPtr.Zero) return;
            int none = unchecked((int)0xFFFFFFFE);              // DWMWA_COLOR_NONE
            DwmSetWindowAttribute(hWnd, DWMWA_BORDER_COLOR, ref none, sizeof(int));
            int round = 2;                                      // DWMWCP_ROUND
            DwmSetWindowAttribute(hWnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
            int backdropNone = 1;                               // DWMSBT_NONE
            DwmSetWindowAttribute(hWnd, DWMWA_SYSTEMBACKDROP_TYPE, ref backdropNone, sizeof(int));
        }
        catch
        {
            // Windows 10 ke bawah tidak mengenal atribut ini.
        }
    }

    public static void ApplyDwmDarkMode(IntPtr hWnd, bool isDark)
    {
        try
        {
            int val = isDark ? 1 : 0;
            DwmSetWindowAttribute(hWnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref val, sizeof(int));
        }
        catch
        {
            // Ignore if OS does not support
        }
    }
}
