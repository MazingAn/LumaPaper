using System.Runtime.InteropServices;
using LumaPaper.Hardware.Windows.Native;

namespace LumaPaper.Hardware.Windows.Services;

internal interface IDimmingLayer : IDisposable
{
    bool Apply(byte alpha);
}

// One black, input-transparent window per independent SDR output. No rendering loop or UI framework.
internal sealed class WindowsDimmingLayer : IDimmingLayer
{
    private const uint ApplyMessage = 0x8170, RaiseMessage = 0x8171, StopMessage = 0x8172;
    private const uint Topmost = 0x8, Transparent = 0x20, ToolWindow = 0x80, Layered = 0x80000, NoActivate = 0x08000000;
    private const uint Styles = Topmost | Transparent | ToolWindow | Layered | NoActivate;
    private const uint LwaAlpha = 2, NoActivatePos = 0x10, Show = 0x40, NoOwnerZOrder = 0x200;
    private const uint WmSessionChange = 0x02B1, ForegroundEvent = 3, MenuPopupStart = 6, ObjectShow = 0x8002, DesktopSwitch = 0x20;
    private readonly string _device;
    private readonly Func<bool> _safeOutput;
    private readonly NativeMessageWindow _window;
    private readonly WinEventCallback _onWinEvent;
    private readonly List<nint> _hooks = [];
    private nint _hwnd;
    private RECT _bounds;
    private byte _alpha;
    private bool _listening, _sessionNotifications, _sessionUnavailable;
    private int _raisePending;
    private int _disposed;

    public WindowsDimmingLayer(string device, Func<bool> safeOutput)
    {
        _device = device;
        _safeOutput = safeOutput;
        _onWinEvent = OnWinEvent;
        _window = new NativeMessageWindow("LumaPaper-Dimming-Overlay", 0, WindowProc,
            new("LumaPaper display dimmer", 0x80000000, Styles, GetStockObject(4), true)); // WS_POPUP, BLACK_BRUSH
    }

    public bool Apply(byte alpha) =>
        _window.Handle != 0 && User32Interop.SendMessage(_window.Handle, ApplyMessage, alpha, 0) != 0;

    private nint? WindowProc(nint hwnd, uint msg, nuint wParam, nint lParam)
    {
        switch (msg)
        {
            case ApplyMessage:
                _hwnd = hwnd;
                _alpha = (byte)wParam;
                StartListening();
                return PositionAndVerify(hwnd) ? 1 : 0;

            case RaiseMessage:
                Interlocked.Exchange(ref _raisePending, 0);
                if (_alpha != 0) PositionAndVerify(hwnd);
                return 0;

            case StopMessage:
                _alpha = 0;
                ShowWindow(hwnd, 0);
                foreach (nint hook in _hooks) UnhookWinEvent(hook);
                _hooks.Clear();
                if (_sessionNotifications) WTSUnRegisterSessionNotification(hwnd);
                return 0;

            case WinConstants.WM_DISPLAYCHANGE:
            case 0x02e0: // WM_DPICHANGED; the monitor's full physical bounds are authoritative.
            case 0x031e: // WM_DWMCOMPOSITIONCHANGED
                if (_alpha != 0) { ShowWindow(hwnd, 0); ScheduleRaise(); }
                return 0;

            case WmSessionChange:
                if (wParam is 2 or 4 or 7) { _sessionUnavailable = true; ShowWindow(hwnd, 0); } // disconnect / lock
                if (wParam is 1 or 3 or 8) { _sessionUnavailable = false; ScheduleRaise(); }
                return 0;

            case WinConstants.WM_POWERBROADCAST:
                if (wParam == WinConstants.PBT_APMSUSPEND) { _sessionUnavailable = true; ShowWindow(hwnd, 0); }
                if (wParam is WinConstants.PBT_APMRESUMESUSPEND or WinConstants.PBT_APMRESUMEAUTOMATIC)
                { _sessionUnavailable = false; ScheduleRaise(); }
                return 1;

            case 0x0084: return -1; // WM_NCHITTEST / HTTRANSPARENT
            case 0x0021: return 3;  // WM_MOUSEACTIVATE / MA_NOACTIVATE
            default: return null;
        }
    }

    private void StartListening()
    {
        if (_listening) return;
        _listening = true;
        _sessionNotifications = WTSRegisterSessionNotification(_hwnd, 0);
        foreach (uint evt in new[] { ForegroundEvent, MenuPopupStart, ObjectShow, DesktopSwitch })
        {
            nint hook = SetWinEventHook(evt, evt, 0, _onWinEvent, 0, 0, 0); // out of context, delivered on the window thread
            if (hook != 0) _hooks.Add(hook);
        }
    }

