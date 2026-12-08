using System.Windows;
using Xunit;

namespace TuneBar.App.Tests;

public sealed class TaskbarGlideTests
{
    [Fact]
    public void CloseHoldUsesTheShellClockEvenWhenTheLayoutArrivesLate()
    {
        var glide = new TaskbarGlide(new Rect(464, 0, 400, 48), new Rect(409, 0, 400, 48),
            now: 90, shellEventAt: 0, closing: true);

        // Replay the first final coordinate, then the nearly unchanged position
        // observed while the middle icon was still disappearing.
        glide.ObserveClosingPosition(409, vertical: false, now: 110);
        glide.ObserveClosingPosition(463, vertical: false, now: 160);
        Assert.Equal(464, glide.GetFrame(214, out _).Left);
        Assert.InRange(glide.GetFrame(250, out _).Left, 459, 461);
        Assert.Equal(glide.Target, glide.GetFrame(430, out var settled));
        Assert.True(settled);
    }

    [Fact]
    public void AClosingSampleCanReleaseTheHoldAtTheStartOfTheNativeSlide()
    {
        var glide = new TaskbarGlide(new Rect(464, 0, 400, 48), new Rect(409, 0, 400, 48),
            now: 25, shellEventAt: 0, closing: true);

        Assert.Equal(464, glide.GetFrame(174, out _).Left);
        glide.ObserveClosingPosition(455, vertical: false, now: 175);
        var firstFrame = glide.GetFrame(175, out _).Left;
        Assert.InRange(firstFrame, 455, 463.9);
        Assert.True(glide.GetFrame(195, out _).Left < firstFrame);
        Assert.Equal(glide.Target, glide.GetFrame(390, out var settled));
        Assert.True(settled);
    }

    [Fact]
    public void ALeftShiftWithoutACloseEventDoesNotWaitForOne()
    {
        var glide = new TaskbarGlide(new Rect(464, 0, 400, 48), new Rect(409, 0, 400, 48),
            now: 100, shellEventAt: null, closing: true);

        Assert.True(glide.GetFrame(116, out _).Left < 464);
    }

    [Fact]
    public void RightShiftAcceleratesAndBrakesWithoutRestartingForAChangedTarget()
    {
        var glide = new TaskbarGlide(new Rect(550, 0, 450, 48), new Rect(630, 0, 370, 48),
            now: 20, shellEventAt: 0, closing: false);
        Assert.InRange(glide.GetFrame(36, out _).Left, 551, 553);
        var prior = glide.GetFrame(70, out _);
        var current = glide.GetFrame(71, out _);
        glide.Retarget(new Rect(650, 0, 350, 48), now: 71);
        Assert.Equal(current, glide.GetFrame(71, out _));
        var next = glide.GetFrame(72, out _);
        Assert.InRange(next.Left - current.Left, (current.Left - prior.Left) - 0.05,
            (current.Left - prior.Left) + 0.05);
        Assert.Equal(1000, next.Right, 7);
        Assert.Equal(glide.Target, glide.GetFrame(195, out var settled));
        Assert.True(settled);
    }

    [Fact]
    public void IntermediateClosingSampleNeverMovesBackTowardTheOrigin()
    {
        var glide = new TaskbarGlide(new Rect(0, 600, 48, 400), new Rect(0, 550, 48, 400),
            now: 40, shellEventAt: 0, closing: true);

        var beforeSample = glide.GetFrame(140, out _).Top;
        glide.ObserveClosingPosition(575, vertical: true, now: 140);
        var afterSample = glide.GetFrame(140, out _).Top;
        Assert.True(afterSample < beforeSample);
        glide.ObserveClosingPosition(585, vertical: true, now: 143);
        Assert.InRange(glide.GetFrame(143, out _).Top, 550, afterSample);
        Assert.Equal(glide.Target, glide.GetFrame(355, out var settled));
        Assert.True(settled);
    }

    [Fact]
    public void LateOpeningLayoutStillMovesGradually()
    {
        var origin = new Rect(500, 0, 400, 48);
        var glide = new TaskbarGlide(origin, new Rect(588, 0, 400, 48),
            now: 175, shellEventAt: 0, closing: false);

        Assert.InRange(glide.GetFrame(191, out _).Left, 501, 504);
        Assert.InRange(glide.GetFrame(250, out var settledAtMidpoint).Left, 540, 552);
        Assert.False(settledAtMidpoint);
        Assert.Equal(glide.Target, glide.GetFrame(320, out var settled));
        Assert.True(settled);
    }
}
