using System.Numerics;
using Hexa.NET.ImGui;
using ModularAudioRouter.Core.Modules;

namespace ModularAudioRouter.App.UI.Widgets;

/// <summary>
/// Custom ImGui DrawList visualizers for Milestone 9 Mastering, Multiband &amp; Analog Modulation packs:
/// 3-Band LR4 Crossover plot, Lissajous Stereo Goniometer Vectorscope + Phase Correlation meter,
/// Brickwall GR + ITU-R BS.1770 LUFS loudness meter, Phaser sweep display, and Spatial Auto-Pan arc.
/// </summary>
public static class MasteringAndModWidgets
{
    public static void DrawMultibandCrossoverCurve(MultibandSplitterModule mb, int sampleRate, float width, float height)
    {
        float lowHz = Math.Clamp(mb.GetParameter(MultibandSplitterModule.ParamLowMidHz), 40f, 1200f);
        float highHz = Math.Clamp(mb.GetParameter(MultibandSplitterModule.ParamMidHighHz), Math.Max(lowHz * 1.4f, 800f), 12000f);
        float gLowDb = mb.GetParameter(MultibandSplitterModule.ParamLowGainDb);
        float gMidDb = mb.GetParameter(MultibandSplitterModule.ParamMidGainDb);
        float gHighDb = mb.GetParameter(MultibandSplitterModule.ParamHighGainDb);

        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, height));

        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        Vector2 max = origin + new Vector2(width, height);
        dl.AddRectFilled(origin, max, PatchTheme.EqBg, 3f);

        const double minF = 20.0;
        const double maxF = 20000.0;
        double logMin = Math.Log10(minF);
        double logSpan = Math.Log10(maxF) - logMin;

        // 0 dB guide line (plot maps -30 dB .. +12 dB)
        float zeroY = origin.Y + height * (12f / 42f);
        dl.AddLine(new Vector2(origin.X + 2f, zeroY), new Vector2(max.X - 2f, zeroY), PatchTheme.EqZeroDb, 1f);

        // Crossover vertical markers
        float xLow = origin.X + (float)((Math.Log10(lowHz) - logMin) / logSpan) * width;
        float xHigh = origin.X + (float)((Math.Log10(highHz) - logMin) / logSpan) * width;
        dl.AddLine(new Vector2(xLow, origin.Y + 2f), new Vector2(xLow, max.Y - 2f), 0x66FFFFFF, 1f);
        dl.AddLine(new Vector2(xHigh, origin.Y + 2f), new Vector2(xHigh, max.Y - 2f), 0x66FFFFFF, 1f);

        const int pts = 64;
        Vector2 prevL = default, prevM = default, prevH = default;
        for (int i = 0; i <= pts; i++)
        {
            float u = (float)i / pts;
            double f = Math.Pow(10.0, logMin + u * logSpan);
            MultibandSplitterModule.EvaluateBandResponsesDb(f, lowHz, highHz, sampleRate, out double dL, out double dM, out double dH);

            float yL = MapDbToY((float)(dL + gLowDb), origin.Y, height);
            float yM = MapDbToY((float)(dM + gMidDb), origin.Y, height);
            float yH = MapDbToY((float)(dH + gHighDb), origin.Y, height);
            float x = origin.X + u * width;

            Vector2 ptL = new(x, yL);
            Vector2 ptM = new(x, yM);
            Vector2 ptH = new(x, yH);
            if (i > 0)
            {
                dl.AddLine(prevL, ptL, PatchTheme.ScopeAudioTrace, 1.8f); // Low = Cyan
                dl.AddLine(prevM, ptM, PatchTheme.ScopeCvTrace, 1.8f);    // Mid = Amber
                dl.AddLine(prevH, ptH, PatchTheme.MeterGreen, 1.8f);      // High = Green
            }
            prevL = ptL; prevM = ptM; prevH = ptH;
        }

        // Mini live band peak indicator pills at top corners
        DrawTinyPeakBar(dl, new Vector2(origin.X + 4f, origin.Y + 3f), 36f, mb.LiveLowPeak, PatchTheme.ScopeAudioTrace, "L");
        DrawTinyPeakBar(dl, new Vector2(origin.X + width * 0.5f - 18f, origin.Y + 3f), 36f, mb.LiveMidPeak, PatchTheme.ScopeCvTrace, "M");
        DrawTinyPeakBar(dl, new Vector2(max.X - 40f, origin.Y + 3f), 36f, mb.LiveHighPeak, PatchTheme.MeterGreen, "H");

        dl.AddRect(origin, max, PatchTheme.MeterBorder, 3f);
    }

    public static void DrawVectorscopeAndCorrelation(StereoImagerModule img, float width, float scopeHeight)
    {
        Span<float> sL = stackalloc float[StereoImagerModule.ScopePoints];
        Span<float> sR = stackalloc float[StereoImagerModule.ScopePoints];
        img.CopyScopeSnapshot(sL, sR);
        float corr = Math.Clamp(img.LiveCorrelation, -1f, 1f);

        const float corrH = 14f;
        const float gap = 4f;
        float totalH = scopeHeight + gap + corrH;

        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, totalH));

        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        Vector2 sMax = origin + new Vector2(width, scopeHeight);
        dl.AddRectFilled(origin, sMax, PatchTheme.ScopeBg, 3f);

        float cx = origin.X + width * 0.5f;
        float cy = origin.Y + scopeHeight * 0.5f;
        float radius = MathF.Min(width * 0.44f, scopeHeight * 0.44f);

        // Goniometer reference circle + M/S cross + L/R 45-deg diagonals
        dl.AddCircle(new Vector2(cx, cy), radius, PatchTheme.ScopeGrid, 32, 1f);
        dl.AddLine(new Vector2(cx, cy - radius), new Vector2(cx, cy + radius), PatchTheme.ScopeZeroLine, 1f);
        dl.AddLine(new Vector2(cx - radius, cy), new Vector2(cx + radius, cy), PatchTheme.ScopeZeroLine, 1f);
        float diag = radius * 0.7071f;
        dl.AddLine(new Vector2(cx - diag, cy - diag), new Vector2(cx + diag, cy + diag), PatchTheme.ScopeGrid, 1f);
        dl.AddLine(new Vector2(cx + diag, cy - diag), new Vector2(cx - diag, cy + diag), PatchTheme.ScopeGrid, 1f);

        dl.AddText(new Vector2(cx - diag - 8f, cy - diag - 6f), 0xFF8892A6, "L");
        dl.AddText(new Vector2(cx + diag + 2f, cy - diag - 6f), 0xFF8892A6, "R");
        dl.AddText(new Vector2(cx - 3f, origin.Y + 1f), 0xFF8892A6, "M");

        // Plot 45-degree rotated Lissajous stereo vectors: X = (R - L)*0.707, Y = -(L + R)*0.707
        Vector2 prev = default;
        for (int i = 0; i < StereoImagerModule.ScopePoints; i++)
        {
            float l = sL[i];
            float r = sR[i];
            float x = Math.Clamp((r - l) * 0.7071f, -1.05f, 1.05f);
            float y = Math.Clamp((l + r) * 0.7071f, -1.05f, 1.05f);
            Vector2 pt = new(cx + x * radius, cy - y * radius);
            if (i > 0)
            {
                uint alpha = (uint)(60 + (i * 185 / StereoImagerModule.ScopePoints));
                uint col = (alpha << 24) | 0x00F0C842;
                dl.AddLine(prev, pt, col, 1.2f);
            }
            prev = pt;
        }
        dl.AddRect(origin, sMax, PatchTheme.MeterBorder, 3f);

        // Phase Correlation Meter (-1 .. 0 .. +1)
        Vector2 cMin = new(origin.X, sMax.Y + gap);
        Vector2 cMax = new(origin.X + width, cMin.Y + corrH);
        dl.AddRectFilled(cMin, cMax, PatchTheme.MeterBg, 2f);

        float midX = cMin.X + width * 0.5f;
        dl.AddLine(new Vector2(midX, cMin.Y + 1f), new Vector2(midX, cMax.Y - 1f), PatchTheme.ScopeZeroLine, 1f);

        float px = midX + corr * (width * 0.46f);
        uint corrCol = corr < -0.15f ? PatchTheme.MeterRed : (corr < 0.25f ? PatchTheme.ScopeCvTrace : PatchTheme.MeterGreen);
        dl.AddRectFilled(new Vector2(MathF.Min(midX, px), cMin.Y + 2f), new Vector2(MathF.Max(midX, px), cMax.Y - 2f), corrCol, 1.5f);
        dl.AddText(new Vector2(cMin.X + 4f, cMin.Y), 0xFF9AA2B4, "-1");
        dl.AddText(new Vector2(cMax.X - 18f, cMin.Y), 0xFF9AA2B4, "+1");
        dl.AddText(new Vector2(midX - 24f, cMin.Y), 0xFFE6EAF2, $"Ph {corr:+0.00;-0.00; 0.00}");
        dl.AddRect(cMin, cMax, PatchTheme.MeterBorder, 2f);
    }

    public static void DrawLimiterGrAndLufs(BrickwallLimiterModule lim, float width, float height)
    {
        float grDb = lim.LiveGainReductionDb;
        float mLufs = lim.LiveMomentaryLufs;
        float sLufs = lim.LiveShortTermLufs;
        float tpDb = lim.LiveTruePeakDb;

        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, height));

        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        Vector2 max = origin + new Vector2(width, height);
        dl.AddRectFilled(origin, max, PatchTheme.ScopeBg, 3f);

        // Top numeric mastering readouts
        string mStr = mLufs <= -69.5f ? "--.-" : $"{mLufs:0.0}";
        string sStr = sLufs <= -69.5f ? "--.-" : $"{sLufs:0.0}";
        string tpStr = tpDb <= -89f ? "--.-" : $"{tpDb:0.0}";
        dl.AddText(new Vector2(origin.X + 5f, origin.Y + 3f), 0xFFE8ECF4, $"LUFS M:{mStr}  S:{sStr}");
        dl.AddText(new Vector2(origin.X + 5f, origin.Y + 17f), 0xFFB4BED2, $"Peak: {tpStr} dBTP | GR: -{grDb:0.0} dB");

        // LUFS Loudness Bar (-36 .. 0 LUFS, with -14 LUFS streaming target tick!)
        float barX0 = origin.X + 5f;
        float barW = width - 10f;
        float lufsY0 = origin.Y + 34f;
        float lufsY1 = lufsY0 + 10f;
        dl.AddRectFilled(new Vector2(barX0, lufsY0), new Vector2(barX0 + barW, lufsY1), PatchTheme.MeterBg, 2f);

        float lufsNorm = Math.Clamp((mLufs + 36f) / 36f, 0f, 1f);
        if (lufsNorm > 0.01f)
        {
            uint lufsCol = mLufs > -9f ? PatchTheme.MeterRed : (mLufs > -15f ? PatchTheme.ScopeCvTrace : PatchTheme.MeterGreen);
            dl.AddRectFilled(new Vector2(barX0 + 1f, lufsY0 + 1f), new Vector2(barX0 + 1f + lufsNorm * (barW - 2f), lufsY1 - 1f), lufsCol, 1.5f);
        }
        // -14 LUFS streaming reference tick
        float ref14X = barX0 + ((-14f + 36f) / 36f) * barW;
        dl.AddLine(new Vector2(ref14X, lufsY0 - 1f), new Vector2(ref14X, lufsY1 + 1f), PatchTheme.MeterHold, 1.5f);

        // Gain Reduction Bar (right-to-left deflection from 0 dB to -24 dB)
        float grY0 = lufsY1 + 5f;
        float grY1 = grY0 + 9f;
        dl.AddRectFilled(new Vector2(barX0, grY0), new Vector2(barX0 + barW, grY1), PatchTheme.MeterBg, 2f);
        float grNorm = Math.Clamp(grDb / 24f, 0f, 1f);
        if (grNorm > 0.005f)
        {
            float fillW = grNorm * (barW - 2f);
            uint grCol = grDb > 10f ? PatchTheme.MeterRed : PatchTheme.ScopeCvTrace;
            dl.AddRectFilled(new Vector2(barX0 + barW - 1f - fillW, grY0 + 1f), new Vector2(barX0 + barW - 1f, grY1 - 1f), grCol, 1.5f);
        }

        dl.AddRect(origin, max, PatchTheme.MeterBorder, 3f);
    }

    public static void DrawPhaserSweepBar(PhaserModule ph, float width, float height)
    {
        float fL = ph.LiveFreqL;
        float fR = ph.LiveFreqR;
        int stages = ph.LiveStages;

        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, height));

        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        Vector2 max = origin + new Vector2(width, height);
        dl.AddRectFilled(origin, max, PatchTheme.ScopeBg, 3f);

        double logMin = Math.Log10(40.0);
        double logSpan = Math.Log10(12000.0) - logMin;

        float uL = Math.Clamp((float)((Math.Log10(Math.Max(40.0, fL)) - logMin) / logSpan), 0f, 1f);
        float uR = Math.Clamp((float)((Math.Log10(Math.Max(40.0, fR)) - logMin) / logSpan), 0f, 1f);

        float trackX0 = origin.X + 6f;
        float trackW = width - 12f;
        float yL = origin.Y + height * 0.35f;
        float yR = origin.Y + height * 0.72f;

        dl.AddLine(new Vector2(trackX0, yL), new Vector2(trackX0 + trackW, yL), PatchTheme.ScopeGrid, 1.5f);
        dl.AddLine(new Vector2(trackX0, yR), new Vector2(trackX0 + trackW, yR), PatchTheme.ScopeGrid, 1.5f);

        dl.AddCircleFilled(new Vector2(trackX0 + uL * trackW, yL), 4.0f, PatchTheme.ScopeAudioTrace);
        dl.AddCircleFilled(new Vector2(trackX0 + uR * trackW, yR), 4.0f, PatchTheme.ScopeCvTrace);
        dl.AddText(new Vector2(origin.X + 5f, origin.Y + 1f), 0xFFAAB4C8, $"{stages}-Stg | L:{fL:0}Hz R:{fR:0}Hz");

        dl.AddRect(origin, max, PatchTheme.MeterBorder, 3f);
    }

    public static void DrawSpatialArc(SpatialPannerModule sp, float width, float height)
    {
        float pan = Math.Clamp(sp.LivePan, -1f, 1f);
        float haasMs = sp.GetParameter(SpatialPannerModule.ParamHaasMs);

        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, height));

        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        Vector2 max = origin + new Vector2(width, height);
        dl.AddRectFilled(origin, max, PatchTheme.ScopeBg, 3f);

        float cx = origin.X + width * 0.5f;
        float cy = max.Y - 8f;
        float rad = MathF.Min(width * 0.42f, height - 16f);

        // Draw semicircular L-C-R panorama arc
        const int arcSegs = 28;
        Vector2 prev = default;
        for (int i = 0; i <= arcSegs; i++)
        {
            float a = MathF.PI * (1.0f - (float)i / arcSegs); // pi (Left) -> 0 (Right)
            Vector2 pt = new(cx + MathF.Cos(a) * rad, cy - MathF.Sin(a) * rad);
            if (i > 0) dl.AddLine(prev, pt, PatchTheme.ScopeZeroLine, 1.5f);
            prev = pt;
        }

        // Live panning vector & glowing puck
        float panAngle = MathF.PI * 0.5f * (1.0f - pan); // pan=-1 -> pi, pan=0 -> pi/2, pan=+1 -> 0
        Vector2 puck = new(cx + MathF.Cos(panAngle) * rad, cy - MathF.Sin(panAngle) * rad);
        dl.AddLine(new Vector2(cx, cy), puck, PatchTheme.ScopeAudioTrace, 2.0f);
        dl.AddCircleFilled(puck, 4.5f, PatchTheme.ScopeCvTrace);

        dl.AddText(new Vector2(origin.X + 5f, max.Y - 14f), 0xFF9AA2B4, "L");
        dl.AddText(new Vector2(max.X - 12f, max.Y - 14f), 0xFF9AA2B4, "R");
        if (MathF.Abs(haasMs) > 0.05f)
        {
            string side = haasMs > 0f ? $"R+{haasMs:0.0}ms" : $"L+{-haasMs:0.0}ms";
            dl.AddText(new Vector2(origin.X + 5f, origin.Y + 2f), 0xFF90D4FF, $"Haas {side}");
        }

        dl.AddRect(origin, max, PatchTheme.MeterBorder, 3f);
    }

    private static float MapDbToY(float db, float topY, float height)
    {
        float clamped = Math.Clamp(db, -30f, 12f);
        float norm = (12f - clamped) / 42f;
        return topY + norm * height;
    }

    private static void DrawTinyPeakBar(ImDrawListPtr dl, Vector2 pos, float w, float peak, uint col, string tag)
    {
        dl.AddText(pos, 0xFFB8C0D0, tag);
        float bx = pos.X + 10f;
        float bw = w - 10f;
        dl.AddRectFilled(new Vector2(bx, pos.Y + 3f), new Vector2(bx + bw, pos.Y + 9f), PatchTheme.MeterBg, 1f);
        float norm = Math.Clamp(peak, 0f, 1f);
        if (norm > 0.01f)
        {
            dl.AddRectFilled(new Vector2(bx, pos.Y + 3f), new Vector2(bx + bw * norm, pos.Y + 9f), col, 1f);
        }
    }
}
