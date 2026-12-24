using Hexa.NET.SDL3;
using SDLWindow = Hexa.NET.SDL3.SDLWindow;

namespace ModularAudioRouter.App.Platform;

/// <summary>What the frame loop needs to skip frames that look like the last one shown.</summary>
public static unsafe class FramePacing
{
    /// <summary>One frame of the display the window is on, in whole milliseconds.</summary>
    public static int DisplayFrameMs(SDLWindow* window)
    {
        var mode = SDL.GetCurrentDisplayMode(SDL.GetDisplayForWindow(window));
        return FrameMs(mode.IsNull ? 0f : mode.RefreshRate);
    }

    /// <summary>
    /// A display's frame in whole milliseconds, rounded up: 7 at 144 Hz, 17 at 60 Hz or an
    /// unknown rate, never 0.
    /// </summary>
    public static int FrameMs(float refreshRate) =>
        refreshRate >= 1f && float.IsFinite(refreshRate) ? (int)MathF.Ceiling(1000f / refreshRate) : 17;

    /// <summary>
    /// A window or display event (uncovered, resized, restored, moved to another display): the
    /// screen may need the picture again though it hasn't changed, so the next frame is shown.
    /// </summary>
    public static bool MayLoseThePicture(SDLEventType type) =>
        type is (>= SDLEventType.DisplayFirst and <= SDLEventType.DisplayLast)
            or (>= SDLEventType.WindowFirst and <= SDLEventType.WindowLast);
}
