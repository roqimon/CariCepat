using System;
using System.Diagnostics;
using System.IO;

namespace QuickFind.BackgroundServices;

/// <summary>
/// Owns only the Everything process started by CariCepat.
/// An already-running user-installed Everything process is never killed.
/// </summary>
public sealed class BackendManager : IDisposable
{
    private Process? _everythingProcess;
    private readonly string _everythingExePath;
    private readonly string _instanceName;

    public string EverythingExePath => _everythingExePath;
    public bool IsRunning => _everythingProcess is { HasExited: false };

    public BackendManager(string instanceName = "QuickFind")
    {
        _instanceName = string.IsNullOrWhiteSpace(instanceName) ? "QuickFind" : instanceName;
        _everythingExePath = FindBundledEverything();
    }

    public bool StartBackend()
    {
        if (IsRunning) return true;
        if (!File.Exists(_everythingExePath)) return false;

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = _everythingExePath,
                Arguments = $"-instance \"{_instanceName}\" -startup",
                WorkingDirectory = Path.GetDirectoryName(_everythingExePath) ?? AppContext.BaseDirectory,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            _everythingProcess = Process.Start(startInfo);
            return _everythingProcess != null;
        }
        catch
        {
            _everythingProcess?.Dispose();
            _everythingProcess = null;
            return false;
        }
    }

    public void StopBackend()
    {
        try
        {
            if (_everythingProcess is { HasExited: false })
            {
                _everythingProcess.Kill(entireProcessTree: true);
                _everythingProcess.WaitForExit(2000);
            }
        }
        catch
        {
            // Shutdown must not prevent the application from closing.
        }
        finally
        {
            _everythingProcess?.Dispose();
            _everythingProcess = null;
        }
    }

    private static string FindBundledEverything()
    {
        string baseDir = AppContext.BaseDirectory;
        var candidates = new[]
        {
            Path.Combine(baseDir, "Everything.exe"),
            Path.Combine(baseDir, "lib", "everything", "Everything.exe")
        };

        foreach (string candidate in candidates)
        {
            if (File.Exists(candidate)) return Path.GetFullPath(candidate);
        }

        string? current = baseDir;
        for (int i = 0; i < 8 && !string.IsNullOrWhiteSpace(current); i++)
        {
            string candidate = Path.Combine(current, "lib", "everything", "Everything.exe");
            if (File.Exists(candidate)) return Path.GetFullPath(candidate);
            current = Directory.GetParent(current)?.FullName;
        }

        return Path.Combine(baseDir, "Everything.exe");
    }

    public void Dispose()
    {
        StopBackend();
        GC.SuppressFinalize(this);
    }
}