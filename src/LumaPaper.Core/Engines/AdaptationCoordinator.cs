using LumaPaper.Core.Interfaces;
using LumaPaper.Core.Models;

namespace LumaPaper.Core.Engines;

public enum CoordinatorState
{
    Manual,
    SolarTracking,
    ManualOverrideActive,
    EasingBackToSolar
}

public sealed class AdaptationCoordinator : IDisposable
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
    private AppConfig _config = new();

    private SynchronizationContext? _context;
    private bool _ticking;
    private bool _initialized;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private readonly SemaphoreSlim _paperLock = new(1, 1);
    private Timer? _backgroundTimer;
    private DateTime? _overrideExpiresAtUtc;
    private DateTime? _easeBackStartedAtUtc;
    private readonly Dictionary<string, int> _easeBackStartBrightness = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    public const int EaseBackDurationSeconds = 120;

    public CoordinatorState State { get; private set; } = CoordinatorState.Manual;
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
        _context = SynchronizationContext.Current;
        _config = await _storageService.LoadAppConfigAsync(cancellationToken);
        var savedProfiles = await _storageService.LoadDisplayProfilesAsync(cancellationToken);
        foreach (var profile in savedProfiles)
        {
            _profiles[profile.DisplayId] = profile;
        }

        _paperProfiles.Clear();
        _paperProfiles.AddRange(await _storageService.LoadPaperProfilesAsync(cancellationToken));

        await RefreshDisplaysAsync(applyDefaults: true, cancellationToken);

        State = _config.ActiveMode == AdaptationMode.SolarSchedule
            ? CoordinatorState.SolarTracking
            : CoordinatorState.Manual;

        _initialized = true;
        _backgroundTimer = new Timer(OnBackgroundTick, null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60));
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task RefreshDisplaysAsync(bool applyDefaults = false, CancellationToken cancellationToken = default)
    {
        await _refreshLock.WaitAsync(cancellationToken);
        try
        {
            var enumerated = await _hardwareService.EnumerateDisplaysAsync(cancellationToken);
            var present = enumerated.Select(d => d.DisplayId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (string missing in _displays.Keys.Where(id => !present.Contains(id)).ToArray())
                _displays.Remove(missing);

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
                    await ApplyDisplayStateAsync(display, profile, cancellationToken);
                }
            }

            await _storageService.SaveDisplayProfilesAsync(_profiles.Values, cancellationToken);
            DisplaysUpdated?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    public async Task SetManualBrightnessAsync(string displayId, int brightnessPercent, CancellationToken cancellationToken = default)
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
            State = CoordinatorState.ManualOverrideActive;
            _easeBackStartedAtUtc = null;
            _overrideExpiresAtUtc = _utcNowProvider().AddMinutes(Math.Max(1, _config.OverrideCooldownMinutes));
        }

        await ApplyDisplayStateAsync(display, profile, cancellationToken);
        await _storageService.SaveDisplayProfilesAsync(_profiles.Values, cancellationToken);
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public Task AdjustBrightnessAsync(string displayId, int deltaPercent, CancellationToken cancellationToken = default)
    {
        if (!_profiles.TryGetValue(displayId, out var profile))
        {
            return Task.CompletedTask;
        }

        return SetManualBrightnessAsync(displayId, profile.CurrentBrightness + deltaPercent, cancellationToken);
    }

    public Task ResetToHardwareDefaultAsync(string displayId, CancellationToken cancellationToken = default)
    {
        if (!_profiles.TryGetValue(displayId, out var profile))
        {
            return Task.CompletedTask;
        }

        return SetManualBrightnessAsync(displayId, profile.HardwareDefaultBrightness, cancellationToken);
    }

    public async Task SetAdaptationModeAsync(AdaptationMode mode, CancellationToken cancellationToken = default)
    {
        var wasSolar = _config.ActiveMode == AdaptationMode.SolarSchedule;
        _config.ActiveMode = mode;
        _overrideExpiresAtUtc = null;
        _easeBackStartedAtUtc = null;

        State = mode == AdaptationMode.SolarSchedule
            ? CoordinatorState.SolarTracking
            : CoordinatorState.Manual;

        await _storageService.SaveAppConfigAsync(_config, cancellationToken);

        if (mode == AdaptationMode.SolarSchedule)
        {
            await EvaluateSolarStepAsync(cancellationToken);
        }
        else if (wasSolar)
        {
            foreach (var display in _displays.Values.ToArray())
                await ApplyDisplayStateAsync(display, _profiles[display.DisplayId], cancellationToken);
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task SetPaperWhiteAsync(string displayId, bool enabled, string? paperProfileId = null, CancellationToken cancellationToken = default)
    {
        if (!_displays.TryGetValue(displayId, out var display) || !_profiles.TryGetValue(displayId, out var profile))
        {
            return;
        }

        profile.PaperWhiteEnabled = enabled;
        if (!string.IsNullOrWhiteSpace(paperProfileId))
        {
            profile.ActivePaperProfileId = paperProfileId;
        }

        await ApplyDisplayStateAsync(display, profile, cancellationToken);
        await _storageService.SaveDisplayProfilesAsync(_profiles.Values, cancellationToken);
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task SavePaperProfileAsync(PaperWhiteProfile profile, CancellationToken cancellationToken = default)
    {
        await _paperLock.WaitAsync(cancellationToken);
        try
        {
            var next = _paperProfiles.ToList();
            int existingIndex = next.FindIndex(p => p.Id == profile.Id);
            if (existingIndex >= 0) next[existingIndex] = profile;
            else next.Add(profile);
            await _storageService.SavePaperProfilesAsync(next, cancellationToken);
            _paperProfiles.Clear();
            _paperProfiles.AddRange(next);
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            _paperLock.Release();
        }
    }

    public async Task<bool> DeletePaperProfileAsync(string profileId, CancellationToken cancellationToken = default)
    {
        await _paperLock.WaitAsync(cancellationToken);
        try
        {
            var profile = _paperProfiles.FirstOrDefault(p => p.Id == profileId);
            if (profile is null || profile.IsBuiltIn || _profiles.Values.Any(p => p.PaperWhiteEnabled && p.ActivePaperProfileId == profileId))
                return false;
            var remaining = _paperProfiles.Where(p => p.Id != profileId).ToList();
            if (remaining.Count == 0) remaining = PaperWhiteProfileCatalog.CreateDefaults();
            var fallback = remaining[0].Id;
            foreach (var display in _profiles.Values.Where(p => p.ActivePaperProfileId == profileId))
                display.ActivePaperProfileId = fallback;
            await _storageService.SaveDisplayProfilesAsync(_profiles.Values, cancellationToken);
            await _storageService.SavePaperProfilesAsync(remaining, cancellationToken);
            _paperProfiles.Clear();
            _paperProfiles.AddRange(remaining);
            StateChanged?.Invoke(this, EventArgs.Empty);
            return true;
        }
        finally
        {
            _paperLock.Release();
        }
    }

    public async Task SaveConfigAsync(AppConfig config, CancellationToken cancellationToken = default)
    {
        _config = config;
        await _storageService.SaveAppConfigAsync(_config, cancellationToken);
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task EvaluateSolarStepAsync(CancellationToken cancellationToken = default)
    {
        if (_config.ActiveMode != AdaptationMode.SolarSchedule)
        {
            return;
        }

        var utcNow = _utcNowProvider();

        if (State == CoordinatorState.ManualOverrideActive)
        {
            if (_overrideExpiresAtUtc.HasValue && utcNow >= _overrideExpiresAtUtc.Value)
            {
                State = CoordinatorState.EasingBackToSolar;
                _easeBackStartedAtUtc = utcNow;
                _easeBackStartBrightness.Clear();
                foreach (var kvp in _profiles)
                {
                    _easeBackStartBrightness[kvp.Key] = kvp.Value.CurrentBrightness;
                }
                StateChanged?.Invoke(this, EventArgs.Empty);
            }
            else
            {
                return;
            }
        }

        double easeFactor = 1.0;
        if (State == CoordinatorState.EasingBackToSolar && _easeBackStartedAtUtc.HasValue)
        {
            double elapsed = (utcNow - _easeBackStartedAtUtc.Value).TotalSeconds;
            if (elapsed >= EaseBackDurationSeconds)
            {
                State = CoordinatorState.SolarTracking;
                _easeBackStartedAtUtc = null;
                easeFactor = 1.0;
            }
            else
            {
                easeFactor = SolarScheduleEngine.CosineStep(elapsed / EaseBackDurationSeconds);
            }
        }

        var localNow = _nowProvider();
        foreach (var (displayId, display) in _displays.ToArray())
        {
            if (!_profiles.TryGetValue(displayId, out var profile))
            {
                continue;
            }

            var target = _solarEngine.Evaluate(
                localNow,
                _config.SolarLocation,
                profile.HardwareDefaultBrightness);

            int nextBrightness = target.TargetBrightness;
            if (State == CoordinatorState.EasingBackToSolar &&
                _easeBackStartBrightness.TryGetValue(displayId, out int startBrightness))
            {
                nextBrightness = (int)Math.Round(startBrightness + (target.TargetBrightness - startBrightness) * easeFactor);
            }

            if (_config.ActiveMode != AdaptationMode.SolarSchedule || State == CoordinatorState.ManualOverrideActive) break;
            profile.CurrentBrightness = Math.Clamp(nextBrightness, 0, 100);
            await ApplyDisplayStateAsync(display, profile, cancellationToken);
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public int? GetScheduledKelvin(string displayId)
    {
        if (_config.ActiveMode != AdaptationMode.SolarSchedule || State == CoordinatorState.ManualOverrideActive ||
            !_profiles.TryGetValue(displayId, out var profile)) return null;
        int kelvin = _solarEngine.Evaluate(_nowProvider(), _config.SolarLocation, profile.HardwareDefaultBrightness).TargetKelvin;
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

            profile.LastApplyFailed = !_colorService.ApplyGammaRamp(display.GdiDeviceName, ramp);
        }
        else if (GetScheduledKelvin(display.DisplayId) is int kelvin)
        {
            var ramp = PaperWhiteMapper.BuildGammaRamp(kelvin, 1, usesSoftwareBrightness ? profile.CurrentBrightness : null);
            profile.LastApplyFailed = !_colorService.ApplyGammaRamp(display.GdiDeviceName, ramp);
        }
        else if (usesSoftwareBrightness)
        {
            var ramp = PaperWhiteMapper.BuildSoftwareBrightnessRamp(profile.CurrentBrightness);
            profile.LastApplyFailed = !_colorService.ApplyGammaRamp(display.GdiDeviceName, ramp);
        }
        else
        {
            profile.LastApplyFailed = !_colorService.ResetToNative(display.GdiDeviceName);
        }
    }

    private void OnBackgroundTick(object? state) => Dispatch(async () =>
    {
        if (_ticking || _disposed || _config.ActiveMode != AdaptationMode.SolarSchedule) return;
        _ticking = true;
        try { await EvaluateSolarStepAsync(); }
        finally { _ticking = false; }
    });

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
