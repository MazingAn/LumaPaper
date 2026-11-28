using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using LumaPaper.Core.Interfaces;
using LumaPaper.Core.Models;

namespace LumaPaper.Core.Services;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(AppConfig))]
[JsonSerializable(typeof(List<DisplayProfile>))]
[JsonSerializable(typeof(PaperWhiteProfileCatalog))]
internal sealed partial class ProfileJson : JsonSerializerContext;

public sealed class ProfileStorageService : IProfileStorageService
{
    private readonly string _baseDirectory;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public ProfileStorageService(string? baseDirectory = null)
    {
        _baseDirectory = baseDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "LumaPaper");
    }

    public string AppConfigPath => Path.Combine(_baseDirectory, "AppConfig.json");
    public string DisplayProfilesPath => Path.Combine(_baseDirectory, "DisplayProfile.json");
    public string PaperProfilesPath => Path.Combine(_baseDirectory, "PaperWhiteProfile.json");

    public async Task<AppConfig> LoadAppConfigAsync(CancellationToken cancellationToken = default)
    {
        var config = await ReadJsonAsync(AppConfigPath, ProfileJson.Default.AppConfig, () => new AppConfig(), cancellationToken);
        config.SolarLocation ??= new SolarCoordinates();
        if (config.SolarLocation.Latitude is < -90 or > 90 || config.SolarLocation.Longitude is < -180 or > 180)
            config.SolarLocation.UseAutomaticCoordinates = false;
        config.Hotkeys ??= new HotkeyConfig();
        var defaultKeys = new HotkeyConfig();
        config.Hotkeys.BrightnessUp ??= defaultKeys.BrightnessUp;
        config.Hotkeys.BrightnessDown ??= defaultKeys.BrightnessDown;
        config.Hotkeys.TogglePaperWhite ??= defaultKeys.TogglePaperWhite;
        config.Hotkeys.ResetDefault ??= defaultKeys.ResetDefault;
        config.OverrideCooldownMinutes = Math.Clamp(config.OverrideCooldownMinutes, 1, 1440);
        return config;
    }

    public Task SaveAppConfigAsync(AppConfig config, CancellationToken cancellationToken = default)
    {
        return WriteJsonAtomicAsync(AppConfigPath, config, ProfileJson.Default.AppConfig, cancellationToken);
    }

    public async Task<IReadOnlyList<DisplayProfile>> LoadDisplayProfilesAsync(CancellationToken cancellationToken = default)
    {
        var list = await ReadJsonAsync(DisplayProfilesPath, ProfileJson.Default.ListDisplayProfile, () => new List<DisplayProfile>(), cancellationToken);
        list.RemoveAll(p => string.IsNullOrWhiteSpace(p?.DisplayId));
        foreach (var profile in list)
        {
            profile.CurrentBrightness = Math.Clamp(profile.CurrentBrightness, 0, 100);
            profile.HardwareDefaultBrightness = Math.Clamp(profile.HardwareDefaultBrightness, 0, 100);
            profile.UserOffset = Math.Clamp(profile.UserOffset, -profile.HardwareDefaultBrightness, 100 - profile.HardwareDefaultBrightness);
        }
        return list;
    }

    public Task SaveDisplayProfilesAsync(IEnumerable<DisplayProfile> profiles, CancellationToken cancellationToken = default)
    {
        return WriteJsonAtomicAsync(DisplayProfilesPath, profiles.ToList(), ProfileJson.Default.ListDisplayProfile, cancellationToken);
    }

    public async Task<IReadOnlyList<PaperWhiteProfile>> LoadPaperProfilesAsync(CancellationToken cancellationToken = default)
    {
        var catalog = await ReadJsonAsync(PaperProfilesPath, ProfileJson.Default.PaperWhiteProfileCatalog, () => new PaperWhiteProfileCatalog(), cancellationToken);
        var profiles = PaperWhiteProfileCatalog.CreateDefaults();
        var ids = profiles.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var profile in catalog.Profiles ?? [])
            if (!string.IsNullOrWhiteSpace(profile?.Id) && !string.IsNullOrWhiteSpace(profile.Name) && ids.Add(profile.Id))
                profiles.Add(profile);
        return profiles;
    }

    public Task SavePaperProfilesAsync(IEnumerable<PaperWhiteProfile> profiles, CancellationToken cancellationToken = default)
    {
        var catalog = new PaperWhiteProfileCatalog
        {
            Profiles = profiles.ToList()
        };
        return WriteJsonAtomicAsync(PaperProfilesPath, catalog, ProfileJson.Default.PaperWhiteProfileCatalog, cancellationToken);
    }

    private async Task<T> ReadJsonAsync<T>(string path, JsonTypeInfo<T> typeInfo, Func<T> defaultFactory, CancellationToken cancellationToken)
    {
        try
        {
            // Allow a concurrent atomic save to replace this path while we finish reading the old file.
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var result = await JsonSerializer.DeserializeAsync(stream, typeInfo, cancellationToken);
            return result ?? defaultFactory();
        }
        catch (Exception error) when (error is JsonException or FileNotFoundException or DirectoryNotFoundException)
        {
            return defaultFactory();
        }
    }

    private async Task WriteJsonAtomicAsync<T>(string path, T value, JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken)
    {
        byte[] snapshot = JsonSerializer.SerializeToUtf8Bytes(value, typeInfo);
        await _writeLock.WaitAsync(cancellationToken);
        string tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(_baseDirectory);

            await using (var stream = File.Create(tempPath))
            {
                await stream.WriteAsync(snapshot, cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (File.Exists(path))
                File.Replace(tempPath, path, destinationBackupFileName: null);
            else
                File.Move(tempPath, path, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);
            }
            finally { _writeLock.Release(); }
        }
    }
}
