using System.Numerics;
using Hexa.NET.ImGui;
using ModularAudioRouter.Core.Modules;

namespace ModularAudioRouter.App.UI.Widgets;

public static class AdsrCurveWidget
{
    public static void DrawEnvelopeCurve(AdsrModule adsr, float width, float height)
    {
        float atkMs = adsr.GetParameter(AdsrModule.ParamAttackMs);
        float decMs = adsr.GetParameter(AdsrModule.ParamDecayMs);
        float sus = Math.Clamp(adsr.GetParameter(AdsrModule.ParamSustain), 0f, 1f);
        float relMs = adsr.GetParameter(AdsrModule.ParamReleaseMs);
        float curve = Math.Clamp(adsr.GetParameter(AdsrModule.ParamCurve), 0f, 1f);

        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, height));

        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        Vector2 max = origin + new Vector2(width, height);
        dl.AddRectFilled(origin, max, PatchTheme.ScopeBg, 3f);

        // Allocate horizontal proportions using log-compressed durations so both 1ms and 5000ms stay legible
        float wAtk = LogWeight(atkMs, 1f, 5000f);
        float wDec = LogWeight(decMs, 1f, 5000f);
        float wSus = 0.22f;
        float wRel = LogWeight(relMs, 1f, 8000f);
        float sumW = wAtk + wDec + wSus + wRel;

        float pad = 5f;
        float innerW = width - pad * 2f;
        float innerH = height - pad * 2f;
        float baseY = max.Y - pad;
        float topY = origin.Y + pad;

        float x0 = origin.X + pad;
        float xAtkEnd = x0 + innerW * (wAtk / sumW);
        float xDecEnd = xAtkEnd + innerW * (wDec / sumW);
        float xSusEnd = xDecEnd + innerW * (wSus / sumW);
        float xRelEnd = max.X - pad;

        // Subtle stage dividers
        dl.AddLine(new Vector2(xAtkEnd, topY), new Vector2(xAtkEnd, baseY), PatchTheme.ScopeGrid, 1f);
        dl.AddLine(new Vector2(xDecEnd, topY), new Vector2(xDecEnd, baseY), PatchTheme.ScopeGrid, 1f);
        dl.AddLine(new Vector2(xSusEnd, topY), new Vector2(xSusEnd, baseY), PatchTheme.ScopeGrid, 1f);

        // Attack segment
        const int segs = 16;
        Vector2 prev = new(x0, baseY);
        for (int i = 1; i <= segs; i++)
        {
            float t = (float)i / segs;
            float yNorm = (float)AdsrModule.ShapeAttack(t, curve);
            Vector2 pt = new(x0 + (xAtkEnd - x0) * t, baseY - yNorm * innerH);
            dl.AddLine(prev, pt, PatchTheme.ScopeCvTrace, 2.0f);
            prev = pt;
        }

        // Decay segment
        for (int i = 1; i <= segs; i++)
        {
            float t = (float)i / segs;
            float shaped = (float)AdsrModule.ShapeDecay(t, curve);
            float yNorm = sus + (1f - sus) * shaped;
            Vector2 pt = new(xAtkEnd + (xDecEnd - xAtkEnd) * t, baseY - yNorm * innerH);
            dl.AddLine(prev, pt, PatchTheme.ScopeCvTrace, 2.0f);
            prev = pt;
        }

        // Sustain horizontal line
        float susY = baseY - sus * innerH;
        Vector2 susEndPt = new(xSusEnd, susY);
        dl.AddLine(prev, susEndPt, PatchTheme.ScopeCvTrace, 2.0f);
        prev = susEndPt;

        // Release segment
        for (int i = 1; i <= segs; i++)
        {
            float t = (float)i / segs;
            float shaped = (float)AdsrModule.ShapeDecay(t, curve);
            float yNorm = sus * shaped;
            Vector2 pt = new(xSusEnd + (xRelEnd - xSusEnd) * t, baseY - yNorm * innerH);
            dl.AddLine(prev, pt, PatchTheme.ScopeCvTrace, 2.0f);
            prev = pt;
        }

        // Live tracking dot showing active stage & current envelope height
        AdsrStage stage = adsr.LiveStage;
        float liveLvl = Math.Clamp(adsr.LiveLevel, 0f, 1f);
        float dotX = stage switch
        {
            AdsrStage.Attack => x0 + (xAtkEnd - x0) * liveLvl,
            AdsrStage.Decay => xAtkEnd + (xDecEnd - xAtkEnd) * 0.5f,
            AdsrStage.Sustain => (xDecEnd + xSusEnd) * 0.5f,
            AdsrStage.Release => xSusEnd + (xRelEnd - xSusEnd) * (1f - (sus > 0.01f ? Math.Clamp(liveLvl / sus, 0f, 1f) : liveLvl)),
            _ => x0,
        };
        float dotY = baseY - liveLvl * innerH;
        uint dotColor = stage == AdsrStage.Idle ? PatchTheme.ScopeZeroLine : PatchTheme.MeterGreen;
        dl.AddCircleFilled(new Vector2(dotX, dotY), 4.0f, dotColor);

        dl.AddRect(origin, max, PatchTheme.MeterBorder, 3f);
    }

    private static float LogWeight(float val, float min, float max)
    {
        float norm = (MathF.Log(Math.Clamp(val, min, max)) - MathF.Log(min)) / (MathF.Log(max) - MathF.Log(min));
        return 0.12f + norm * 0.28f;
    }
}
