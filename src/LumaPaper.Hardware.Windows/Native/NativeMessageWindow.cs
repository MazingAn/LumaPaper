using System.Runtime.InteropServices;

namespace LumaPaper.Hardware.Windows.Native;

internal sealed record NativeWindowAppearance(string Title, uint Style, uint ExtendedStyle, nint Background, bool PerMonitorDpi);

internal sealed class NativeMessageWindow : IDisposable
{
    private readonly WndProcDelegate _procedure;
    private readonly Func<nint, uint, nuint, nint, nint?> _onMessage;
    private readonly Thread _thread;
    private readonly string _className;
    private readonly nint _parent;
    private readonly NativeWindowAppearance? _appearance;
    private readonly TaskCompletionSource<nint> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _disposed;

    internal nint Handle => _ready.Task.GetAwaiter().GetResult();

    internal NativeMessageWindow(string name, nint parent, Func<nint, uint, nuint, nint, nint?> onMessage, NativeWindowAppearance? appearance = null)
    {
        _onMessage = onMessage;
        _procedure = WindowProc;
        _parent = parent;
        _appearance = appearance;
        // A window class retains its original WndProc even if a second instance tries to register it.
        _className = $"{name}_{Guid.NewGuid():N}";
        _thread = new Thread(Run) { Name = name, IsBackground = true };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _ = Handle;
    }

    private void Run()
    {
        if (_appearance?.PerMonitorDpi == true && SetThreadDpiAwarenessContext(-4) == 0)
        {
            _ready.SetResult(0);
            return;
        }
        nint module = User32Interop.GetModuleHandle(null);
        var cls = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_procedure),
            hInstance = module,
            hbrBackground = _appearance?.Background ?? 0,
            lpszClassName = _className
        };
        if (User32Interop.RegisterClassEx(ref cls) == 0)
        {
            _ready.SetResult(0);
            return;
        }
        try
        {
            nint hwnd = User32Interop.CreateWindowEx(_appearance?.ExtendedStyle ?? 0, _className, _appearance?.Title ?? _thread.Name!, _appearance?.Style ?? 0, 0, 0, 0, 0, _parent, 0, module, 0);
            _ready.SetResult(hwnd);
            if (hwnd == 0) return;
            while (User32Interop.GetMessage(out var msg, 0, 0, 0) > 0)
            {
                User32Interop.TranslateMessage(ref msg);
                User32Interop.DispatchMessage(ref msg);
            }
        }
        finally { User32Interop.UnregisterClass(_className, module); }
    }

    private nint WindowProc(nint hwnd, uint msg, nuint wParam, nint lParam)
    {
        if (msg == WinConstants.WM_DESTROY)
        {
            User32Interop.PostQuitMessage(0);
            return 0;
        }
        try
        {
            if (_onMessage(hwnd, msg, wParam, lParam) is nint result) return result;
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
        return User32Interop.DefWindowProc(hwnd, msg, wParam, lParam);
    }

    [DllImport("user32.dll")] private static extern nint SetThreadDpiAwarenessContext(nint context);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0 || Handle == 0) return;
        User32Interop.PostMessage(Handle, 0x10, 0, 0); // WM_CLOSE destroys the window on its owner thread.
        if (Thread.CurrentThread != _thread) _thread.Join();
    }
}
