using System.Runtime.InteropServices;
using LumaPaper.Core.Interfaces;
using LumaPaper.Hardware.Windows.Native;
using LumaPaper.Hardware.Windows.Services;
using Xunit;

namespace LumaPaper.Hardware.Windows.Tests;

public class MessageWindowTests
{
    private const HotkeyModifiers TestModifiers = HotkeyModifiers.Control | HotkeyModifiers.Shift | HotkeyModifiers.Alt;
    private static (HotkeyModifiers, uint)[] Chords(params uint[] keys) =>
        keys.Select(key => (TestModifiers, key)).ToArray();

    private static void SendHotkey(GlobalHotkeyService service, HotkeyAction action, uint key, HotkeyModifiers modifiers = TestModifiers) =>
        User32Interop.SendMessage(service.WindowHandle, WinConstants.WM_HOTKEY, (nuint)action + 1,
            (nint)((key << 16) | (uint)modifiers));

    [Fact]
    public void CanReleaseAndReacquireHotkeysAndIgnoreQueuedActionsAfterUnregister()
    {
        // These private test chords use Ctrl+Shift+Alt and F17–F20. SendMessage targets only our HWND.
        var candidates = new[] { Chords(0x80), Chords(0x81), Chords(0x82), Chords(0x83) };
        using var first = new GlobalHotkeyService(candidates);
        using var second = new GlobalHotkeyService(candidates);
        List<HotkeyAction> received = [];
        first.HotkeyPressed += (_, action) => received.Add(action);
        Assert.True(first.RegisterDefaultHotkeys());
        Assert.False(second.RegisterDefaultHotkeys());
        foreach (var binding in first.RegisteredBindings)
            SendHotkey(first, binding.Action, binding.VirtualKey);
        Assert.Equal(Enum.GetValues<HotkeyAction>(), received);
        first.UnregisterAll();
        SendHotkey(first, HotkeyAction.BrightnessUp, 0x80);
        Assert.Empty(first.RegisteredBindings);
        Assert.Equal(4, received.Count);
        Assert.True(second.RegisterDefaultHotkeys());
        Assert.False(first.RegisterDefaultHotkeys());
        second.Dispose();
        Assert.Empty(second.RegisteredBindings);
        Assert.True(first.RegisterDefaultHotkeys());
    }

    [Fact]
    public void ConflictsChoosePerActionAndDispatchOnlyTheRegisteredChord()
    {
        // Isolated F13–F24 chords. Both services ask the actual Windows hotkey manager for ownership.
        using var blocker = new GlobalHotkeyService([Chords(0x80), Chords(0x84), Chords(0x82), Chords(0x85)]);
        using var service = new GlobalHotkeyService([
            Chords(0x80, 0x84, 0x86), Chords(0x81, 0x87), Chords(0x82, 0x85), Chords(0x85, 0x7C)]);
        Assert.True(blocker.RegisterDefaultHotkeys());
        Assert.False(service.RegisterDefaultHotkeys());
        HotkeyBinding[] partial = [
            new(HotkeyAction.BrightnessUp, TestModifiers, 0x86, true),
            new(HotkeyAction.BrightnessDown, TestModifiers, 0x81, false),
            new(HotkeyAction.ResetDefault, TestModifiers, 0x7C, true)];
        Assert.Equal(partial, service.RegisteredBindings);
        List<HotkeyAction> received = [];
        service.HotkeyPressed += (_, action) => received.Add(action);
        SendHotkey(service, HotkeyAction.BrightnessUp, 0x80);
        SendHotkey(service, HotkeyAction.TogglePaperWhite, 0x82);
        SendHotkey(service, HotkeyAction.ResetDefault, 0x7C, HotkeyModifiers.Shift);
        Assert.Empty(received);
        foreach (var binding in partial) SendHotkey(service, binding.Action, binding.VirtualKey);
        Assert.Equal(partial.Select(b => b.Action), received);

        blocker.Dispose();
        Assert.True(service.RegisterDefaultHotkeys());
        Assert.All(partial, binding => Assert.Contains(binding, service.RegisteredBindings));
        Assert.Contains(new(HotkeyAction.TogglePaperWhite, TestModifiers, 0x82, false), service.RegisteredBindings);
        service.UnregisterAll();
        Assert.True(service.RegisterDefaultHotkeys());
        Assert.All(service.RegisteredBindings, binding => Assert.False(binding.IsFallback));
        SendHotkey(service, HotkeyAction.BrightnessUp, 0x86);
        Assert.Equal(partial.Length, received.Count);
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
