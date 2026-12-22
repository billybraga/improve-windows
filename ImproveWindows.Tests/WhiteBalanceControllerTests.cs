using FluentAssertions;
using ImproveWindows.Ui.Webcam;

namespace ImproveWindows.Tests;

public class WhiteBalanceControllerTests
{
    private static readonly WebcamControl WhiteBalance = new(
        new WebcamSetting(UvcCamera.ProcAmpKind, "WhiteBalance", 4500, false),
        2800, 6500, 10, 4600, true
    );

    private static NeutralColor Grey(double blueToRed)
    {
        return new NeutralColor(100, 100, 100 * blueToRed, 0.2);
    }

    [Fact]
    public void LeavesGreyAloneWithoutTint()
    {
        WhiteBalanceController.Next(Grey(1), WhiteBalance).Should().BeNull();
    }

    [Fact]
    public void WarmsGreyWithAWarmTint()
    {
        // Higher temperature makes the camera warm the image up
        WhiteBalanceController.Next(Grey(1), WhiteBalance, tint: 10).Should().BeGreaterThan(WhiteBalance.Setting.Value);
    }

    [Fact]
    public void CoolsGreyWithACoolTint()
    {
        WhiteBalanceController.Next(Grey(1), WhiteBalance, tint: -10).Should().BeLessThan(WhiteBalance.Setting.Value);
    }

    [Fact]
    public void HoldsOnceTheTintIsReached()
    {
        WhiteBalanceController.Next(Grey(Math.Exp(-0.10)), WhiteBalance, tint: 10).Should().BeNull();
    }
}
