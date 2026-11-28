using System.Runtime.InteropServices;
using LumaPaper.Core.Interfaces;
using LumaPaper.Hardware.Windows.Native;
using LumaPaper.Hardware.Windows.Services;
using Xunit;

namespace LumaPaper.Hardware.Windows.Tests;

public class MessageWindowTests
{
    [Fact]
    public void CanReleaseAndReacquireHotkeysAndIgnoreQueuedActionsAfterUnregister()
    {
        // These private test chords use Ctrl+Shift+Alt and F17–F20. SendMessage targets only our HWND.
        uint[] keys = [0x80, 0x81, 0x82, 0x83];
        using var first = new GlobalHotkeyService(0x4007, keys);
        using var second = new GlobalHotkeyService(0x4007, keys);
        List<HotkeyAction> received = [];
        first.HotkeyPressed += (_, action) => received.Add(action);
        Assert.True(first.RegisterDefaultHotkeys());
        Assert.False(second.RegisterDefaultHotkeys());
        for (nuint id = 1; id <= 4; id++)
            User32Interop.SendMessage(first.WindowHandle, WinConstants.WM_HOTKEY, id, 0);
        Assert.Equal(Enum.GetValues<HotkeyAction>(), received);
        first.UnregisterAll();
        User32Interop.SendMessage(first.WindowHandle, WinConstants.WM_HOTKEY, 1, 0);
        Assert.Equal(4, received.Count);
        Assert.True(second.RegisterDefaultHotkeys());
        Assert.False(first.RegisterDefaultHotkeys());
        second.Dispose();
        Assert.True(first.RegisterDefaultHotkeys());
    }

    [Fact]
    public async Task MonitorArrivalAndRemovalUseOnlyTheTargetWindowAndCoalesce()
    {
        using var first = new DisplayTopologyWatcher();
        using var second = new DisplayTopologyWatcher();
        int firstEvents = 0, secondEvents = 0;
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        first.TopologyChanged += (_, _) => { Interlocked.Increment(ref firstEvents); received.TrySetResult(); };
        second.TopologyChanged += (_, _) => Interlocked.Increment(ref secondEvents);
        SendDeviceEvent(first.WindowHandle, DisplayTopologyWatcher.MonitorInterface, 0x8000);
        SendDeviceEvent(first.WindowHandle, DisplayTopologyWatcher.MonitorInterface, 0x8004);
        SendDeviceEvent(second.WindowHandle, Guid.Empty, 0x8000);
        await received.Task.WaitAsync(TimeSpan.FromSeconds(4));
        Assert.Equal(1, Volatile.Read(ref firstEvents));
        Assert.Equal(0, Volatile.Read(ref secondEvents));
    }

    [Fact]
    public async Task ResolutionAndPowerResumeCoalesceAndDisposingCancelsPendingRefresh()
    {
        using var watcher = new DisplayTopologyWatcher();
        int events = 0;
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        watcher.TopologyChanged += (_, _) => { Interlocked.Increment(ref events); received.TrySetResult(); };
        User32Interop.SendMessage(watcher.WindowHandle, WinConstants.WM_DISPLAYCHANGE, 0, 0);
        User32Interop.SendMessage(watcher.WindowHandle, WinConstants.WM_POWERBROADCAST, WinConstants.PBT_APMRESUMEAUTOMATIC, 0);
        await received.Task.WaitAsync(TimeSpan.FromSeconds(4));
        User32Interop.SendMessage(watcher.WindowHandle, WinConstants.WM_DISPLAYCHANGE, 0, 0);
        watcher.Dispose();
        await Task.Delay(1600);
        Assert.Equal(1, events);
    }

    private static void SendDeviceEvent(nint hwnd, Guid classGuid, nuint eventCode)
    {
        var data = new DisplayTopologyWatcher.MonitorBroadcast
        {
            Size = (uint)Marshal.SizeOf<DisplayTopologyWatcher.MonitorBroadcast>(),
            DeviceType = 5,
            ClassGuid = classGuid
        };
        nint buffer = Marshal.AllocHGlobal((int)data.Size);
        try
        {
            Marshal.StructureToPtr(data, buffer, false);
            User32Interop.SendMessage(hwnd, 0x219, eventCode, buffer);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }
}
