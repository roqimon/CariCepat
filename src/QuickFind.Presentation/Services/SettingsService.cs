using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows.Input;
using Microsoft.Win32;

namespace QuickFind.Presentation.Services;

public enum ExtensionFilterMode
{
    All,
    IncludeOnly,
    Exclude
}

public class AppSettings
{
    public bool StartMinimized { get; set; } = true;
    public bool RunOnStartup { get; set; } = false;
    public string HotkeyModifiers { get; set; } = "Alt";
    public string HotkeyKey { get; set; } = "Space";
    public ExtensionFilterMode ExtensionFilterMode { get; set; } = ExtensionFilterMode.All;
    public string FilteredExtensions { get; set; } = string.Empty;
    public string SharedFolders { get; set; } = string.Empty;
    public double WindowWidth { get; set; } = 960;
    public double WindowHeight { get; set; } = 580;
    public double CompactWindowWidth { get; set; } = 720;
    public double CompactWindowHeight { get; set; } = 440;

    public bool IsPreviewVisible { get; set; } = true;
    public bool AutoHideOnDeactivate { get; set; } = true;
    public bool ContentSearchEnabled { get; set; } = false;
    public double PreviewZoom { get; set; } = 1.0;
    public string Theme { get; set; } = "System";
    public bool BackgroundIndexingEnabled { get; set; } = true;
    public bool EnableOcrIndexing { get; set; } = false;
    public bool ExplorerContextMenuEnabled { get; set; } = false;
    public string DefaultSourceFilter { get; set; } = "Semua";
    public string DefaultCategoryFilter { get; set; } = "Semua";
    public bool HideNoiseFiles { get; set; } = true;

    public (int vkCode, bool alt, bool ctrl, bool shift, bool win) GetHotkeyTuple()
    {
        var mods = (HotkeyModifiers ?? "Alt")
            .Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(m => m.ToLowerInvariant())
            .ToHashSet();

        bool alt = mods.Contains("alt");
        bool ctrl = mods.Contains("ctrl") || mods.Contains("control");
        bool shift = mods.Contains("shift");
        bool win = mods.Contains("win") || mods.Contains("windows");

        int vk = 0x20; // Default Space
        if (Enum.TryParse<Key>(HotkeyKey, true, out var wpfKey) && wpfKey != Key.None)
        {
            vk = KeyInterop.VirtualKeyFromKey(wpfKey);
        }

        if (!alt && !ctrl && !shift && !win)
        {
            alt = true;
        }

        return (vk, alt, ctrl, shift, win);
    }

    public string GetHotkeyDisplayText()
    {
        var keyText = string.Equals(HotkeyKey, "Space", StringComparison.OrdinalIgnoreCase)
            ? "Spasi"
            : HotkeyKey;
        return string.IsNullOrWhiteSpace(HotkeyModifiers)
            ? keyText
            : $"{HotkeyModifiers}+{keyText}";
    }

    public HashSet<string> GetParsedExtensions()
    {
        if (string.IsNullOrWhiteSpace(FilteredExtensions))
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        return FilteredExtensions
            .Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(ext => (ext.StartsWith('.') ? ext : "." + ext).ToLowerInvariant())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }
}

public static class SettingsService
{
    private static readonly string SettingsDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "CariCepat");

    private static readonly string SettingsPath = Path.Combine(SettingsDir, "settings.json");
    private const string RunRegistryKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppRegistryName = "CariCepat";

    public static AppSettings Current { get; private set; } = Load();

    public static event Action<AppSettings>? SettingsChanged;

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var json = File.ReadAllText(SettingsPath);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json);
                if (loaded != null)
                {
                    Current = loaded;
                    return Current;
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Log($"Failed to load settings: {ex.Message}");
        }

        Current = new AppSettings();
        return Current;
    }

    public static void Save(AppSettings settings)
    {
        var previous = Current;
        if (settings.WindowWidth < 400) settings.WindowWidth = previous.WindowWidth;
        if (settings.WindowHeight < 300) settings.WindowHeight = previous.WindowHeight;
        if (settings.PreviewZoom <= 0) settings.PreviewZoom = previous.PreviewZoom;
        settings.PreviewZoom = Math.Clamp(settings.PreviewZoom, 0.5, 3.0);
        settings.SharedFolders ??= previous.SharedFolders;
        Current = settings;
        try
        {
            Directory.CreateDirectory(SettingsDir);
            var json = JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(SettingsPath, json);
        }
        catch (Exception ex)
        {
            AppLogger.Log($"Failed to save settings: {ex.Message}");
        }

        SyncWindowsStartup(settings.RunOnStartup);
        SettingsChanged?.Invoke(settings);
    }

    public static void SyncWindowsStartup(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistryKey, writable: true);
            if (key == null) return;

            if (enable)
            {
                var exePath = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(exePath))
                {
                    key.SetValue(AppRegistryName, $"\"{exePath}\"");
                }
            }
            else
            {
                if (key.GetValue(AppRegistryName) != null)
                {
                    key.DeleteValue(AppRegistryName, throwOnMissingValue: false);
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Log($"Failed to sync Windows startup registry: {ex.Message}");
        }
    }
}
