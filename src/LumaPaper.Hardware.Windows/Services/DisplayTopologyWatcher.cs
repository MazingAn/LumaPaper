using System.Runtime.InteropServices;
using LumaPaper.Hardware.Windows.Native;

namespace LumaPaper.Hardware.Windows.Services;

/// <summary>
/// Listens for WM_DISPLAYCHANGE and WM_POWERBROADCAST (resume events) using a hidden top-level window,
/// then fires TopologyChanged after a 1500ms settle delay to give the OS time to stabilize after
/// a monitor hotplug or power resume.
/// </summary>
public sealed class DisplayTopologyWatcher : IDisposable
{
    private const string WindowClassName = "LumaPaper_TopologyWatcher";
    private const int SettleDelayMs = 1500;

    private readonly WndProcDelegate _wndProc;
    private nint _hWnd;
    private Thread? _messageThread;
    private volatile bool _running;
    private bool _disposed;
    private readonly ManualResetEventSlim _windowReady = new(false);
    private CancellationTokenSource? _settleCts;

    public event EventHandler? TopologyChanged;

    public DisplayTopologyWatcher()
    {
        _wndProc = WndProc;
        StartMessageLoop();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _running = false;
        _settleCts?.Cancel();

        if (_hWnd != IntPtr.Zero)
        {
            User32Interop.PostMessage(_hWnd, WinConstants.WM_DESTROY, 0, 0);
        }

        _messageThread?.Join(TimeSpan.FromSeconds(2));
        _windowReady.Dispose();
        _settleCts?.Dispose();
    }

    private void StartMessageLoop()
    {
        _running = true;

        _messageThread = new Thread(MessageLoopThreadProc)
        {
            IsBackground = true,
            Name = "LumaPaper-TopologyWnd"
        };
        _messageThread.SetApartmentState(ApartmentState.STA);
        _messageThread.Start();

        _windowReady.Wait(TimeSpan.FromSeconds(2));
    }

    private void MessageLoopThreadProc()
    {
        nint hInstance = User32Interop.GetModuleHandle(null);

        var wndClass = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = hInstance,
            lpszClassName = WindowClassName
        };

        User32Interop.RegisterClassEx(ref wndClass);

        _hWnd = User32Interop.CreateWindowEx(
            dwExStyle: 0,
            lpClassName: WindowClassName,
            lpWindowName: "LumaPaper Topology Watcher",
            dwStyle: 0,
            x: 0, y: 0, nWidth: 0, nHeight: 0,
            hWndParent: IntPtr.Zero,
            hMenu: IntPtr.Zero,
            hInstance: hInstance,
            lpParam: IntPtr.Zero);

        _windowReady.Set();

        if (_hWnd == IntPtr.Zero)
        {
            User32Interop.UnregisterClass(WindowClassName, hInstance);
            return;
        }

        while (_running)
        {
            int ret = User32Interop.GetMessage(out MSG msg, _hWnd, 0, 0);
            if (ret == 0 || ret == -1)
            {
                break;
            }

            User32Interop.TranslateMessage(ref msg);
            User32Interop.DispatchMessage(ref msg);
        }

        if (_hWnd != IntPtr.Zero)
        {
            User32Interop.DestroyWindow(_hWnd);
            _hWnd = IntPtr.Zero;
        }

        User32Interop.UnregisterClass(WindowClassName, hInstance);
    }

    private nint WndProc(nint hwnd, uint msg, nuint wParam, nint lParam)
    {
        if (msg == WinConstants.WM_DISPLAYCHANGE)
        {
            ScheduleTopologyRefresh();
            return IntPtr.Zero;
        }

        if (msg == WinConstants.WM_POWERBROADCAST)
        {
            int eventCode = (int)wParam;
            if (eventCode == WinConstants.PBT_APMRESUMESUSPEND ||
                eventCode == WinConstants.PBT_APMRESUMEAUTOMATIC)
            {
                ScheduleTopologyRefresh();
            }

            return IntPtr.Zero;
        }

        if (msg == WinConstants.WM_DESTROY)
        {
            _running = false;
            User32Interop.PostQuitMessage(0);
            return IntPtr.Zero;
        }

        return User32Interop.DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private void ScheduleTopologyRefresh()
    {
        // Cancel any pending settle timer and start fresh to coalesce rapid events
        var oldCts = _settleCts;
        _settleCts = new CancellationTokenSource();
        oldCts?.Cancel();
        oldCts?.Dispose();

        var token = _settleCts.Token;

        _ = Task.Delay(SettleDelayMs, token).ContinueWith(t =>
        {
            if (t.IsCompletedSuccessfully && !_disposed)
            {
                TopologyChanged?.Invoke(this, EventArgs.Empty);
            }
        }, TaskScheduler.Default);
    }
}
