using FluentAssertions;
using ImproveWindows.Ui.Webcam;

namespace ImproveWindows.Tests;

public class PatienceTests
{
    [Fact]
    public void IgnoresASmallErrorThatDoesNotLast()
    {
        var patience = new Patience(settle: 8, wake: 14, immediate: 40, ticks: 3);

        patience.ShouldCorrect(20).Should().BeFalse();
        patience.ShouldCorrect(20).Should().BeFalse();
        patience.ShouldCorrect(5).Should().BeFalse();
        patience.ShouldCorrect(20).Should().BeFalse();
    }

    [Fact]
    public void CorrectsASmallErrorThatLastsUntilSettled()
    {
        var patience = new Patience(settle: 8, wake: 14, immediate: 40, ticks: 3);

        patience.ShouldCorrect(20).Should().BeFalse();
        patience.ShouldCorrect(20).Should().BeFalse();
        patience.ShouldCorrect(20).Should().BeTrue();
        patience.ShouldCorrect(10).Should().BeTrue();
        patience.ShouldCorrect(6).Should().BeFalse();
        patience.ShouldCorrect(12).Should().BeFalse();
    }

    [Fact]
    public void RestartsCountingWhenTheDirectionFlips()
    {
        var patience = new Patience(settle: 8, wake: 14, immediate: 40, ticks: 3);

        patience.ShouldCorrect(20).Should().BeFalse();
        patience.ShouldCorrect(20).Should().BeFalse();
        patience.ShouldCorrect(-20).Should().BeFalse();
        patience.ShouldCorrect(-20).Should().BeFalse();
        patience.ShouldCorrect(-20).Should().BeTrue();
    }

    [Fact]
    public void CorrectsALargeErrorRightAway()
    {
        new Patience(settle: 8, wake: 14, immediate: 40, ticks: 3).ShouldCorrect(-50).Should().BeTrue();
    }

    [Fact]
    public void ConfirmsAStepOnlyOnceWantedLongEnough()
    {
        var patience = new Patience(settle: 0, wake: 0, immediate: double.MaxValue, ticks: 2);

        patience.Confirm(1).Should().BeFalse();
        patience.Confirm(0).Should().BeFalse();
        patience.Confirm(1).Should().BeFalse();
        patience.Confirm(1).Should().BeTrue();
    }
}
