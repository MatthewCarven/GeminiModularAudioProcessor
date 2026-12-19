using System.Numerics;
using Hexa.NET.ImGui;
using ModularAudioRouter.Core.Modules;

namespace ModularAudioRouter.App.UI.Widgets;

/// <summary>
/// Custom ImGui DrawList visualizers for Milestone 13 Tactile Performance &amp; Modulation Pack:
/// Interactive Kaoss-style 2D XY Touchpad with glowing comet motion trail, and
/// 4-Lane Concentric Geometric Euclidean Rhythm Polygons.
/// </summary>
public static class PerformancePackWidgets
{
    public static void DrawXyTouchpad(XyMacroControllerModule xy, float width, float height, ref bool commitUndo)
    {
        float curX = Math.Clamp(xy.GetLiveSource(MacroSourceSlot.PadX), 0f, 1f);
        float curY = Math.Clamp(xy.GetLiveSource(MacroSourceSlot.PadY), 0f, 1f);

        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.InvisibleButton("##xy_touchpad", new Vector2(width, height));
        bool hovered = ImGui.IsItemHovered();
        bool active = ImGui.IsItemActive();

        xy.IsPadTouched = active;

        if (active)
        {
            Vector2 mouse = ImGui.GetIO().MousePos;
            float nx = Math.Clamp((mouse.X - origin.X) / MathF.Max(1f, width), 0f, 1f);
            float ny = Math.Clamp(1f - (mouse.Y - origin.Y) / MathF.Max(1f, height), 0f, 1f);
            xy.SetParameter(XyMacroControllerModule.ParamPadX, nx);
            xy.SetParameter(XyMacroControllerModule.ParamPadY, ny);
            xy.RecordTrailPoint(nx, ny);
            curX = nx;
            curY = ny;
        }
        else if (hovered && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
        {
            xy.SetParameter(XyMacroControllerModule.ParamPadX, 0.5f);
            xy.SetParameter(XyMacroControllerModule.ParamPadY, 0.5f);
            commitUndo = true;
        }

        if (ImGui.IsItemDeactivatedAfterEdit())
        {
            commitUndo = true;
        }

        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        Vector2 max = origin + new Vector2(width, height);
        dl.AddRectFilled(origin, max, PatchTheme.ScopeBg, 4f);

        // Subtle 4x4 performance grid
        for (int g = 1; g <= 3; g++)
        {
            float frac = g * 0.25f;
            float gx = origin.X + width * frac;
            float gy = origin.Y + height * frac;
            uint gridCol = g == 2 ? PatchTheme.ScopeZeroLine : PatchTheme.ScopeGrid;
            dl.AddLine(new Vector2(gx, origin.Y + 2f), new Vector2(gx, max.Y - 2f), gridCol, 1f);
            dl.AddLine(new Vector2(origin.X + 2f, gy), new Vector2(max.X - 2f, gy), gridCol, 1f);
        }

        // Fading comet motion trail
        Span<float> tx = stackalloc float[XyMacroControllerModule.TrailCapacity];
        Span<float> ty = stackalloc float[XyMacroControllerModule.TrailCapacity];
        int trailLen = xy.CopyTrailPoints(tx, ty);
        if (trailLen >= 2)
        {
            for (int i = 1; i < trailLen; i++)
            {
                float alpha = (float)i / trailLen;
                uint aByte = (uint)(Math.Clamp(alpha * 180f, 20f, 200f));
                uint col = (aByte << 24) | 0x00E8C840u; // Glowing cyan/gold trail (ABGR)
                Vector2 p0 = new(origin.X + tx[i - 1] * width, max.Y - ty[i - 1] * height);
                Vector2 p1 = new(origin.X + tx[i] * width, max.Y - ty[i] * height);
                dl.AddLine(p0, p1, col, 1.5f + alpha * 2.0f);
            }
        }

        // Active crosshair & glowing orb
        Vector2 pt = new(origin.X + curX * width, max.Y - curY * height);
        dl.AddLine(new Vector2(pt.X, origin.Y + 2f), new Vector2(pt.X, max.Y - 2f), 0x44FFFFFFu, 1f);
        dl.AddLine(new Vector2(origin.X + 2f, pt.Y), new Vector2(max.X - 2f, pt.Y), 0x44FFFFFFu, 1f);

        uint orbCol = active ? PatchTheme.ScopeCvTrace : PatchTheme.ScopeAudioTrace;
        dl.AddCircleFilled(pt, active ? 11f : 8f, active ? 0x4440B8FFu : 0x3360E8B0u, 20);
        dl.AddCircleFilled(pt, 5.5f, orbCol, 18);
        dl.AddCircle(pt, 6.0f, 0xFFFFFFFFu, 18, 1.3f);

        dl.AddText(new Vector2(origin.X + 6f, origin.Y + 4f), 0xFFD8E0ECu, $"X:{curX:0.00}  Y:{curY:0.00}");
        dl.AddText(new Vector2(max.X - 78f, max.Y - 16f), 0xFF8C96A8u, "DblClk: Ctr");
        dl.AddRect(origin, max, active ? PatchTheme.ScopeCvTrace : PatchTheme.MeterBorder, 4f);
    }

    public static void DrawEuclideanRings(EuclideanRhythmModule euc, float width, float height = 152f)
    {
        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, height));

        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        Vector2 max = origin + new Vector2(width, height);
        dl.AddRectFilled(origin, max, PatchTheme.ScopeBg, 4f);

