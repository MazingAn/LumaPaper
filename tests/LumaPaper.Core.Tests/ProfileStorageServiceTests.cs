using System.Text.Json;
using LumaPaper.Core.Models;
using LumaPaper.Core.Services;
using Xunit;

namespace LumaPaper.Core.Tests;

public class ProfileStorageServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly ProfileStorageService _service;

    public ProfileStorageServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"LumaPaperTests_{Guid.NewGuid():N}");
        _service = new ProfileStorageService(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task LoadAppConfigAsync_WhenMissing_ReturnsSpecDefaults()
    {
        var config = await _service.LoadAppConfigAsync();

        Assert.Equal("https://json.lumapaper.dev/v0.1/app-config.schema.json", config.Schema);
        Assert.Equal(AdaptationMode.Manual, config.ActiveMode);
        Assert.Equal(30, config.OverrideCooldownMinutes);
        Assert.False(config.LaunchAtStartup);
        Assert.True(config.MinimizeToTrayOnClose);
        Assert.Equal("Win+Alt+Up", config.Hotkeys.BrightnessUp);
        Assert.Equal(37.7749, config.SolarLocation.Latitude, precision: 4);
    }

    [Fact]
    public async Task SaveAndLoadAppConfigAsync_RoundTripsWithCamelCaseAndSchema()
    {
        var config = new AppConfig
        {
            ActiveMode = AdaptationMode.SolarSchedule,
            OverrideCooldownMinutes = 45,
            LaunchAtStartup = true,
            MinimizeToTrayOnClose = false,
            SolarLocation = new SolarCoordinates
            {
                UseAutomaticCoordinates = true,
                Latitude = 51.5074,
                Longitude = -0.1278,
                ManualSunrise = new TimeOnly(5, 45),
                ManualSunset = new TimeOnly(21, 10)
            }
        };

        await _service.SaveAppConfigAsync(config);

        string json = await File.ReadAllTextAsync(_service.AppConfigPath);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("https://json.lumapaper.dev/v0.1/app-config.schema.json", doc.RootElement.GetProperty("$schema").GetString());
        Assert.Equal("SolarSchedule", doc.RootElement.GetProperty("activeMode").GetString());
        Assert.Equal(45, doc.RootElement.GetProperty("overrideCooldownMinutes").GetInt32());

        var loaded = await _service.LoadAppConfigAsync();
        Assert.Equal(AdaptationMode.SolarSchedule, loaded.ActiveMode);
        Assert.Equal(45, loaded.OverrideCooldownMinutes);
        Assert.True(loaded.LaunchAtStartup);
        Assert.False(loaded.MinimizeToTrayOnClose);
        Assert.True(loaded.SolarLocation.UseAutomaticCoordinates);
        Assert.Equal(new TimeOnly(5, 45), loaded.SolarLocation.ManualSunrise);
    }

    [Fact]
    public async Task SaveAndLoadDisplayProfilesAsync_RoundTripsCorrectly()
    {
        var profiles = new[]
        {
            new DisplayProfile
            {
                DisplayId = @"\\.\DISPLAY1\DELA0F4",
                GdiDeviceName = @"\\.\DISPLAY1",
                EdidModel = "Dell U2723QE",
                SerialNumberHash = "abc123",
                DdcSupported = true,
                HardwareDefaultBrightness = 65,
                UserOffset = -10,
                CurrentBrightness = 55,
                PaperWhiteEnabled = true,
                ActivePaperProfileId = "prof-warm-lamp-01"
            }
        };

        await _service.SaveDisplayProfilesAsync(profiles);
        var loaded = await _service.LoadDisplayProfilesAsync();

        Assert.Single(loaded);
        Assert.Equal(@"\\.\DISPLAY1\DELA0F4", loaded[0].DisplayId);
        Assert.Equal("Dell U2723QE", loaded[0].EdidModel);
        Assert.True(loaded[0].DdcSupported);
        Assert.Equal(55, loaded[0].CurrentBrightness);
        Assert.Equal(-10, loaded[0].UserOffset);
        Assert.True(loaded[0].PaperWhiteEnabled);
    }

    [Fact]
    public async Task LoadPaperProfilesAsync_WhenMissing_ReturnsThreeBuiltInDefaults()
    {
        var profiles = await _service.LoadPaperProfilesAsync();

        Assert.Equal(3, profiles.Count);
        Assert.Contains(profiles, p => p.Id == "prof-warm-lamp-01" && p.Kelvin == 4800 && p.IsBuiltIn);
        Assert.Contains(profiles, p => p.Id == "prof-daylight-window-02" && p.Kelvin == 6200 && p.IsBuiltIn);
        Assert.Contains(profiles, p => p.Id == "prof-evening-study-03" && p.Kelvin == 3900 && p.IsBuiltIn);
    }

    [Fact]
    public async Task SaveAndLoadPaperProfilesAsync_PersistsCustomProfileWithCatalogSchema()
    {
        var profiles = PaperWhiteProfileCatalog.CreateDefaults();
        profiles.Add(new PaperWhiteProfile
        {
            Id = "prof-custom-01",
            Name = "Halogen Desk",
            Kelvin = 3500,
            LuminanceNits = 100,
            LuminanceScale = 0.70,
            IsBuiltIn = false
        });

        await _service.SavePaperProfilesAsync(profiles);

        string json = await File.ReadAllTextAsync(_service.PaperProfilesPath);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("https://json.lumapaper.dev/v0.1/paper-profile.schema.json", doc.RootElement.GetProperty("$schema").GetString());

        var loaded = await _service.LoadPaperProfilesAsync();
        Assert.Equal(4, loaded.Count);
        Assert.Contains(loaded, p => p.Id == "prof-custom-01" && p.Kelvin == 3500 && !p.IsBuiltIn);
    }

    [Fact]
    public async Task ExplicitNullsInLegacyFilesKeepValidSettingsAndSkipUnusableProfiles()
    {
        Directory.CreateDirectory(_tempDir);
        await File.WriteAllTextAsync(_service.AppConfigPath, """{"language":"en","solarLocation":null,"hotkeys":null}""");
        await File.WriteAllTextAsync(_service.DisplayProfilesPath, """[null,{"displayId":null},{"displayId":"one","currentBrightness":42}]""");
        await File.WriteAllTextAsync(_service.PaperProfilesPath, """{"profiles":null}""");
        var config = await _service.LoadAppConfigAsync();
        Assert.Equal("en", config.Language);
        Assert.NotNull(config.SolarLocation);
        Assert.NotNull(config.Hotkeys);
        Assert.Equal(42, Assert.Single(await _service.LoadDisplayProfilesAsync()).CurrentBrightness);
        Assert.Equal(3, (await _service.LoadPaperProfilesAsync()).Count);
    }

    [Fact]
    public async Task FailedAtomicReplaceLeavesPreviousDataAndNoTemporaryFile()
    {
        await _service.SaveAppConfigAsync(new AppConfig { Language = "en" });
        if (!OperatingSystem.IsWindows()) return;
        using (File.Open(_service.AppConfigPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await Assert.ThrowsAsync<IOException>(() => _service.SaveAppConfigAsync(new AppConfig { Language = "zh" }));
        }
        Assert.Equal("en", (await _service.LoadAppConfigAsync()).Language);
        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));
    }

    [Fact]
    public async Task LoadAppConfigAsync_WhenCorruptJson_ReturnsDefaults()
    {
        Directory.CreateDirectory(_tempDir);
        await File.WriteAllTextAsync(_service.AppConfigPath, "{ not valid json !!!");

        var config = await _service.LoadAppConfigAsync();

        Assert.Equal(AdaptationMode.Manual, config.ActiveMode);
        Assert.Equal(30, config.OverrideCooldownMinutes);
    }
}
