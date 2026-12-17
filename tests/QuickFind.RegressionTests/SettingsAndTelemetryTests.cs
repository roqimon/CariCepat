using Microsoft.VisualStudio.TestTools.UnitTesting;
using QuickFind.LocalData;
using QuickFind.Presentation.Services;

namespace QuickFind.RegressionTests;

[TestClass]
public sealed class SettingsAndTelemetryTests
{
    [TestMethod]
    public void BackgroundIndexingPreference_DefaultsEnabledAndPersistsPause()
    {
        Assert.IsTrue(new AppSettings().BackgroundIndexingEnabled);
        Assert.IsTrue(new AppSettings().HideNoiseFiles);
        string json = System.Text.Json.JsonSerializer.Serialize(new AppSettings { BackgroundIndexingEnabled = false, HideNoiseFiles = false });
        Assert.IsFalse(System.Text.Json.JsonSerializer.Deserialize<AppSettings>(json)!.BackgroundIndexingEnabled);
        Assert.IsFalse(System.Text.Json.JsonSerializer.Deserialize<AppSettings>(json)!.HideNoiseFiles);
    }

    [TestMethod]
    public void AppSettings_ParsesConfiguredHotkeyAndExtensions()
    {
        var settings = new AppSettings
        {
            HotkeyModifiers = "Ctrl+Shift",
            HotkeyKey = "F12",
            FilteredExtensions = "pdf, .DOCX;txt"
        };

        var hotkey = settings.GetHotkeyTuple();

        Assert.IsTrue(hotkey.ctrl);
        Assert.IsTrue(hotkey.shift);
        Assert.IsFalse(hotkey.alt);
        CollectionAssert.AreEquivalent(
            new[] { ".pdf", ".docx", ".txt" },
            settings.GetParsedExtensions().ToArray());
    }

    [TestMethod]
    public void AppSettings_UsesAltSpaceWhenModifiersAreEmpty()
    {
        var settings = new AppSettings { HotkeyModifiers = "", HotkeyKey = "Space" };

        var hotkey = settings.GetHotkeyTuple();

        Assert.IsTrue(hotkey.alt);
        Assert.AreEqual(0x20, hotkey.vkCode);
    }

    [TestMethod]
    public void Telemetry_DoesNotClaimTimeSavedWithoutSuccessfulLaunches()
    {
        string dataPath = Path.Combine(Path.GetTempPath(), "CariCepatTelemetryTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataPath);
        string filePath = Path.Combine(dataPath, "impact.json");

        var tracker = ImpactTelemetryTracker.CreateForTesting(filePath);
        tracker.RecordSearch(100, false, resultCount: 0);

        Assert.AreEqual(0, tracker.GetEstimatedTimeSavedHours());
    }
}
