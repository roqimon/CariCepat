using System;
using System.Collections.Generic;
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
    public string InstanceName => _instanceName;
    public bool IsRunning => _everythingProcess is { HasExited: false };

    /// <summary>
    /// A database below this size cannot hold a real index. Everything saves an empty index
    /// (no volumes, no files) as a ~380 byte file, and every later launch loads that empty
    /// state and answers with nothing but the volume roots.
    /// </summary>
    private const long MinimumHealthyDatabaseBytes = 128 * 1024;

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
                // Ask Everything to shut down through IPC first: on a clean exit it writes the
                // index database, so the next launch does not have to rebuild millions of entries.
                RequestGracefulExit();
                if (!_everythingProcess.WaitForExit(6000))
                {
                    _everythingProcess.Kill(entireProcessTree: true);
                    _everythingProcess.WaitForExit(2000);
                }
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

    private void RequestGracefulExit()
    {
        try
        {
            var exitInfo = new ProcessStartInfo
            {
                FileName = _everythingExePath,
                Arguments = $"-instance \"{_instanceName}\" -exit",
                WorkingDirectory = Path.GetDirectoryName(_everythingExePath) ?? AppContext.BaseDirectory,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var exitProcess = Process.Start(exitInfo);
            exitProcess?.WaitForExit(4000);
        }
        catch
        {
            // Fall back to Kill in the caller.
        }
    }

    /// <summary>
    /// Moves an empty/stale index database out of the way so Everything rebuilds from scratch.
    /// Returns the quarantined file names (empty when no small database was found).
    /// </summary>
    public IReadOnlyList<string> QuarantineEmptyIndexDatabase()
    {
        var removed = new List<string>();
        foreach (string path in EnumerateDatabasePaths())
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists || info.Length >= MinimumHealthyDatabaseBytes) continue;

                string target = path + ".empty-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
                info.MoveTo(target, overwrite: true);
                removed.Add(target);
            }
            catch
            {
                // A locked or read-only database must not block startup.
            }
        }

        return removed;
    }

    /// <summary>
    /// Stops the owned Everything process and starts a fresh one (used after a fallback to the
    /// bundled Everything from a user installation, or after an unusable index state).
    /// </summary>
    public bool RestartBackend()
    {
        StopBackend();
        return StartBackend();
    }

    private IEnumerable<string> EnumerateDatabasePaths()
    {
        string? exeDirectory = Path.GetDirectoryName(_everythingExePath);
        if (!string.IsNullOrWhiteSpace(exeDirectory))
        {
            yield return Path.Combine(exeDirectory, $"Everything-{_instanceName}.db");
            yield return Path.Combine(exeDirectory, $"Everything-{_instanceName}.backup.db");
        }

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            yield return Path.Combine(localAppData, "Everything", $"Everything-{_instanceName}.db");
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