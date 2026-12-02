using LumaPaper.Core.Models;

namespace LumaPaper.Core.Engines;

public static class PaperWhiteMapper
{
    public const int MinKelvin = 3400;
    public const int MaxKelvin = 7500;
    public const double MinLuminanceScale = 0.55;
    public const double MaxLuminanceScale = 1.00;
    public const int MinSoftwareBrightness = 15;
    public const ushort MinimumNonZeroRampValue = 12;

    public static (double R, double G, double B) KelvinToRgbMultipliers(int kelvin)
    {
        double temp = Math.Clamp(kelvin, MinKelvin, MaxKelvin) / 100.0;

        double r = temp <= 66.0
            ? 1.0
            : Math.Clamp(329.698727446 * Math.Pow(temp - 60.0, -0.1332047592) / 255.0, 0.0, 1.0);

        double g = temp <= 66.0
            ? Math.Clamp((99.4708025861 * Math.Log(temp) - 161.1195681661) / 255.0, 0.0, 1.0)
            : Math.Clamp(288.1221695283 * Math.Pow(temp - 60.0, -0.0755148492) / 255.0, 0.0, 1.0);

        double b = temp >= 66.0
            ? 1.0
            : temp <= 19.0
                ? 0.0
                : Math.Clamp((138.5177312231 * Math.Log(temp - 10.0) - 305.0447927307) / 255.0, 0.0, 1.0);

        return (r, g, b);
    }

    public static GammaRamp BuildGammaRamp(int kelvin, double luminanceScale, int? softwareBrightnessPercent = null)
    {
        var (rm, gm, bm) = KelvinToRgbMultipliers(kelvin);
        double clampedScale = Math.Clamp(luminanceScale, MinLuminanceScale, MaxLuminanceScale);

        double brightnessFactor = softwareBrightnessPercent.HasValue
            ? Math.Clamp(softwareBrightnessPercent.Value, MinSoftwareBrightness, 100) / 100.0
            : 1.0;

        double rFinal = rm * clampedScale * brightnessFactor;
        double gFinal = gm * clampedScale * brightnessFactor;
        double bFinal = bm * clampedScale * brightnessFactor;

        var ramp = new GammaRamp();
        for (int i = 0; i < GammaRamp.EntryCount; i++)
        {
            ramp.Red[i] = ScaleEntry(i, rFinal);
            ramp.Green[i] = ScaleEntry(i, gFinal);
            ramp.Blue[i] = ScaleEntry(i, bFinal);
        }

        return ramp;
    }

    public static GammaRamp BuildSoftwareBrightnessRamp(int brightnessPercent)
    {
        double factor = Math.Clamp(brightnessPercent, MinSoftwareBrightness, 100) / 100.0;
        var ramp = new GammaRamp();
        for (int i = 0; i < GammaRamp.EntryCount; i++)
        {
            ushort val = ScaleEntry(i, factor);
            ramp.Red[i] = val;
            ramp.Green[i] = val;
            ramp.Blue[i] = val;
        }
        return ramp;
    }

    private static ushort ScaleEntry(int index, double multiplier)
    {
        if (index == 0)
        {
            return 0;
        }

        int raw = (int)Math.Round(index * 257.0 * multiplier);
        int clamped = Math.Clamp(raw, MinimumNonZeroRampValue, ushort.MaxValue);
        return (ushort)clamped;
    }
}
