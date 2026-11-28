namespace LumaPaper.Core.Interfaces;

public enum HotkeyAction
{
    BrightnessUp,
    BrightnessDown,
    TogglePaperWhite,
    ResetDefault
}

[Flags]
public enum HotkeyModifiers : uint
{
    Alt = 1,
    Control = 2,
    Shift = 4,
    Windows = 8
}

public sealed record HotkeyBinding(HotkeyAction Action, HotkeyModifiers Modifiers, uint VirtualKey, bool IsFallback);

public interface IHotkeyService : IDisposable
{
    event EventHandler<HotkeyAction>? HotkeyPressed;
    IReadOnlyList<HotkeyBinding> RegisteredBindings { get; }

    bool RegisterDefaultHotkeys();
    void UnregisterAll();
}
