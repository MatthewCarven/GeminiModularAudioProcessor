using Hexa.NET.SDL3;
using ModularAudioRouter.App.Platform;
using ModularAudioRouter.App.UI.Widgets;

namespace ModularAudioRouter.Tests.UI;

public class FramePacingTests
{
    [Theory]
    [InlineData(144f, 7)]
    [InlineData(60f, 17)]
    [InlineData(59.94f, 17)]
    [InlineData(1000f, 1)]
    [InlineData(5000f, 1)]
    [InlineData(0f, 17)]
    [InlineData(-1f, 17)]
    [InlineData(float.NaN, 17)]
    [InlineData(float.PositiveInfinity, 17)]
    public void FrameMs_IsOneDisplayFrameRoundedUp(float refreshRate, int expectedMs)
    {
        Assert.Equal(expectedMs, FramePacing.FrameMs(refreshRate));
    }

    [Theory]
    [InlineData(SDLEventType.WindowExposed, true)]
    [InlineData(SDLEventType.WindowResized, true)]
    [InlineData(SDLEventType.WindowPixelSizeChanged, true)]
    [InlineData(SDLEventType.WindowRestored, true)]
    [InlineData(SDLEventType.WindowDisplayChanged, true)]
    [InlineData(SDLEventType.DisplayAdded, true)]
    [InlineData(SDLEventType.MouseMotion, false)]
    [InlineData(SDLEventType.KeyDown, false)]
    [InlineData(SDLEventType.DropFile, false)]
    public void MayLoseThePicture_IsTrueForWindowAndDisplayEventsOnly(SDLEventType type, bool expected)
    {
        Assert.Equal(expected, FramePacing.MayLoseThePicture(type));
    }

    [Fact]
    public void HeldReadout_KeepsEachValueForItsTimeThenShowsTheLatest()
    {
        var readout = new HeldReadout(secondsHeld: 0.25);

        Assert.Equal(1f, readout.Show(1f, time: 10.0));
        Assert.Equal(1f, readout.Show(2f, time: 10.1));
        Assert.Equal(1f, readout.Show(3f, time: 10.249));
        Assert.Equal(4f, readout.Show(4f, time: 10.25));
        Assert.Equal(4f, readout.Show(5f, time: 10.49));
        Assert.Equal(6f, readout.Show(6f, time: 10.5));
    }
}
