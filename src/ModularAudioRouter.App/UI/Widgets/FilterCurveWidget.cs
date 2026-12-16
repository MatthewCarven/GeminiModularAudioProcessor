using System.Numerics;
using Hexa.NET.ImGui;
using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Modules;

namespace ModularAudioRouter.App.UI.Widgets;

public static class FilterCurveWidget
{
    private const double MinFreq = 20.0;
    private const double MaxFreq = 20000.0;
    private static readonly double[] GridFreqs = [50, 100, 250, 500, 1000, 2000, 5000, 10000];

    public static void DrawFilterResponse(SvfFilterModule svf, int sampleRate, float width, float height)
    {
        var mode = (SvfFilterMode)Math.Clamp((int)MathF.Round(svf.GetParameter(SvfFilterModule.ParamMode)), 0, 3);
        float liveFc = svf.LiveCutoffHz;
        float liveRes = svf.LiveResonance;

        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, height));

        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        Vector2 max = origin + new Vector2(width, height);
        dl.AddRectFilled(origin, max, PatchTheme.EqBg, 3f);

        foreach (double gf in GridFreqs)
        {
            float gx = origin.X + FreqToNormX(gf) * width;
            dl.AddLine(new Vector2(gx, origin.Y), new Vector2(gx, max.Y), PatchTheme.EqGrid, 1f);
        }

        // Range: -36 dB .. +18 dB (shows deep roll-off AND resonant peak cleanly)
        float yZero = DbToY(0f, origin.Y, height);
        dl.AddLine(new Vector2(origin.X, yZero), new Vector2(max.X, yZero), PatchTheme.EqZeroDb, 1f);

        const int steps = 64;
        Vector2 prev = default;
        for (int s = 0; s <= steps; s++)
        {
            float u = (float)s / steps;
            double freq = MinFreq * Math.Pow(MaxFreq / MinFreq, u);
            float db = (float)TptSvfFilter.EvaluateMagnitudeDb(mode, freq, liveFc, liveRes, sampleRate);
            Vector2 pt = new(origin.X + u * width, DbToY(db, origin.Y, height));
            if (s > 0)
            {
                dl.AddLine(prev, pt, PatchTheme.EqCurve, 2.0f);
            }
            prev = pt;
        }

        // Live cutoff frequency dot
        float cx = origin.X + FreqToNormX(liveFc) * width;
        float cDb = (float)TptSvfFilter.EvaluateMagnitudeDb(mode, liveFc, liveFc, liveRes, sampleRate);
        dl.AddCircleFilled(new Vector2(cx, DbToY(cDb, origin.Y, height)), 3.8f, PatchTheme.EqBandDot);
        dl.AddRect(origin, max, PatchTheme.MeterBorder, 3f);
    }

    private static float FreqToNormX(double f)
    {
        double clamped = Math.Clamp(f, MinFreq, MaxFreq);
        return (float)(Math.Log(clamped / MinFreq) / Math.Log(MaxFreq / MinFreq));
    }

    private static float DbToY(float db, float originY, float height)
    {
        float norm = Math.Clamp((db + 36f) / 54f, 0f, 1f); // -36 dB -> 0, +18 dB -> 1
        return originY + (1f - norm) * (height - 4f) + 2f;
    }
}
