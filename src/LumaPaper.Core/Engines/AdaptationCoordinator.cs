using LumaPaper.Core.Interfaces;
using LumaPaper.Core.Ipc;
using LumaPaper.Core.Models;

namespace LumaPaper.Core.Engines;

public enum CoordinatorState
{
    Manual,
    SolarTracking,
    ManualOverrideActive,
    EasingBackToSolar
}

public sealed class AdaptationCoordinator : IAdaptationSession, IDisposable
{
    private readonly IDisplayHardwareService _hardwareService;
    private readonly IColorCalibrationService _colorService;
    private readonly IProfileStorageService _storageService;
    private readonly IAmbientLightProvider _ambientLightProvider;
    private readonly SolarScheduleEngine _solarEngine = new();
    private readonly Func<DateTime> _nowProvider;
    private readonly TimeProvider _timerProvider;

    private readonly Dictionary<string, DisplayIdentity> _displays = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DisplayProfile> _profiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DisplayProfile> _transientProfiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<PaperWhiteProfile> _paperProfiles = [];
    private readonly Dictionary<string, GammaSample[]?> _nativeSamples = new(StringComparer.OrdinalIgnoreCase);
    private long _snapshotRevision;
    private AppConfig _config = new();

    private SynchronizationContext? _context;
    private int _ticking;
    private bool _initialized;
    private readonly SemaphoreSlim _stateLock = new(1, 1);
    private ITimer? _backgroundTimer;
    private bool _timerRunning;
    private bool _disposed;

    public CoordinatorState State => _displays.Values.Any(IsFollowingSchedule)
        ? CoordinatorState.SolarTracking : CoordinatorState.Manual;

    public CoordinatorState GetDisplayState(string displayId) =>
        !string.IsNullOrEmpty(displayId) && _displays.TryGetValue(displayId, out var display) && IsFollowingSchedule(display)
            ? CoordinatorState.SolarTracking : CoordinatorState.Manual;

    private bool IsFollowingSchedule(DisplayIdentity display) =>
        !display.IsControlSuspended && !display.RequiresExplicitControl &&
        _profiles.TryGetValue(display.DisplayId, out var profile) && profile.BrightnessMode == AdaptationMode.SolarSchedule;

    private DisplayProfile ProfileFor(string id) =>
        _transientProfiles.TryGetValue(id, out var profile) ? profile : _profiles[id];

    private readonly record struct StateLease(SemaphoreSlim Gate) : IDisposable
    {
        public void Dispose() => Gate.Release();
    }

    private async Task<StateLease> EnterStateAsync(CancellationToken cancellationToken)
    {
        await _stateLock.WaitAsync(cancellationToken);
        if (_disposed)
        {
            _stateLock.Release();
            throw new ObjectDisposedException(nameof(AdaptationCoordinator));
        }
        return new StateLease(_stateLock);
    }
    public AppConfig Config => _config;
    public IReadOnlyDictionary<string, DisplayIdentity> Displays => _displays;
    public IReadOnlyDictionary<string, DisplayProfile> Profiles
    {
        get
        {
            if (_transientProfiles.Count == 0) return _profiles;
            var view = new Dictionary<string, DisplayProfile>(_profiles, StringComparer.OrdinalIgnoreCase);
            foreach (var (id, profile) in _transientProfiles) view[id] = profile;
            return view;
        }
    }
    public IReadOnlyList<PaperWhiteProfile> PaperProfiles => _paperProfiles;

    public event EventHandler? StateChanged;
    public event EventHandler? DisplaysUpdated;

