using LumaPaper.Core.Models;
using LumaPaper.Hardware.Windows.Services;
using Xunit;

namespace LumaPaper.Hardware.Windows.Tests;

public class GammaTests
{
    private static GammaRamp Ramp(int scale)
    {
        var ramp = GammaRamp.CreateIdentity();
        for (int i = 0; i < GammaRamp.EntryCount; i++)
            ramp.Blue[i] = (ushort)(ramp.Blue[i] * scale / 100);
        return ramp;
    }

    [Fact]
    public void RestoreUsesImmediatelyPrecedingCurveEvenIfInspectorPreviouslyReadIt()
    {
        GammaRamp current = Ramp(100);
        using var service = new WindowsGammaColorService(_ => new("panel A", false), _ => current,
            (_, ramp) => { current = ramp; return true; });
        Assert.NotNull(service.GetNativeSnapshot("GDI"));
        var before = current = Ramp(90);
        Assert.True(service.ApplyGammaRamp("GDI", Ramp(72)));
        service.GetNativeSnapshot("GDI")!.Blue[200] = 0;
        Assert.True(service.ResetToNative("GDI"));
        Assert.Equal(before.Blue, current.Blue);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedOrPartialWriteRestoresAllThreeChannels(bool driverReturn)
    {
        GammaRamp before = Ramp(95), current = before, requested = Ramp(70);
        int calls = 0;
        using var service = new WindowsGammaColorService(_ => new("A", false), _ => current,
            (_, ramp) =>
            {
                calls++;
                current = calls == 1 ? Ramp(80) : ramp;
                return calls != 1 || driverReturn;
            });
        Assert.False(service.ApplyGammaRamp("GDI", requested));
        Assert.Equal(2, calls);
        Assert.Equal(before.Red, current.Red);
        Assert.Equal(before.Green, current.Green);
        Assert.Equal(before.Blue, current.Blue);
    }

    [Fact]
    public void RefusedWritePreservesPreviouslyOwnedRampAndCanStillReset()
    {
        GammaRamp before = Ramp(93), current = before;
        bool accept = true;
        using var service = new WindowsGammaColorService(_ => new("A", false), _ => current,
            (_, ramp) => { if (accept) current = ramp; return true; });
        Assert.True(service.ApplyGammaRamp("GDI", Ramp(80)));
        accept = false;
        Assert.False(service.ApplyGammaRamp("GDI", Ramp(70)));
        accept = true;
        Assert.True(service.ResetToNative("GDI"));
        Assert.Equal(before.Blue, current.Blue);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NeitherExternalCurveNorReplacementPanelIsOverwritten(bool replacementPanel)
    {
        GammaRamp current = Ramp(100);
        string path = "panel A";
        int writes = 0;
        using var service = new WindowsGammaColorService(_ => new(path, false), _ => current,
            (_, ramp) => { writes++; current = ramp; return true; });
        Assert.True(service.ApplyGammaRamp("DISPLAY1", Ramp(70)));
        if (replacementPanel) path = "panel B";
        else current = Ramp(65);
        Assert.True(service.ResetToNative("DISPLAY1"));
        Assert.Equal(1, writes);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("A", null)]
    [InlineData("A", true)]
    public void SharedTargetUnknownHdrOrHdrActiveCannotWrite(string? path, bool? hdr)
    {
        using var service = new WindowsGammaColorService(_ => new(path, hdr), _ => Ramp(100),
            (_, _) => throw new InvalidOperationException("Unexpected write"));
        Assert.False(service.ApplyGammaRamp("GDI", Ramp(70)));
    }

    [Fact]
    public void HdrDeferThenDisposeRestoresWhenSdrReturns()
    {
        GammaRamp before = Ramp(95), current = before;
        bool hdr = false;
        using var service = new WindowsGammaColorService(_ => new("A", hdr), _ => current,
            (_, ramp) => { current = ramp; return true; });
        Assert.True(service.ApplyGammaRamp("GDI", Ramp(60)));
        hdr = true;
        Assert.False(service.ResetToNative("GDI"));
        Assert.NotEqual(before.Blue[200], current.Blue[200]);
        hdr = false;
        service.Dispose();
        Assert.Equal(before.Blue, current.Blue);
    }

    [Theory]
    [InlineData("serial A", 2)]
    [InlineData("serial B", 1)]
    public void EdidLossDefersRestorationUntilSamePhysicalPanelIsConfirmed(string nextSerial, int expectedWrites)
    {
        string? serial = "serial A";
        var current = Ramp(100);
        int writes = 0;
        using var service = new WindowsGammaColorService(_ => new("same PnP path", false, serial), _ => current,
            (_, ramp) => { writes++; current = ramp; return true; });
        Assert.True(service.ApplyGammaRamp("DISPLAY1", Ramp(70)));
        serial = null;
        Assert.NotNull(service.GetNativeSnapshot("DISPLAY1"));
        Assert.False(service.ResetToNative("DISPLAY1"));
        Assert.Equal(1, writes);
        serial = nextSerial;
        Assert.True(service.ResetToNative("DISPLAY1"));
        Assert.Equal(expectedWrites, writes);
    }

    [Fact]
    public void RepeatingAnAcknowledgedQuantizedLutDoesNotWriteAgain()
    {
        int writes = 0;
        var current = Ramp(100);
        var requested = Ramp(72);
        using var service = new WindowsGammaColorService(_ => new("A", false), _ => current,
            (_, ramp) =>
            {
                writes++;
                current = GammaRamp.CreateIdentity();
                for (int i = 0; i < GammaRamp.EntryCount; i++)
                    current.Blue[i] = (ushort)(ramp.Blue[i] / 257 * 257);
                return true;
            });
        Assert.True(service.ApplyGammaRamp("DISPLAY1", requested));
        Assert.True(service.ApplyGammaRamp("DISPLAY1", requested));
        Assert.Equal(1, writes);
    }
}
