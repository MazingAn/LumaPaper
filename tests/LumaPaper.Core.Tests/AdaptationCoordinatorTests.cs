using LumaPaper.Core.Engines;
using LumaPaper.Core.Interfaces;
using LumaPaper.Core.Models;
using LumaPaper.Core.Services;
using Xunit;

namespace LumaPaper.Core.Tests;

public partial class AdaptationCoordinatorTests : IDisposable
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

    [Fact]
    public async Task BuiltInPresetAndADeletedSelectionCannotBeOverwritten()
    {
        _hardware.Displays.Add(new DisplayIdentity { DisplayId = "one", GdiDeviceName = "screen" });
        using var coordinator = new AdaptationCoordinator(_hardware, _color, _storage, _ambient);
        await coordinator.InitializeAsync();
        var original = coordinator.PaperProfiles.First();
        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.SavePaperProfileAsync(
            new PaperWhiteProfile { Id = original.Id, Name = "Replacement" }));
        await Assert.ThrowsAsync<ArgumentException>(() => coordinator.SetPaperWhiteAsync("one", true, "no-longer-present"));
        Assert.False(coordinator.Profiles["one"].PaperWhiteEnabled);
        Assert.Equal(original.Id, coordinator.Profiles["one"].ActivePaperProfileId);
        Assert.Equal(original.Name, coordinator.PaperProfiles.First().Name);
    }

    [Fact]
    public async Task SolarStartupAppliesCurrentScheduleOnTheFirstHardwareWrite()
    {
        _hardware.Displays.Add(new DisplayIdentity { DisplayId = "one", GdiDeviceName = "screen", DdcSupported = true });
        await _storage.SaveAppConfigAsync(new AppConfig { ActiveMode = AdaptationMode.SolarSchedule });
        using var coordinator = new AdaptationCoordinator(_hardware, _color, _storage, _ambient,
            nowProvider: () => new DateTime(2026, 1, 1, 23, 0, 0));
        await coordinator.InitializeAsync();
        Assert.Equal(("one", 20), Assert.Single(_hardware.SetBrightnessCalls));
    }

    [Fact]
    public async Task ReturningToManualRestoresThePersistedManualBrightnessForEachScreen()
    {
        foreach (var id in new[] { "one", "two" })
            _hardware.Displays.Add(new DisplayIdentity { DisplayId = id, GdiDeviceName = id, DdcSupported = true });
        using var coordinator = new AdaptationCoordinator(_hardware, _color, _storage, _ambient,
            nowProvider: () => new DateTime(2026, 1, 1, 23, 0, 0));
        await coordinator.InitializeAsync();
        await coordinator.SetManualBrightnessAsync("one", 73);
        await coordinator.SetManualBrightnessAsync("two", 48);
        await coordinator.SetAdaptationModeAsync(AdaptationMode.SolarSchedule);
        Assert.All(coordinator.Profiles.Values, profile => Assert.Equal(20, profile.CurrentBrightness));
        await coordinator.SetAdaptationModeAsync(AdaptationMode.Manual);
        Assert.Equal(73, coordinator.Profiles["one"].CurrentBrightness);
        Assert.Equal(48, coordinator.Profiles["two"].CurrentBrightness);
        Assert.All(await _storage.LoadDisplayProfilesAsync(), p => Assert.Equal(p.CurrentBrightness,
            _hardware.SetBrightnessCalls.Last(write => write.DisplayId == p.DisplayId).Brightness));
    }

    [Fact]
    public async Task SolarOverrideOnlyHoldsTheSelectedDisplay()
    {
        var now = new DateTime(2026, 1, 1, 15, 0, 0);
        foreach (string id in new[] { "one", "two" })
            _hardware.Displays.Add(new DisplayIdentity { DisplayId = id, GdiDeviceName = id, DdcSupported = true });
        using var coordinator = new AdaptationCoordinator(_hardware, _color, _storage, _ambient,
            nowProvider: () => now);
        await coordinator.InitializeAsync();
        await coordinator.SetAdaptationModeAsync(AdaptationMode.SolarSchedule);
        await coordinator.SetManualBrightnessAsync("one", 79);
        now = now.Date.AddHours(23);
        await coordinator.EvaluateSolarStepAsync();
        Assert.Equal(79, coordinator.Profiles["one"].CurrentBrightness);
        Assert.Equal(20, coordinator.Profiles["two"].CurrentBrightness);
        Assert.Null(coordinator.GetScheduledKelvin("one"));
        Assert.Equal(3900, coordinator.GetScheduledKelvin("two"));
    }

    [Fact]
    public async Task LateHardwareCompletionCannotUndoANewerManualAdjustment()
    {
        _hardware.Displays.Add(new DisplayIdentity { DisplayId = "one", GdiDeviceName = "screen", DdcSupported = true });
        using var coordinator = new AdaptationCoordinator(_hardware, _color, _storage, _ambient);
        await coordinator.InitializeAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _hardware.BeforeSet = value => value == 25 ? release.Task : Task.CompletedTask;
        var older = coordinator.SetManualBrightnessAsync("one", 25);
        var newer = coordinator.AdjustBrightnessAsync("one", 5);
        release.SetResult();
        await Task.WhenAll(older, newer);
        Assert.Equal(30, coordinator.Profiles["one"].CurrentBrightness);
        Assert.Equal(30, _hardware.SetBrightnessCalls.Last().Brightness);
        Assert.Equal(30, (await _storage.LoadDisplayProfilesAsync()).Single().CurrentBrightness);
    }

    [Fact]
    public async Task CancelledRequestChangesNeitherTheProfileNorTheDevice()
    {
        _hardware.Displays.Add(new DisplayIdentity { DisplayId = "one", GdiDeviceName = "screen", DdcSupported = true });
        using var coordinator = new AdaptationCoordinator(_hardware, _color, _storage, _ambient);
        await coordinator.InitializeAsync();
        var original = coordinator.Profiles["one"].CurrentBrightness;
        _hardware.SetBrightnessCalls.Clear();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            coordinator.SetManualBrightnessAsync("one", 12, new CancellationToken(canceled: true)));
        Assert.Empty(_hardware.SetBrightnessCalls);
        Assert.Equal(original, coordinator.Profiles["one"].CurrentBrightness);
    }

    private sealed class FakeDisplayHardwareService : IDisplayHardwareService
    {
        public event EventHandler? DisplayTopologyChanged
        {
            add { }
            remove { }
        }
        public bool RejectBrightness { get; set; }
        public Func<int, Task>? BeforeSet { get; set; }
        public Func<CancellationToken, Task>? BeforeEnumerate { get; set; }
        public List<DisplayIdentity> Displays { get; } = [];
        public List<(string DisplayId, int Brightness)> SetBrightnessCalls { get; } = [];

        public async Task<IReadOnlyList<DisplayIdentity>> EnumerateDisplaysAsync(CancellationToken cancellationToken = default)
        {
            if (BeforeEnumerate is not null) await BeforeEnumerate(cancellationToken);
            return Displays.ToList();
        }

        public Task<int?> GetBrightnessAsync(string displayId, CancellationToken cancellationToken = default)
            => Task.FromResult<int?>(65);

        public async Task<bool> SetBrightnessAsync(string displayId, int brightnessPercent, CancellationToken cancellationToken = default)
        {
            if (BeforeSet != null) await BeforeSet(brightnessPercent);
            SetBrightnessCalls.Add((displayId, brightnessPercent));
            return !RejectBrightness;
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
