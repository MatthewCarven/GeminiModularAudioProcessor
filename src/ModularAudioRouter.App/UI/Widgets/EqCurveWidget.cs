using System.Numerics;
using Hexa.NET.ImGui;
using ModularAudioRouter.Core.Modules;

namespace ModularAudioRouter.App.UI.Widgets;

public static class EqCurveWidget
{
    private const double MinFreq = 20.0;
    private const double MaxFreq = 20000.0;
    private const float MaxDb = 24.0f;

    private static readonly double[] GridFreqs = [50, 100, 250, 500, 1000, 2000, 5000, 10000];

    public static void DrawResponseCurve(EqualizerModule eq, int sampleRate, float width, float height)
    {
        Span<EqBandVisualState> bands = stackalloc EqBandVisualState[EqualizerModule.BandCount];
        eq.GetLiveBandVisuals(bands);

        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, height));

        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        Vector2 max = origin + new Vector2(width, height);
        dl.AddRectFilled(origin, max, PatchTheme.EqBg, 3f);

        // Log-frequency vertical grid lines
        foreach (double gf in GridFreqs)
        {
            float x = origin.X + FreqToNormalizedX(gf) * width;
            dl.AddLine(new Vector2(x, origin.Y), new Vector2(x, max.Y), PatchTheme.EqGrid, 1f);
        }

        // Horizontal dB lines (-12, 0, +12 dB)
        float yZero = origin.Y + height * 0.5f;
        float yPlus12 = DbToY(+12f, origin.Y, height);
        float yMinus12 = DbToY(-12f, origin.Y, height);
        dl.AddLine(new Vector2(origin.X, yPlus12), new Vector2(max.X, yPlus12), PatchTheme.EqGrid, 1f);
        dl.AddLine(new Vector2(origin.X, yMinus12), new Vector2(max.X, yMinus12), PatchTheme.EqGrid, 1f);
        dl.AddLine(new Vector2(origin.X, yZero), new Vector2(max.X, yZero), PatchTheme.EqZeroDb, 1f);

        // Composite EQ magnitude response polyline (shows live Spread CV, Shift CV & Band Gain CV modulation!)
        const int steps = 72;
        Vector2 prev = default;
        for (int s = 0; s <= steps; s++)
        {
            float u = (float)s / steps;
            double freq = MinFreq * Math.Pow(MaxFreq / MinFreq, u);
            float db = (float)EqualizerModule.EvaluateCompositeMagnitudeDb(bands, freq, sampleRate);
            Vector2 pt = new(origin.X + u * width, DbToY(db, origin.Y, height));
            if (s > 0)
            {
                dl.AddLine(prev, pt, PatchTheme.EqCurve, 2.0f);
            }
            prev = pt;
        }

        // Live band marker dots showing real-time pitch separation & loudness
        for (int b = 0; b < bands.Length; b++)
        {
            float bx = origin.X + FreqToNormalizedX(bands[b].EffectiveFreqHz) * width;
            float by = DbToY(bands[b].EffectiveGainDb, origin.Y, height);
            dl.AddCircleFilled(new Vector2(bx, by), 3.5f, PatchTheme.EqBandDot);
        }

        dl.AddRect(origin, max, PatchTheme.MeterBorder, 3f);
    }

    private static float FreqToNormalizedX(double freqHz)
    {
        double clamped = Math.Clamp(freqHz, MinFreq, MaxFreq);
        return (float)(Math.Log(clamped / MinFreq) / Math.Log(MaxFreq / MinFreq));
    }

    private static float DbToY(float db, float originY, float height)
    {
        float norm = Math.Clamp(db / MaxDb, -1f, 1f);
        return originY + (0.5f - norm * 0.46f) * height;
    }
}
