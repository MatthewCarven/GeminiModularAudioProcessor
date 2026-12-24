namespace ModularAudioRouter.App.UI.Widgets;

/// <summary>
/// A fast-changing number shown at a readable pace: each value shown stays for a set time before
/// the latest one replaces it.
/// </summary>
public sealed class HeldReadout(double secondsHeld)
{
    private float _shown;
    private double _nextAt = double.NegativeInfinity;

    /// <summary>The value to draw this frame.</summary>
    /// <param name="latest">The value as it is now.</param>
    /// <param name="time">The time now, in seconds, such as <c>ImGui.GetTime()</c>.</param>
    public float Show(float latest, double time)
    {
        if (time >= _nextAt)
        {
            _shown = latest;
            _nextAt = time + secondsHeld;
        }
        return _shown;
    }
}
