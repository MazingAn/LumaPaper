using LumaPaper.Core.Models;

namespace LumaPaper.Core.Interfaces;

public interface IColorCalibrationService : IDisposable
{
    bool IsHdrActive(string gdiDeviceName);
    bool ApplyGammaRamp(string gdiDeviceName, GammaRamp ramp);
    bool ApplyDimmingRamp(string gdiDeviceName, GammaRamp ramp) => ApplyGammaRamp(gdiDeviceName, ramp);
    bool ResetToNative(string gdiDeviceName);
    GammaRamp? GetNativeSnapshot(string gdiDeviceName);
}
