using System;
using System.IO;

namespace QuickFind.Presentation;

public static class AppLogger
{
    private static readonly string LogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "QuickFind", "Logs", "quickfind.log");
    private static readonly object _lock = new object();

    public static void Log(string msg)
    {
        try
        {
            lock (_lock)
            {
                string? directory = Path.GetDirectoryName(LogPath);
                if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
                File.AppendAllText(LogPath, DateTime.Now.ToString("HH:mm:ss.fff") + " " + msg + Environment.NewLine);
            }
        }
        catch { }
    }
}
