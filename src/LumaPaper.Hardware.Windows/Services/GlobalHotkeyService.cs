using System.Runtime.InteropServices;
using LumaPaper.Core.Interfaces;
using LumaPaper.Hardware.Windows.Native;

namespace LumaPaper.Hardware.Windows.Services;

public sealed class GlobalHotkeyService : IHotkeyService
{
    private const uint UnregisterMessage = 0x8001;
    private const string WindowClassName = "LumaPaper_HotkeyMsgWnd";
    private const int HotkeyIdBrightnessUp = 1;
    private const int HotkeyIdBrightnessDown = 2;
    private const int HotkeyIdTogglePaperWhite = 3;
    private const int HotkeyIdResetDefault = 4;

    private readonly WndProcDelegate _wndProc;
    private nint _hWnd;
    private Thread? _messageThread;
    private bool _registered;
    private bool _disposed;
    private volatile bool _running;
    private readonly ManualResetEventSlim _windowReady = new(false);

    public event EventHandler<HotkeyAction>? HotkeyPressed;

    public GlobalHotkeyService()
    {
        _wndProc = WndProc;
    }

    public bool RegisterDefaultHotkeys()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!_running)
        {
            StartMessageLoop();
        }

        _windowReady.Wait(TimeSpan.FromSeconds(2));

        if (_hWnd == IntPtr.Zero)
        {
            return false;
        }

        return _registered;
    }

    public void UnregisterAll()
    {
        if (_hWnd != IntPtr.Zero)
            User32Interop.PostMessage(_hWnd, UnregisterMessage, 0, 0);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        UnregisterAll();
        _running = false;

        if (_hWnd != IntPtr.Zero)
        {
            User32Interop.PostMessage(_hWnd, WinConstants.WM_DESTROY, 0, 0);
        }

        _messageThread?.Join(TimeSpan.FromSeconds(2));
        _windowReady.Dispose();
    }

    private void StartMessageLoop()
    {
        _running = true;

        _messageThread = new Thread(MessageLoopThreadProc)
        {
            IsBackground = true,
            Name = "LumaPaper-HotkeyWnd"
        };
        _messageThread.SetApartmentState(ApartmentState.STA);
        _messageThread.Start();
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
            lpWindowName: "LumaPaper Hotkey Window",
            dwStyle: 0,
            x: 0, y: 0, nWidth: 0, nHeight: 0,
            hWndParent: WinConstants.HWND_MESSAGE,
            hMenu: IntPtr.Zero,
            hInstance: hInstance,
            lpParam: IntPtr.Zero);

        if (_hWnd != IntPtr.Zero)
        {
            uint mods = WinConstants.MOD_WIN | WinConstants.MOD_ALT | WinConstants.MOD_NOREPEAT;

            bool ok = true;
            ok &= User32Interop.RegisterHotKey(_hWnd, HotkeyIdBrightnessUp, mods, WinConstants.VK_UP);
            ok &= User32Interop.RegisterHotKey(_hWnd, HotkeyIdBrightnessDown, mods, WinConstants.VK_DOWN);
            ok &= User32Interop.RegisterHotKey(_hWnd, HotkeyIdTogglePaperWhite, mods, WinConstants.VK_P);
            ok &= User32Interop.RegisterHotKey(_hWnd, HotkeyIdResetDefault, mods, WinConstants.VK_R);

            _registered = ok;
        }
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
        if (msg == UnregisterMessage)
        {
            User32Interop.UnregisterHotKey(_hWnd, HotkeyIdBrightnessUp);
            User32Interop.UnregisterHotKey(_hWnd, HotkeyIdBrightnessDown);
            User32Interop.UnregisterHotKey(_hWnd, HotkeyIdTogglePaperWhite);
            User32Interop.UnregisterHotKey(_hWnd, HotkeyIdResetDefault);
            return IntPtr.Zero;
        }

        if (msg == WinConstants.WM_HOTKEY)
        {
            var action = (int)wParam switch
            {
                HotkeyIdBrightnessUp => (HotkeyAction?)HotkeyAction.BrightnessUp,
                HotkeyIdBrightnessDown => HotkeyAction.BrightnessDown,
                HotkeyIdTogglePaperWhite => HotkeyAction.TogglePaperWhite,
                HotkeyIdResetDefault => HotkeyAction.ResetDefault,
                _ => null
            };

            if (action.HasValue)
            {
                HotkeyPressed?.Invoke(this, action.Value);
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
}
