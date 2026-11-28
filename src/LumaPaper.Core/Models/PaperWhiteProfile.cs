using System.Text.Json.Serialization;

namespace LumaPaper.Core.Models;

public sealed class PaperWhiteProfile
{
    internal PaperWhiteProfile Copy() => (PaperWhiteProfile)MemberwiseClone();
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Name { get; set; } = "Custom Profile";
    public int Kelvin { get; set; } = 4800;
    public int LuminanceNits { get; set; } = 120;
    public double LuminanceScale { get; set; } = 0.82;
    public bool IsBuiltIn { get; set; }
}

public sealed class PaperWhiteProfileCatalog
{
    [JsonPropertyName("$schema")]
    public string Schema { get; set; } = "https://json.lumapaper.dev/v0.1/paper-profile.schema.json";

    public List<PaperWhiteProfile> Profiles { get; set; } = CreateDefaults();

    public static List<PaperWhiteProfile> CreateDefaults() =>
    [
        new PaperWhiteProfile
        {
            Id = "prof-warm-lamp-01",
            Name = "Warm Desk Lamp",
            Kelvin = 4800,
            LuminanceNits = 120,
            LuminanceScale = 0.82,
            IsBuiltIn = true
        },
        new PaperWhiteProfile
        {
            Id = "prof-daylight-window-02",
            Name = "Daylight Window",
            Kelvin = 6200,
            LuminanceNits = 220,
            LuminanceScale = 0.95,
            IsBuiltIn = true
        },
        new PaperWhiteProfile
        {
            Id = "prof-evening-study-03",
            Name = "Evening Study",
            Kelvin = 3900,
            LuminanceNits = 95,
            LuminanceScale = 0.72,
            IsBuiltIn = true
        }
    ];
}
