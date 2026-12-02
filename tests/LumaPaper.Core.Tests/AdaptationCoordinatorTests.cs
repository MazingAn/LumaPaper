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
    public async Task ManualAdjustmentSurvivesEveryLaterTickAndRestartUntilExplicitSolarSelection()
    {
        var now = new DateTime(2026, 6, 15, 23, 0, 0);
        _hardware.Displays.Add(new DisplayIdentity { DisplayId = "one", GdiDeviceName = "screen", DdcSupported = true });
        using (var first = new AdaptationCoordinator(_hardware, _color, _storage, _ambient, nowProvider: () => now))
        {
            await first.InitializeAsync();
            await first.SetDisplayModeAsync("one", AdaptationMode.SolarSchedule);
            Assert.Equal(20, first.Profiles["one"].CurrentBrightness);
            await first.SetManualBrightnessAsync("one", 80);
            var count = _hardware.SetBrightnessCalls.Count;
            now = now.AddDays(1);
            await first.EvaluateSolarStepAsync();
            await first.RefreshDisplaysAsync(true);
            Assert.Equal(count, _hardware.SetBrightnessCalls.Count);
            Assert.Equal(CoordinatorState.Manual, first.GetDisplayState("one"));
        }

        using var next = new AdaptationCoordinator(_hardware, _color, _storage, _ambient, nowProvider: () => now);
        await next.InitializeAsync();
        Assert.Equal(80, next.Profiles["one"].CurrentBrightness);
        Assert.Equal(CoordinatorState.Manual, next.State);
        await next.EvaluateSolarStepAsync();
        Assert.Equal(80, next.Profiles["one"].CurrentBrightness);
        await next.SetDisplayModeAsync("one", AdaptationMode.SolarSchedule);
        Assert.Equal(20, next.Profiles["one"].CurrentBrightness);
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
    public async Task SolarOnlyChangesBrightnessAndColorControlsNeverSendBacklightWrites()
    {
        var now = new DateTime(2026, 1, 1, 23, 0, 0);
        _hardware.Displays.Add(new DisplayIdentity { DisplayId = "one", GdiDeviceName = "screen", DdcSupported = true });
        using var c = new AdaptationCoordinator(_hardware, _color, _storage, _ambient, nowProvider: () => now);
        await c.InitializeAsync();
        await c.SetDisplayModeAsync("one", AdaptationMode.SolarSchedule);
        Assert.Empty(_color.AppliedRamps);
        var initialWrites = _hardware.SetBrightnessCalls.Count;
        await c.SetPaperWhiteAsync("one", true, "prof-warm-lamp-01");
        var preset = c.PaperProfiles.Single(p => p.Id == "prof-warm-lamp-01");
        Assert.Equal(PaperWhiteMapper.BuildGammaRamp(preset.Kelvin, 1).Green, _color.AppliedRamps.Last().Ramp.Green);
        await c.SetManualWhitePointAsync("one", 4300);
        Assert.Equal(initialWrites, _hardware.SetBrightnessCalls.Count);
        var colorWrites = _color.AppliedRamps.Count;
        now = now.Date.AddHours(13);
        await c.EvaluateSolarStepAsync();
        Assert.Equal(colorWrites, _color.AppliedRamps.Count);
        Assert.Null(c.GetScheduledKelvin("one"));
        Assert.Equal(CoordinatorState.SolarTracking, c.GetDisplayState("one"));
        var scheduled = c.Profiles["one"].CurrentBrightness;
        var writes = _hardware.SetBrightnessCalls.Count;
        await c.SetManualWhitePointAsync("one", null);
        Assert.Equal("screen", _color.ResetCalls.Last());
        Assert.Equal(4300, c.Profiles["one"].ManualWhitePointKelvin);
        Assert.Equal(scheduled, c.Profiles["one"].CurrentBrightness);
        Assert.Equal(writes, _hardware.SetBrightnessCalls.Count);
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
    public async Task VerifiedHardwareRejectionFallsBackOnceAndExplicitSoftwareBrightnessSurvivesRestart()
    {
        _hardware.Displays.Add(new DisplayIdentity { DisplayId = "one", GdiDeviceName = "screen", DdcSupported = true });
        _hardware.RejectBrightness = true;
        using (var c = new AdaptationCoordinator(_hardware, _color, _storage, _ambient))
        {
            await c.InitializeAsync();
            Assert.Empty(_hardware.SetBrightnessCalls);
            await c.SetManualBrightnessAsync("one", 43);
            Assert.Equal(BrightnessProtocol.SoftwareGamma, c.Displays["one"].ActiveProtocol);
            var writes = _hardware.SetBrightnessCalls.Count;
            await c.RefreshDisplaysAsync(true);
            await c.SetManualWhitePointAsync("one", 4900);
            Assert.Equal(writes, _hardware.SetBrightnessCalls.Count);
        }
        using var next = new AdaptationCoordinator(_hardware, _color, _storage, _ambient);
        await next.InitializeAsync();
        Assert.Equal(43, next.Profiles["one"].CurrentBrightness);
        var expected = PaperWhiteMapper.BuildGammaRamp(4900, 1, 43);
        Assert.Equal(expected.Red, _color.AppliedRamps.Last().Ramp.Red);
        Assert.Equal(expected.Blue, _color.AppliedRamps.Last().Ramp.Blue);
        await next.SetManualWhitePointAsync("one", null);
        Assert.Equal(PaperWhiteMapper.BuildSoftwareBrightnessRamp(43).Blue, _color.AppliedRamps.Last().Ramp.Blue);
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
        await _storage.SaveDisplayProfilesAsync([new DisplayProfile { DisplayId = "one" }]);
        _hardware.Displays.Add(new DisplayIdentity { DisplayId = "new", GdiDeviceName = "new", DdcSupported = true });
        using var coordinator = new AdaptationCoordinator(_hardware, _color, _storage, _ambient,
            nowProvider: () => new DateTime(2026, 1, 1, 23, 0, 0));
        await coordinator.InitializeAsync();
        Assert.Equal(("one", 20), Assert.Single(_hardware.SetBrightnessCalls));
        Assert.Equal(CoordinatorState.Manual, coordinator.GetDisplayState("new"));
    }

    [Fact]
    public async Task EnteringManualLocksTheCurrentOutputRatherThanAddingAnOldOffsetToTheBaseline()
    {
        _hardware.Displays.Add(new DisplayIdentity { DisplayId = "one", GdiDeviceName = "screen", DdcSupported = true });
        await _storage.SaveAppConfigAsync(new AppConfig { ActiveMode = AdaptationMode.SolarSchedule });
        await _storage.SaveDisplayProfilesAsync([new DisplayProfile { DisplayId = "one", HardwareDefaultBrightness = 54, UserOffset = 46, CurrentBrightness = 46 }]);
        using var c = new AdaptationCoordinator(_hardware, _color, _storage, _ambient);
        await c.InitializeAsync();
        _hardware.Readback["one"] = 46;
        _hardware.SetBrightnessCalls.Clear();
        await c.SetDisplayModeAsync("one", AdaptationMode.Manual);
        Assert.Equal(46, c.Profiles["one"].CurrentBrightness);
        Assert.Equal(-8, c.Profiles["one"].UserOffset);
        Assert.Empty(_hardware.SetBrightnessCalls);
    }

    [Fact]
    public async Task ManualAdjustmentLeavesOtherDisplaysTrackingTheirOwnSchedule()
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
        Assert.Null(coordinator.GetScheduledKelvin("two"));
        Assert.Equal(CoordinatorState.SolarTracking, coordinator.GetDisplayState("two"));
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

    [Fact]
    public async Task FirstContactAndManualRescanObservePhysicalButtonsWithoutWritingHardwareOrGamma()
    {
        _hardware.Displays.Add(new DisplayIdentity { DisplayId = "screen", GdiDeviceName = "A", DdcSupported = true });
        _hardware.Displays.Add(new DisplayIdentity { DisplayId = "software", GdiDeviceName = "B" });
        _hardware.Readback["screen"] = 46;
        await _storage.SaveDisplayProfilesAsync([new DisplayProfile
            { DisplayId = "screen", HardwareDefaultBrightness = 54, UserOffset = 46, CurrentBrightness = 90 }]);
        using var c = new AdaptationCoordinator(_hardware, _color, _storage, _ambient);
        await c.InitializeAsync();
        Assert.Equal(46, c.Profiles["screen"].CurrentBrightness);
        Assert.Equal(100, c.Profiles["software"].CurrentBrightness);
        _hardware.Readback["screen"] = 38;
        await c.RefreshDisplaysAsync(true);
        await c.EvaluateSolarStepAsync();
        Assert.Equal(38, c.Profiles["screen"].CurrentBrightness);
        Assert.Empty(_hardware.SetBrightnessCalls);
        Assert.Empty(_color.AppliedRamps);
        Assert.Empty(_color.ResetCalls);
    }

    [Fact]
    public async Task RelativeHotkeyStartsAtThePhysicalButtonValueAndAbsoluteStillHonorsItsTarget()
    {
        _hardware.Displays.Add(new DisplayIdentity { DisplayId = "panel", GdiDeviceName = "A", WmiSupported = true });
        using var c = new AdaptationCoordinator(_hardware, _color, _storage, _ambient);
        await c.InitializeAsync();
        await c.SetManualBrightnessAsync("panel", 80);
        _hardware.Readback["panel"] = 36;
        await c.AdjustBrightnessAsync("panel", 5);
        Assert.Equal(41, c.Profiles["panel"].CurrentBrightness);
        Assert.Equal(("panel", 41), _hardware.SetBrightnessCalls.Last());
        _hardware.Readback["panel"] = 63;
        await c.SetManualBrightnessAsync("panel", 41);
        Assert.Equal(41, _hardware.Readback["panel"]);
    }

    [Fact]
    public async Task AnOldUnclaimedSoftwareEstimateIsNeverReappliedAsAUserChoice()
    {
        _hardware.Displays.Add(new DisplayIdentity { DisplayId = "panel", GdiDeviceName = "A" });
        await _storage.SaveDisplayProfilesAsync([new DisplayProfile
            { DisplayId = "panel", CurrentBrightness = 54, HardwareDefaultBrightness = 54, UserOffset = 0 }]);
        using var c = new AdaptationCoordinator(_hardware, _color, _storage, _ambient);
        await c.InitializeAsync();
        Assert.Equal(100, c.Profiles["panel"].CurrentBrightness);
        Assert.Empty(_color.AppliedRamps);
        await c.SetManualWhitePointAsync("panel", 4900);
        Assert.Equal(PaperWhiteMapper.BuildGammaRamp(4900, 1).Red, _color.AppliedRamps.Last().Ramp.Red);
    }

    [Fact]
    public async Task SolarTimerKeepsItsDeadlineDuringEditsToAnotherScreenAndUnchangedTicksDoNotWrite()
    {
        var timer = new RecordingTimeProvider();
        var now = new DateTime(2026, 6, 1, 23, 0, 0);
        _hardware.Displays.Add(new DisplayIdentity { DisplayId = "automatic", GdiDeviceName = "C", DdcSupported = true });
        _hardware.Displays.Add(new DisplayIdentity { DisplayId = "manual", GdiDeviceName = "D", DdcSupported = true });
        using var c = new AdaptationCoordinator(_hardware, _color, _storage, _ambient, () => now, timerProvider: timer);
        await c.InitializeAsync();
        await c.SetDisplayModeAsync("automatic", AdaptationMode.SolarSchedule);
        await c.SetManualBrightnessAsync("manual", 44);
        await c.SetManualWhitePointAsync("manual", 4800);
        await c.RefreshDisplaysAsync();
        await c.EvaluateSolarStepAsync();
        Assert.Single(_hardware.SetBrightnessCalls, x => x.DisplayId == "automatic");
        Assert.Equal((TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1)), Assert.Single(timer.Ticks.Changes));
        await c.SetDisplayModeAsync("automatic", AdaptationMode.Manual);
        Assert.Equal((Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan), timer.Ticks.Changes.Last());
    }

    [Fact]
    public async Task WeakIdentityOnlyAcceptsLiveExplicitChangesAndSuspendedOutputsReceiveNoCommands()
    {
        var strong = new DisplayIdentity { DisplayId = "strong", GdiDeviceName = "A", EdidModel = "same", SerialNumberHash = "123" };
        var weak = strong with { DisplayId = "UNK-port-A", SerialNumberHash = "", RequiresExplicitControl = true };
        await _storage.SaveDisplayProfilesAsync([new DisplayProfile { DisplayId = weak.DisplayId, BrightnessMode = AdaptationMode.SolarSchedule,
            PaperWhiteEnabled = true, ManualWhitePointKelvin = 3400, CurrentBrightness = 15, BrightnessManaged = true }]);
        _hardware.Displays.Add(strong);
        using var c = new AdaptationCoordinator(_hardware, _color, _storage, _ambient);
        await c.InitializeAsync();
        await c.SetManualBrightnessAsync("strong", 41);
        await c.SetManualWhitePointAsync("strong", 4900);
        _hardware.Displays[0] = weak;
        _color.AppliedRamps.Clear();
        await c.RefreshDisplaysAsync();
        await c.EvaluateSolarStepAsync();
        Assert.Equal(CoordinatorState.Manual, c.GetDisplayState(weak.DisplayId));
        Assert.False(c.Profiles[weak.DisplayId].PaperWhiteEnabled);
        Assert.Empty(_color.AppliedRamps);
        await Assert.ThrowsAsync<InvalidOperationException>(() => c.SetDisplayModeAsync(weak.DisplayId, AdaptationMode.SolarSchedule));
        await c.SetManualBrightnessAsync(weak.DisplayId, 27);
        Assert.Equal(PaperWhiteMapper.BuildSoftwareBrightnessRamp(27).Blue, _color.AppliedRamps.Single().Ramp.Blue);
        _hardware.Displays[0] = weak with { IsControlSuspended = true };
        _color.AppliedRamps.Clear();
        await c.RefreshDisplaysAsync();
        await c.SetManualBrightnessAsync(weak.DisplayId, 88);
        await c.SetManualWhitePointAsync(weak.DisplayId, 4800);
        Assert.Empty(_color.AppliedRamps);
        Assert.Equal(15, (await _storage.LoadDisplayProfilesAsync()).Single(p => p.DisplayId == weak.DisplayId).CurrentBrightness);
        _hardware.Displays[0] = strong;
        await c.RefreshDisplaysAsync();
        Assert.Equal(PaperWhiteMapper.BuildGammaRamp(4900, 1, 41).Blue, _color.AppliedRamps.Single().Ramp.Blue);
    }

    [Theory]
    [InlineData(false, false, 15)]
    [InlineData(true, true, 15)]
    [InlineData(true, false, 2)]
    public async Task ReportedAndPersistedBrightnessMatchTheAvailableProtocolMinimum(bool hardware, bool rejects, int expected)
    {
        _hardware.Displays.Add(new DisplayIdentity { DisplayId = "one", GdiDeviceName = "screen", DdcSupported = hardware });
        _hardware.RejectBrightness = rejects;
        using var c = new AdaptationCoordinator(_hardware, _color, _storage, _ambient);
        await c.InitializeAsync();
        await c.SetManualBrightnessAsync("one", 2);
        Assert.Equal(expected, c.Profiles["one"].CurrentBrightness);
        Assert.Equal(expected, (await _storage.LoadDisplayProfilesAsync()).Single().CurrentBrightness);
        if (!hardware || rejects)
            Assert.Equal(PaperWhiteMapper.BuildSoftwareBrightnessRamp(expected).Red, _color.AppliedRamps.Last().Ramp.Red);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnreadableOrDisconnectedDisplayCannotTransferDimmingToAnotherMonitor(bool unplugged)
    {
        var display = new DisplayIdentity { DisplayId = "serial1", GdiDeviceName = "A", DdcSupported = true };
        _hardware.Displays.Add(display);
        using var c = new AdaptationCoordinator(_hardware, _color, _storage, _ambient);
        await c.InitializeAsync();
        _hardware.RejectBrightness = true;
        if (unplugged) _hardware.Displays[0] = display with { DisplayId = "serial2" };
        else _hardware.Readback["serial1"] = null;
        await c.SetManualBrightnessAsync("serial1", 24);
        Assert.True(c.Profiles["serial1"].LastApplyFailed);
        Assert.Equal(65, c.Profiles["serial1"].CurrentBrightness);
        Assert.False(c.Profiles["serial1"].SoftwareBrightnessFallback);
        Assert.Empty(_color.AppliedRamps);
    }

    [Fact]
    public async Task ARejectedWhitePointNeitherRewritesUnchangedSolarBrightnessNorGetsClearedByAChangedBacklight()
    {
        var now = new DateTime(2026, 1, 1, 23, 0, 0);
        _hardware.Displays.Add(new DisplayIdentity { DisplayId = "one", GdiDeviceName = "screen", DdcSupported = true });
        using var c = new AdaptationCoordinator(_hardware, _color, _storage, _ambient, nowProvider: () => now);
        await c.InitializeAsync();
        await c.SetDisplayModeAsync("one", AdaptationMode.SolarSchedule);
        Assert.Single(_hardware.SetBrightnessCalls);
        _color.RejectRamp = true;
        await c.SetManualWhitePointAsync("one", 4900);
        await c.EvaluateSolarStepAsync();
        Assert.Single(_hardware.SetBrightnessCalls);
        Assert.True(c.Profiles["one"].LastApplyFailed);
        now = now.Date.AddHours(13);
        await c.EvaluateSolarStepAsync();
        Assert.Equal(2, _hardware.SetBrightnessCalls.Count);
        Assert.True(c.Profiles["one"].LastApplyFailed);
        await c.SetManualWhitePointAsync("one", null);
        Assert.False(c.Profiles["one"].LastApplyFailed);
    }

    [Fact]
    public async Task VerifiedNonCurrentTargetCannotReceiveAColorWriteEvenBeforeTopologyEvent()
    {
        _hardware.Displays.Add(new DisplayIdentity { DisplayId = "old", GdiDeviceName = "A" });
        using var c = new AdaptationCoordinator(_hardware, _color, _storage, _ambient);
        await c.InitializeAsync();
        _hardware.CurrentTarget = false;
        await c.SetManualWhitePointAsync("old", 4300);
        Assert.True(c.Profiles["old"].LastApplyFailed);
        Assert.Empty(_color.AppliedRamps);
    }

    private sealed class RecordingTimeProvider : TimeProvider
    {
        public RecordedTimer Ticks { get; } = new();
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => Ticks;
    }

    private sealed class RecordedTimer : ITimer
    {
        public List<(TimeSpan, TimeSpan)> Changes { get; } = [];
        public bool Change(TimeSpan dueTime, TimeSpan period) { Changes.Add((dueTime, period)); return true; }
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeDisplayHardwareService : IDisplayHardwareService
    {
        public event EventHandler? DisplayTopologyChanged
        {
            add { }
            remove { }
        }
        public bool RejectBrightness { get; set; }
        public bool CurrentTarget { get; set; } = true;
        public bool IsCurrentTarget(DisplayIdentity display) => CurrentTarget;
        public Dictionary<string, int?> Readback { get; } = [];
        public List<string> BrightnessReads { get; } = [];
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
        {
            BrightnessReads.Add(displayId);
            return Task.FromResult(Readback.GetValueOrDefault(displayId, 65));
        }

        public async Task<bool> SetBrightnessAsync(string displayId, int brightnessPercent, CancellationToken cancellationToken = default)
        {
            if (BeforeSet != null) await BeforeSet(brightnessPercent);
            SetBrightnessCalls.Add((displayId, brightnessPercent));
            if (!RejectBrightness) Readback[displayId] = brightnessPercent;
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
