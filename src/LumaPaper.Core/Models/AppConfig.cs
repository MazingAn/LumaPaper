using System.Text.Json.Serialization;

namespace LumaPaper.Core.Models;

[JsonConverter(typeof(JsonStringEnumConverter<AdaptationMode>))]
public enum AdaptationMode
{
    Manual,
    SolarSchedule,
    AutoSensor
}

public sealed class HotkeyConfig
{
    internal HotkeyConfig Copy() => (HotkeyConfig)MemberwiseClone();
    public string BrightnessUp { get; set; } = "Win+Alt+Up";
    public string BrightnessDown { get; set; } = "Win+Alt+Down";
    public string TogglePaperWhite { get; set; } = "Win+Alt+P";
    public string ResetDefault { get; set; } = "Win+Alt+R";
}

public sealed class AppConfig
{
    internal AppConfig Copy()
    {
        var copy = (AppConfig)MemberwiseClone();
        copy.Hotkeys = Hotkeys.Copy();
        copy.SolarLocation = SolarLocation.Copy();
        return copy;
    }
    [JsonPropertyName("$schema")]
    public string Schema { get; set; } = "https://json.lumapaper.dev/v0.1/app-config.schema.json";

    public AdaptationMode ActiveMode { get; set; } = AdaptationMode.Manual;
    public string? Language { get; set; }
    public int OverrideCooldownMinutes { get; set; } = 30;
    public bool LaunchAtStartup { get; set; }
    public bool MinimizeToTrayOnClose { get; set; } = true;
    public HotkeyConfig Hotkeys { get; set; } = new();
    public SolarCoordinates SolarLocation { get; set; } = new();
}
