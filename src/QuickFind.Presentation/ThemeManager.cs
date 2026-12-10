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
