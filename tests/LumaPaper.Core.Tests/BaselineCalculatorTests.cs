using LumaPaper.Core.Engines;
using Xunit;

namespace LumaPaper.Core.Tests;

public class BaselineCalculatorTests
{
    [Theory]
    [InlineData(true, 300, false, 60)]
    [InlineData(true, 500, true, 60)]
    [InlineData(true, 200, false, 60)]
    public void ComputeDefaultBrightness_Laptop_AlwaysReturns60(
        bool isLaptop, int maxLuminanceNits, bool isHdrCapable, int expected)
    {
        int result = BaselineCalculator.ComputeDefaultBrightness(isLaptop, maxLuminanceNits, isHdrCapable);
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData(false, 400, false, 54)]
    [InlineData(false, 600, true, 54)]
    [InlineData(false, 300, true, 54)]
    [InlineData(false, 1000, true, 54)]
    public void ComputeDefaultBrightness_HdrOrHighLuminanceDesktop_Returns54(
        bool isLaptop, int maxLuminanceNits, bool isHdrCapable, int expected)
    {
        int result = BaselineCalculator.ComputeDefaultBrightness(isLaptop, maxLuminanceNits, isHdrCapable);
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData(false, 180, false, 75)]
    [InlineData(false, 249, false, 75)]
    [InlineData(false, 1, false, 75)]
    public void ComputeDefaultBrightness_LowLuminanceLegacyDesktop_Returns75(
        bool isLaptop, int maxLuminanceNits, bool isHdrCapable, int expected)
    {
        int result = BaselineCalculator.ComputeDefaultBrightness(isLaptop, maxLuminanceNits, isHdrCapable);
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData(false, 250, false, 65)]
    [InlineData(false, 300, false, 65)]
    [InlineData(false, 350, false, 65)]
    [InlineData(false, 399, false, 65)]
    [InlineData(false, 0, false, 65)]
    public void ComputeDefaultBrightness_StandardDesktop_Returns65(
        bool isLaptop, int maxLuminanceNits, bool isHdrCapable, int expected)
    {
        int result = BaselineCalculator.ComputeDefaultBrightness(isLaptop, maxLuminanceNits, isHdrCapable);
        Assert.Equal(expected, result);
    }
}
