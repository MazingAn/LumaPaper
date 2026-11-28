namespace LumaPaper.Core.Engines;

public static class BaselineCalculator
{
    public static int ComputeDefaultBrightness(
        bool isLaptop,
        int maxLuminanceNits,
        bool isHdrCapable)
    {
        if (isLaptop)
        {
            return 60; // Standard notebook battery/luminance profile
        }

        if (isHdrCapable || maxLuminanceNits >= 400)
        {
            // High-peak luminance desktop panel (e.g., VESA HDR 400/600/1000)
            return 54;
        }

        if (maxLuminanceNits > 0 && maxLuminanceNits < 250)
        {
            // Low-luminance legacy panel
            return 75;
        }

        // Standard desktop panel (250 - 350 nits default baseline)
        return 65;
    }
}
