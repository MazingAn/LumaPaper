using System.Collections.Concurrent;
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
    private readonly Func<DateTime> _utcNowProvider;

    private readonly Dictionary<string, DisplayIdentity> _displays = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DisplayProfile> _profiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<PaperWhiteProfile> _paperProfiles = [];
    private readonly Dictionary<string, GammaSample[]?> _nativeSamples = new(StringComparer.OrdinalIgnoreCase);
    private long _snapshotRevision;
    private AppConfig _config = new();

    private SynchronizationContext? _context;
    private int _ticking;
    private bool _initialized;
    private readonly SemaphoreSlim _stateLock = new(1, 1);
    private Timer? _backgroundTimer;
    private sealed record SolarOverride(DateTime ExpiresAtUtc, int Brightness, bool Easing = false);
    private readonly ConcurrentDictionary<string, SolarOverride> _overrides = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    public const int EaseBackDurationSeconds = 120;

    public CoordinatorState State => _config.ActiveMode != AdaptationMode.SolarSchedule ? CoordinatorState.Manual
        : _overrides.Values.Any(o => !o.Easing) ? CoordinatorState.ManualOverrideActive
        : !_overrides.IsEmpty ? CoordinatorState.EasingBackToSolar : CoordinatorState.SolarTracking;

    public CoordinatorState GetDisplayState(string displayId)
    {
        if (_config.ActiveMode != AdaptationMode.SolarSchedule) return CoordinatorState.Manual;
        if (string.IsNullOrEmpty(displayId) || !_overrides.TryGetValue(displayId, out var active))
            return CoordinatorState.SolarTracking;
        return active.Easing ? CoordinatorState.EasingBackToSolar : CoordinatorState.ManualOverrideActive;
    }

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
    public IReadOnlyDictionary<string, DisplayProfile> Profiles => _profiles;
    public IReadOnlyList<PaperWhiteProfile> PaperProfiles => _paperProfiles;

    public event EventHandler? StateChanged;
    public event EventHandler? DisplaysUpdated;

    public AdaptationCoordinator(
        IDisplayHardwareService hardwareService,
        IColorCalibrationService colorService,
        IProfileStorageService storageService,
        IAmbientLightProvider ambientLightProvider,
        Func<DateTime>? nowProvider = null,
        Func<DateTime>? utcNowProvider = null)
    {
        _hardwareService = hardwareService;
        _colorService = colorService;
        _storageService = storageService;
        _ambientLightProvider = ambientLightProvider;
        _nowProvider = nowProvider ?? (() => DateTime.Now);
        _utcNowProvider = utcNowProvider ?? (() => DateTime.UtcNow);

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
            _profiles[profile.DisplayId] = profile;
        }

        _paperProfiles.Clear();
        _paperProfiles.AddRange(await _storageService.LoadPaperProfilesAsync(cancellationToken));
        var paperIds = _paperProfiles.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var profile in _profiles.Values)
            if (!paperIds.Contains(profile.ActivePaperProfileId) && _paperProfiles.Count > 0)
                profile.ActivePaperProfileId = _paperProfiles[0].Id;

        await RefreshDisplaysCoreAsync(applyDefaults: true, cancellationToken);
        if (_disposed) return;
        _initialized = true;
        _backgroundTimer = new Timer(OnBackgroundTick);
        ScheduleNextTick();
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task RefreshDisplaysAsync(bool applyDefaults = false, CancellationToken cancellationToken = default)
    {
        using var lease = await EnterStateAsync(cancellationToken);
        await RefreshDisplaysCoreAsync(applyDefaults, cancellationToken);
    }

    private async Task RefreshDisplaysCoreAsync(bool applyDefaults, CancellationToken cancellationToken)
    {
        var enumerated = await _hardwareService.EnumerateDisplaysAsync(cancellationToken);
        _nativeSamples.Clear();
        var present = enumerated.Select(d => d.DisplayId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (string missing in _displays.Keys.Where(id => !present.Contains(id)).ToArray())
        {
            _displays.Remove(missing);
            _overrides.TryRemove(missing, out _);
        }

        foreach (var detected in enumerated)
        {
            var display = !applyDefaults && _displays.TryGetValue(detected.DisplayId, out var previous)
                         && previous.HardwareWriteRejected && previous.GdiDeviceName == detected.GdiDeviceName
                ? detected with { HardwareWriteRejected = true }
                : detected;
            _displays[display.DisplayId] = display;
            bool isNew = !_profiles.TryGetValue(display.DisplayId, out var profile);
            // Older releases keyed a screen without a serial number by its GDI name.
            if (isNew && display.SerialNumberHash.Length == 0)
            {
                string legacyId = display.GdiDeviceName.Replace('\\', '_').TrimStart('_');
                if (_profiles.TryGetValue(legacyId, out var legacy) && legacy.EdidModel == display.EdidModel &&
                    legacy.GdiDeviceName == display.GdiDeviceName && !present.Contains(legacyId))
                {
                    _profiles.Remove(legacyId);
                    legacy.DisplayId = display.DisplayId;
                    _profiles[display.DisplayId] = profile = legacy;
                    isNew = false;
                }
            }
            if (isNew || profile is null)
            {
                int defaultBrightness = BaselineCalculator.ComputeDefaultBrightness(
                    display.IsLaptop,
                    display.MaxLuminanceNits,
                    display.IsHdrCapable);

                profile = new DisplayProfile
                {
                    DisplayId = display.DisplayId,
                    GdiDeviceName = display.GdiDeviceName,
                    EdidModel = display.EdidModel,
                    SerialNumberHash = display.SerialNumberHash,
                    DdcSupported = display.DdcSupported,
                    WmiSupported = display.WmiSupported,
                    HdrActive = display.IsHdrActive,
                    HardwareDefaultBrightness = defaultBrightness,
                    CurrentBrightness = defaultBrightness,
                    PaperWhiteEnabled = false,
                    ActivePaperProfileId = _paperProfiles.FirstOrDefault()?.Id ?? "prof-warm-lamp-01"
                };
                _profiles[display.DisplayId] = profile;
            }
            else
            {
                profile.GdiDeviceName = display.GdiDeviceName;
                profile.DdcSupported = display.DdcSupported;
                profile.WmiSupported = display.WmiSupported;
                profile.HdrActive = display.IsHdrActive;
            }

            if (applyDefaults)
            {
                if (_config.ActiveMode == AdaptationMode.SolarSchedule)
                    UpdateSolarBrightness(profile, _nowProvider(), _utcNowProvider());
                await ApplyDisplayStateAsync(display, profile, cancellationToken);
            }
        }

        await _storageService.SaveDisplayProfilesAsync(_profiles.Values, cancellationToken);
        DisplaysUpdated?.Invoke(this, EventArgs.Empty);
    }

    public async Task SetManualBrightnessAsync(string displayId, int brightnessPercent, CancellationToken cancellationToken = default)
    {
        using var lease = await EnterStateAsync(cancellationToken);
        await SetManualBrightnessCoreAsync(displayId, brightnessPercent);
    }

    private async Task SetManualBrightnessCoreAsync(string displayId, int brightnessPercent)
    {
        if (!_displays.TryGetValue(displayId, out var display) || !_profiles.TryGetValue(displayId, out var profile))
        {
            return;
        }

        int clamped = Math.Clamp(brightnessPercent, 0, 100);
        profile.CurrentBrightness = clamped;
        profile.UserOffset = clamped - profile.HardwareDefaultBrightness;

        if (_config.ActiveMode == AdaptationMode.SolarSchedule)
        {
            _overrides[displayId] = new SolarOverride(
                _utcNowProvider().AddMinutes(Math.Clamp(_config.OverrideCooldownMinutes, 1, 1440)), clamped);
            ScheduleNextTick();
        }

        // Once a hardware change begins, finish saving its matching profile even if its caller is cancelled.
        await ApplyDisplayStateAsync(display, profile, CancellationToken.None);
        await _storageService.SaveDisplayProfilesAsync(_profiles.Values, CancellationToken.None);
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task AdjustBrightnessAsync(string displayId, int deltaPercent, CancellationToken cancellationToken = default)
    {
        using var lease = await EnterStateAsync(cancellationToken);
        if (_profiles.TryGetValue(displayId, out var profile))
            await SetManualBrightnessCoreAsync(displayId, profile.CurrentBrightness + deltaPercent);
    }

    public async Task ResetToHardwareDefaultAsync(string displayId, CancellationToken cancellationToken = default)
    {
        using var lease = await EnterStateAsync(cancellationToken);
        if (_profiles.TryGetValue(displayId, out var profile))
            await SetManualBrightnessCoreAsync(displayId, profile.HardwareDefaultBrightness);
    }

    public async Task SetAdaptationModeAsync(AdaptationMode mode, CancellationToken cancellationToken = default)
    {
        using var lease = await EnterStateAsync(cancellationToken);
        var previousMode = _config.ActiveMode;
        _config.ActiveMode = mode;
        try { await _storageService.SaveAppConfigAsync(_config, cancellationToken); }
        catch
        {
            _config.ActiveMode = previousMode;
            throw;
        }
        _overrides.Clear();
        ScheduleNextTick();

        if (mode == AdaptationMode.SolarSchedule)
        {
            await EvaluateSolarStepCoreAsync(CancellationToken.None);
            return;
        }
        if (previousMode == AdaptationMode.SolarSchedule)
        {
            foreach (var profile in _profiles.Values)
                profile.CurrentBrightness = Math.Clamp(profile.HardwareDefaultBrightness + profile.UserOffset, 0, 100);
            await _storageService.SaveDisplayProfilesAsync(_profiles.Values, CancellationToken.None);
            foreach (var display in _displays.Values.ToArray())
                await ApplyDisplayStateAsync(display, _profiles[display.DisplayId], CancellationToken.None);
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task SetPaperWhiteAsync(string displayId, bool enabled, string? paperProfileId = null, CancellationToken cancellationToken = default)
    {
        using var lease = await EnterStateAsync(cancellationToken);
        if (!_displays.TryGetValue(displayId, out var display) || !_profiles.TryGetValue(displayId, out var profile))
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(paperProfileId))
        {
            if (!_paperProfiles.Any(p => p.Id == paperProfileId))
                throw new ArgumentException("The selected paper profile is no longer available.", nameof(paperProfileId));
            profile.ActivePaperProfileId = paperProfileId;
        }
        profile.PaperWhiteEnabled = enabled;

        await ApplyDisplayStateAsync(display, profile, CancellationToken.None);
        await _storageService.SaveDisplayProfilesAsync(_profiles.Values, CancellationToken.None);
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
        await SaveConfigCoreAsync(config, cancellationToken);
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
        if (config.ActiveMode == AdaptationMode.SolarSchedule) await EvaluateSolarStepCoreAsync(CancellationToken.None);
    }

    public IReadOnlyList<GammaSample>? GetNativeGammaSamples(string displayId)
    {
        if (!_displays.TryGetValue(displayId, out var display) || display.IsHdrActive) return null;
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
            var profile = _profiles[id];
            var kelvin = GetScheduledKelvin(id);
            GammaSample[]? samples = null;
            if (!profile.HdrActive && !profile.PaperWhiteEnabled && kelvin is null &&
                display.ActiveProtocol != BrightnessProtocol.SoftwareGamma && !_nativeSamples.TryGetValue(id, out samples))
                _nativeSamples[id] = samples = GetNativeGammaSamples(id)?.ToArray();
            screens.Add(new(id, GetDisplayState(id), kelvin, profile.LastApplyFailed, samples));
        }
        return new(++_snapshotRevision, _config.Copy(), State, _displays.Values.ToArray(),
            _profiles.Values.Select(p => p.Copy()).ToArray(), _paperProfiles.Select(p => p.Copy()).ToArray(), screens.ToArray());
    }

    public async Task EvaluateSolarStepAsync(CancellationToken cancellationToken = default)
    {
        using var lease = await EnterStateAsync(cancellationToken);
        await EvaluateSolarStepCoreAsync(cancellationToken);
    }

    private async Task EvaluateSolarStepCoreAsync(CancellationToken cancellationToken)
    {
        if (_config.ActiveMode != AdaptationMode.SolarSchedule) return;
        var localNow = _nowProvider();
        var utcNow = _utcNowProvider();
        foreach (var (id, display) in _displays.ToArray())
        {
            var profile = _profiles[id];
            if (UpdateSolarBrightness(profile, localNow, utcNow))
                await ApplyDisplayStateAsync(display, profile, cancellationToken);
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private bool UpdateSolarBrightness(DisplayProfile profile, DateTime localNow, DateTime utcNow)
    {
        int target = _solarEngine.Evaluate(localNow, _config.SolarLocation, profile.HardwareDefaultBrightness).TargetBrightness;
        if (_overrides.TryGetValue(profile.DisplayId, out var hold))
        {
            double elapsed = (utcNow - hold.ExpiresAtUtc).TotalSeconds;
            if (elapsed < 0) return false;
            if (elapsed < EaseBackDurationSeconds)
            {
                if (!hold.Easing) _overrides[profile.DisplayId] = hold with { Easing = true };
                double factor = SolarScheduleEngine.CosineStep(elapsed / EaseBackDurationSeconds);
                target = (int)Math.Round(hold.Brightness + (target - hold.Brightness) * factor);
            }
            else
            {
                _overrides.TryRemove(profile.DisplayId, out _);
            }
        }

        profile.CurrentBrightness = Math.Clamp(target, 0, 100);
        return true;
    }

    public int? GetScheduledKelvin(string displayId)
    {
        if (GetDisplayState(displayId) is CoordinatorState.Manual or CoordinatorState.ManualOverrideActive ||
            string.IsNullOrEmpty(displayId) || !_profiles.TryGetValue(displayId, out var profile)) return null;
        int kelvin = _solarEngine.Evaluate(_nowProvider(), _config.SolarLocation, profile.HardwareDefaultBrightness).TargetKelvin;
        if (_overrides.TryGetValue(displayId, out var hold) && hold.Easing)
        {
            double t = (_utcNowProvider() - hold.ExpiresAtUtc).TotalSeconds / EaseBackDurationSeconds;
            kelvin = (int)Math.Round(SolarScheduleEngine.DefaultDayKelvin +
                (kelvin - SolarScheduleEngine.DefaultDayKelvin) * SolarScheduleEngine.CosineStep(t));
        }
        return kelvin < SolarScheduleEngine.DefaultDayKelvin ? kelvin : null;
    }

    private async Task ApplyDisplayStateAsync(DisplayIdentity display, DisplayProfile profile, CancellationToken cancellationToken)
    {
        bool usesSoftwareBrightness = display.ActiveProtocol == BrightnessProtocol.SoftwareGamma;

        if (!usesSoftwareBrightness)
        {
            if (!await _hardwareService.SetBrightnessAsync(display.DisplayId, profile.CurrentBrightness, cancellationToken))
            {
                if (!_displays.ContainsKey(display.DisplayId) || _disposed) return;
                display = display with { HardwareWriteRejected = true };
                _displays[display.DisplayId] = display;
                usesSoftwareBrightness = true;
            }
        }

        if (_disposed) return;
        if (_colorService.IsHdrActive(display.GdiDeviceName))
        {
            profile.LastApplyFailed = usesSoftwareBrightness;
            profile.HdrActive = true;
            return;
        }

        profile.HdrActive = false;

        if (profile.PaperWhiteEnabled)
        {
            var paperProfile = _paperProfiles.FirstOrDefault(p => p.Id == profile.ActivePaperProfileId)
                               ?? _paperProfiles.FirstOrDefault()
                               ?? new PaperWhiteProfile();

            var ramp = PaperWhiteMapper.BuildGammaRamp(
                paperProfile.Kelvin,
                paperProfile.LuminanceScale,
                usesSoftwareBrightness ? profile.CurrentBrightness : null);

            profile.LastApplyFailed = !_colorService.ApplyDimmingRamp(display.GdiDeviceName, ramp);
        }
        else if (GetScheduledKelvin(display.DisplayId) is int kelvin)
        {
            var ramp = PaperWhiteMapper.BuildGammaRamp(kelvin, 1, usesSoftwareBrightness ? profile.CurrentBrightness : null);
            profile.LastApplyFailed = !_colorService.ApplyDimmingRamp(display.GdiDeviceName, ramp);
        }
        else if (usesSoftwareBrightness)
        {
            var ramp = PaperWhiteMapper.BuildSoftwareBrightnessRamp(profile.CurrentBrightness);
            profile.LastApplyFailed = !_colorService.ApplyDimmingRamp(display.GdiDeviceName, ramp);
        }
        else
        {
            profile.LastApplyFailed = !_colorService.ResetToNative(display.GdiDeviceName);
        }
    }

    private void OnBackgroundTick(object? state) => Dispatch(async () =>
    {
        if (_disposed || Interlocked.Exchange(ref _ticking, 1) != 0) return;
        try { await EvaluateSolarStepAsync(); }
        finally
        {
            Interlocked.Exchange(ref _ticking, 0);
            ScheduleNextTick();
        }
    });

    private void ScheduleNextTick()
    {
        if (_disposed || _backgroundTimer is null) return;
        var delay = Timeout.InfiniteTimeSpan;
        if (_config.ActiveMode == AdaptationMode.SolarSchedule)
        {
            double seconds = 60;
            foreach (var hold in _overrides.Values)
                seconds = Math.Min(seconds, hold.Easing ? 5 : Math.Max(1, (hold.ExpiresAtUtc - _utcNowProvider()).TotalSeconds));
            delay = TimeSpan.FromSeconds(seconds);
        }
        _backgroundTimer.Change(delay, Timeout.InfiniteTimeSpan);
    }

    private void OnDisplayTopologyChanged(object? sender, EventArgs e) => Dispatch(async () =>
    {
        if (_initialized && !_disposed) await RefreshDisplaysAsync(applyDefaults: true);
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
