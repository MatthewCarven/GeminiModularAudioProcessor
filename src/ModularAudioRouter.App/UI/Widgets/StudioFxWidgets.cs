using System.Numerics;
using Hexa.NET.ImGui;
using ModularAudioRouter.Core.Modules;

namespace ModularAudioRouter.App.UI.Widgets;

public static class StudioFxWidgets
{
    /// <summary>
    /// Draws a live soft-knee dB transfer curve alongside a downward-deflecting Gain Reduction (GR) meter.
    /// </summary>
    public static void DrawCompressorCurveAndGrMeter(CompressorModule comp, float width, float height)
    {
        float thresh = comp.GetParameter(CompressorModule.ParamThresholdDb);
        float ratio = comp.GetParameter(CompressorModule.ParamRatio);
        float knee = comp.GetParameter(CompressorModule.ParamKneeDb);
        float grDb = comp.LiveGainReductionDb;
        float detDb = comp.LiveDetectorDb;

        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, height));

        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        const float grWidth = 22f;
        const float gap = 6f;
        float curveW = width - grWidth - gap;

        Vector2 curveMin = origin;
        Vector2 curveMax = origin + new Vector2(curveW, height);
        dl.AddRectFilled(curveMin, curveMax, PatchTheme.EqBg, 3f);

        // Unity 1:1 diagonal reference line (-48..0 dB)
        dl.AddLine(new Vector2(curveMin.X, curveMax.Y), new Vector2(curveMax.X, curveMin.Y), PatchTheme.ScopeGrid, 1f);

        // Threshold crosshair
        float tNorm = Math.Clamp((thresh + 48f) / 48f, 0f, 1f);
        float tx = curveMin.X + tNorm * curveW;
        dl.AddLine(new Vector2(tx, curveMin.Y), new Vector2(tx, curveMax.Y), PatchTheme.EqGrid, 1f);

        // Transfer curve (-48..0 dB -> out dB)
        const int segs = 36;
        Vector2 prev = default;
        for (int i = 0; i <= segs; i++)
        {
            float u = (float)i / segs;
            float inDb = -48f + u * 48f;
            float red = CompressorModule.ComputeStaticReductionDb(inDb, thresh, ratio, knee);
            float outDb = Math.Clamp(inDb - red, -48f, 0f);
            float v = (outDb + 48f) / 48f;
            Vector2 pt = new(curveMin.X + u * curveW, curveMax.Y - v * height);
            if (i > 0) dl.AddLine(prev, pt, PatchTheme.EqCurve, 2.0f);
            prev = pt;
        }

        // Live detector operating point dot
        float dNorm = Math.Clamp((detDb + 48f) / 48f, 0f, 1f);
        float dOutNorm = Math.Clamp((detDb - grDb + 48f) / 48f, 0f, 1f);
        dl.AddCircleFilled(new Vector2(curveMin.X + dNorm * curveW, curveMax.Y - dOutNorm * height), 3.5f, PatchTheme.MeterGreen);
        dl.AddRect(curveMin, curveMax, PatchTheme.MeterBorder, 3f);

        // Downward-deflecting Gain Reduction bar (0 dB at top -> -24 dB at bottom)
        Vector2 grMin = new(curveMax.X + gap, origin.Y);
        Vector2 grMax = new(origin.X + width, origin.Y + height);
        dl.AddRectFilled(grMin, grMax, PatchTheme.MeterBg, 3f);

        float grNorm = Math.Clamp(grDb / 24f, 0f, 1f);
        if (grNorm > 0.005f)
        {
            float fillH = grNorm * (height - 2f);
            uint col = grDb > 12f ? PatchTheme.MeterRed : PatchTheme.ScopeCvTrace;
            dl.AddRectFilled(
                new Vector2(grMin.X + 1f, grMin.Y + 1f),
                new Vector2(grMax.X - 1f, grMin.Y + 1f + fillH),
                col,
                2f);
        }
        dl.AddRect(grMin, grMax, PatchTheme.MeterBorder, 3f);
    }

    /// <summary>
    /// Plots the live waveshaper transfer curve y = f(x) including wavefolding &amp; bit-depth stair-stepping.
    /// </summary>
    public static void DrawWaveshaperCurve(DistortionModule dist, float width, float height)
    {
        var mode = (WaveshaperMode)Math.Clamp((int)MathF.Round(dist.GetParameter(DistortionModule.ParamMode)), 0, 3);
        float drive = dist.LiveDrive;
        float bits = dist.GetParameter(DistortionModule.ParamBitDepth);

        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, height));

        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        Vector2 max = origin + new Vector2(width, height);
        dl.AddRectFilled(origin, max, PatchTheme.ScopeBg, 3f);

        float midX = origin.X + width * 0.5f;
        float midY = origin.Y + height * 0.5f;
        dl.AddLine(new Vector2(origin.X, midY), new Vector2(max.X, midY), PatchTheme.ScopeZeroLine, 1f);
        dl.AddLine(new Vector2(midX, origin.Y), new Vector2(midX, max.Y), PatchTheme.ScopeZeroLine, 1f);

        const int pts = 64;
        float halfH = (height - 6f) * 0.48f;
        Vector2 prev = default;
        for (int i = 0; i <= pts; i++)
        {
            float u = (float)i / pts;
            float x = u * 2f - 1f;
            float y = DistortionModule.ApplyWaveshaper(mode, x, drive);
            if (bits < 15.8f)
            {
                float levels = MathF.Pow(2f, bits - 1f);
                y = MathF.Round(y * levels) / levels;
            }
            y = Math.Clamp(y, -1.05f, 1.05f);
            Vector2 pt = new(origin.X + u * width, midY - y * halfH);
            if (i > 0) dl.AddLine(prev, pt, PatchTheme.ScopeCvTrace, 2.0f);
            prev = pt;
        }

        dl.AddRect(origin, max, PatchTheme.MeterBorder, 3f);
    }

    public static void DrawCrossfadeBar(float livePosition, float width, float height = 16f)
    {
        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, height));

        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        Vector2 max = origin + new Vector2(width, height);
        dl.AddRectFilled(origin, max, PatchTheme.MeterBg, 3f);

        float clamped = Math.Clamp(livePosition, 0f, 1f);
        float px = origin.X + 4f + clamped * (width - 8f);
        dl.AddLine(new Vector2(origin.X + width * 0.5f, origin.Y + 2f), new Vector2(origin.X + width * 0.5f, max.Y - 2f), PatchTheme.ScopeGrid, 1f);
        dl.AddRectFilled(new Vector2(origin.X + 2f, origin.Y + 4f), new Vector2(px, max.Y - 4f), PatchTheme.ScopeAudioTrace, 2f);
        dl.AddCircleFilled(new Vector2(px, origin.Y + height * 0.5f), 5f, PatchTheme.MeterHold);
        dl.AddText(new Vector2(origin.X + 4f, origin.Y + 1f), 0xFFD8DCE6, "A");
        dl.AddText(new Vector2(max.X - 12f, origin.Y + 1f), 0xFFD8DCE6, "B");
        dl.AddRect(origin, max, PatchTheme.MeterBorder, 3f);
    }
}
