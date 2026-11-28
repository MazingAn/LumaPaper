using LumaPaper.Core.Models;

namespace LumaPaper.Core.Interfaces;

public interface IProfileStorageService
{
    Task<AppConfig> LoadAppConfigAsync(CancellationToken cancellationToken = default);
    Task SaveAppConfigAsync(AppConfig config, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DisplayProfile>> LoadDisplayProfilesAsync(CancellationToken cancellationToken = default);
    Task SaveDisplayProfilesAsync(IEnumerable<DisplayProfile> profiles, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PaperWhiteProfile>> LoadPaperProfilesAsync(CancellationToken cancellationToken = default);
    Task SavePaperProfilesAsync(IEnumerable<PaperWhiteProfile> profiles, CancellationToken cancellationToken = default);
}
