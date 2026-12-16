using System.Numerics;
using Hexa.NET.ImGui;
using ModularAudioRouter.Core.Modules;

namespace ModularAudioRouter.App.UI.Widgets;

public static class CvVisualWidgets
{
    public static void DrawClockLeds(ClockModule clock, float width)
    {
        Vector2 origin = ImGui.GetCursorScreenPos();
        const float height = 18f;
        ImGui.Dummy(new Vector2(width, height));

        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        (string Label, float Level)[] leds =
        [
            ("x1", clock.LedX1),
            ("/2", clock.LedDiv2),
            ("/4", clock.LedDiv4),
            ("x2", clock.LedX2),
        ];

        float cellW = width / leds.Length;
        for (int i = 0; i < leds.Length; i++)
        {
            float cx = origin.X + i * cellW + 9f;
            float cy = origin.Y + height * 0.5f;
            bool on = leds[i].Level >= 0.5f;
            dl.AddCircleFilled(new Vector2(cx, cy), 5f, on ? PatchTheme.MeterGreen : PatchTheme.ScopeGrid);
            dl.AddCircle(new Vector2(cx, cy), 5f, PatchTheme.MeterBorder);
            dl.AddText(new Vector2(cx + 8f, origin.Y + 2f), 0xFFD8DCE6, leds[i].Label);
        }
    }

