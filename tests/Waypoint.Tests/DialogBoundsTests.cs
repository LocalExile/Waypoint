using Waypoint;
using Xunit;

namespace Waypoint.Tests;

public sealed class DialogBoundsTests
{
    [Theory]
    [InlineData(1080.0, 918.0)]
    [InlineData(768.0, 652.0)]
    [InlineData(260.0, DialogBounds.MinDialogHeight)]
    [InlineData(240.0, DialogBounds.MinDialogHeight)]
    [InlineData(200.0, 200.0)]
    [InlineData(180.9, 180.0)]
    [InlineData(1.0, 1.0)]
    public void MaxHeight_ScalesWorkAreaAndClampsToWorkArea(double workAreaHeight, double expected)
    {
        double result = DialogBounds.MaxHeight(workAreaHeight);
        Assert.Equal(expected, result);
        Assert.True(result <= Math.Floor(workAreaHeight));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0.0)]
    [InlineData(-100.0)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void MaxHeight_InvalidInputsReturnFallback(double? workAreaHeight)
    {
        Assert.Equal(DialogBounds.FallbackMaxHeight, DialogBounds.MaxHeight(workAreaHeight));
    }

    [Theory]
    [InlineData(1920.0, DialogBounds.FallbackMaxWidth, DialogBounds.FallbackMaxWidth)]
    [InlineData(1920.0, 1000.0, 1000.0)]
    [InlineData(600.0, DialogBounds.FallbackMaxWidth, 510.0)]
    [InlineData(450.0, DialogBounds.FallbackMaxWidth, DialogBounds.MinDialogWidth)]
    [InlineData(400.0, DialogBounds.FallbackMaxWidth, DialogBounds.MinDialogWidth)]
    [InlineData(300.0, DialogBounds.FallbackMaxWidth, 300.0)]
    [InlineData(300.0, 320.0, 300.0)]
    [InlineData(300.0, 250.0, 250.0)]
    [InlineData(199.7, DialogBounds.FallbackMaxWidth, 199.0)]
    public void MaxWidth_ScalesWorkAreaAndClampsToWorkAreaAndPreferred(double workAreaWidth, double preferredMaxWidth, double expected)
    {
        double result = DialogBounds.MaxWidth(workAreaWidth, preferredMaxWidth);
        Assert.Equal(expected, result);
        Assert.True(result <= Math.Floor(workAreaWidth));
    }

    [Theory]
    [InlineData(null, 576.0)]
    [InlineData(0.0, 576.0)]
    [InlineData(-50.0, 480.0)]
    [InlineData(double.NaN, 500.0)]
    [InlineData(double.PositiveInfinity, 500.0)]
    [InlineData(double.NegativeInfinity, 500.0)]
    public void MaxWidth_InvalidInputsReturnPreferred(double? workAreaWidth, double preferredMaxWidth)
    {
        Assert.Equal(preferredMaxWidth, DialogBounds.MaxWidth(workAreaWidth, preferredMaxWidth));
    }

    [Theory]
    [InlineData(1920.0, double.NaN, DialogBounds.FallbackMaxWidth)]
    [InlineData(1920.0, double.PositiveInfinity, DialogBounds.FallbackMaxWidth)]
    [InlineData(1920.0, double.NegativeInfinity, DialogBounds.FallbackMaxWidth)]
    [InlineData(1920.0, 0.0, DialogBounds.FallbackMaxWidth)]
    [InlineData(1920.0, -100.0, DialogBounds.FallbackMaxWidth)]
    [InlineData(600.0, double.NaN, 510.0)]
    [InlineData(null, double.NaN, DialogBounds.FallbackMaxWidth)]
    [InlineData(null, double.PositiveInfinity, DialogBounds.FallbackMaxWidth)]
    [InlineData(null, 0.0, DialogBounds.FallbackMaxWidth)]
    [InlineData(null, -100.0, DialogBounds.FallbackMaxWidth)]
    public void MaxWidth_InvalidPreferredWidthFallsBackToDefault(double? workAreaWidth, double preferredMaxWidth, double expected)
    {
        Assert.Equal(expected, DialogBounds.MaxWidth(workAreaWidth, preferredMaxWidth));
    }
}
