using LumaPaper.Core.Engines;
using LumaPaper.Core.Models;
using Xunit;

namespace LumaPaper.Core.Tests;

public class PaperWhiteMapperTests
{
    [Fact]
    public void KelvinToRgbMultipliers_Warm3400K_RedDominatesBlue()
    {
        var (r, g, b) = PaperWhiteMapper.KelvinToRgbMultipliers(3400);

        Assert.Equal(1.0, r, precision: 4);
        Assert.True(g < 1.0 && g > 0.5);
        Assert.True(b < g);
    }

    [Fact]
    public void KelvinToRgbMultipliers_Cool7500K_BlueDominatesRed()
    {
        var (r, g, b) = PaperWhiteMapper.KelvinToRgbMultipliers(7500);

        Assert.Equal(1.0, b, precision: 4);
        Assert.True(r < 1.0 && r > 0.7);
        Assert.True(g < 1.0 && g > r);
    }

    [Fact]
    public void KelvinToRgbMultipliers_ClampsOutOfRangeKelvin()
    {
        var belowMin = PaperWhiteMapper.KelvinToRgbMultipliers(1000);
        var atMin = PaperWhiteMapper.KelvinToRgbMultipliers(PaperWhiteMapper.MinKelvin);
        Assert.Equal(atMin, belowMin);

        var aboveMax = PaperWhiteMapper.KelvinToRgbMultipliers(12000);
        var atMax = PaperWhiteMapper.KelvinToRgbMultipliers(PaperWhiteMapper.MaxKelvin);
        Assert.Equal(atMax, aboveMax);
    }

    [Fact]
    public void BuildGammaRamp_IndexZeroIsZero_NonZeroEntriesMeetMinimum12()
    {
        var ramp = PaperWhiteMapper.BuildGammaRamp(
            kelvin: 3400,
            luminanceScale: 0.55,
            softwareBrightnessPercent: 15);

        Assert.Equal(GammaRamp.EntryCount, ramp.Red.Length);
        Assert.Equal(GammaRamp.EntryCount, ramp.Green.Length);
        Assert.Equal(GammaRamp.EntryCount, ramp.Blue.Length);

        Assert.Equal(0, ramp.Red[0]);
        Assert.Equal(0, ramp.Green[0]);
        Assert.Equal(0, ramp.Blue[0]);

        for (int i = 1; i < GammaRamp.EntryCount; i++)
        {
            Assert.True(ramp.Red[i] >= PaperWhiteMapper.MinimumNonZeroRampValue);
            Assert.True(ramp.Green[i] >= PaperWhiteMapper.MinimumNonZeroRampValue);
            Assert.True(ramp.Blue[i] >= PaperWhiteMapper.MinimumNonZeroRampValue);
        }
    }

    [Fact]
    public void BuildGammaRamp_ClampsLuminanceScaleTo055And100()
    {
        var belowMin = PaperWhiteMapper.BuildGammaRamp(4800, 0.10);
        var atMin = PaperWhiteMapper.BuildGammaRamp(4800, PaperWhiteMapper.MinLuminanceScale);
        Assert.Equal(atMin.Red, belowMin.Red);
        Assert.Equal(atMin.Green, belowMin.Green);
        Assert.Equal(atMin.Blue, belowMin.Blue);

        var aboveMax = PaperWhiteMapper.BuildGammaRamp(4800, 1.50);
        var atMax = PaperWhiteMapper.BuildGammaRamp(4800, PaperWhiteMapper.MaxLuminanceScale);
        Assert.Equal(atMax.Red, aboveMax.Red);
        Assert.Equal(atMax.Green, aboveMax.Green);
        Assert.Equal(atMax.Blue, aboveMax.Blue);
    }

    [Fact]
    public void BuildSoftwareBrightnessRamp_100Percent_MatchesIdentityRamp()
    {
        var ramp = PaperWhiteMapper.BuildSoftwareBrightnessRamp(100);
        var identity = GammaRamp.CreateIdentity();

        Assert.Equal(identity.Red, ramp.Red);
        Assert.Equal(identity.Green, ramp.Green);
        Assert.Equal(identity.Blue, ramp.Blue);
    }

    [Fact]
    public void BuildSoftwareBrightnessRamp_NeutralGrayChannelsAreEqual()
    {
        var ramp = PaperWhiteMapper.BuildSoftwareBrightnessRamp(50);

        Assert.Equal(0, ramp.Red[0]);
        for (int i = 1; i < GammaRamp.EntryCount; i++)
        {
            Assert.Equal(ramp.Red[i], ramp.Green[i]);
            Assert.Equal(ramp.Green[i], ramp.Blue[i]);
            Assert.True(ramp.Red[i] >= PaperWhiteMapper.MinimumNonZeroRampValue);
        }
    }
}
