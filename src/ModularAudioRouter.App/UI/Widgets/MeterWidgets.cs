using System.Numerics;
using Hexa.NET.ImGui;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.App.UI.Widgets;

public static class MeterWidgets
{
    public static void DrawStereoHorizontalMeter(
        float peakL,
        float peakR,
        float width,
        float barHeight = 7f,
        float holdL = 0f,
        float holdR = 0f)
    {
        float totalHeight = barHeight * 2f + 3f;
        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, totalHeight));

        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        DrawSingleHorizontalBar(dl, origin, width, barHeight, peakL, holdL);
        DrawSingleHorizontalBar(dl, new Vector2(origin.X, origin.Y + barHeight + 3f), width, barHeight, peakR, holdR);
    }

    public static void DrawCvBar(float cvValue, float width, float height = 10f)
    {
        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, height));

        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        Vector2 max = origin + new Vector2(width, height);
        dl.AddRectFilled(origin, max, PatchTheme.MeterBg, 2f);

        float center = origin.X + width * 0.5f;
        float clamped = Math.Clamp(cvValue, -1f, 1f);
        float x = center + clamped * (width * 0.5f);

        float x0 = MathF.Min(center, x);
        float x1 = MathF.Max(center, x);
        if (x1 - x0 >= 1f)
        {
            dl.AddRectFilled(new Vector2(x0, origin.Y + 1f), new Vector2(x1, max.Y - 1f), PatchTheme.ScopeCvTrace, 1f);
        }

        dl.AddLine(new Vector2(center, origin.Y), new Vector2(center, max.Y), PatchTheme.ScopeZeroLine, 1f);
        dl.AddRect(origin, max, PatchTheme.MeterBorder, 2f);
    }

    private static void DrawSingleHorizontalBar(ImDrawListPtr dl, Vector2 pos, float width, float height, float peak, float hold)
    {
        Vector2 max = pos + new Vector2(width, height);
        dl.AddRectFilled(pos, max, PatchTheme.MeterBg, 2f);

        float norm = DbToNormalized(AudioConstants.LinearToDb(peak));
        if (norm > 0.001f)
        {
            float fillW = width * norm;
            float greenEnd = MathF.Min(fillW, width * 0.72f);
            if (greenEnd > 0f)
            {
                dl.AddRectFilled(pos, new Vector2(pos.X + greenEnd, max.Y), PatchTheme.MeterGreen, 1f);
            }

            if (fillW > width * 0.72f)
            {
                float yellowEnd = MathF.Min(fillW, width * 0.90f);
                dl.AddRectFilled(new Vector2(pos.X + width * 0.72f, pos.Y), new Vector2(pos.X + yellowEnd, max.Y), PatchTheme.MeterYellow);
            }

            if (fillW > width * 0.90f)
            {
                dl.AddRectFilled(new Vector2(pos.X + width * 0.90f, pos.Y), new Vector2(pos.X + fillW, max.Y), PatchTheme.MeterRed);
            }
        }

        if (hold > 0.001f)
        {
            float holdNorm = DbToNormalized(AudioConstants.LinearToDb(hold));
            float hx = pos.X + width * holdNorm;
            dl.AddLine(new Vector2(hx, pos.Y), new Vector2(hx, max.Y), PatchTheme.MeterHold, 1.5f);
        }

        dl.AddRect(pos, max, PatchTheme.MeterBorder, 2f);
    }

    private static float DbToNormalized(float db)
    {
        // Map -60 dBFS..0 dBFS -> [0..1]
        return Math.Clamp((db + 60f) / 60f, 0f, 1f);
    }
}
