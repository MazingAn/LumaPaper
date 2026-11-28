using LumaPaper.Core.Engines;
using LumaPaper.Core.Models;
using Xunit;

namespace LumaPaper.Core.Tests;

public class SolarScheduleEngineTests
{
    private static SolarCoordinates ManualCoords(int sunriseHour = 6, int sunriseMin = 30, int sunsetHour = 20, int sunsetMin = 15) =>
        new()
        {
            UseAutomaticCoordinates = false,
            ManualSunrise = new TimeOnly(sunriseHour, sunriseMin, 0),
            ManualSunset = new TimeOnly(sunsetHour, sunsetMin, 0)
        };

    [Theory]
    [InlineData(-0.5, 0.0)]
    [InlineData(0.0, 0.0)]
    [InlineData(0.5, 0.5)]
    [InlineData(1.0, 1.0)]
    [InlineData(1.5, 1.0)]
    public void CosineStep_ClampsAndInterpolatesSmoothly(double t, double expected)
    {
        double result = SolarScheduleEngine.CosineStep(t);
        Assert.Equal(expected, result, precision: 6);
    }

    [Fact]
    public void CosineStep_IsMonotonicallyIncreasing()
    {
        double prev = SolarScheduleEngine.CosineStep(0.0);
        for (int i = 1; i <= 20; i++)
        {
            double current = SolarScheduleEngine.CosineStep(i / 20.0);
            Assert.True(current >= prev);
            prev = current;
        }
    }

    [Fact]
    public void Evaluate_BeforeSunrise_ReturnsNightPhase()
    {
        var engine = new SolarScheduleEngine();
        var coords = ManualCoords();
        var time = new DateTime(2026, 6, 15, 3, 0, 0);

        var target = engine.Evaluate(time, coords, dayBrightness: 65);

        Assert.Equal(SolarPhase.Night, target.Phase);
        Assert.Equal(SolarScheduleEngine.DefaultNightBrightness, target.TargetBrightness);
        Assert.Equal(SolarScheduleEngine.DefaultNightKelvin, target.TargetKelvin);
        Assert.Equal(0.0, target.TransitionProgress, precision: 6);
    }

    [Fact]
    public void Evaluate_AfterSunset_ReturnsNightPhase()
    {
        var engine = new SolarScheduleEngine();
        var coords = ManualCoords();
        var time = new DateTime(2026, 6, 15, 22, 0, 0);

        var target = engine.Evaluate(time, coords, dayBrightness: 65);

        Assert.Equal(SolarPhase.Night, target.Phase);
        Assert.Equal(SolarScheduleEngine.DefaultNightBrightness, target.TargetBrightness);
        Assert.Equal(SolarScheduleEngine.DefaultNightKelvin, target.TargetKelvin);
        Assert.Equal(0.0, target.TransitionProgress, precision: 6);
    }

    [Fact]
    public void Evaluate_Midday_ReturnsDayBrightnessAndKelvin()
    {
        var engine = new SolarScheduleEngine();
        var coords = ManualCoords();
        var time = new DateTime(2026, 6, 15, 13, 0, 0);

        var target = engine.Evaluate(time, coords, dayBrightness: 70);

        Assert.Equal(SolarPhase.Midday, target.Phase);
        Assert.Equal(70, target.TargetBrightness);
        Assert.Equal(SolarScheduleEngine.DefaultDayKelvin, target.TargetKelvin);
        Assert.Equal(1.0, target.TransitionProgress, precision: 6);
    }

    [Fact]
    public void Evaluate_SunriseMidpoint_InterpolatesHalfway()
    {
        var engine = new SolarScheduleEngine();
        var coords = ManualCoords(sunriseHour: 6, sunriseMin: 0);
        // Sunrise window is 45 minutes: midpoint is 06:22:30
        var time = new DateTime(2026, 6, 15, 6, 22, 30);

        var target = engine.Evaluate(time, coords, dayBrightness: 80, nightBrightness: 20, dayKelvin: 6500, nightKelvin: 3900);

        Assert.Equal(SolarPhase.Sunrise, target.Phase);
        Assert.Equal(0.5, target.TransitionProgress, precision: 4);
        Assert.Equal(50, target.TargetBrightness);
        Assert.Equal(5200, target.TargetKelvin);
    }

    [Fact]
    public void Evaluate_SunsetMidpoint_InterpolatesHalfwayDown()
    {
        var engine = new SolarScheduleEngine();
        var coords = ManualCoords(sunsetHour: 20, sunsetMin: 0);
        // Sunset window is 60 minutes ending at 20:00 -> 19:00 to 20:00, midpoint is 19:30
        var time = new DateTime(2026, 6, 15, 19, 30, 0);

        var target = engine.Evaluate(time, coords, dayBrightness: 80, nightBrightness: 20, dayKelvin: 6500, nightKelvin: 3900);

        Assert.Equal(SolarPhase.Sunset, target.Phase);
        Assert.Equal(0.5, target.TransitionProgress, precision: 4);
        Assert.Equal(50, target.TargetBrightness);
        Assert.Equal(5200, target.TargetKelvin);
    }

    [Fact]
    public void ResolveSunTimes_AutomaticCoordinates_ReturnsValidSunriseBeforeSunset()
    {
        var coords = new SolarCoordinates
        {
            UseAutomaticCoordinates = true,
            Latitude = 37.7749,
            Longitude = -122.4194
        };

        var (sunrise, sunset) = SolarScheduleEngine.ResolveSunTimes(new DateTime(2026, 6, 21), coords);

        Assert.True(sunrise < sunset);
    }

    [Fact]
    public void Evaluate_ClampsBrightnessTo0To100()
    {
        var engine = new SolarScheduleEngine();
        var coords = ManualCoords();
        var midday = new DateTime(2026, 6, 15, 12, 0, 0);

        var over = engine.Evaluate(midday, coords, dayBrightness: 150);
        var under = engine.Evaluate(midday, coords, dayBrightness: -10);

        Assert.Equal(100, over.TargetBrightness);
        Assert.Equal(0, under.TargetBrightness);
    }
}