        Vector2 center = origin + new Vector2(width * 0.5f, height * 0.5f);
        float maxRad = MathF.Min(width, height) * 0.43f;
        float[] radii = [maxRad, maxRad * 0.77f, maxRad * 0.54f, maxRad * 0.31f];
        uint[] laneCols =
        [
            0xFFE8C840u, // L1 Kick: bright cyan-blue (ABGR)
            0xFF5C6CF0u, // L2 Snare: warm coral-red
            0xFF42C4F5u, // L3 Hat: golden amber
            0xFFE678C8u, // L4 Perc: electric violet
        ];

        Span<Vector2> hitPts = stackalloc Vector2[16];

        for (int l = 0; l < EuclideanRhythmModule.LaneCount; l++)
        {
            int steps = Math.Clamp((int)MathF.Round(euc.GetParameter(EuclideanRhythmModule.LaneStepsParam(l))), 1, 16);
            int hits = Math.Clamp((int)MathF.Round(euc.GetParameter(EuclideanRhythmModule.LaneHitsParam(l))), 0, steps);
            int rot = Math.Clamp((int)MathF.Round(euc.GetParameter(EuclideanRhythmModule.LaneRotateParam(l))), 0, 15);
            int curStep = euc.GetLiveStep(l);
            float led = euc.GetLiveLaneLed(l);

            float rad = radii[l];
            uint col = laneCols[l];
            uint dimCol = (col & 0x00FFFFFFu) | 0x48000000u;

            // Base ring guide circle
            dl.AddCircle(center, rad, 0xFF282E3A, 36, 1.0f);

            int hitCount = 0;
            for (int s = 0; s < steps; s++)
            {
                float angle = -MathF.PI * 0.5f + (s / (float)steps) * 2f * MathF.PI;
                Vector2 pt = center + new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * rad;
                bool isHit = EuclideanRhythmModule.IsEuclideanHit(s, steps, hits, rot);
                if (isHit && hitCount < 16)
                {
                    hitPts[hitCount++] = pt;
                }
            }

            // Geometric Euclidean polygon connecting active hits!
            if (hitCount >= 2)
            {
                for (int h = 0; h < hitCount; h++)
                {
                    Vector2 a = hitPts[h];
                    Vector2 b = hitPts[(h + 1) % hitCount];
                    dl.AddLine(a, b, led > 0.25f ? col : dimCol, led > 0.25f ? 2.0f : 1.3f);
                }
            }

            // Step nodes & live playhead dot
            for (int s = 0; s < steps; s++)
            {
                float angle = -MathF.PI * 0.5f + (s / (float)steps) * 2f * MathF.PI;
                Vector2 pt = center + new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * rad;
                bool isHit = EuclideanRhythmModule.IsEuclideanHit(s, steps, hits, rot);
                bool isCur = s == curStep;

                if (isCur)
                {
                    dl.AddCircleFilled(pt, isHit ? 5.2f : 3.8f, 0xFFFFFFFFu, 14);
                    if (isHit) dl.AddCircle(pt, 7.2f, col, 16, 1.5f);
                }
                else if (isHit)
                {
                    dl.AddCircleFilled(pt, 3.6f, col, 12);
                }
                else
                {
                    dl.AddCircleFilled(pt, 1.8f, 0xFF485060u, 8);
                }
            }
        }

        // Compact corner pattern legend: E(hits,steps)
        for (int l = 0; l < EuclideanRhythmModule.LaneCount; l++)
        {
            int st = Math.Clamp((int)MathF.Round(euc.GetParameter(EuclideanRhythmModule.LaneStepsParam(l))), 1, 16);
            int ht = Math.Clamp((int)MathF.Round(euc.GetParameter(EuclideanRhythmModule.LaneHitsParam(l))), 0, st);
            float tx = l < 2 ? origin.X + 5f : max.X - 60f;
            float ty = (l % 2 == 0) ? origin.Y + 4f : max.Y - 16f;
            dl.AddText(new Vector2(tx, ty), laneCols[l], $"L{l + 1} {ht}/{st}");
        }

        dl.AddRect(origin, max, PatchTheme.MeterBorder, 4f);
    }
}
