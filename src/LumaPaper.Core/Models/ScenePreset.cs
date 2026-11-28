namespace LumaPaper.Core.Models;

public sealed record ScenePreset(string Id, string Name, int TargetBrightness, string Description)
{
    public static IReadOnlyList<ScenePreset> BuiltInPresets { get; } =
    [
        new("night", "Night Reading", 15, "Darkened environment / high contrast text consumption"),
        new("paper", "Paper Reading", 40, "Standard indoor office with ambient lamp illumination"),
        new("indoor", "Indoor Balance", 65, "Balanced daytime indoor environment"),
        new("bright", "Bright Environment", 90, "High sun glare / bright window illumination")
    ];
}

public sealed class GammaRamp
{
    public const int EntryCount = 256;

    public ushort[] Red { get; } = new ushort[EntryCount];
    public ushort[] Green { get; } = new ushort[EntryCount];
    public ushort[] Blue { get; } = new ushort[EntryCount];

    public static GammaRamp CreateIdentity()
    {
        var ramp = new GammaRamp();
        for (int i = 0; i < EntryCount; i++)
        {
            ushort value = (ushort)(i * 257);
            ramp.Red[i] = value;
            ramp.Green[i] = value;
            ramp.Blue[i] = value;
        }
        return ramp;
    }
}
