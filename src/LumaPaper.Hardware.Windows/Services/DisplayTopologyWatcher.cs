using System.Runtime.InteropServices;
using LumaPaper.Hardware.Windows.Native;

namespace LumaPaper.Hardware.Windows.Services;

public sealed class DisplayTopologyWatcher : IDisposable
{
    private readonly object _gate = new();
    private readonly NativeMessageWindow _window;
    private readonly nint _deviceNotification;
    private readonly Timer _timer;
    private bool _disposed;
    private const int SettleDelayMs = 1500;

    internal static readonly Guid MonitorInterface = new("e6f07b5f-ee97-4a90-b076-33f57bf4eaa7");
    internal nint WindowHandle => _window.Handle;
    public event EventHandler? TopologyChanged;

    public DisplayTopologyWatcher()
    {
        _timer = new Timer(_ => TopologyChanged?.Invoke(this, EventArgs.Empty));
        _window = new("LumaPaper-TopologyWnd", 0, WindowProc);
        if (WindowHandle == 0) return;
        var filter = new MonitorBroadcast
        {
            Size = (uint)Marshal.SizeOf<MonitorBroadcast>(), DeviceType = 5, ClassGuid = MonitorInterface
        };
        _deviceNotification = RegisterDeviceNotification(WindowHandle, ref filter, 0);
    }

    private nint? WindowProc(nint hwnd, uint msg, nuint wParam, nint lParam)
    {
        bool monitorChanged = false;
        if (msg == 0x0219 && wParam is 0x8000 or 0x8004 && lParam != 0) // WM_DEVICECHANGE: arrival/removal
        {
            if (Marshal.ReadInt32(lParam) >= Marshal.SizeOf<MonitorBroadcast>() && Marshal.ReadInt32(lParam, 4) == 5)
                monitorChanged = Marshal.PtrToStructure<MonitorBroadcast>(lParam).ClassGuid == MonitorInterface;
        }
        bool resumed = msg == WinConstants.WM_POWERBROADCAST && wParam is
            WinConstants.PBT_APMRESUMESUSPEND or WinConstants.PBT_APMRESUMEAUTOMATIC;
        if (!monitorChanged && !resumed && msg != WinConstants.WM_DISPLAYCHANGE) return null;
        lock (_gate)
        {
            if (!_disposed) _timer.Change(SettleDelayMs, Timeout.Infinite);
        }
        return resumed || monitorChanged ? 1 : 0;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _timer.Dispose();
        }
        if (_deviceNotification != 0) UnregisterDeviceNotification(_deviceNotification);
        _window.Dispose();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct MonitorBroadcast
    {
        public uint Size;
        public uint DeviceType;
        public uint Reserved;
        public Guid ClassGuid;
        public char Name;
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint RegisterDeviceNotification(nint recipient, ref MonitorBroadcast filter, uint flags);
    [DllImport("user32.dll")]
    private static extern bool UnregisterDeviceNotification(nint registration);
}