    /// <summary>
    /// Interactive bar-graph step sequencer grid: click or drag any column to sculpt step pitch CV,
    /// with active step highlight and per-step Gate / Accent toggles beneath.
    /// </summary>
    public static void DrawSequencerStepGrid(SequencerModule seq, float width, float barAreaHeight, out bool commitUndo)
    {
        commitUndo = false;
        int stepCount = Math.Clamp((int)MathF.Round(seq.GetParameter(SequencerModule.ParamStepCount)), 2, SequencerModule.MaxSteps);
        int activeStep = seq.CurrentStep;

        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.InvisibleButton("##seqgrid", new Vector2(width, barAreaHeight));
        bool hovered = ImGui.IsItemHovered();
        bool active = ImGui.IsItemActive();

        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        Vector2 max = origin + new Vector2(width, barAreaHeight);
        dl.AddRectFilled(origin, max, PatchTheme.ScopeBg, 3f);

        float midY = origin.Y + barAreaHeight * 0.5f;
        dl.AddLine(new Vector2(origin.X, midY), new Vector2(max.X, midY), PatchTheme.ScopeZeroLine, 1f);

        float colW = width / stepCount;

        if ((hovered || active) && ImGui.IsMouseDown(ImGuiMouseButton.Left))
        {
            Vector2 mouse = ImGui.GetMousePos();
            int hitStep = Math.Clamp((int)((mouse.X - origin.X) / colW), 0, stepCount - 1);
            float normY = Math.Clamp((midY - mouse.Y) / (barAreaHeight * 0.46f), -1f, 1f);
            // Snap lightly to 24th-octave (half-semitone) increments when not holding Shift for easier pitch dialing
            float value = ImGui.GetIO().KeyShift ? normY : MathF.Round(normY * 12f) / 12f;
            seq.SetStepValue(hitStep, value);
        }

        if (ImGui.IsItemDeactivatedAfterEdit() || (hovered && ImGui.IsMouseReleased(ImGuiMouseButton.Left)))
        {
            commitUndo = true;
        }

        for (int s = 0; s < stepCount; s++)
        {
            float x0 = origin.X + s * colW + 2f;
            float x1 = origin.X + (s + 1) * colW - 2f;
            bool isPlaying = s == activeStep;
            bool gateOn = seq.GetStepGate(s);
            bool accentOn = seq.GetStepAccent(s);

            if (isPlaying)
            {
                dl.AddRectFilled(new Vector2(x0 - 1f, origin.Y + 1f), new Vector2(x1 + 1f, max.Y - 1f), 0x3340E080, 2f);
            }

            float v = seq.GetStepValue(s);
            float barY = midY - v * (barAreaHeight * 0.46f);
            float yTop = MathF.Min(midY, barY);
            float yBot = MathF.Max(midY, barY);
            if (yBot - yTop < 2f)
            {
                yTop = midY - 1f;
                yBot = midY + 1f;
            }

            uint barCol = !gateOn
                ? 0xFF454A54
                : isPlaying
                    ? PatchTheme.MeterGreen
                    : accentOn
                        ? PatchTheme.MeterYellow
                        : PatchTheme.ScopeCvTrace;

            dl.AddRectFilled(new Vector2(x0, yTop), new Vector2(x1, yBot), barCol, 1.5f);
        }

        dl.AddRect(origin, max, PatchTheme.MeterBorder, 3f);

        // Compact clickable Gate strip (toggle active / rest per step)
        Vector2 gateOrigin = ImGui.GetCursorScreenPos();
        const float gateStripH = 16f;
        ImGui.InvisibleButton("##seqgates", new Vector2(width, gateStripH));
        if (ImGui.IsItemHovered() && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        {
            int hit = Math.Clamp((int)((ImGui.GetMousePos().X - gateOrigin.X) / colW), 0, stepCount - 1);
            seq.SetStepGate(hit, !seq.GetStepGate(hit));
            commitUndo = true;
        }
        if (ImGui.IsItemHovered() && ImGui.IsMouseClicked(ImGuiMouseButton.Right))
        {
            int hit = Math.Clamp((int)((ImGui.GetMousePos().X - gateOrigin.X) / colW), 0, stepCount - 1);
            seq.SetStepAccent(hit, !seq.GetStepAccent(hit));
            commitUndo = true;
        }

        for (int s = 0; s < stepCount; s++)
        {
            float x0 = gateOrigin.X + s * colW + 2f;
            float x1 = gateOrigin.X + (s + 1) * colW - 2f;
            bool gateOn = seq.GetStepGate(s);
            bool accentOn = seq.GetStepAccent(s);
            uint col = !gateOn ? PatchTheme.ScopeBg : (accentOn ? PatchTheme.MeterYellow : PatchTheme.ScopeAudioTrace);
            dl.AddRectFilled(new Vector2(x0, gateOrigin.Y + 2f), new Vector2(x1, gateOrigin.Y + gateStripH - 2f), col, 2f);
            dl.AddRect(new Vector2(x0, gateOrigin.Y + 2f), new Vector2(x1, gateOrigin.Y + gateStripH - 2f), PatchTheme.MeterBorder, 2f);
        }
    }

    /// <summary>
    /// Interactive 12-semitone mini keyboard showing scale-enabled notes &amp; live quantized note.
    /// Clicking any key toggles that scale degree (switching into Custom Mask mode).
    /// </summary>
    public static void DrawQuantizerKeyboard(QuantizerModule quant, float width, float height, out bool commitUndo)
    {
        commitUndo = false;
        int root = Math.Clamp((int)MathF.Round(quant.GetParameter(QuantizerModule.ParamRootNote)), 0, 11);
        int livePc = ((quant.LiveSemitoneOffset % 12) + 12) % 12;

        // White key semitones in an octave: C(0), D(2), E(4), F(5), G(7), A(9), B(11)
        ReadOnlySpan<int> whiteSemis = [0, 2, 4, 5, 7, 9, 11];
        // Black key semitones and their fractional white-key X positions
        ReadOnlySpan<(int Semi, float Slot)> blackKeys = [(1, 0.65f), (3, 1.65f), (6, 3.65f), (8, 4.65f), (10, 5.65f)];

        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.InvisibleButton("##qkbd", new Vector2(width, height));

        float whiteW = width / 7f;
        float blackW = whiteW * 0.62f;
        float blackH = height * 0.58f;

        if (ImGui.IsItemHovered() && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        {
            Vector2 m = ImGui.GetMousePos();
            int clickedSemi = -1;

            // Check black keys first (on top)
            for (int b = 0; b < blackKeys.Length; b++)
            {
                float bx0 = origin.X + blackKeys[b].Slot * whiteW;
                float bx1 = bx0 + blackW;
                if (m.X >= bx0 && m.X <= bx1 && m.Y >= origin.Y && m.Y <= origin.Y + blackH)
                {
                    clickedSemi = blackKeys[b].Semi;
                    break;
                }
            }

            if (clickedSemi < 0)
            {
                int wIdx = Math.Clamp((int)((m.X - origin.X) / whiteW), 0, 6);
                clickedSemi = whiteSemis[wIdx];
            }

            int degreeRelativeToRoot = ((clickedSemi - root) % 12 + 12) % 12;
            quant.ToggleCustomPitchClass(degreeRelativeToRoot);
            commitUndo = true;
        }

        ImDrawListPtr dl = ImGui.GetWindowDrawList();

        // Draw white keys
        for (int i = 0; i < whiteSemis.Length; i++)
        {
            int semi = whiteSemis[i];
            int rel = ((semi - root) % 12 + 12) % 12;
            bool inScale = quant.IsPitchClassEnabled(rel);
            bool isLive = semi == livePc;

            float x0 = origin.X + i * whiteW;
            float x1 = x0 + whiteW - 1f;
            uint fill = isLive ? PatchTheme.MeterGreen : (inScale ? 0xFFDADEE6 : 0xFF3E424C);
            dl.AddRectFilled(new Vector2(x0, origin.Y), new Vector2(x1, origin.Y + height), fill, 2f);
            dl.AddRect(new Vector2(x0, origin.Y), new Vector2(x1, origin.Y + height), PatchTheme.MeterBg, 2f);
        }

        // Draw black keys
        for (int b = 0; b < blackKeys.Length; b++)
        {
            int semi = blackKeys[b].Semi;
            int rel = ((semi - root) % 12 + 12) % 12;
            bool inScale = quant.IsPitchClassEnabled(rel);
            bool isLive = semi == livePc;

            float bx0 = origin.X + blackKeys[b].Slot * whiteW;
            float bx1 = bx0 + blackW;
            uint fill = isLive ? PatchTheme.MeterGreen : (inScale ? PatchTheme.ScopeCvTrace : 0xFF1A1C22);
            dl.AddRectFilled(new Vector2(bx0, origin.Y), new Vector2(bx1, origin.Y + blackH), fill, 2f);
            dl.AddRect(new Vector2(bx0, origin.Y), new Vector2(bx1, origin.Y + blackH), PatchTheme.MeterBg, 2f);
        }
    }
}