    private void OnWinEvent(nint hook, uint evt, nint hwnd, int obj, int child, uint thread, uint timestamp)
    {
        if (_alpha == 0 || hwnd == _hwnd) return;
        if (evt == DesktopSwitch) { ScheduleRaise(); return; }
        if (hwnd == 0 || !IsWindowVisible(hwnd) || GetAncestor(hwnd, 2) != hwnd) return;
        if (evt == ObjectShow && (obj != 0 || child != 0 || (GetWindowLongW(hwnd, -20) & Topmost) == 0)) return;
        if (GetWindowRect(hwnd, out var other) && other.Left < _bounds.Right && other.Right > _bounds.Left &&
            other.Top < _bounds.Bottom && other.Bottom > _bounds.Top) ScheduleRaise();
    }

    private void ScheduleRaise()
    {
        if (_hwnd != 0 && Interlocked.Exchange(ref _raisePending, 1) == 0)
            User32Interop.PostMessage(_hwnd, RaiseMessage, 0, 0);
    }

    private bool PositionAndVerify(nint hwnd)
    {
        if (_sessionUnavailable || !_safeOutput() || !MonitorBounds(out var bounds) ||
            DwmIsCompositionEnabled(out bool compositing) < 0 || !compositing)
        {
            ShowWindow(hwnd, 0);
            return false;
        }
        bool needsPaint = !IsWindowVisible(hwnd) ||
            _bounds.Right - _bounds.Left != bounds.Right - bounds.Left || _bounds.Bottom - _bounds.Top != bounds.Bottom - bounds.Top;
        _bounds = bounds;
        if (!SetLayeredWindowAttributes(hwnd, 0, _alpha, LwaAlpha) ||
            !SetWindowPos(hwnd, -1, bounds.Left, bounds.Top, bounds.Right - bounds.Left, bounds.Bottom - bounds.Top,
                          NoActivatePos | Show | NoOwnerZOrder) ||
            (needsPaint && !RedrawWindow(hwnd, 0, 0, 0x105)) || // invalidate, erase, paint synchronously
            DwmFlush() < 0 || !IsWindowVisible(hwnd) || GetForegroundWindow() == hwnd ||
            (GetWindowLongW(hwnd, -20) & Styles) != Styles ||
            DwmGetWindowAttribute(hwnd, 14, out int cloaked, sizeof(int)) < 0 || cloaked != 0 ||
            !GetLayeredWindowAttributes(hwnd, out _, out byte readAlpha, out uint flags) ||
            readAlpha != _alpha || (flags & LwaAlpha) == 0 ||
            !GetWindowRect(hwnd, out var actual) || actual.Left != bounds.Left || actual.Right != bounds.Right ||
            actual.Top != bounds.Top || actual.Bottom != bounds.Bottom || !_safeOutput())
        {
            ShowWindow(hwnd, 0);
            return false;
        }
        return true;
    }

    private bool MonitorBounds(out RECT bounds)
    {
        RECT found = default;
        User32Interop.EnumDisplayMonitors(0, 0, (nint h, nint _, ref RECT _, nint _) =>
        {
            var info = new MONITORINFOEX { cbSize = (uint)Marshal.SizeOf<MONITORINFOEX>() };
            if (User32Interop.GetMonitorInfo(h, ref info) && string.Equals(info.szDevice, _device, StringComparison.OrdinalIgnoreCase))
            {
                found = info.rcMonitor;
                return false;
            }
            return true;
        }, 0);
        bounds = found;
        return bounds.Right > bounds.Left && bounds.Bottom > bounds.Top;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_window.Handle != 0) User32Interop.SendMessage(_window.Handle, StopMessage, 0, 0);
        _window.Dispose();
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void WinEventCallback(nint hook, uint evt, nint hwnd, int obj, int child, uint thread, uint timestamp);
    [DllImport("user32.dll")] private static extern nint SetWinEventHook(uint min, uint max, nint module, WinEventCallback callback, uint process, uint thread, uint flags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(nint hook);
    [DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(nint hwnd, uint key, byte alpha, uint flags);
    [DllImport("user32.dll")] private static extern bool GetLayeredWindowAttributes(nint hwnd, out uint key, out byte alpha, out uint flags);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern bool RedrawWindow(nint hwnd, nint update, nint region, uint flags);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int command);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out RECT rect);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint hwnd, uint flags);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowLongW(nint hwnd, int index);
    [DllImport("gdi32.dll")] private static extern nint GetStockObject(int index);
    [DllImport("dwmapi.dll")] private static extern int DwmIsCompositionEnabled(out bool enabled);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint hwnd, uint attribute, out int value, int bytes);
    [DllImport("dwmapi.dll")] private static extern int DwmFlush();
    [DllImport("wtsapi32.dll")] private static extern bool WTSRegisterSessionNotification(nint hwnd, uint flags);
    [DllImport("wtsapi32.dll")] private static extern bool WTSUnRegisterSessionNotification(nint hwnd);
}
