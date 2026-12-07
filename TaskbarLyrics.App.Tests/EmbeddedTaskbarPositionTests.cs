using Xunit;

namespace TaskbarLyrics.App.Tests;

public sealed class EmbeddedTaskbarPositionTests
{
    [Theory]
    [InlineData(1400, 64)]
    [InlineData(1400, 58)]
    [InlineData(1200, 48)]
    public void HorizontalTaskbarKeepsTheLeftAlignedVerticallyCenteredAnchor(double width, double height)
    {
        var position = EmbeddedTaskbarPosition.Calculate(new AppSettings(), new TaskbarBounds(0, 0, width, height), 1.25);

        Assert.Equal(0, position.Left);
        Assert.Equal((height - position.Height) / 2, position.Top, 6);
    }

    [Theory]
    [InlineData(64, 1100)]
    [InlineData(48, 900)]
    public void VerticalTaskbarKeepsTheTopAlignedAnchor(double width, double height)
    {
        var position = EmbeddedTaskbarPosition.Calculate(new AppSettings(), new TaskbarBounds(0, 0, width, height), 1.25);

        Assert.Equal(width, position.Width);
        Assert.Equal(0, position.Left);
        Assert.Equal(0, position.Top);
    }

    [Theory]
    [InlineData(1400, 58, LyricsHorizontalAnchor.Left, 2000, -3)]
    [InlineData(1400, 64, LyricsHorizontalAnchor.Right, -161, 3)]
    [InlineData(1200, 48, LyricsHorizontalAnchor.Center, 74, 3)]
    [InlineData(64, 1100, LyricsHorizontalAnchor.Left, 0, 300)]
    public void LegacyOffsetsStayClampedInsideTheTaskbarWithoutChangingSettings(
        double width, double height, LyricsHorizontalAnchor anchor, double xOffset, double yOffset)
    {
        var taskbar = new TaskbarBounds(0, 0, width, height);
        var settings = new AppSettings { HorizontalAnchor = anchor, XOffset = xOffset, YOffset = yOffset };

        var position = EmbeddedTaskbarPosition.Calculate(settings, taskbar, 1.5);

        Assert.InRange(position.Left, 0, taskbar.Width - position.Width);
        Assert.InRange(position.Top, 0, taskbar.Height - position.Height);
        Assert.Equal(xOffset, settings.XOffset);
        Assert.Equal(yOffset, settings.YOffset);
    }
}
