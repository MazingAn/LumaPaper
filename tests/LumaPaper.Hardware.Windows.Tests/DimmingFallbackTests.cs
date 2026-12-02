using LumaPaper.Core.Engines;
using LumaPaper.Core.Models;
using LumaPaper.Hardware.Windows.Services;
using Xunit;

namespace LumaPaper.Hardware.Windows.Tests;

public class DimmingFallbackTests
{
    private static GammaRamp NonlinearIcc()
    {
        var ramp = GammaRamp.CreateIdentity();
        for (int i = 0; i < GammaRamp.EntryCount; i++)
        {
            ramp.Green[i] = (ushort)(62000 * Math.Pow(i / 255d, 1.08));
            ramp.Blue[i] = (ushort)(61000 * Math.Pow(i / 255d, 1.12));
        }
        return ramp;
    }

    private sealed class Layer(bool accepts = true) : IDimmingLayer
    {
        public byte Alpha { get; private set; }
        public bool Disposed { get; private set; }
        public bool Apply(byte alpha) { Alpha = alpha; return accepts && !Disposed; }
        public void Dispose() => Disposed = true;
    }

    [Fact]
    public void WhitePointComposesWithExternalDimmingAndNeutralRestoresIt()
    {
        var baseline = NonlinearIcc();
        for (int i = 0; i < GammaRamp.EntryCount; i++)
            baseline.Red[i] = (ushort)(baseline.Red[i] / 2);
        var current = baseline;
        int writes = 0;
        using var service = new WindowsGammaColorService(_ => new("A", false), _ => current,
            (_, ramp) => { writes++; current = ramp; return true; });
        Assert.True(service.ApplyDimmingRamp("A", PaperWhiteMapper.BuildGammaRamp(4900, 1)));
        Assert.Equal(baseline.Red, current.Red);
        Assert.True(current.Blue[128] < baseline.Blue[128]);
        Assert.True(service.ApplyDimmingRamp("A", PaperWhiteMapper.BuildGammaRamp(4900, 1)));
        Assert.Equal(1, writes);
        Assert.True(service.ApplyDimmingRamp("A", GammaRamp.CreateIdentity()));
        Assert.Equal(baseline.Red, current.Red);
        Assert.Equal(baseline.Blue, current.Blue);
        Assert.Equal(baseline.Green, current.Green);
        service.Dispose();
        Assert.Equal(2, writes);
    }

    [Fact]
    public void LaterExternalChangeBecomesNewBaselineWithoutStackingSoftwareDimming()
    {
        var current = NonlinearIcc();
        using var service = new WindowsGammaColorService(_ => new("A", false), _ => current,
            (_, ramp) => { current = ramp; return true; });
        Assert.True(service.ApplyDimmingRamp("A", PaperWhiteMapper.BuildSoftwareBrightnessRamp(80)));

        var external = current = NonlinearIcc();
        external.Red[^1] = 32000;
        Assert.Equal(32000, service.GetNativeSnapshot("A")!.Red[^1]);
        Assert.True(service.ApplyDimmingRamp("A", PaperWhiteMapper.BuildSoftwareBrightnessRamp(75)));
        Assert.InRange((int)current.Red[^1], 23999, 24001);
        Assert.True(service.ApplyDimmingRamp("A", PaperWhiteMapper.BuildSoftwareBrightnessRamp(50)));
        Assert.InRange((int)current.Red[^1], 15999, 16001);
        Assert.True(service.ResetToNative("A"));
        Assert.Equal(external.Red, current.Red);
    }

    [Theory]
    [InlineData(4900, .73, 218)]
    [InlineData(5500, .78, 215)]
    public void SilentLowLutRejectionUsesRequestedChromaticityAndVerifiedLayerOnSelectedDisplay(int kelvin, double scale, int alpha)
    {
        var initial = NonlinearIcc();
        var current = initial;
        var other = GammaRamp.CreateIdentity();
        var layer = new Layer();
        int attempts = 0;
        using var service = new WindowsGammaColorService(device => new(device, false),
            device => device == "A" ? current : other,
            (device, ramp) => { Assert.Equal("A", device); attempts++; if (ramp.Red[^1] > 30000) current = ramp; return true; },
            (device, target) => { Assert.Equal("A", device); Assert.Equal("A", target.TargetPath); return layer; });
        var requested = PaperWhiteMapper.BuildGammaRamp(kelvin, scale, 20);
        Assert.True(service.ApplyDimmingRamp("A", requested));
        Assert.Equal(alpha, layer.Alpha);
        Assert.Equal(2, attempts);
        Assert.Equal(initial.Red, current.Red);
        Assert.Equal((ushort)Math.Round(initial.Green[128] * (requested.Green[^1] / (double)requested.Red[^1])), current.Green[128]);
        Assert.Equal((ushort)Math.Round(initial.Blue[255] * (requested.Blue[^1] / (double)requested.Red[^1])), current.Blue[^1]);
        Assert.True(service.ApplyDimmingRamp("A", requested));
        Assert.Equal(2, attempts);
        Assert.True(service.ApplyDimmingRamp("A", PaperWhiteMapper.BuildSoftwareBrightnessRamp(90)));
        Assert.True(layer.Disposed);
        service.Dispose();
        Assert.Equal(initial.Red, current.Red);
        Assert.Equal(initial.Green, current.Green);
        Assert.Equal(initial.Blue, current.Blue);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OverlayFailureCannotReportSuccessAndRestoresOriginalIcc(bool throws)
    {
        var initial = NonlinearIcc();
        var current = initial;
        var layer = new Layer(false);
        using var service = new WindowsGammaColorService(_ => new("A", false), _ => current,
            (_, ramp) => { if (ramp.Red[^1] > 30000) current = ramp; return true; },
            (_, _) => throws ? throw new InvalidOperationException() : layer);
        Assert.False(service.ApplyDimmingRamp("DISPLAY1", PaperWhiteMapper.BuildGammaRamp(4900, .73, 20)));
        Assert.Equal(initial.Green, current.Green);
        Assert.Equal(initial.Blue, current.Blue);
        if (!throws) Assert.True(layer.Disposed);
    }

    [Theory]
    [InlineData("A", true)]
    [InlineData(null, false)]
    [InlineData(null, null)]
    [InlineData("B", false)]
    public void TopologyOrHdrChangeImmediatelyRemovesLayerWithoutWritingToReplacement(string? nextPath, bool? hdr)
    {
        var current = NonlinearIcc();
        GammaOutput output = new("A", false);
        var layer = new Layer();
        int writes = 0;
        using var service = new WindowsGammaColorService(_ => output, _ => current,
            (_, ramp) => { writes++; if (ramp.Red[^1] > 30000) current = ramp; return true; },
            (_, _) => layer);
        Assert.True(service.ApplyDimmingRamp("DISPLAY1", PaperWhiteMapper.BuildGammaRamp(4900, .73, 20)));
        int before = writes;
        output = new(nextPath, hdr);
        service.RefreshDimmingTargets();
        Assert.True(layer.Disposed);
        Assert.Equal(before, writes);
    }

    [Fact]
    public void RejectedChromaticityDoesNotClaimAColorableDesktop()
    {
        using var service = new WindowsGammaColorService(_ => new("A", false), _ => GammaRamp.CreateIdentity(),
            (_, _) => true, (_, _) => throw new InvalidOperationException("A layer must only follow a verified color LUT."));
        Assert.False(service.ApplyDimmingRamp("A", PaperWhiteMapper.BuildGammaRamp(4900, .73, 20)));
    }
}
