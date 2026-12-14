using System;
using System.IO;
using Microsoft.Win32;

namespace QuickFind.WindowsIntegration.Shell;

/// <summary>
/// Registers/unregisters HKCU Windows Explorer folder context menu ("Cari dengan CariCepat")
/// without requiring administrator privileges.
/// </summary>
public static class ExplorerContextMenuRegistrar
{
    private const string DirectoryMenuKey = @"Software\Classes\Directory\shell\CariCepatSearch";
    private const string BackgroundMenuKey = @"Software\Classes\Directory\Background\shell\CariCepatSearch";

    public static bool IsRegistered()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(DirectoryMenuKey);
            return key != null;
        }
        catch
        {
            return false;
        }
    }

    public static bool SetEnabled(bool enabled, string? executablePath = null)
    {
        if (!OperatingSystem.IsWindows()) return false;

        try
        {
            if (!enabled)
            {
                Registry.CurrentUser.DeleteSubKeyTree(DirectoryMenuKey, throwOnMissingSubKey: false);
                Registry.CurrentUser.DeleteSubKeyTree(BackgroundMenuKey, throwOnMissingSubKey: false);
                return true;
            }

            string exe = executablePath ?? Environment.ProcessPath ?? string.Empty;
            if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe)) return false;
            exe = Path.GetFullPath(exe);

            WriteMenuEntry(DirectoryMenuKey, "Cari dengan CariCepat", exe, $"\"{exe}\" --folder \"%1\"");
            WriteMenuEntry(BackgroundMenuKey, "Cari dengan CariCepat di sini", exe, $"\"{exe}\" --folder \"%V\"");
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void WriteMenuEntry(string subKeyPath, string label, string exePath, string command)
    {
        using var key = Registry.CurrentUser.CreateSubKey(subKeyPath);
        key.SetValue(string.Empty, label);
        key.SetValue("Icon", $"\"{exePath}\",0");

        using var cmdKey = key.CreateSubKey("command");
        cmdKey.SetValue(string.Empty, command);
    }
}
