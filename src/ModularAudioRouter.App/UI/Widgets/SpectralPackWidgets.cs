using System.Numerics;
using Hexa.NET.ImGui;
using ModularAudioRouter.Core.Modules;

namespace ModularAudioRouter.App.UI.Widgets;

public static class SpectralPackWidgets
{
    private static readonly float[] s_liveBins = new float[SpectralFreezeModule.VisualBins];
    private static readonly float[] s_frozenBins = new float[SpectralFreezeModule.VisualBins];

    public static void DrawSpectralFreezeEnvelope(SpectralFreezeModule mod, float width, float height = 56f)
    {
        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, height));
        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        Vector2 max = origin + new Vector2(width, height);

        dl.AddRectFilled(origin, max, PatchTheme.ScopeBg, 3f);

        mod.CopyVisualSpectra(s_liveBins, s_frozenBins);
        bool frozen = mod.IsFrozenActive;
        int n = SpectralFreezeModule.VisualBins;
        float barW = (width - 8f) / n;
        float plotH = height - 8f;

        for (int i = 0; i < n; i++)
        {
            float x0 = origin.X + 4f + i * barW;
            float x1 = x0 + MathF.Max(1.5f, barW - 1f);
            float yBot = max.Y - 4f;

            float liveH = Math.Clamp(s_liveBins[i], 0f, 1f) * plotH;
            if (liveH > 1f)
            {
                uint col = frozen ? PatchTheme.Rgba(72, 165, 220, 120) : PatchTheme.ScopeAudioTrace;
                dl.AddRectFilled(new Vector2(x0, yBot - liveH), new Vector2(x1, yBot), col, 1f);
            }

            float fH = Math.Clamp(s_frozenBins[i], 0f, 1f) * plotH;
            if (fH > 1.5f)
            {
                dl.AddRectFilled(new Vector2(x0, yBot - fH), new Vector2(x1, yBot - fH + 2.5f), PatchTheme.Rgba(212, 126, 255), 1f);
            }
        }

        if (frozen)
        {
            dl.AddText(new Vector2(origin.X + 6f, origin.Y + 3f), PatchTheme.Rgba(224, 152, 255), "FROZEN PAD");
        }

        dl.AddRect(origin, max, frozen ? PatchTheme.Rgba(196, 112, 245) : PatchTheme.MeterBorder, 3f);
    }

    public static void DrawGlitchPlayheadBar(GlitchStutterModule mod, float width)
    {
        const float h = 28f;
        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, h));
        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        Vector2 max = origin + new Vector2(width, h);

        bool active = mod.IsStuttering;
        dl.AddRectFilled(origin, max, PatchTheme.ScopeBg, 3f);

        if (active)
        {
            float prog = mod.LivePlayProgress;
            float px = origin.X + 4f + prog * (width - 8f);
            dl.AddRectFilled(new Vector2(origin.X + 2f, origin.Y + 2f), new Vector2(px, max.Y - 2f), PatchTheme.Rgba(238, 92, 92, 70), 2f);
            dl.AddLine(new Vector2(px, origin.Y + 2f), new Vector2(px, max.Y - 2f), PatchTheme.MeterYellow, 2.2f);
            dl.AddText(new Vector2(origin.X + 7f, origin.Y + 6f), 0xFFF5F8FF, $"STUTTER x{mod.LiveRepeatCount + 1}");
        }
        else
        {
            dl.AddText(new Vector2(origin.X + 7f, origin.Y + 6f), 0xFF8C94A4, "THRU (Hold Stutter or Patch Gate)");
        }

        dl.AddRect(origin, max, active ? PatchTheme.Rgba(238, 92, 92) : PatchTheme.MeterBorder, 3f);
    }

    public static void DrawMultibandOttMeters(MultibandOttModule mod, float width, float height = 68f)
    {
        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, height));
        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        Vector2 max = origin + new Vector2(width, height);

        dl.AddRectFilled(origin, max, PatchTheme.ScopeBg, 3f);

        string[] labels = ["LOW", "MID", "HIGH"];
        float colW = (width - 16f) / 3f;
        float topY = origin.Y + 15f;
        float botY = max.Y - 15f;
        float midY = (topY + botY) * 0.5f;
        float halfH = (botY - topY) * 0.5f;

        dl.AddLine(new Vector2(origin.X + 4f, midY), new Vector2(max.X - 4f, midY), PatchTheme.ScopeZeroLine, 1f);

        for (int b = 0; b < 3; b++)
        {
            float x0 = origin.X + 6f + b * (colW + 2f);
            float x1 = x0 + colW - 4f;
            float gainDb = mod.GetBandGainDb(b); // +dB upward lift, -dB downward GR

            dl.AddText(new Vector2(x0 + 4f, origin.Y + 1f), 0xFFC8D0DC, labels[b]);
            dl.AddRectFilled(new Vector2(x0, topY), new Vector2(x1, botY), PatchTheme.MeterBg, 2f);

            float norm = Math.Clamp(MathF.Abs(gainDb) / 16f, 0f, 1f);
            float barH = norm * (halfH - 1f);
            if (gainDb >= 0.05f)
            {
                // Upward OTT lift (bright cyan rising above center)
                dl.AddRectFilled(new Vector2(x0 + 2f, midY - barH), new Vector2(x1 - 2f, midY), PatchTheme.ScopeAudioTrace, 1.5f);
            }
            else if (gainDb <= -0.05f)
            {
                // Downward OTT compression (warm amber/orange pulling down below center)
                dl.AddRectFilled(new Vector2(x0 + 2f, midY), new Vector2(x1 - 2f, midY + barH), PatchTheme.Rgba(242, 134, 54), 1.5f);
            }

            dl.AddRect(new Vector2(x0, topY), new Vector2(x1, botY), PatchTheme.MeterBorder, 2f);
            dl.AddText(new Vector2(x0 + 2f, botY + 1f), gainDb >= 0 ? PatchTheme.ScopeAudioTrace : PatchTheme.MeterYellow, $"{gainDb:+0.0;-0.0; 0.0}");
        }

        dl.AddRect(origin, max, PatchTheme.MeterBorder, 3f);
    }

    public static void DrawInteractiveVowelPad(VowelFormantFilterModule mod, float width, float height, out bool commitUndo)
    {
        commitUndo = false;
        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.InvisibleButton("##vowel_pad", new Vector2(width, height));
        bool hovered = ImGui.IsItemHovered();
        bool active = ImGui.IsItemActive();

        if (active && ImGui.IsMouseDown(ImGuiMouseButton.Left))
        {
            Vector2 m = ImGui.GetMousePos();
            float nx = Math.Clamp((m.X - origin.X) / MathF.Max(1f, width), 0f, 1f);
            float ny = Math.Clamp((m.Y - origin.Y) / MathF.Max(1f, height), 0f, 1f);
            mod.SetParameter(VowelFormantFilterModule.ParamVowelX, nx);
            mod.SetParameter(VowelFormantFilterModule.ParamVowelY, ny);
        }
        if (ImGui.IsItemDeactivated())
        {
            commitUndo = true;
        }
        if (hovered)
        {
            ImGui.SetTooltip("Drag across the 2D Vocal Tract Pad to morph vowels (I / E / A / O / U)");
        }

        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        Vector2 max = origin + new Vector2(width, height);
        dl.AddRectFilled(origin, max, PatchTheme.ScopeBg, 4f);

        // Subtle quadrant grid
        dl.AddLine(new Vector2(origin.X + width * 0.5f, origin.Y), new Vector2(origin.X + width * 0.5f, max.Y), PatchTheme.ScopeGrid, 1f);
        dl.AddLine(new Vector2(origin.X, origin.Y + height * 0.5f), new Vector2(max.X, origin.Y + height * 0.5f), PatchTheme.ScopeGrid, 1f);

        // Labeled vowel landmarks
        dl.AddText(new Vector2(origin.X + 6f, origin.Y + 4f), 0xFFD0E8FF, "I (Ee)");
        dl.AddText(new Vector2(origin.X + 6f, origin.Y + height * 0.45f), 0xFFC0D4E8, "E (Eh)");
        dl.AddText(new Vector2(origin.X + width * 0.28f, max.Y - 17f), 0xFFFFD88A, "A (Ah)");
        dl.AddText(new Vector2(max.X - 44f, max.Y - 17f), 0xFFFFC078, "O (Oh)");
        dl.AddText(new Vector2(max.X - 44f, origin.Y + 4f), 0xFFB8E2FF, "U (Oo)");

        // Live glowing formant puck
        float lx = origin.X + mod.LiveX * width;
        float ly = origin.Y + mod.LiveY * height;
        dl.AddLine(new Vector2(lx, origin.Y), new Vector2(lx, max.Y), PatchTheme.Rgba(78, 198, 240, 75), 1f);
        dl.AddLine(new Vector2(origin.X, ly), new Vector2(max.X, ly), PatchTheme.Rgba(78, 198, 240, 75), 1f);
        dl.AddCircleFilled(new Vector2(lx, ly), 6.5f, PatchTheme.Rgba(78, 198, 240, 220));
        dl.AddCircle(new Vector2(lx, ly), 6.5f, PatchTheme.MeterHold, 16, 1.5f);

        dl.AddRect(origin, max, PatchTheme.MeterBorder, 4f);
        ImGui.TextDisabled($"F1 {mod.LiveF1Hz:0} Hz | F2 {mod.LiveF2Hz:0} Hz | F3 {mod.LiveF3Hz:0} Hz");
    }

    public static void DrawInteractiveBinauralRadar(Binaural3DPannerModule mod, float width, float radarSize, out bool commitUndo)
    {
        commitUndo = false;
        float padX = MathF.Max(0f, (width - radarSize) * 0.5f);
        if (padX > 1f)
        {
            ImGui.Dummy(new Vector2(padX, 0f));
            ImGui.SameLine(0f, 0f);
        }

        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.InvisibleButton("##binaural_radar", new Vector2(radarSize, radarSize));
        bool hovered = ImGui.IsItemHovered();
        bool active = ImGui.IsItemActive();

        Vector2 center = origin + new Vector2(radarSize * 0.5f, radarSize * 0.5f);
        float radius = radarSize * 0.44f;

        if (active && ImGui.IsMouseDown(ImGuiMouseButton.Left))
        {
            Vector2 delta = ImGui.GetMousePos() - center;
            // Screen Y points down; 0° is straight ahead (up = -Y), +90° is right (+X)
            float azRad = MathF.Atan2(delta.X, -delta.Y);
            float azDeg = azRad * (180f / MathF.PI);
            float normDist = Math.Clamp(delta.Length() / MathF.Max(1f, radius), 0.05f, 1.0f);
            float distM = 0.5f * MathF.Pow(12.0f / 0.5f, normDist);

            mod.SetParameter(Binaural3DPannerModule.ParamAzimuthDeg, azDeg);
            mod.SetParameter(Binaural3DPannerModule.ParamDistanceM, distM);
        }
        if (ImGui.IsItemDeactivated())
        {
            commitUndo = true;
        }
        if (hovered)
        {
            ImGui.SetTooltip("Drag sound orb around listener's head to control 360° Azimuth & Distance!");
        }

        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        dl.AddRectFilled(origin, origin + new Vector2(radarSize, radarSize), PatchTheme.ScopeBg, 4f);

        // Concentric distance rings & crosshairs
        dl.AddCircle(center, radius, PatchTheme.ScopeZeroLine, 36, 1.2f);
        dl.AddCircle(center, radius * 0.62f, PatchTheme.ScopeGrid, 28, 1.0f);
        dl.AddCircle(center, radius * 0.30f, PatchTheme.ScopeGrid, 20, 1.0f);
        dl.AddLine(new Vector2(center.X - radius, center.Y), new Vector2(center.X + radius, center.Y), PatchTheme.ScopeGrid, 1f);
        dl.AddLine(new Vector2(center.X, center.Y - radius), new Vector2(center.X, center.Y + radius), PatchTheme.ScopeGrid, 1f);

        // Listener head + nose + ears silhouette at center
        dl.AddCircleFilled(center, 9f, PatchTheme.Rgba(62, 72, 88));
        dl.AddCircle(center, 9f, PatchTheme.MeterBorder);
        // Nose pointing Up (Front 0°)
        dl.AddTriangleFilled(
            new Vector2(center.X - 3.5f, center.Y - 8.5f),
            new Vector2(center.X + 3.5f, center.Y - 8.5f),
            new Vector2(center.X, center.Y - 13.5f),
            PatchTheme.Rgba(160, 175, 198));
        // Left & Right ears
        dl.AddRectFilled(new Vector2(center.X - 11.5f, center.Y - 3f), new Vector2(center.X - 8.5f, center.Y + 3f), PatchTheme.Rgba(140, 155, 178), 1f);
        dl.AddRectFilled(new Vector2(center.X + 8.5f, center.Y - 3f), new Vector2(center.X + 11.5f, center.Y + 3f), PatchTheme.Rgba(140, 155, 178), 1f);

        // Cardinal cues
        dl.AddText(new Vector2(center.X - 4f, origin.Y + 2f), 0xFF98A4B8, "F");
        dl.AddText(new Vector2(center.X - 4f, origin.Y + radarSize - 15f), 0xFF707C90, "B");
        dl.AddText(new Vector2(origin.X + 3f, center.Y - 7f), 0xFF8894A8, "L");
        dl.AddText(new Vector2(origin.X + radarSize - 11f, center.Y - 7f), 0xFF8894A8, "R");

        // Sound source glowing orb (log-mapped distance + live azimuth + elevation tint!)
        float azRadLive = mod.LiveAzimuthDeg * (MathF.PI / 180f);
        float distNorm = Math.Clamp(MathF.Log(MathF.Max(0.5f, mod.LiveDistanceM) / 0.5f) / MathF.Log(12.0f / 0.5f), 0.14f, 1.0f);
        Vector2 orbPos = center + new Vector2(MathF.Sin(azRadLive), -MathF.Cos(azRadLive)) * (distNorm * radius);

        float elNorm = Math.Clamp((mod.LiveElevationDeg + 90f) / 180f, 0f, 1f);
        uint orbCol = PatchTheme.Rgba(
            (byte)(68 + (1f - elNorm) * 165),
            (byte)(192 + elNorm * 40),
            (byte)(240 - (1f - elNorm) * 110));

        dl.AddLine(center, orbPos, (orbCol & 0x00FFFFFFu) | 0x66000000u, 1.4f);
        dl.AddCircleFilled(orbPos, 5.5f + elNorm * 2.5f, orbCol);
        dl.AddCircle(orbPos, 5.5f + elNorm * 2.5f, PatchTheme.MeterHold, 16, 1.2f);
        dl.AddRect(origin, origin + new Vector2(radarSize, radarSize), PatchTheme.MeterBorder, 4f);

        ImGui.TextDisabled($"AZ {mod.LiveAzimuthDeg:+0;-0; 0} deg | EL {mod.LiveElevationDeg:+0;-0; 0} | ITD {mod.LiveItdMs:+0.00;-0.00; 0.00} ms");
    }
}
