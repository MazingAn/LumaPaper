using LumaPaper.Core.Interfaces;
using LumaPaper.Hardware.Windows.Native;

namespace LumaPaper.Hardware.Windows.Services;

public sealed class GlobalHotkeyService : IHotkeyService
{
    private const uint RegisterMessage = 0x8000;
    private const uint UnregisterMessage = 0x8001;
    private readonly (HotkeyModifiers Modifiers, uint Key)[][] _candidates;
    private readonly HotkeyBinding?[] _registered = new HotkeyBinding?[Actions.Length];
    private volatile IReadOnlyList<HotkeyBinding> _bindings = Array.Empty<HotkeyBinding>();
    private readonly NativeMessageWindow _window;
    private int _disposed;
    private static readonly HotkeyAction[] Actions =
        [HotkeyAction.BrightnessUp, HotkeyAction.BrightnessDown, HotkeyAction.TogglePaperWhite, HotkeyAction.ResetDefault];

    public event EventHandler<HotkeyAction>? HotkeyPressed;
    public IReadOnlyList<HotkeyBinding> RegisteredBindings => _bindings;
    internal nint WindowHandle => _window.Handle;

    public GlobalHotkeyService() : this([
        Candidates(WinConstants.VK_UP, 0x75),   // F6
        Candidates(WinConstants.VK_DOWN, 0x76), // F7
        Candidates(WinConstants.VK_P, 0x77),    // F8
        Candidates(WinConstants.VK_R, 0x78)     // F9
    ]) { }

    private static (HotkeyModifiers, uint)[] Candidates(uint key, uint functionKey)
    {
        const HotkeyModifiers alternate = HotkeyModifiers.Control | HotkeyModifiers.Alt | HotkeyModifiers.Shift;
        return [(HotkeyModifiers.Windows | HotkeyModifiers.Alt, key), (alternate, key), (alternate, functionKey)];
    }

    internal GlobalHotkeyService((HotkeyModifiers Modifiers, uint Key)[][] candidates)
    {
        if (candidates.Length != Actions.Length) throw new ArgumentException("Expected candidates for each action.", nameof(candidates));
        _candidates = candidates;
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
            for (int i = 0; i < Actions.Length; i++)
            {
                if (_registered[i] != null) continue;
                for (int choice = 0; choice < _candidates[i].Length; choice++)
                {
                    var (modifiers, key) = _candidates[i][choice];
                    if (!User32Interop.RegisterHotKey(hwnd, i + 1, (uint)modifiers | WinConstants.MOD_NOREPEAT, key)) continue;
                    _registered[i] = new(Actions[i], modifiers, key, choice != 0);
                    break;
                }
            }
            PublishBindings();
            return _bindings.Count == Actions.Length ? 1 : 0;
        }
        if (msg == UnregisterMessage)
        {
            for (int i = 0; i < Actions.Length; i++)
                if (_registered[i] != null && User32Interop.UnregisterHotKey(hwnd, i + 1)) _registered[i] = null;
            PublishBindings();
            return 0;
        }
        if (msg == WinConstants.WM_HOTKEY)
        {
            uint chord = (uint)lParam;
            if (wParam >= 1 && wParam <= (nuint)Actions.Length && _registered[(int)wParam - 1] is { } binding
                && chord >> 16 == binding.VirtualKey && (chord & 0xFFFF & ~WinConstants.MOD_NOREPEAT) == (uint)binding.Modifiers)
                HotkeyPressed?.Invoke(this, binding.Action);
            return 0;
        }
        return null;
    }

    private void PublishBindings() => _bindings = Array.AsReadOnly(_registered.OfType<HotkeyBinding>().ToArray());

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (WindowHandle != 0) User32Interop.SendMessage(WindowHandle, UnregisterMessage, 0, 0);
        _window.Dispose();
        _bindings = Array.Empty<HotkeyBinding>();
    }
}
