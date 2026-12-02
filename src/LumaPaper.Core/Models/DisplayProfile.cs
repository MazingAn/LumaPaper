using System.Text.Json.Serialization;

namespace LumaPaper.Core.Models;

public sealed class DisplayProfile
{
    internal DisplayProfile Copy() => (DisplayProfile)MemberwiseClone();
    [JsonPropertyName("$schema")]
    public string Schema { get; set; } = "https://json.lumapaper.dev/v0.1/display-profile.schema.json";

    public string DisplayId { get; set; } = string.Empty;
    public string GdiDeviceName { get; set; } = string.Empty;
    public string EdidModel { get; set; } = string.Empty;
    public string SerialNumberHash { get; set; } = string.Empty;
    public bool DdcSupported { get; set; }
    public bool WmiSupported { get; set; }
    [JsonIgnore]
    public bool LastApplyFailed { get; set; }
    internal bool BrightnessApplyFailed { get; private set; }
    private bool _whitePointApplyFailed;

    internal bool RecordBrightnessResult(bool applied)
    {
        BrightnessApplyFailed = !applied;
        LastApplyFailed = BrightnessApplyFailed || _whitePointApplyFailed;
        return applied;
    }

    internal bool RecordWhitePointResult(bool applied)
    {
        _whitePointApplyFailed = !applied;
        LastApplyFailed = BrightnessApplyFailed || _whitePointApplyFailed;
        return applied;
    }
    public bool HdrActive { get; set; }
    public int HardwareDefaultBrightness { get; set; } = 65;
    public int UserOffset { get; set; }
    public int CurrentBrightness { get; set; } = 65;
    // Null identifies a profile from a release that only stored the global mode.
    public AdaptationMode? BrightnessMode { get; set; }
    public bool BrightnessManaged { get; set; }
    public bool SoftwareBrightnessFallback { get; set; }
    public int? ManualWhitePointKelvin { get; set; }
    public bool PaperWhiteEnabled { get; set; }
    public string ActivePaperProfileId { get; set; } = "prof-warm-lamp-01";
}
