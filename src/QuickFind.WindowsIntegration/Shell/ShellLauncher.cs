using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;

namespace QuickFind.WindowsIntegration.Shell;

public static class ShellLauncher
{
    public static bool Open(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        // Support untuk Windows Settings URI (misal: ms-settings:display)
        if (path.StartsWith("ms-settings:", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = path,
                    UseShellExecute = true
                });
                return true;
            }
            catch
            {
                return false;
            }
        }

        // Support untuk Windows Store / UWP Applications (AUMID, misal: 5319275A.WhatsAppDesktop_cv1g1gvanyjgm!App)
        if (path.Contains('!') && !File.Exists(path) && !Directory.Exists(path))
        {
            try
            {
                var psiUwp = new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"shell:AppsFolder\\{path}",
                    UseShellExecute = true
                };
                Process.Start(psiUwp);
                return true;
            }
            catch
            {
                return false;
            }
        }

        if (!File.Exists(path) && !Directory.Exists(path))
        {
            return false;
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true
            };
            Process.Start(psi);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool OpenParentFolder(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;

        try
        {
            if (File.Exists(path))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{path}\"",
                    UseShellExecute = true
                });
                return true;
            }
            else if (Directory.Exists(path))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"\"{path}\"",
                    UseShellExecute = true
                });
                return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }
}
