namespace LumaPaper.Core.Models;

public enum BrightnessProtocol
{
    DdcCi,
    Wmi,
    SoftwareGamma,
    Unavailable
}

public sealed record DisplayIdentity
{
    public required string DisplayId { get; init; }
    public required string GdiDeviceName { get; init; }
    public string EdidModel { get; init; } = "Generic Monitor";
    public string ManufacturerCode { get; init; } = "UNK";
    public string ProductCode { get; init; } = "0000";
    public string SerialNumberHash { get; init; } = string.Empty;
    public string? Resolution { get; init; }
    public double? NativeGamma { get; init; }
    public bool IsPrimary { get; init; }
    public bool IsLaptop { get; init; }
    public bool IsHdrCapable { get; init; }
    public bool IsHdrActive { get; init; }
    public int MaxLuminanceNits { get; init; }
    public int MaxHorizontalCm { get; init; }
    public int MaxVerticalCm { get; init; }
    public string ConnectionType { get; init; } = "Digital";
    public bool DdcSupported { get; init; }
    public bool WmiSupported { get; init; }
    public bool HardwareWriteRejected { get; init; }
    public bool IsControlSuspended { get; init; }
    public bool RequiresExplicitControl { get; init; }
    public BrightnessProtocol ActiveProtocol =>
        IsControlSuspended ? BrightnessProtocol.Unavailable :
        HardwareWriteRejected ? BrightnessProtocol.SoftwareGamma :
        DdcSupported ? BrightnessProtocol.DdcCi :
        WmiSupported ? BrightnessProtocol.Wmi :
        BrightnessProtocol.SoftwareGamma;
}
