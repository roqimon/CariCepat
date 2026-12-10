using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace QuickFind.LocalData;

public class UsageRecord
{
    public string Path { get; set; } = "";
    public int LaunchCount { get; set; } = 0;
    public DateTime LastLaunched { get; set; } = DateTime.UtcNow;
}

public class UsageTracker
{
    private static readonly Lazy<UsageTracker> _instance = new(() => new UsageTracker());
    public static UsageTracker Instance => _instance.Value;

    private readonly string _storageFilePath;
    private readonly ConcurrentDictionary<string, UsageRecord> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _fileLock = new();

    private UsageTracker()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string dataFolder = Path.Combine(localAppData, "QuickFind", "Data");
        Directory.CreateDirectory(dataFolder);
        _storageFilePath = Path.Combine(dataFolder, "usage_stats.json");

        // Migrasi data lama dari AppDomain.CurrentDomain.BaseDirectory jika ada
        try
        {
            string oldBaseDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Data", "usage_stats.json");
            if (!File.Exists(_storageFilePath) && File.Exists(oldBaseDir))
            {
                File.Copy(oldBaseDir, _storageFilePath, true);
            }
        }
        catch { }

        Load();
    }

    private void Load()
    {
        try
        {
            if (File.Exists(_storageFilePath))
            {
                string json = File.ReadAllText(_storageFilePath);
                var list = JsonSerializer.Deserialize<List<UsageRecord>>(json);
                if (list != null)
                {
                    foreach (var item in list)
                    {
                        if (!string.IsNullOrWhiteSpace(item.Path))
                        {
                            _cache[item.Path] = item;
                        }
                    }
                }
            }
        }
        catch
        {
            // Fallback graceful
        }
    }

    private void Save()
    {
        lock (_fileLock)
        {
            try
            {
                var list = _cache.Values.ToList();
                string json = JsonSerializer.Serialize(list, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(_storageFilePath, json);
            }
            catch
            {
                // Ignore transient write errors
            }
        }
    }

    public void RecordLaunch(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;

        _cache.AddOrUpdate(path,
            _ => new UsageRecord { Path = path, LaunchCount = 1, LastLaunched = DateTime.UtcNow },
            (_, record) =>
            {
                record.LaunchCount++;
                record.LastLaunched = DateTime.UtcNow;
                return record;
            });

        // Simpan async di background thread
        System.Threading.ThreadPool.QueueUserWorkItem(_ => Save());
    }

    public int GetLaunchCount(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return 0;
        return _cache.TryGetValue(path, out var record) ? record.LaunchCount : 0;
    }

    public int GetFrequencyBoost(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return 0;
        
        if (!_cache.TryGetValue(path, out var record))
        {
            return 0;
        }

        // Frecency score calculation:
        // Bobot frekuensi dan resensi dibuat masif (+1000 per launch, +5000 jika <24 jam)
        // Ini memastikan item yang sering/terakhir dibuka selalu memuncaki hasil pencarian
        int baseScore = record.LaunchCount * 1000;
        var diff = DateTime.UtcNow - record.LastLaunched;
        if (diff.TotalHours < 24)
        {
            baseScore += 5000;
        }
        else if (diff.TotalDays < 7)
        {
            baseScore += 2000;
        }

        return baseScore;
    }
}
