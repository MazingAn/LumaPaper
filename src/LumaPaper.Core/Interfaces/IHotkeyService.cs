namespace LumaPaper.Core.Interfaces;

public enum HotkeyAction
{
    BrightnessUp,
    BrightnessDown,
    TogglePaperWhite,
    ResetDefault
}

public interface IHotkeyService : IDisposable
{
    event EventHandler<HotkeyAction>? HotkeyPressed;

    bool RegisterDefaultHotkeys();
    void UnregisterAll();
}