    public AdaptationCoordinator(
        IDisplayHardwareService hardwareService,
        IColorCalibrationService colorService,
        IProfileStorageService storageService,
        IAmbientLightProvider ambientLightProvider,
        Func<DateTime>? nowProvider = null,
        Func<DateTime>? utcNowProvider = null,
        TimeProvider? timerProvider = null)
    {
        _hardwareService = hardwareService;
        _colorService = colorService;
        _storageService = storageService;
        _ambientLightProvider = ambientLightProvider;
        _nowProvider = nowProvider ?? (() => DateTime.Now);
        _timerProvider = timerProvider ?? TimeProvider.System;

        _hardwareService.DisplayTopologyChanged += OnDisplayTopologyChanged;
        _ambientLightProvider.LightChanged += OnAmbientLightChanged;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        using var lease = await EnterStateAsync(cancellationToken);
        if (_initialized) return;
        _context = SynchronizationContext.Current;
        _config = await _storageService.LoadAppConfigAsync(cancellationToken);
        var savedProfiles = await _storageService.LoadDisplayProfilesAsync(cancellationToken);
        foreach (var profile in savedProfiles)
        {
            if (profile.BrightnessMode is null)
            {
                profile.BrightnessMode = _config.ActiveMode == AdaptationMode.SolarSchedule
                    ? AdaptationMode.SolarSchedule : AdaptationMode.Manual;
                profile.BrightnessManaged = profile.UserOffset != 0;
            }
            _profiles[profile.DisplayId] = profile;
        }

        _paperProfiles.Clear();
        _paperProfiles.AddRange(await _storageService.LoadPaperProfilesAsync(cancellationToken));
        var paperIds = _paperProfiles.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var profile in _profiles.Values)
            if (!paperIds.Contains(profile.ActivePaperProfileId) && _paperProfiles.Count > 0)
                profile.ActivePaperProfileId = _paperProfiles[0].Id;

