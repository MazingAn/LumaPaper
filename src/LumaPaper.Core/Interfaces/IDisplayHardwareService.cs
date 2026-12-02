using LumaPaper.Core.Models;

namespace LumaPaper.Core.Interfaces;

public interface IDisplayHardwareService : IDisposable
{
    event EventHandler? DisplayTopologyChanged;
    bool IsCurrentTarget(DisplayIdentity display) => true;

    Task<IReadOnlyList<DisplayIdentity>> EnumerateDisplaysAsync(CancellationToken cancellationToken = default);
    Task<int?> GetBrightnessAsync(string displayId, CancellationToken cancellationToken = default);
    Task<bool> SetBrightnessAsync(string displayId, int brightnessPercent, CancellationToken cancellationToken = default);
}
