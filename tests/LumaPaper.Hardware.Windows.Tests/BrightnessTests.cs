using LumaPaper.Hardware.Windows.Services;
using LumaPaper.Core.Models;
using Xunit;

namespace LumaPaper.Hardware.Windows.Tests;

public class BrightnessTests
{
    [Theory]
    [InlineData("path-A", "AUS", "34FA", "001", false, true)]
    [InlineData("path-a", "AUS", "34FA", "001", false, true)]
    [InlineData("path-B", "AUS", "34FA", "001", false, false)]
    [InlineData("path-A", "AUS", "34FA", "002", false, false)]
    [InlineData("path-A", "UNK", "0000", "", false, false)]
    [InlineData("path-A", "AUS", "34FA", "001", true, false)]
    [InlineData("", "AUS", "34FA", "001", false, false)]
    public void DdcCapabilityCanOnlySurviveATransientReadFailureOnTheSamePanel(
        string path, string manufacturer, string product, string serial, bool previouslySuspended, bool canReuse)
    {
        var previous = new DisplayIdentity
        {
            DisplayId = "AUS-34FA-001", GdiDeviceName = "DISPLAY1", ManufacturerCode = "AUS",
            ProductCode = "34FA", SerialNumberHash = "001", IsControlSuspended = previouslySuspended
        };
        Assert.Equal(canReuse, WindowsDisplayHardwareService.SamePanel("path-A", previous, path, manufacturer, product, serial));
    }

    [Fact]
    public void SuccessfulDriverReturnWithUnchangedReadbackIsRejected()
    {
        var writes = new List<(bool Vcp, uint Level)>();
        bool applied = WindowsDisplayHardwareService.WriteDdcBrightness(51, _ => new(0, 50, 100),
            (vcp, level) => { writes.Add((vcp, level)); return true; });
        Assert.False(applied);
        Assert.Equal([(false, 51u), (true, 51u)], writes);
    }

    [Theory]
    [InlineData(false, 10, 110)]
    [InlineData(true, 0, 255)]
    public void EachProtocolTranslatesPercentAndVerifiesNativeUnits(bool vcp, int min, int max)
    {
        uint current = (uint)min;
        var writes = new List<uint>();
        bool applied = WindowsDisplayHardwareService.WriteDdcBrightness(60,
            channel => channel == vcp ? new((uint)min, current, (uint)max) : null,
            (channel, level) => { Assert.Equal(vcp, channel); writes.Add(level); current = level; return true; });
        Assert.True(applied);
        Assert.Equal((uint)(min + (max - min) * .6), Assert.Single(writes));
    }

    [Fact]
    public void ConfirmedVcpChangeBecomesTheSourceOfSubsequentReads()
    {
        uint vcp = 50;
        bool preferVcp = false;
        WindowsDisplayHardwareService.BrightnessRange? Read(bool alternate) => new(0, alternate ? vcp : 50, 100);
        Assert.True(WindowsDisplayHardwareService.WriteDdcBrightness(51, Read,
            (alternate, level) => { if (alternate) vcp = level; return true; },
            preferVcp, verified => preferVcp = verified));
        Assert.True(preferVcp);
        Assert.Equal(51, WindowsDisplayHardwareService.ReadDdcBrightness(preferVcp, Read));
    }

    [Fact]
    public void MatchingBrightnessDoesNotWriteToDevice()
    {
        Assert.True(WindowsDisplayHardwareService.WriteDdcBrightness(50, _ => new(0, 50, 100),
            (_, _) => throw new InvalidOperationException()));
    }

    [Fact]
    public async Task CancelledLatestRequestDoesNotWriteAndOlderLiveRequestIsKept()
    {
        var writes = new List<(string, int)>();
        using var writer = new BrightnessWriter((d, p) => { writes.Add((d, p)); return true; });
        using var stop = new CancellationTokenSource();
        var first = writer.Enqueue("A", 40, default);
        var latest = writer.Enqueue("A", 80, stop.Token);
        var other = writer.Enqueue("B", 35, default);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => latest);
        Assert.True(await first);
        Assert.True(await other);
        Assert.Equal([("A", 40), ("B", 35)], writes);
    }

    [Fact]
    public async Task DisposalCompletesQueuedRequestsAndDiscardsPendingWrites()
    {
        var writer = new BrightnessWriter((_, _) => throw new InvalidOperationException());
        var request = writer.Enqueue("A", 50, default);
        writer.Dispose();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request.WaitAsync(TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public async Task ThrowingDriverDoesNotStopOtherDisplaysOrFutureRequests()
    {
        using var writer = new BrightnessWriter((d, _) => d == "A" ? throw new InvalidOperationException() : true);
        var a = writer.Enqueue("A", 40, default);
        var b = writer.Enqueue("B", 40, default);
        Assert.False(await a);
        Assert.True(await b);
        Assert.True(await writer.Enqueue("B", 35, default));
    }
}
