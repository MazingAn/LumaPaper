using LumaPaper.Core.Engines;
using LumaPaper.Core.Models;

namespace LumaPaper.Core.Interfaces;

public interface IAdaptationSession
{
    AppConfig Config { get; }
    CoordinatorState State { get; }
    IReadOnlyDictionary<string, DisplayIdentity> Displays { get; }
    IReadOnlyDictionary<string, DisplayProfile> Profiles { get; }
    IReadOnlyList<PaperWhiteProfile> PaperProfiles { get; }
    event EventHandler? StateChanged;
    event EventHandler? DisplaysUpdated;
    CoordinatorState GetDisplayState(string displayId);
    int? GetScheduledKelvin(string displayId);
    IReadOnlyList<GammaSample>? GetNativeGammaSamples(string displayId);
    Task RefreshDisplaysAsync(bool applyDefaults = false, CancellationToken cancellationToken = default);
    Task SetManualBrightnessAsync(string displayId, int brightnessPercent, CancellationToken cancellationToken = default);
    Task AdjustBrightnessAsync(string displayId, int deltaPercent, CancellationToken cancellationToken = default);
    Task ResetToHardwareDefaultAsync(string displayId, CancellationToken cancellationToken = default);
    Task SetAdaptationModeAsync(AdaptationMode mode, CancellationToken cancellationToken = default);
    Task SetDisplayModeAsync(string displayId, AdaptationMode mode, CancellationToken cancellationToken = default);
    Task SetManualWhitePointAsync(string displayId, int? kelvin, CancellationToken cancellationToken = default);
    Task SetPaperWhiteAsync(string displayId, bool enabled, string? paperProfileId = null, CancellationToken cancellationToken = default);
    Task SavePaperProfileAsync(PaperWhiteProfile profile, CancellationToken cancellationToken = default);
    Task<bool> DeletePaperProfileAsync(string profileId, CancellationToken cancellationToken = default);
    Task SaveConfigAsync(AppConfig config, CancellationToken cancellationToken = default);
    Task SetLanguageAsync(string language, CancellationToken cancellationToken = default);
    Task SetScheduleAsync(TimeOnly sunrise, TimeOnly sunset, int cooldownMinutes, CancellationToken cancellationToken = default);
    Task EvaluateSolarStepAsync(CancellationToken cancellationToken = default);
}
