using System.Text.Json;
using LumaPaper.Core.Interfaces;
using LumaPaper.Core.Models;

namespace LumaPaper.Core.Services;

public sealed class ProfileStorageService : IProfileStorageService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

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
        return await ReadJsonAsync(AppConfigPath, () => new AppConfig(), cancellationToken);
    }

    public Task SaveAppConfigAsync(AppConfig config, CancellationToken cancellationToken = default)
    {
        return WriteJsonAtomicAsync(AppConfigPath, config, cancellationToken);
    }

    public async Task<IReadOnlyList<DisplayProfile>> LoadDisplayProfilesAsync(CancellationToken cancellationToken = default)
    {
        var list = await ReadJsonAsync(DisplayProfilesPath, () => new List<DisplayProfile>(), cancellationToken);
        return list;
    }

    public Task SaveDisplayProfilesAsync(IEnumerable<DisplayProfile> profiles, CancellationToken cancellationToken = default)
    {
        return WriteJsonAtomicAsync(DisplayProfilesPath, profiles.ToList(), cancellationToken);
    }

    public async Task<IReadOnlyList<PaperWhiteProfile>> LoadPaperProfilesAsync(CancellationToken cancellationToken = default)
    {
        var catalog = await ReadJsonAsync(PaperProfilesPath, () => new PaperWhiteProfileCatalog(), cancellationToken);
        return catalog.Profiles.Count > 0 ? catalog.Profiles : PaperWhiteProfileCatalog.CreateDefaults();
    }

    public Task SavePaperProfilesAsync(IEnumerable<PaperWhiteProfile> profiles, CancellationToken cancellationToken = default)
    {
        var catalog = new PaperWhiteProfileCatalog
        {
            Profiles = profiles.ToList()
        };
        return WriteJsonAtomicAsync(PaperProfilesPath, catalog, cancellationToken);
    }

    private async Task<T> ReadJsonAsync<T>(string path, Func<T> defaultFactory, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return defaultFactory();
        }

        try
        {
            await using var stream = File.OpenRead(path);
            var result = await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions, cancellationToken);
            return result ?? defaultFactory();
        }
        catch (Exception error) when (error is JsonException or IOException)
        {
            return defaultFactory();
        }
    }

    private async Task WriteJsonAtomicAsync<T>(string path, T value, CancellationToken cancellationToken)
    {
        byte[] snapshot = JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions);
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            Directory.CreateDirectory(_baseDirectory);
            string tempPath = $"{path}.{Guid.NewGuid():N}.tmp";

            await using (var stream = File.Create(tempPath))
            {
                await stream.WriteAsync(snapshot, cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }

            if (File.Exists(path))
            {
                File.Replace(tempPath, path, destinationBackupFileName: null);
            }
            else
            {
                File.Move(tempPath, path, overwrite: true);
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }
}
