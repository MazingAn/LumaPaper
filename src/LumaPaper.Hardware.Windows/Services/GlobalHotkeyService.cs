using LumaPaper.Core.Interfaces;
using LumaPaper.Hardware.Windows.Native;

namespace LumaPaper.Hardware.Windows.Services;

public sealed class GlobalHotkeyService : IHotkeyService
{
    private const uint RegisterMessage = 0x8000;
    private const uint UnregisterMessage = 0x8001;
    private readonly uint _modifiers;
    private readonly uint[] _keys;
    private readonly bool[] _registered;
    private readonly NativeMessageWindow _window;
    private int _disposed;
    private static readonly HotkeyAction[] Actions =
        [HotkeyAction.BrightnessUp, HotkeyAction.BrightnessDown, HotkeyAction.TogglePaperWhite, HotkeyAction.ResetDefault];

    public event EventHandler<HotkeyAction>? HotkeyPressed;
    internal nint WindowHandle => _window.Handle;

    public GlobalHotkeyService() : this(WinConstants.MOD_WIN | WinConstants.MOD_ALT | WinConstants.MOD_NOREPEAT,
        [WinConstants.VK_UP, WinConstants.VK_DOWN, WinConstants.VK_P, WinConstants.VK_R]) { }

    internal GlobalHotkeyService(uint modifiers, uint[] keys)
    {
        if (keys.Length != Actions.Length) throw new ArgumentException("Expected one key for each action.", nameof(keys));
        _modifiers = modifiers;
        _keys = keys;
        _registered = new bool[keys.Length];
        _window = new("LumaPaper-HotkeyWnd", WinConstants.HWND_MESSAGE, WindowProc);
    }

    public bool RegisterDefaultHotkeys()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return WindowHandle != 0 && User32Interop.SendMessage(WindowHandle, RegisterMessage, 0, 0) != 0;
    }

    public void UnregisterAll()
    {
        if (Volatile.Read(ref _disposed) == 0 && WindowHandle != 0)
            User32Interop.SendMessage(WindowHandle, UnregisterMessage, 0, 0);
    }

    private nint? WindowProc(nint hwnd, uint msg, nuint wParam, nint lParam)
    {
        if (msg == RegisterMessage)
        {
            for (int i = 0; i < _keys.Length; i++)
                if (!_registered[i]) _registered[i] = User32Interop.RegisterHotKey(hwnd, i + 1, _modifiers, _keys[i]);
            return _registered.All(active => active) ? 1 : 0;
        }
        if (msg == UnregisterMessage)
        {
            for (int i = 0; i < _keys.Length; i++)
                if (_registered[i] && User32Interop.UnregisterHotKey(hwnd, i + 1)) _registered[i] = false;
            return 0;
        }
        if (msg == WinConstants.WM_HOTKEY)
        {
            if (wParam >= 1 && wParam <= (nuint)_keys.Length && _registered[(int)wParam - 1])
                HotkeyPressed?.Invoke(this, Actions[(int)wParam - 1]);
            return 0;
        }
        return null;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (WindowHandle != 0) User32Interop.SendMessage(WindowHandle, UnregisterMessage, 0, 0);
        _window.Dispose();
    }
}
