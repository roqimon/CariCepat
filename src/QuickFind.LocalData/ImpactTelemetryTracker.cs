using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;

namespace QuickFind.LocalData;

public class ImpactTelemetryData
{
    public long TotalSearches { get; set; }
    public long TotalSuccessfulSearches { get; set; }
    public long TotalContentSearches { get; set; }
    public long TotalLaunches { get; set; }
    public long TotalSearchTimeMs { get; set; }
    public long TotalLaunchSearchTimeMs { get; set; }
    public DateTime FirstRecordedUtc { get; set; } = DateTime.UtcNow;
    public DateTime LastUpdatedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Stores local usage measurements. Savings are based only on items actually opened,
/// not on every keystroke or unsuccessful search.
/// </summary>
public class ImpactTelemetryTracker
{
    public const double ManualSearchBaselineSeconds = 45.0;

    private static readonly Lazy<ImpactTelemetryTracker> _instance =
        new(() => new ImpactTelemetryTracker(GetDefaultPath()));

    public static ImpactTelemetryTracker Instance => _instance.Value;

    private readonly string _filePath;
    private readonly object _lock = new();
    private ImpactTelemetryData _data = new();
    private long _lastSearchElapsedMs;

    private ImpactTelemetryTracker(string filePath)
    {
        _filePath = filePath;
        string? directory = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }
        Load();
    }

    public static ImpactTelemetryTracker CreateForTesting(string filePath)
    {
        return new ImpactTelemetryTracker(filePath);
    }

    private static string GetDefaultPath()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "QuickFind", "Data", "impact_telemetry.json");
    }

    private void Load()
    {
        lock (_lock)
        {
            try
            {
                if (!File.Exists(_filePath)) return;
                var loaded = JsonSerializer.Deserialize<ImpactTelemetryData>(File.ReadAllText(_filePath));
                if (loaded != null) _data = loaded;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"CariCepat telemetry load failed: {ex.Message}");
            }
        }
    }

    private void SaveLocked()
    {
        string tempPath = _filePath + ".tmp";
        try
        {
            string json = JsonSerializer.Serialize(_data, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(tempPath, json, Encoding.UTF8);
            File.Move(tempPath, _filePath, true);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"CariCepat telemetry save failed: {ex.Message}");
            try
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);
            }
            catch { }
        }
    }

    public void RecordSearch(long elapsedMs, bool isContentSearch = false, int resultCount = 0)
    {
        lock (_lock)
        {
            long safeElapsed = Math.Max(0, elapsedMs);
            _lastSearchElapsedMs = safeElapsed;
            _data.TotalSearches++;
            if (resultCount > 0) _data.TotalSuccessfulSearches++;
            if (isContentSearch) _data.TotalContentSearches++;
            _data.TotalSearchTimeMs += safeElapsed;
            _data.LastUpdatedUtc = DateTime.UtcNow;
            SaveLocked();
        }
    }

    public void RecordLaunch(long searchElapsedMs = 0)
    {
        lock (_lock)
        {
            _data.TotalLaunches++;
            _data.TotalLaunchSearchTimeMs += Math.Max(0, searchElapsedMs > 0 ? searchElapsedMs : _lastSearchElapsedMs);
            _data.LastUpdatedUtc = DateTime.UtcNow;
            SaveLocked();
        }
    }

    public ImpactTelemetryData GetSnapshot()
    {
        lock (_lock)
        {
            return new ImpactTelemetryData
            {
                TotalSearches = _data.TotalSearches,
                TotalSuccessfulSearches = _data.TotalSuccessfulSearches,
                TotalContentSearches = _data.TotalContentSearches,
                TotalLaunches = _data.TotalLaunches,
                TotalSearchTimeMs = _data.TotalSearchTimeMs,
                TotalLaunchSearchTimeMs = _data.TotalLaunchSearchTimeMs,
                FirstRecordedUtc = _data.FirstRecordedUtc,
                LastUpdatedUtc = _data.LastUpdatedUtc
            };
        }
    }

    public double GetAverageSearchMs()
    {
        lock (_lock)
        {
            return _data.TotalSearches > 0
                ? (double)_data.TotalSearchTimeMs / _data.TotalSearches
                : 0;
        }
    }

    public double GetEstimatedTimeSavedHours()
    {
        lock (_lock)
        {
            if (_data.TotalLaunches <= 0) return 0;
            double manualSeconds = _data.TotalLaunches * ManualSearchBaselineSeconds;
            double measuredSeconds = _data.TotalLaunchSearchTimeMs / 1000.0;
            return Math.Max(0, (manualSeconds - measuredSeconds) / 3600.0);
        }
    }

    public string GetCompactSummary()
    {
        var snap = GetSnapshot();
        double savedHours = GetEstimatedTimeSavedHours();
        return $"{snap.TotalSearches:N0} cari • {GetAverageSearchMs():F0} ms rata-rata • " +
               $"{snap.TotalLaunches:N0} dibuka • Hemat ±{savedHours:F2} jam";
    }

    public void ExportCsv(string outputPath)
    {
        if (string.IsNullOrWhiteSpace(outputPath)) throw new ArgumentException("Output path is required.", nameof(outputPath));
        string? directory = Path.GetDirectoryName(Path.GetFullPath(outputPath));
        if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);

        var snap = GetSnapshot();
        var sb = new StringBuilder();
        sb.AppendLine("Metric,Value");
        sb.AppendLine($"FirstRecordedUtc,{snap.FirstRecordedUtc:O}");
        sb.AppendLine($"LastUpdatedUtc,{snap.LastUpdatedUtc:O}");
        sb.AppendLine($"TotalSearches,{snap.TotalSearches}");
        sb.AppendLine($"TotalSuccessfulSearches,{snap.TotalSuccessfulSearches}");
        sb.AppendLine($"TotalContentSearches,{snap.TotalContentSearches}");
        sb.AppendLine($"TotalLaunches,{snap.TotalLaunches}");
        sb.AppendLine($"TotalSearchTimeMs,{snap.TotalSearchTimeMs}");
        sb.AppendLine($"TotalLaunchSearchTimeMs,{snap.TotalLaunchSearchTimeMs}");
        sb.AppendLine($"AverageSearchTimeMs,{GetAverageSearchMs():F2}");
        sb.AppendLine($"ManualSearchBaselineSeconds,{ManualSearchBaselineSeconds:F2}");
        sb.AppendLine($"EstimatedTimeSavedHours,{GetEstimatedTimeSavedHours():F2}");
        File.WriteAllText(outputPath, sb.ToString(), Encoding.UTF8);
    }
}