        await RefreshDisplaysCoreAsync(cancellationToken);
        if (_disposed) return;
        _initialized = true;
        _backgroundTimer = _timerProvider.CreateTimer(OnBackgroundTick, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        ScheduleNextTick();
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task RefreshDisplaysAsync(bool applyDefaults = false, CancellationToken cancellationToken = default)
    {
        using var lease = await EnterStateAsync(cancellationToken);
        // The old applyDefaults flag must not reapply an estimated brightness to a live screen.
        await RefreshDisplaysCoreAsync(cancellationToken);
    }

    private async Task RefreshDisplaysCoreAsync(CancellationToken cancellationToken)
    {
        var enumerated = await _hardwareService.EnumerateDisplaysAsync(cancellationToken);
        _nativeSamples.Clear();
        var present = enumerated.Select(d => d.DisplayId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var id in _displays.Keys.Where(id => !present.Contains(id)).ToArray())
        {
            _displays.Remove(id);
            _transientProfiles.Remove(id);
        }

        foreach (var detected in enumerated)
        {
            var id = detected.DisplayId;
            _displays.TryGetValue(id, out var prior);
            var display = detected;
            bool temporary = display.IsControlSuspended || display.RequiresExplicitControl;
            bool attached = prior is null || prior.GdiDeviceName != display.GdiDeviceName ||
                prior.IsControlSuspended != display.IsControlSuspended || prior.RequiresExplicitControl != display.RequiresExplicitControl ||
                prior.IsHdrActive != display.IsHdrActive || prior.DdcSupported != display.DdcSupported || prior.WmiSupported != display.WmiSupported;
            var profiles = temporary ? _transientProfiles : _profiles;
            if (!temporary)
            {
                _transientProfiles.Remove(id);
                if (!profiles.ContainsKey(id) && display.SerialNumberHash.Length > 0)
                {
                    var legacyId = display.GdiDeviceName.Replace('\\', '_').TrimStart('_');
                    if (profiles.TryGetValue(legacyId, out var legacy) && !present.Contains(legacyId) &&
                        legacy.SerialNumberHash == display.SerialNumberHash && legacy.EdidModel == display.EdidModel &&
                        enumerated.Count(d => d.SerialNumberHash == display.SerialNumberHash && d.EdidModel == display.EdidModel) == 1)
                    {
                        profiles.Remove(legacyId);
                        legacy.DisplayId = id;
                        profiles[id] = legacy;
                    }
                }
            }
            if (!profiles.TryGetValue(id, out var profile) || (temporary && attached))
            {
                profile = new DisplayProfile
                {
                    DisplayId = id, BrightnessMode = AdaptationMode.Manual,
                    HardwareDefaultBrightness = BaselineCalculator.ComputeDefaultBrightness(display.IsLaptop,
                        display.MaxLuminanceNits, display.IsHdrCapable),
                    CurrentBrightness = 100,
                    ActivePaperProfileId = _paperProfiles.FirstOrDefault()?.Id ?? "prof-warm-lamp-01"
                };
                profiles[id] = profile;
            }
            bool formerlyHardware = profile.DdcSupported || profile.WmiSupported;
            profile.GdiDeviceName = display.GdiDeviceName;
            profile.EdidModel = display.EdidModel;
            profile.SerialNumberHash = display.SerialNumberHash;
            profile.DdcSupported = display.DdcSupported;
            profile.WmiSupported = display.WmiSupported;
            profile.HdrActive = display.IsHdrActive;

            var canWriteBacklight = display.DdcSupported || display.WmiSupported;
            if (profile.SoftwareBrightnessFallback && canWriteBacklight)
                display = display with { HardwareWriteRejected = true };
            _displays[id] = display;
            if (display.IsControlSuspended) continue;

            bool automatic = IsFollowingSchedule(display);
            if (!automatic && display.ActiveProtocol == BrightnessProtocol.SoftwareGamma)
            {
                if (formerlyHardware && !profile.SoftwareBrightnessFallback) profile.BrightnessManaged = false;
                profile.CurrentBrightness = profile.BrightnessManaged
                    ? Math.Max(PaperWhiteMapper.MinSoftwareBrightness, profile.CurrentBrightness) : 100;
                profile.UserOffset = profile.CurrentBrightness - profile.HardwareDefaultBrightness;
            }
            // On a hardware-controlled screen, the monitor's own buttons also change brightness.
            // Merely opening or re-enumerating the screen must never reassert a stale value.
            if (!automatic && display.ActiveProtocol is BrightnessProtocol.DdcCi or BrightnessProtocol.Wmi)
            {
                var actual = await ReadLiveBacklightAsync(display, cancellationToken);
                if (actual is int brightness)
                {
                    profile.CurrentBrightness = Math.Clamp(brightness, 0, 100);
                    profile.UserOffset = profile.CurrentBrightness - profile.HardwareDefaultBrightness;
                }
            }
            if (!attached || temporary) continue;
            if (automatic)
            {
                await ApplyScheduledBrightnessAsync(display, profile, _nowProvider(), force: true);
                if (profile.PaperWhiteEnabled && _displays[id].ActiveProtocol is BrightnessProtocol.DdcCi or BrightnessProtocol.Wmi)
                    ApplyColor(display, profile);
            }
            else if (profile.PaperWhiteEnabled || (profile.BrightnessManaged && display.ActiveProtocol == BrightnessProtocol.SoftwareGamma))
            {
                ApplyColor(display, profile);
            }
            else if (prior?.ActiveProtocol == BrightnessProtocol.SoftwareGamma && display.ActiveProtocol != BrightnessProtocol.SoftwareGamma)
                ApplyColor(display, profile);
        }

        await _storageService.SaveDisplayProfilesAsync(_profiles.Values, cancellationToken);
        ScheduleNextTick();
        DisplaysUpdated?.Invoke(this, EventArgs.Empty);
    }

    public async Task SetManualBrightnessAsync(string displayId, int brightnessPercent, CancellationToken cancellationToken = default)
    {
        using var lease = await EnterStateAsync(cancellationToken);
        await SetManualBrightnessCoreAsync(displayId, brightnessPercent);
    }

    private async Task SetManualBrightnessCoreAsync(string displayId, int brightnessPercent)
    {
        if (!_displays.TryGetValue(displayId, out var display) || display.IsControlSuspended) return;
        var profile = ProfileFor(displayId);
        var minimum = display.ActiveProtocol == BrightnessProtocol.SoftwareGamma ? PaperWhiteMapper.MinSoftwareBrightness : 0;
        var clamped = Math.Clamp(brightnessPercent, minimum, 100);
        if (profile.CurrentBrightness == clamped && await ReadLiveBacklightAsync(display) is int actual)
            profile.CurrentBrightness = actual;
        bool apply = profile.CurrentBrightness != clamped || !profile.BrightnessManaged || profile.BrightnessApplyFailed;
        int before = profile.CurrentBrightness;
        bool managedBefore = profile.BrightnessManaged;
        profile.BrightnessMode = AdaptationMode.Manual;
        profile.BrightnessManaged = true;
        profile.CurrentBrightness = clamped;
        if (apply && !await ApplyBrightnessAsync(display, profile))
        {
            profile.CurrentBrightness = before;
            profile.BrightnessManaged = managedBefore;
        }
        profile.UserOffset = profile.CurrentBrightness - profile.HardwareDefaultBrightness;
        await SaveDisplayChangeAsync(display);
    }

    public async Task AdjustBrightnessAsync(string displayId, int deltaPercent, CancellationToken cancellationToken = default)
    {
        using var lease = await EnterStateAsync(cancellationToken);
        if (!_displays.TryGetValue(displayId, out var display) || display.IsControlSuspended) return;
        var profile = ProfileFor(displayId);
        if (await ReadLiveBacklightAsync(display, cancellationToken) is int actual)
            profile.CurrentBrightness = actual;
        await SetManualBrightnessCoreAsync(displayId, (int)Math.Clamp((long)profile.CurrentBrightness + deltaPercent, 0L, 100L));
    }

    private async Task<int?> ReadLiveBacklightAsync(DisplayIdentity display, CancellationToken token = default)
    {
        if (display.ActiveProtocol is not (BrightnessProtocol.DdcCi or BrightnessProtocol.Wmi) ||
            !_hardwareService.IsCurrentTarget(display)) return null;
        var actual = await _hardwareService.GetBrightnessAsync(display.DisplayId, token);
        return actual is >= 0 and <= 100 ? actual : null;
    }

    public async Task ResetToHardwareDefaultAsync(string displayId, CancellationToken cancellationToken = default)
    {
        using var lease = await EnterStateAsync(cancellationToken);
        if (_displays.ContainsKey(displayId))
            await SetManualBrightnessCoreAsync(displayId, ProfileFor(displayId).HardwareDefaultBrightness);
    }

    // Legacy clients used one mode button for all connected displays.
    public async Task SetAdaptationModeAsync(AdaptationMode mode, CancellationToken cancellationToken = default)
    {
        ValidateMode(mode);
        using var lease = await EnterStateAsync(cancellationToken);
        var config = _config.Copy();
        config.ActiveMode = mode;
        await _storageService.SaveAppConfigAsync(config, cancellationToken);
        _config = config;
        foreach (var display in _displays.Values.ToArray())
            if (!display.IsControlSuspended && !display.RequiresExplicitControl)
                await ChangeDisplayModeAsync(display, mode);
        await _storageService.SaveDisplayProfilesAsync(_profiles.Values, CancellationToken.None);
        ScheduleNextTick();
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task SetDisplayModeAsync(string displayId, AdaptationMode mode, CancellationToken cancellationToken = default)
    {
        ValidateMode(mode);
        using var lease = await EnterStateAsync(cancellationToken);
        if (!_displays.TryGetValue(displayId, out var display) || display.IsControlSuspended) return;
        if (display.RequiresExplicitControl && mode == AdaptationMode.SolarSchedule)
            throw new InvalidOperationException("A stable display identity is required for automatic brightness.");
        await ChangeDisplayModeAsync(display, mode);
        await SaveDisplayChangeAsync(display);
    }

    private static void ValidateMode(AdaptationMode mode)
    {
        if (mode is not (AdaptationMode.Manual or AdaptationMode.SolarSchedule))
            throw new ArgumentOutOfRangeException(nameof(mode));
    }

    private async Task ChangeDisplayModeAsync(DisplayIdentity display, AdaptationMode mode)
    {
        var profile = ProfileFor(display.DisplayId);
        if (profile.BrightnessMode == mode) return;
        profile.BrightnessMode = mode;
        profile.BrightnessManaged = true;
        if (mode == AdaptationMode.SolarSchedule)
            await ApplyScheduledBrightnessAsync(display, profile, _nowProvider(), force: true);
        else
        {
            if (await ReadLiveBacklightAsync(display) is int actual)
                profile.CurrentBrightness = actual;
            profile.UserOffset = profile.CurrentBrightness - profile.HardwareDefaultBrightness;
        }
    }

    public async Task SetPaperWhiteAsync(string displayId, bool enabled, string? paperProfileId = null, CancellationToken cancellationToken = default)
    {
        using var lease = await EnterStateAsync(cancellationToken);
        if (!_displays.TryGetValue(displayId, out var display) || display.IsControlSuspended) return;
        var profile = ProfileFor(displayId);
        if (!string.IsNullOrWhiteSpace(paperProfileId))
        {
            if (!_paperProfiles.Any(p => p.Id == paperProfileId))
                throw new ArgumentException("The selected paper profile is no longer available.", nameof(paperProfileId));
            profile.ActivePaperProfileId = paperProfileId;
            profile.ManualWhitePointKelvin = null;
        }
        profile.PaperWhiteEnabled = enabled;
        ApplyColor(display, profile);
        await SaveDisplayChangeAsync(display);
    }

    public async Task SetManualWhitePointAsync(string displayId, int? kelvin, CancellationToken cancellationToken = default)
    {
        if (kelvin is < PaperWhiteMapper.MinKelvin or > PaperWhiteMapper.MaxKelvin)
            throw new ArgumentOutOfRangeException(nameof(kelvin));
        using var lease = await EnterStateAsync(cancellationToken);
        if (!_displays.TryGetValue(displayId, out var display) || display.IsControlSuspended) return;
        var profile = ProfileFor(displayId);
        if (kelvin.HasValue) profile.ManualWhitePointKelvin = kelvin;
        profile.PaperWhiteEnabled = kelvin.HasValue;
        ApplyColor(display, profile);
        await SaveDisplayChangeAsync(display);
    }

    private async Task SaveDisplayChangeAsync(DisplayIdentity display)
    {
        if (!display.RequiresExplicitControl)
            await _storageService.SaveDisplayProfilesAsync(_profiles.Values, CancellationToken.None);
        ScheduleNextTick();
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task SavePaperProfileAsync(PaperWhiteProfile profile, CancellationToken cancellationToken = default)
    {
        using var lease = await EnterStateAsync(cancellationToken);
        var next = _paperProfiles.ToList();
        int existingIndex = next.FindIndex(p => p.Id == profile.Id);
        if (profile.IsBuiltIn || (existingIndex >= 0 && next[existingIndex].IsBuiltIn))
            throw new InvalidOperationException("Built-in paper profiles cannot be overwritten.");
        if (existingIndex >= 0) next[existingIndex] = profile;
        else next.Add(profile);
        await _storageService.SavePaperProfilesAsync(next, cancellationToken);
        _paperProfiles.Clear();
        _paperProfiles.AddRange(next);
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task<bool> DeletePaperProfileAsync(string profileId, CancellationToken cancellationToken = default)
    {
        using var lease = await EnterStateAsync(cancellationToken);
        var profile = _paperProfiles.FirstOrDefault(p => p.Id == profileId);
        if (profile is null || profile.IsBuiltIn || _profiles.Values.Any(p => p.PaperWhiteEnabled && p.ActivePaperProfileId == profileId))
            return false;
        var remaining = _paperProfiles.Where(p => p.Id != profileId).ToList();
        if (remaining.Count == 0) remaining = PaperWhiteProfileCatalog.CreateDefaults();
        var fallback = remaining[0].Id;
        var affected = _profiles.Values.Where(p => p.ActivePaperProfileId == profileId).ToArray();
        if (affected.Length > 0)
        {
            foreach (var display in affected) display.ActivePaperProfileId = fallback;
            try { await _storageService.SaveDisplayProfilesAsync(_profiles.Values, cancellationToken); }
            catch
            {
                foreach (var display in affected) display.ActivePaperProfileId = profileId;
                throw;
            }
        }
        await _storageService.SavePaperProfilesAsync(remaining, cancellationToken);
        _paperProfiles.Clear();
        _paperProfiles.AddRange(remaining);
        StateChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public async Task SaveConfigAsync(AppConfig config, CancellationToken cancellationToken = default)
    {
        using var lease = await EnterStateAsync(cancellationToken);
        var settings = config.Copy();
        settings.ActiveMode = _config.ActiveMode;
        await SaveConfigCoreAsync(settings, cancellationToken);
    }

    private async Task SaveConfigCoreAsync(AppConfig config, CancellationToken cancellationToken)
    {
        await _storageService.SaveAppConfigAsync(config, cancellationToken);
        _config = config;
        ScheduleNextTick();
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task SetLanguageAsync(string language, CancellationToken cancellationToken = default)
    {
        using var lease = await EnterStateAsync(cancellationToken);
        var config = _config.Copy();
        config.Language = language;
        await SaveConfigCoreAsync(config, cancellationToken);
    }

    public async Task SetScheduleAsync(TimeOnly sunrise, TimeOnly sunset, int cooldownMinutes, CancellationToken cancellationToken = default)
    {
        if (sunset.ToTimeSpan() - sunrise.ToTimeSpan() <
            TimeSpan.FromMinutes(SolarScheduleEngine.SunriseWindowMinutes + SolarScheduleEngine.SunsetWindowMinutes))
            throw new ArgumentException("Sunset must follow both solar transition windows.");
        if (cooldownMinutes is < 1 or > 1440) throw new ArgumentOutOfRangeException(nameof(cooldownMinutes));
        using var lease = await EnterStateAsync(cancellationToken);
        var config = _config.Copy();
        config.SolarLocation.UseAutomaticCoordinates = false;
        config.SolarLocation.ManualSunrise = sunrise;
        config.SolarLocation.ManualSunset = sunset;
        config.OverrideCooldownMinutes = cooldownMinutes;
        await SaveConfigCoreAsync(config, cancellationToken);
        await EvaluateSolarStepCoreAsync(CancellationToken.None);
    }

    public IReadOnlyList<GammaSample>? GetNativeGammaSamples(string displayId)
    {
        if (!_displays.TryGetValue(displayId, out var display) || display.IsControlSuspended ||
            display.RequiresExplicitControl || display.IsHdrActive || !_hardwareService.IsCurrentTarget(display)) return null;
        var original = _colorService.GetNativeSnapshot(display.GdiDeviceName);
        if (original is null) return null;
        return Array.ConvertAll(new[] { 64, 128, 192, 255 },
            i => new GammaSample(i, original.Red[i], original.Green[i], original.Blue[i]));
    }

    internal async Task<SessionSnapshot> CaptureSnapshotAsync(CancellationToken cancellationToken)
    {
        using var lease = await EnterStateAsync(cancellationToken);
        var screens = new List<ScreenRuntime>(_displays.Count);
        foreach (var (id, display) in _displays)
        {
            var profile = ProfileFor(id);
            GammaSample[]? samples = null;
            if (!display.IsControlSuspended && !display.RequiresExplicitControl && !profile.HdrActive && !profile.PaperWhiteEnabled &&
                display.ActiveProtocol != BrightnessProtocol.SoftwareGamma && !_nativeSamples.TryGetValue(id, out samples))
                _nativeSamples[id] = samples = GetNativeGammaSamples(id)?.ToArray();
            screens.Add(new(id, GetDisplayState(id), null, profile.LastApplyFailed, samples));
        }
        return new(++_snapshotRevision, _config.Copy(), State, _displays.Values.ToArray(),
            Profiles.Values.Select(p => p.Copy()).ToArray(), _paperProfiles.Select(p => p.Copy()).ToArray(), screens.ToArray());
    }

    public async Task EvaluateSolarStepAsync(CancellationToken cancellationToken = default)
    {
        using var lease = await EnterStateAsync(cancellationToken);
        await EvaluateSolarStepCoreAsync(cancellationToken);
    }

    private async Task EvaluateSolarStepCoreAsync(CancellationToken cancellationToken)
    {
        var now = _nowProvider();
        foreach (var display in _displays.Values.ToArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsFollowingSchedule(display))
                await ApplyScheduledBrightnessAsync(display, ProfileFor(display.DisplayId), now, force: false);
        }
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task ApplyScheduledBrightnessAsync(DisplayIdentity display, DisplayProfile profile, DateTime now, bool force)
    {
        var target = _solarEngine.Evaluate(now, _config.SolarLocation, profile.HardwareDefaultBrightness).TargetBrightness;
        if (display.ActiveProtocol == BrightnessProtocol.SoftwareGamma)
            target = Math.Max(target, PaperWhiteMapper.MinSoftwareBrightness);
        if (force && await ReadLiveBacklightAsync(display) == target)
        {
            profile.CurrentBrightness = target;
            profile.RecordBrightnessResult(true);
            return;
        }
        if (!force && profile.CurrentBrightness == target && !profile.BrightnessApplyFailed) return;
        int before = profile.CurrentBrightness;
        profile.CurrentBrightness = target;
        if (!await ApplyBrightnessAsync(display, profile))
        {
            profile.CurrentBrightness = before;
            return;
        }
    }

    // The solar schedule controls only brightness. Kept for older UI clients.
    public int? GetScheduledKelvin(string displayId) => null;

    private async Task<bool> ApplyBrightnessAsync(DisplayIdentity display, DisplayProfile profile)
    {
        if (display.ActiveProtocol == BrightnessProtocol.Unavailable || !_hardwareService.IsCurrentTarget(display))
        {
            return profile.RecordBrightnessResult(false);
        }
        if (display.ActiveProtocol != BrightnessProtocol.SoftwareGamma)
        {
            if (await _hardwareService.SetBrightnessAsync(display.DisplayId, profile.CurrentBrightness, CancellationToken.None))
            {
                return profile.RecordBrightnessResult(true);
            }
            // A disappeared physical target or an unreadable bus is not a verified write rejection.
            var candidates = await _hardwareService.EnumerateDisplaysAsync();
            var confirmed = candidates.FirstOrDefault(d => d.DisplayId.Equals(display.DisplayId, StringComparison.OrdinalIgnoreCase) &&
                d.GdiDeviceName == display.GdiDeviceName && d.RequiresExplicitControl == display.RequiresExplicitControl &&
                !d.IsControlSuspended && (d.DdcSupported || d.WmiSupported));
            if (_disposed || confirmed is null || !_hardwareService.IsCurrentTarget(confirmed) ||
                await _hardwareService.GetBrightnessAsync(display.DisplayId) is not int readback)
            {
                return profile.RecordBrightnessResult(false);
            }
            if (readback == profile.CurrentBrightness)
            {
                return profile.RecordBrightnessResult(true);
            }
            display = display with { HardwareWriteRejected = true };
            _displays[display.DisplayId] = display;
            profile.SoftwareBrightnessFallback = true;
            profile.CurrentBrightness = Math.Max(profile.CurrentBrightness, PaperWhiteMapper.MinSoftwareBrightness);
        }
        return profile.RecordBrightnessResult(ApplyColor(display, profile));
    }

    private bool ApplyColor(DisplayIdentity display, DisplayProfile profile)
    {
        if (_disposed || display.IsControlSuspended || !_hardwareService.IsCurrentTarget(display))
        {
            return profile.RecordWhitePointResult(false);
        }
        profile.HdrActive = display.IsHdrActive || _colorService.IsHdrActive(display.GdiDeviceName);
        if (profile.HdrActive)
        {
            return profile.RecordWhitePointResult(false);
        }
        bool software = display.ActiveProtocol == BrightnessProtocol.SoftwareGamma;
        int brightness = software && (profile.BrightnessManaged || IsFollowingSchedule(display)) ? profile.CurrentBrightness : 100;
        if (profile.PaperWhiteEnabled)
        {
            int kelvin = profile.ManualWhitePointKelvin
                ?? _paperProfiles.FirstOrDefault(p => p.Id == profile.ActivePaperProfileId)?.Kelvin
                ?? SolarScheduleEngine.DefaultDayKelvin;
            var ramp = PaperWhiteMapper.BuildGammaRamp(kelvin, 1, software ? brightness : null);
            return profile.RecordWhitePointResult(_colorService.ApplyDimmingRamp(display.GdiDeviceName, ramp));
        }
        else if (software && brightness < 100)
            return profile.RecordWhitePointResult(_colorService.ApplyDimmingRamp(display.GdiDeviceName, PaperWhiteMapper.BuildSoftwareBrightnessRamp(brightness)));
        else
            return profile.RecordWhitePointResult(_colorService.ResetToNative(display.GdiDeviceName));
    }

    private void OnBackgroundTick(object? state) => Dispatch(async () =>
    {
        if (_disposed || Interlocked.Exchange(ref _ticking, 1) != 0) return;
        try
        {
            using var lease = await EnterStateAsync(CancellationToken.None);
            await EvaluateSolarStepCoreAsync(CancellationToken.None);
        }
        finally { Interlocked.Exchange(ref _ticking, 0); }
    });

    private void ScheduleNextTick()
    {
        if (_disposed || _backgroundTimer is null) return;
        bool automatic = State == CoordinatorState.SolarTracking;
        if (_timerRunning == automatic) return;
        var interval = automatic ? TimeSpan.FromMinutes(1) : Timeout.InfiniteTimeSpan;
        _backgroundTimer.Change(interval, interval);
        _timerRunning = automatic;
    }

    private void OnDisplayTopologyChanged(object? sender, EventArgs e) => Dispatch(async () =>
    {
        if (_initialized && !_disposed) await RefreshDisplaysAsync();
    });

    private void Dispatch(Func<Task> action)
    {
        async void Run(object? _)
        {
            if (_disposed) return;
            try { await action(); }
            catch (Exception e) { System.Diagnostics.Trace.WriteLine(e); }
        }
        if (_context is not null) _context.Post(Run, null);
        else Run(null);
    }

    private void OnAmbientLightChanged(object? sender, AmbientLightReading e)
    {
        // Reserved for v1.1 ambient light sensor integration
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _backgroundTimer?.Dispose();
        _hardwareService.DisplayTopologyChanged -= OnDisplayTopologyChanged;
        _ambientLightProvider.LightChanged -= OnAmbientLightChanged;
    }
}
