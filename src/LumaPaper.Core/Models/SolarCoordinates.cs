namespace LumaPaper.Core.Models;

public sealed class SolarCoordinates
{
    internal SolarCoordinates Copy() => (SolarCoordinates)MemberwiseClone();
    public bool UseAutomaticCoordinates { get; set; }
    public double Latitude { get; set; } = 37.7749;
    public double Longitude { get; set; } = -122.4194;
    public TimeOnly ManualSunrise { get; set; } = new(6, 30, 0);
    public TimeOnly ManualSunset { get; set; } = new(20, 15, 0);
}
