using System.Numerics;
using Hexa.NET.ImGui;
using ModularAudioRouter.Core.Modules;

namespace ModularAudioRouter.App.UI.Widgets;

public static class EurorackCvWidgets
{
    private static readonly float[] s_traceA = new float[DualFunctionGenModule.ScopeHistoryLength];
    private static readonly float[] s_traceB = new float[DualFunctionGenModule.ScopeHistoryLength];
    private static readonly float[] s_traceSum = new float[DualFunctionGenModule.ScopeHistoryLength];
    private static readonly int[] s_arpPattern = new int[16];

    public static void DrawDualFunctionScope(DualFunctionGenModule mod, float width, float height = 64f)
    {
        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, height));
        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        Vector2 max = origin + new Vector2(width, height);

        dl.AddRectFilled(origin, max, PatchTheme.ScopeBg, 3f);
        float midY = origin.Y + height * 0.5f;
        dl.AddLine(new Vector2(origin.X, midY), new Vector2(max.X, midY), PatchTheme.ScopeZeroLine, 1f);

        mod.CopyScopeTraces(s_traceA, s_traceB, s_traceSum);
        int n = DualFunctionGenModule.ScopeHistoryLength;
        float stepX = width / MathF.Max(1f, n - 1);
        float ampH = height * 0.43f;

        void DrawTrace(float[] src, uint col, float thickness)
        {
            for (int i = 1; i < n; i++)
            {
                float x0 = origin.X + (i - 1) * stepX;
                float x1 = origin.X + i * stepX;
                float y0 = Math.Clamp(midY - src[i - 1] * ampH, origin.Y + 2f, max.Y - 2f);
                float y1 = Math.Clamp(midY - src[i] * ampH, origin.Y + 2f, max.Y - 2f);
                dl.AddLine(new Vector2(x0, y0), new Vector2(x1, y1), col, thickness);
            }
        }

        DrawTrace(s_traceSum, PatchTheme.Rgba(235, 240, 250, 95), 1.2f);
        DrawTrace(s_traceA, PatchTheme.ScopeCvTrace, 1.8f);     // Amber Ch A
        DrawTrace(s_traceB, PatchTheme.ScopeAudioTrace, 1.8f);  // Cyan Ch B

        // Live EOR A / EOC B indicator dots in top corners
        bool eorOn = mod.LedEorA >= 0.35f;
        bool eocOn = mod.LedEocB >= 0.35f;
        dl.AddCircleFilled(new Vector2(origin.X + 8f, origin.Y + 9f), 3.8f, eorOn ? PatchTheme.MeterYellow : PatchTheme.ScopeGrid);
        dl.AddText(new Vector2(origin.X + 15f, origin.Y + 2f), 0xFFD0D4DE, "EOR");

        dl.AddCircleFilled(new Vector2(max.X - 42f, origin.Y + 9f), 3.8f, eocOn ? PatchTheme.MeterGreen : PatchTheme.ScopeGrid);
        dl.AddText(new Vector2(max.X - 35f, origin.Y + 2f), 0xFFD0D4DE, "EOC");

        dl.AddRect(origin, max, PatchTheme.MeterBorder, 3f);
    }

    public static void DrawTuringRegisterLeds(TuringMachineModule mod, float width, out bool commitUndo)
    {
        commitUndo = false;
        int loopLen = Math.Clamp((int)MathF.Round(mod.GetParameter(TuringMachineModule.ParamLength)), 2, TuringMachineModule.MaxBits);
        uint reg = mod.LiveRegister;
        float prob = mod.GetParameter(TuringMachineModule.ParamLockProb);

        const float ledBarH = 26f;
        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.InvisibleButton("##tm_bits", new Vector2(width, ledBarH));
        bool hovered = ImGui.IsItemHovered();

        float cellW = width / TuringMachineModule.MaxBits;
        if (hovered && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        {
            int hitBit = Math.Clamp((int)((ImGui.GetMousePos().X - origin.X) / cellW), 0, TuringMachineModule.MaxBits - 1);
            mod.ToggleBit(hitBit);
            commitUndo = true;
            reg = mod.LiveRegister;
        }
        if (hovered)
        {
            ImGui.SetTooltip("Click any bit LED to flip it live inside the shift register!");
        }

        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        Vector2 max = origin + new Vector2(width, ledBarH);
        dl.AddRectFilled(origin, max, PatchTheme.ScopeBg, 3f);

        // Highlight active loop length span
        float activeEndX = origin.X + loopLen * cellW;
        dl.AddRectFilled(origin, new Vector2(activeEndX, max.Y), PatchTheme.Rgba(70, 120, 175, 42), 3f);
        if (loopLen < TuringMachineModule.MaxBits)
        {
            dl.AddLine(new Vector2(activeEndX, origin.Y + 2f), new Vector2(activeEndX, max.Y - 2f), PatchTheme.Rgba(240, 178, 72, 180), 1.5f);
        }

        for (int b = 0; b < TuringMachineModule.MaxBits; b++)
        {
            bool bitHigh = ((reg >> b) & 1u) != 0;
            bool inLoop = b < loopLen;
            float cx = origin.X + (b + 0.5f) * cellW;
            float cy = origin.Y + ledBarH * 0.5f;
            float rad = b < 8 ? 4.4f : 3.6f; // Top 8 bits feed the DAC!

            uint fillCol = bitHigh
                ? (inLoop ? (b < 8 ? PatchTheme.MeterYellow : PatchTheme.MeterGreen) : PatchTheme.Rgba(120, 130, 145, 160))
                : PatchTheme.Rgba(34, 38, 46, 255);
            uint rimCol = inLoop ? PatchTheme.MeterBorder : PatchTheme.Rgba(52, 56, 64, 140);

            dl.AddCircleFilled(new Vector2(cx, cy), rad, fillCol);
            dl.AddCircle(new Vector2(cx, cy), rad, rimCol);
        }

        dl.AddRect(origin, max, PatchTheme.MeterBorder, 3f);

        // Live lock state caption + DAC voltage readout
        string modeTag = prob <= 0.01f
            ? "LOCKED LOOP"
            : prob >= 0.99f
                ? "2x MIRROR LOOP"
                : prob is >= 0.42f and <= 0.58f
                    ? "50/50 CHAOS"
                    : prob < 0.5f ? $"EVOLVE {prob * 100f:0}%" : $"SLIP {prob * 100f:0}%";

        ImGui.TextDisabled($"{modeTag}  |  CV: {mod.LivePitchCv:+0.00;-0.00; 0.00} V");
    }

    public static void DrawAudioToClockPanel(AudioToClockModule mod, float width)
    {
        const float height = 56f;
        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, height));
        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        Vector2 max = origin + new Vector2(width, height);

        dl.AddRectFilled(origin, max, PatchTheme.ScopeBg, 3f);

        // Top row: Beat LED + Tracked BPM + Lock pill
        bool beatOn = mod.LedBeat >= 0.5f;
        bool locked = mod.IsTempoLocked;
        dl.AddCircleFilled(new Vector2(origin.X + 12f, origin.Y + 13f), 5.2f, beatOn ? PatchTheme.MeterGreen : PatchTheme.ScopeGrid);
        dl.AddCircle(new Vector2(origin.X + 12f, origin.Y + 13f), 5.2f, PatchTheme.MeterBorder);

        string bpmTxt = $"{mod.LiveTrackedBpm:0.0} BPM";
        dl.AddText(new Vector2(origin.X + 24f, origin.Y + 6f), 0xFFF0F4FA, bpmTxt);

        string lockTxt = locked ? "PLL LOCK" : "TRACKING";
        uint lockCol = locked ? PatchTheme.MeterGreen : PatchTheme.MeterYellow;
        dl.AddText(new Vector2(max.X - 66f, origin.Y + 6f), lockCol, lockTxt);

        // Bottom row: 3 band energy + trigger strips (KICK, SNARE, HAT)
        (string Name, float Energy, float Led, uint BarCol)[] bands =
        [
            ("KICK", mod.LiveKickEnergy, mod.LedKick, PatchTheme.Rgba(238, 102, 74)),
            ("SNR", mod.LiveSnareEnergy, mod.LedSnare, PatchTheme.Rgba(242, 184, 62)),
            ("HAT", mod.LiveHatEnergy, mod.LedHat, PatchTheme.Rgba(74, 198, 238)),
        ];

        float bandW = (width - 16f) / 3f;
        float barY = origin.Y + 30f;
        for (int i = 0; i < 3; i++)
        {
            float bx = origin.X + 6f + i * (bandW + 2f);
            bool trigOn = bands[i].Led >= 0.35f;
            dl.AddCircleFilled(new Vector2(bx + 5f, barY + 5f), 3.6f, trigOn ? bands[i].BarCol : PatchTheme.ScopeGrid);
            dl.AddText(new Vector2(bx + 12f, barY - 2f), 0xFFD0D6E0, bands[i].Name);

            float meterY = barY + 14f;
            float meterW = bandW - 4f;
            dl.AddRectFilled(new Vector2(bx, meterY), new Vector2(bx + meterW, meterY + 7f), PatchTheme.MeterBg, 2f);
            float fillW = meterW * Math.Clamp(bands[i].Energy, 0f, 1f);
            if (fillW > 1f)
            {
                dl.AddRectFilled(new Vector2(bx, meterY), new Vector2(bx + fillW, meterY + 7f), bands[i].BarCol, 2f);
            }
            dl.AddRect(new Vector2(bx, meterY), new Vector2(bx + meterW, meterY + 7f), PatchTheme.MeterBorder, 2f);
        }

        dl.AddRect(origin, max, PatchTheme.MeterBorder, 3f);
    }

    public static void DrawArpeggiatorRibbon(ArpeggiatorModule mod, float width, float height = 48f)
    {
        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, height));
        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        Vector2 max = origin + new Vector2(width, height);

        dl.AddRectFilled(origin, max, PatchTheme.ScopeBg, 3f);

        int count = mod.CopyActivePatternSemitones(s_arpPattern);
        int activeIdx = mod.LiveActiveNoteIndex;
        int minSemi = 0;
        int maxSemi = 12;
        for (int i = 0; i < count; i++)
        {
            if (s_arpPattern[i] > maxSemi) maxSemi = s_arpPattern[i];
        }
        float semiSpan = MathF.Max(12f, maxSemi - minSemi);

        float padX = 6f;
        float topInfoH = 16f;
        float plotH = height - topInfoH - 5f;
        float colW = (width - padX * 2f) / MathF.Max(1, count);

        for (int i = 0; i < count; i++)
        {
            float norm = Math.Clamp((s_arpPattern[i] - minSemi) / semiSpan, 0f, 1f);
            float x0 = origin.X + padX + i * colW + 1.5f;
            float x1 = origin.X + padX + (i + 1) * colW - 1.5f;
            float pillY = max.Y - 4f - norm * (plotH - 6f);
            bool isActive = i == activeIdx;

            uint col = isActive ? PatchTheme.MeterGreen : PatchTheme.ScopeCvTrace;
            dl.AddRectFilled(new Vector2(x0, pillY - 5f), new Vector2(x1, max.Y - 3f), isActive ? col : (col & 0x00FFFFFFu) | 0x88000000u, 2f);
            if (isActive)
            {
                dl.AddRect(new Vector2(x0, pillY - 5f), new Vector2(x1, max.Y - 3f), PatchTheme.MeterHold, 2f);
            }
        }

        string chordName = ArpeggiatorModule.ChordLabels[Math.Clamp(mod.LiveChordIndex, 0, ArpeggiatorModule.ChordLabels.Length - 1)];
        dl.AddText(new Vector2(origin.X + 6f, origin.Y + 2f), 0xFFD8DCE6, $"{chordName} ({count} notes)");
        dl.AddText(new Vector2(max.X - 38f, origin.Y + 2f), PatchTheme.MeterGreen, mod.FormatLiveNoteName());

        dl.AddRect(origin, max, PatchTheme.MeterBorder, 3f);
    }

    public static void DrawLogicAndComparatorPanel(CvLogicBernoulliModule mod, float width)
    {
        const float height = 46f;
        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, height));
        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        Vector2 max = origin + new Vector2(width, height);

        dl.AddRectFilled(origin, max, PatchTheme.ScopeBg, 3f);

        // Top LED row: AND, XOR, OR/NAND/NOR, CMP, A, B
        int l3Idx = Math.Clamp((int)MathF.Round(mod.GetParameter(CvLogicBernoulliModule.ParamLogic3Mode)), 0, 2);
        string l3Name = CvLogicBernoulliModule.Logic3Labels[l3Idx];
        (string Name, float Val, uint OnCol)[] leds =
        [
            ("AND", mod.LedAnd, PatchTheme.MeterGreen),
            ("XOR", mod.LedXor, PatchTheme.MeterYellow),
            (l3Name, mod.LedLogic3, PatchTheme.ScopeAudioTrace),
            ("CMP", mod.LedComp, PatchTheme.Rgba(198, 114, 244)),
            ("A", mod.LedCoinA, PatchTheme.ScopeAudioTrace),
            ("B", mod.LedCoinB, PatchTheme.Rgba(242, 134, 62)),
        ];

        float cellW = (width - 8f) / leds.Length;
        for (int i = 0; i < leds.Length; i++)
        {
            float x = origin.X + 5f + i * cellW;
            bool on = leds[i].Val >= 0.35f;
            dl.AddCircleFilled(new Vector2(x + 4f, origin.Y + 11f), 3.6f, on ? leds[i].OnCol : PatchTheme.ScopeGrid);
            dl.AddText(new Vector2(x + 10f, origin.Y + 4f), 0xFFD4D8E2, leds[i].Name);
        }

        // Bottom Analog Window Comparator visual gauge (-1V .. +1V)
        float barX0 = origin.X + 6f;
        float barX1 = max.X - 6f;
        float barW = barX1 - barX0;
        float barY0 = origin.Y + 26f;
        float barY1 = origin.Y + 40f;

        dl.AddRectFilled(new Vector2(barX0, barY0), new Vector2(barX1, barY1), PatchTheme.MeterBg, 2f);

        float center = Math.Clamp(mod.GetParameter(CvLogicBernoulliModule.ParamCompCenter), -1f, 1f);
        float halfW = Math.Clamp(mod.GetParameter(CvLogicBernoulliModule.ParamCompWidth), 0.02f, 1f) * 0.5f;
        var mode = (ComparatorMode)Math.Clamp((int)MathF.Round(mod.GetParameter(CvLogicBernoulliModule.ParamCompMode)), 0, 2);

        float ToX(float v) => barX0 + (Math.Clamp(v, -1f, 1f) * 0.5f + 0.5f) * barW;
        uint zoneCol = PatchTheme.Rgba(186, 108, 242, 95);

        if (mode == ComparatorMode.AboveThreshold)
        {
            dl.AddRectFilled(new Vector2(ToX(center), barY0), new Vector2(barX1, barY1), zoneCol, 1f);
        }
        else if (mode == ComparatorMode.InsideWindow)
        {
            dl.AddRectFilled(new Vector2(ToX(center - halfW), barY0), new Vector2(ToX(center + halfW), barY1), zoneCol, 1f);
        }
        else
        {
            dl.AddRectFilled(new Vector2(barX0, barY0), new Vector2(ToX(center - halfW), barY1), zoneCol, 1f);
            dl.AddRectFilled(new Vector2(ToX(center + halfW), barY0), new Vector2(barX1, barY1), zoneCol, 1f);
        }

        // 0V tick and live input signal needle
        float zeroX = ToX(0f);
        dl.AddLine(new Vector2(zeroX, barY0), new Vector2(zeroX, barY1), PatchTheme.ScopeZeroLine, 1f);

        float sigX = ToX(mod.LiveCompareSignal);
        dl.AddLine(new Vector2(sigX, barY0 - 1f), new Vector2(sigX, barY1 + 1f), PatchTheme.MeterHold, 2f);

        dl.AddRect(new Vector2(barX0, barY0), new Vector2(barX1, barY1), PatchTheme.MeterBorder, 2f);
        dl.AddRect(origin, max, PatchTheme.MeterBorder, 3f);
    }
}
