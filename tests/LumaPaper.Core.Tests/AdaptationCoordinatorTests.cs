using LumaPaper.Core.Engines;
using LumaPaper.Core.Interfaces;
using LumaPaper.Core.Models;
using LumaPaper.Core.Services;
using Xunit;

namespace LumaPaper.Core.Tests;

public class AdaptationCoordinatorTests : IDisposable
{
    private readonly string _tempDir;
    private readonly FakeDisplayHardwareService _hardware = new();
    private readonly FakeColorCalibrationService _color = new();
    private readonly ProfileStorageService _storage;
    private readonly SensorFreeAmbientLightProvider _ambient = new();

    public AdaptationCoordinatorTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"LumaPaperCoordTests_{Guid.NewGuid():N}");
        _storage = new ProfileStorageService(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ManualOverrideInSolarMode_Holds30MinCooldown_ThenEasesBackOver120Seconds()
    {
        var localNow = new DateTime(2026, 6, 15, 22, 0, 0); // Night -> target brightness 20
        var utcNow = new DateTime(2026, 6, 15, 22, 0, 0, DateTimeKind.Utc);

        _hardware.Displays.Add(new DisplayIdentity
        {
            DisplayId = "DISP1",
            GdiDeviceName = @"\\.\DISPLAY1",
            DdcSupported = true,
            MaxLuminanceNits = 300
        });

        using var coordinator = new AdaptationCoordinator(
            _hardware,
            _color,
            _storage,
            _ambient,
            nowProvider: () => localNow,
            utcNowProvider: () => utcNow);

        await coordinator.InitializeAsync();
        await coordinator.SetAdaptationModeAsync(AdaptationMode.SolarSchedule);

        // At night, solar target is 20
        Assert.Equal(CoordinatorState.SolarTracking, coordinator.State);
        Assert.Equal(20, coordinator.Profiles["DISP1"].CurrentBrightness);

        // User manually overrides to 80%
        await coordinator.SetManualBrightnessAsync("DISP1", 80);
        Assert.Equal(CoordinatorState.ManualOverrideActive, coordinator.State);
        Assert.Equal(80, coordinator.Profiles["DISP1"].CurrentBrightness);

        // 29 minutes later: still in cooldown
        utcNow = utcNow.AddMinutes(29);
        await coordinator.EvaluateSolarStepAsync();
        Assert.Equal(CoordinatorState.ManualOverrideActive, coordinator.State);
        Assert.Equal(80, coordinator.Profiles["DISP1"].CurrentBrightness);

        // At 30 minutes: enters EasingBackToSolar at start brightness (80)
        utcNow = utcNow.AddMinutes(1);
        await coordinator.EvaluateSolarStepAsync();
        Assert.Equal(CoordinatorState.EasingBackToSolar, coordinator.State);
        Assert.Equal(80, coordinator.Profiles["DISP1"].CurrentBrightness);

        // At 60 seconds into 120s ease-back: halfway between 80 and 20 => 50
        utcNow = utcNow.AddSeconds(60);
        await coordinator.EvaluateSolarStepAsync();
        Assert.Equal(CoordinatorState.EasingBackToSolar, coordinator.State);
        Assert.Equal(50, coordinator.Profiles["DISP1"].CurrentBrightness);

        // At 120 seconds: completes ease-back to SolarTracking (20)
        utcNow = utcNow.AddSeconds(60);
        await coordinator.EvaluateSolarStepAsync();
        Assert.Equal(CoordinatorState.SolarTracking, coordinator.State);
        Assert.Equal(20, coordinator.Profiles["DISP1"].CurrentBrightness);
    }

    [Fact]
    public async Task SoftwareGammaDisplay_UsesGammaRampInsteadOfHardwareSetBrightness()
    {
        _hardware.Displays.Add(new DisplayIdentity
        {
            DisplayId = "DISP_SW",
            GdiDeviceName = @"\\.\DISPLAY2",
            DdcSupported = false,
            WmiSupported = false
        });

        using var coordinator = new AdaptationCoordinator(_hardware, _color, _storage, _ambient);
        await coordinator.InitializeAsync();

        await coordinator.SetManualBrightnessAsync("DISP_SW", 45);

        Assert.Empty(_hardware.SetBrightnessCalls);
        Assert.True(_color.AppliedRamps.Count > 0);
    }

    [Fact]
    public async Task HdrActiveDisplay_SkipsGammaRampApplication()
    {
        _hardware.Displays.Add(new DisplayIdentity
        {
            DisplayId = "DISP_HDR",
            GdiDeviceName = @"\\.\DISPLAY3",
            DdcSupported = true,
            IsHdrCapable = true,
            IsHdrActive = true
        });
        _color.HdrDevices.Add(@"\\.\DISPLAY3");

        using var coordinator = new AdaptationCoordinator(_hardware, _color, _storage, _ambient);
        await coordinator.InitializeAsync();
        await coordinator.SetPaperWhiteAsync("DISP_HDR", enabled: true);

        Assert.Empty(_color.AppliedRamps);
        Assert.True(coordinator.Profiles["DISP_HDR"].HdrActive);
    }

    [Fact]
    public async Task UsedPaperProfilesSurviveDeleteAndUnusedProfilesAreRemovedFromDisk()
    {
        _hardware.Displays.Add(new DisplayIdentity { DisplayId = "one", GdiDeviceName = "screen" });
        using var coordinator = new AdaptationCoordinator(_hardware, _color, _storage, _ambient);
        await coordinator.InitializeAsync();
        var custom = new PaperWhiteProfile { Id = "custom", Name = "My desk", Kelvin = 4800 };
        await coordinator.SavePaperProfileAsync(custom);
        await coordinator.SetPaperWhiteAsync("one", true, custom.Id);
        Assert.False(await coordinator.DeletePaperProfileAsync(custom.Id));
        Assert.False(await coordinator.DeletePaperProfileAsync("prof-warm-lamp-01"));
        await coordinator.SetPaperWhiteAsync("one", false);
        Assert.True(await coordinator.DeletePaperProfileAsync(custom.Id));
        Assert.DoesNotContain(await _storage.LoadPaperProfilesAsync(), p => p.Id == custom.Id);
        Assert.NotEqual(custom.Id, (await _storage.LoadDisplayProfilesAsync()).Single().ActivePaperProfileId);
    }

    [Fact]
    public async Task NightScheduleAppliesWarmWhiteAndManualModeRestoresTheNativeRamp()
    {
        _hardware.Displays.Add(new DisplayIdentity { DisplayId = "one", GdiDeviceName = "screen", DdcSupported = true });
        using var coordinator = new AdaptationCoordinator(_hardware, _color, _storage, _ambient,
            nowProvider: () => new DateTime(2026, 1, 1, 23, 0, 0));
        await coordinator.InitializeAsync();
        await coordinator.SetAdaptationModeAsync(AdaptationMode.SolarSchedule);
        var warm = _color.AppliedRamps.Last().Ramp;
        Assert.True(warm.Blue[255] < warm.Red[255]);
        await coordinator.SetAdaptationModeAsync(AdaptationMode.Manual);
        Assert.Null(coordinator.GetScheduledKelvin("one"));
        Assert.Equal("screen", _color.ResetCalls.Last());
    }

    [Fact]
    public async Task RejectedSoftwareRampIsReportedForOnlyTheAffectedDisplay()
    {
        _hardware.Displays.Add(new DisplayIdentity { DisplayId = "one", GdiDeviceName = "screen" });
        _hardware.Displays.Add(new DisplayIdentity { DisplayId = "two", GdiDeviceName = "other", DdcSupported = true });
        using var coordinator = new AdaptationCoordinator(_hardware, _color, _storage, _ambient);
        await coordinator.InitializeAsync();
        _color.RejectRamp = true;
        await coordinator.SetManualBrightnessAsync("one", 45);
        Assert.True(coordinator.Profiles["one"].LastApplyFailed);
        Assert.False(coordinator.Profiles["two"].LastApplyFailed);
    }

    [Fact]
    public async Task RejectedHardwareWriteFallsBackToSoftwareUntilHardwareIsRetried()
    {
        _hardware.Displays.Add(new DisplayIdentity { DisplayId = "one", GdiDeviceName = "screen", DdcSupported = true });
        _hardware.RejectBrightness = true;
        using var coordinator = new AdaptationCoordinator(_hardware, _color, _storage, _ambient);
        await coordinator.InitializeAsync();
        Assert.True(coordinator.Displays["one"].DdcSupported);
        Assert.Equal(BrightnessProtocol.SoftwareGamma, coordinator.Displays["one"].ActiveProtocol);
        await coordinator.RefreshDisplaysAsync(applyDefaults: false);
        Assert.Equal(BrightnessProtocol.SoftwareGamma, coordinator.Displays["one"].ActiveProtocol);
        Assert.NotEmpty(_color.AppliedRamps);
        _hardware.RejectBrightness = false;
        await coordinator.RefreshDisplaysAsync(applyDefaults: true);
        Assert.Equal(BrightnessProtocol.DdcCi, coordinator.Displays["one"].ActiveProtocol);
        Assert.Equal("screen", _color.ResetCalls.Last());
    }

    private sealed class FakeDisplayHardwareService : IDisplayHardwareService
    {
        public event EventHandler? DisplayTopologyChanged
        {
            add { }
            remove { }
        }
        public bool RejectBrightness { get; set; }
        public List<DisplayIdentity> Displays { get; } = [];
        public List<(string DisplayId, int Brightness)> SetBrightnessCalls { get; } = [];

        public Task<IReadOnlyList<DisplayIdentity>> EnumerateDisplaysAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<DisplayIdentity>>(Displays.ToList());

        public Task<int?> GetBrightnessAsync(string displayId, CancellationToken cancellationToken = default)
            => Task.FromResult<int?>(65);

        public Task<bool> SetBrightnessAsync(string displayId, int brightnessPercent, CancellationToken cancellationToken = default)
        {
            SetBrightnessCalls.Add((displayId, brightnessPercent));
            return Task.FromResult(!RejectBrightness);
        }

        public void Dispose() { }
    }

    private sealed class FakeColorCalibrationService : IColorCalibrationService
    {
        public bool RejectRamp { get; set; }
        public HashSet<string> HdrDevices { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<(string Device, GammaRamp Ramp)> AppliedRamps { get; } = [];
        public List<string> ResetCalls { get; } = [];

        public bool IsHdrActive(string gdiDeviceName) => HdrDevices.Contains(gdiDeviceName);

        public bool ApplyGammaRamp(string gdiDeviceName, GammaRamp ramp)
        {
            AppliedRamps.Add((gdiDeviceName, ramp));
            return !RejectRamp;
        }

        public bool ResetToNative(string gdiDeviceName)
        {
            ResetCalls.Add(gdiDeviceName);
            return true;
        }

        public GammaRamp? GetNativeSnapshot(string gdiDeviceName) => GammaRamp.CreateIdentity();
        public void Dispose() { }
    }
}
