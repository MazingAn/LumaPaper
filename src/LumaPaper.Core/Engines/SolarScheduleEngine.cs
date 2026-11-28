using LumaPaper.Core.Models;

namespace LumaPaper.Core.Engines;

public enum SolarPhase
{
    Night,
    Sunrise,
    Midday,
    Sunset
}

public sealed record SolarTarget(
    SolarPhase Phase,
    int TargetBrightness,
    int TargetKelvin,
    double TransitionProgress);

public sealed class SolarScheduleEngine
{
    public const int SunriseWindowMinutes = 45;
    public const int SunsetWindowMinutes = 60;
    public const int DefaultNightBrightness = 20;
    public const int DefaultNightKelvin = 3900;
    public const int DefaultDayKelvin = 6500;

    public static double CosineStep(double t)
    {
        double clamped = Math.Clamp(t, 0.0, 1.0);
        return (1.0 - Math.Cos(Math.PI * clamped)) / 2.0;
    }

    public SolarTarget Evaluate(
        DateTime localTime,
        SolarCoordinates coordinates,
        int dayBrightness,
        int nightBrightness = DefaultNightBrightness,
        int dayKelvin = DefaultDayKelvin,
        int nightKelvin = DefaultNightKelvin)
    {
        var (sunrise, sunset) = ResolveSunTimes(localTime.Date, coordinates);
        var current = localTime.TimeOfDay;

        var sunriseStart = sunrise.ToTimeSpan();
        var sunriseEnd = sunriseStart + TimeSpan.FromMinutes(SunriseWindowMinutes);
        var sunsetEnd = sunset.ToTimeSpan();
        var sunsetStart = sunsetEnd - TimeSpan.FromMinutes(SunsetWindowMinutes);

        if (current >= sunriseStart && current < sunriseEnd)
        {
            double t = (current - sunriseStart).TotalMinutes / SunriseWindowMinutes;
            double factor = CosineStep(t);
            int brightness = (int)Math.Round(Lerp(nightBrightness, dayBrightness, factor));
            int kelvin = (int)Math.Round(Lerp(nightKelvin, dayKelvin, factor));
            return new SolarTarget(SolarPhase.Sunrise, Math.Clamp(brightness, 0, 100), kelvin, factor);
        }

        if (current >= sunriseEnd && current < sunsetStart)
        {
            return new SolarTarget(SolarPhase.Midday, Math.Clamp(dayBrightness, 0, 100), dayKelvin, 1.0);
        }

        if (current >= sunsetStart && current < sunsetEnd)
        {
            double t = (current - sunsetStart).TotalMinutes / SunsetWindowMinutes;
            double factor = CosineStep(t);
            int brightness = (int)Math.Round(Lerp(dayBrightness, nightBrightness, factor));
            int kelvin = (int)Math.Round(Lerp(dayKelvin, nightKelvin, factor));
            return new SolarTarget(SolarPhase.Sunset, Math.Clamp(brightness, 0, 100), kelvin, factor);
        }

        return new SolarTarget(SolarPhase.Night, Math.Clamp(nightBrightness, 0, 100), nightKelvin, 0.0);
    }

    public static (TimeOnly Sunrise, TimeOnly Sunset) ResolveSunTimes(DateTime date, SolarCoordinates coordinates)
    {
        if (!coordinates.UseAutomaticCoordinates)
        {
            return (coordinates.ManualSunrise, coordinates.ManualSunset);
        }

        return ApproximateSunTimes(date, coordinates.Latitude, coordinates.Longitude);
    }

    private static (TimeOnly Sunrise, TimeOnly Sunset) ApproximateSunTimes(DateTime date, double latitude, double longitude)
    {
        // NOAA-style solar hour angle approximation for local standard time
        int dayOfYear = date.DayOfYear;
        double latRad = latitude * Math.PI / 180.0;
        double declination = 23.44 * Math.PI / 180.0 * Math.Sin(2.0 * Math.PI / 365.0 * (dayOfYear - 81));
        double cosHourAngle = -Math.Tan(latRad) * Math.Tan(declination);
        cosHourAngle = Math.Clamp(cosHourAngle, -0.99, 0.99);

        double hourAngleHours = Math.Acos(cosHourAngle) * 180.0 / Math.PI / 15.0;
        double utcOffsetHours = TimeZoneInfo.Local.GetUtcOffset(date).TotalHours;
        double solarNoonHours = 12.0 + utcOffsetHours - (longitude / 15.0);

        double sunriseHours = Math.Clamp(solarNoonHours - hourAngleHours, 0.0, 23.99);
        double sunsetHours = Math.Clamp(solarNoonHours + hourAngleHours, 0.0, 23.99);

        return (TimeOnly.FromTimeSpan(TimeSpan.FromHours(sunriseHours)),
                TimeOnly.FromTimeSpan(TimeSpan.FromHours(sunsetHours)));
    }

    private static double Lerp(double a, double b, double t) => a + (b - a) * t;
}
