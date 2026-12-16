using System.Numerics;
using Hexa.NET.ImGui;
using ModularAudioRouter.Core.Modules;

namespace ModularAudioRouter.App.UI.Widgets;

public static class ScopeWidget
{
    private static readonly float[] AudioScratch = new float[MeterScopeModule.ScopeLength];
    private static readonly float[] CvScratch = new float[MeterScopeModule.ScopeLength];

    public static void DrawDualScope(MeterScopeModule module, float width, float height)
    {
        module.CopyScopeSnapshots(AudioScratch, CvScratch);

        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, height));

        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        Vector2 max = origin + new Vector2(width, height);
        dl.AddRectFilled(origin, max, PatchTheme.ScopeBg, 3f);

        // Horizontal grid lines (-1, -0.5, 0, +0.5, +1)
        float midY = origin.Y + height * 0.5f;
        dl.AddLine(new Vector2(origin.X, origin.Y + height * 0.25f), new Vector2(max.X, origin.Y + height * 0.25f), PatchTheme.ScopeGrid, 1f);
        dl.AddLine(new Vector2(origin.X, origin.Y + height * 0.75f), new Vector2(max.X, origin.Y + height * 0.75f), PatchTheme.ScopeGrid, 1f);
        dl.AddLine(new Vector2(origin.X, midY), new Vector2(max.X, midY), PatchTheme.ScopeZeroLine, 1f);

        // Rising-edge zero-crossing trigger search in first half of buffer to stabilize periodic waveforms
        const int windowLen = 512;
        int triggerStart = 0;
        for (int i = 1; i < MeterScopeModule.ScopeLength - windowLen; i++)
        {
            if (AudioScratch[i - 1] <= 0f && AudioScratch[i] > 0f)
            {
                triggerStart = i;
                break;
            }
        }

        // Draw Audio trace (cyan) and CV trace (amber)
        float halfH = (height - 6f) * 0.48f;
        int plotPoints = Math.Clamp((int)(width * 0.6f), 48, 160);

        DrawTrace(dl, AudioScratch, triggerStart, windowLen, plotPoints, origin.X, width, midY, halfH, PatchTheme.ScopeAudioTrace, 1.5f);
        DrawTrace(dl, CvScratch, triggerStart, windowLen, plotPoints, origin.X, width, midY, halfH, PatchTheme.ScopeCvTrace, 1.5f);

        dl.AddRect(origin, max, PatchTheme.MeterBorder, 3f);
    }

    private static void DrawTrace(
        ImDrawListPtr dl,
        float[] samples,
        int startIdx,
        int windowLen,
        int plotPoints,
        float originX,
        float width,
        float midY,
        float halfH,
        uint color,
        float thickness)
    {
        Vector2 prev = default;
        for (int p = 0; p < plotPoints; p++)
        {
            float frac = (float)p / (plotPoints - 1);
            int sampleIdx = Math.Clamp(startIdx + (int)(frac * (windowLen - 1)), 0, samples.Length - 1);
            float val = Math.Clamp(samples[sampleIdx], -1.1f, 1.1f);
            Vector2 curr = new(originX + frac * width, midY - val * halfH);
            if (p > 0)
            {
                dl.AddLine(prev, curr, color, thickness);
            }
            prev = curr;
        }
    }
}
