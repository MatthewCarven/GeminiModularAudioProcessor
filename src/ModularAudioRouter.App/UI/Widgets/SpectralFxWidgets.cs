using System.Numerics;
using Hexa.NET.ImGui;
using ModularAudioRouter.Core.Modules;

namespace ModularAudioRouter.App.UI.Widgets;

/// <summary>
/// Custom ImGui DrawList visualizers for the Milestone 7 Spectral &amp; Granular FX modules:
/// 16-Band Analog Vocoder meter, Pitch Shifter dual-head phase monitor, and Granular Cloud buffer display.
/// </summary>
public static class SpectralFxWidgets
{
    public static void DrawVocoderBandBars(VocoderModule voc, float width, float height)
    {
        Span<float> bands = stackalloc float[VocoderModule.BandCount];
        voc.CopyBandLevels(bands);
        bool frozen = voc.LiveFrozen;

        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, height));

        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        Vector2 max = origin + new Vector2(width, height);
        dl.AddRectFilled(origin, max, PatchTheme.ScopeBg, 3f);

        // Subtle horizontal guide lines
        float midY = origin.Y + height * 0.5f;
        dl.AddLine(new Vector2(origin.X + 2f, midY), new Vector2(max.X - 2f, midY), PatchTheme.ScopeGrid, 1f);

        const float padX = 4f;
        const float padTop = 4f;
        const float padBottom = 13f;
        float plotW = width - padX * 2f;
        float plotH = Math.Max(8f, height - padTop - padBottom);
        float slotW = plotW / VocoderModule.BandCount;
        float barW = Math.Max(2f, slotW - 2f);

        for (int b = 0; b < VocoderModule.BandCount; b++)
        {
            float level = Math.Clamp(bands[b], 0f, 1f);
            float x0 = origin.X + padX + b * slotW + 1f;
            float x1 = x0 + barW;
            float yBase = origin.Y + padTop + plotH;

            // Inactive slot backdrop
            dl.AddRectFilled(new Vector2(x0, origin.Y + padTop), new Vector2(x1, yBase), 0xFF1E222A, 1f);

            if (level > 0.01f)
            {
                float barH = Math.Max(2f, level * plotH);
                uint col = frozen
                    ? 0xFFFFD866 // Icy bright cyan-blue in ABGR when formants are frozen
                    : (level > 0.82f ? PatchTheme.MeterRed : (level > 0.55f ? PatchTheme.ScopeCvTrace : PatchTheme.ScopeAudioTrace));

                dl.AddRectFilled(new Vector2(x0, yBase - barH), new Vector2(x1, yBase), col, 1.5f);
                // Glowing cap pixel
                dl.AddRectFilled(new Vector2(x0, yBase - barH), new Vector2(x1, Math.Min(yBase, yBase - barH + 2f)), PatchTheme.MeterHold);
            }
        }

        // Frequency axis labels
        float labelY = max.Y - 12f;
        dl.AddText(new Vector2(origin.X + 4f, labelY), 0xFF8C94A8, "80Hz");
        dl.AddText(new Vector2(origin.X + width * 0.45f, labelY), 0xFF8C94A8, "1k");
        dl.AddText(new Vector2(max.X - 30f, labelY), 0xFF8C94A8, "10k");

        if (frozen)
        {
            dl.AddRectFilled(new Vector2(max.X - 52f, origin.Y + 3f), new Vector2(max.X - 4f, origin.Y + 17f), 0xCC7A4E14, 2f);
            dl.AddText(new Vector2(max.X - 48f, origin.Y + 3f), 0xFFFFE588, "FROZEN");
        }

        dl.AddRect(origin, max, frozen ? 0xFFFFCC66 : PatchTheme.MeterBorder, 3f);
    }

    public static void DrawPitchShifterMonitor(PitchShifterModule ps, float width, float height)
    {
        float liveSemi = ps.LiveSemitones;
        float phaseA = Math.Clamp(ps.LivePhase, 0f, 1f);
        float phaseB = (phaseA + 0.5f) % 1f;

        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, height));

        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        Vector2 max = origin + new Vector2(width, height);
        dl.AddRectFilled(origin, max, PatchTheme.ScopeBg, 3f);

        // Live semitone + ratio readout on top row
        double ratio = Math.Pow(2.0, liveSemi / 12.0);
        string sign = liveSemi >= 0f ? "+" : "";
        dl.AddText(new Vector2(origin.X + 6f, origin.Y + 3f), 0xFFE6EAF2, $"{sign}{liveSemi:0.0} st  ({ratio:0.00}x)");

        // Dual Hann-windowed read-head phase strip on bottom half
        float trackY = origin.Y + height - 9f;
        float trackX0 = origin.X + 8f;
        float trackX1 = max.X - 8f;
        float trackW = Math.Max(10f, trackX1 - trackX0);
        dl.AddLine(new Vector2(trackX0, trackY), new Vector2(trackX1, trackY), PatchTheme.ScopeZeroLine, 2f);

        float sA = MathF.Sin(MathF.PI * phaseA);
        float wA = sA * sA;
        float wB = 1f - wA;

        float xA = trackX0 + phaseA * trackW;
        float xB = trackX0 + phaseB * trackW;
        dl.AddCircleFilled(new Vector2(xA, trackY), 2.5f + 2.8f * wA, PatchTheme.ScopeAudioTrace);
        dl.AddCircleFilled(new Vector2(xB, trackY), 2.5f + 2.8f * wB, PatchTheme.ScopeCvTrace);

        dl.AddRect(origin, max, PatchTheme.MeterBorder, 3f);
    }

    public static void DrawGranularCloudVisualizer(GranularCloudModule gc, float width, float height)
    {
        Span<float> wf = stackalloc float[GranularCloudModule.WaveformBins];
        Span<float> gPos = stackalloc float[GranularCloudModule.MaxGrains];
        Span<float> gEnv = stackalloc float[GranularCloudModule.MaxGrains];
        gc.CopyTelemetry(wf, gPos, gEnv);

        float writeNorm = Math.Clamp(gc.LiveWriteHeadNorm, 0f, 1f);
        float targetNorm = Math.Clamp(gc.LiveTargetPosNorm, 0f, 1f);
        bool frozen = gc.LiveFrozen;
        float spray = gc.GetParameter(GranularCloudModule.ParamSpray);

        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, height));

        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        Vector2 max = origin + new Vector2(width, height);
        dl.AddRectFilled(origin, max, frozen ? 0xFF201A14 : PatchTheme.ScopeBg, 3f);

        float midY = origin.Y + height * 0.5f;
        float halfH = (height - 8f) * 0.46f;
        dl.AddLine(new Vector2(origin.X + 2f, midY), new Vector2(max.X - 2f, midY), PatchTheme.ScopeGrid, 1f);

        // Spray window highlight band around target read cursor
        float targetX = origin.X + 2f + targetNorm * (width - 4f);
        float sprayPx = spray * 0.30f * (width - 4f);
        if (sprayPx > 2f)
        {
            float sx0 = Math.Max(origin.X + 2f, targetX - sprayPx);
            float sx1 = Math.Min(max.X - 2f, targetX + sprayPx);
            dl.AddRectFilled(new Vector2(sx0, origin.Y + 2f), new Vector2(sx1, max.Y - 2f), 0x223EA6FF);
        }

        // Recorded 4-second circular waveform bars
        float binW = (width - 4f) / GranularCloudModule.WaveformBins;
        uint wfCol = frozen ? 0xAAFFCC77 : 0x8899B8CC;
        for (int i = 0; i < GranularCloudModule.WaveformBins; i++)
        {
            float amp = Math.Clamp(wf[i], 0f, 1f);
            if (amp < 0.01f) continue;
            float bx = origin.X + 2f + i * binW;
            float bh = Math.Max(1.5f, amp * halfH);
            dl.AddRectFilled(
                new Vector2(bx, midY - bh),
                new Vector2(bx + Math.Max(1.5f, binW - 1f), midY + bh),
                wfCol);
        }

        // Live write-head cursor (red/amber when recording, dimmed cyan when frozen)
        float writeX = origin.X + 2f + writeNorm * (width - 4f);
        dl.AddLine(
            new Vector2(writeX, origin.Y + 2f),
            new Vector2(writeX, max.Y - 2f),
            frozen ? 0x99FFCC66 : PatchTheme.MeterRed,
            1.5f);

        // Target grain playback center line
        dl.AddLine(
            new Vector2(targetX, origin.Y + 2f),
            new Vector2(targetX, max.Y - 2f),
            PatchTheme.ScopeCvTrace,
            1.5f);

        // Active Hann-windowed grain particles glowing across the buffer
        for (int g = 0; g < GranularCloudModule.MaxGrains; g++)
        {
            float env = gEnv[g];
            if (env <= 0.02f) continue;

            float gx = origin.X + 3f + Math.Clamp(gPos[g], 0f, 1f) * (width - 6f);
            // Distribute grains vertically cleanly by slot index so dense clouds look airy and legible
            float vLane = ((g % 7) - 3f) / 3.6f;
            float gy = midY + vLane * halfH * 0.82f;
            float radius = 2.0f + env * 3.0f;
            uint alpha = (uint)Math.Clamp((int)(env * 255f), 40, 255);
            uint col = (alpha << 24) | 0x00F0C842; // Crisp sky-cyan grain sparkle
            dl.AddCircleFilled(new Vector2(gx, gy), radius, col);
        }

        if (frozen)
        {
            dl.AddRectFilled(new Vector2(max.X - 52f, origin.Y + 3f), new Vector2(max.X - 4f, origin.Y + 17f), 0xCC7A4E14, 2f);
            dl.AddText(new Vector2(max.X - 48f, origin.Y + 3f), 0xFFFFE588, "FROZEN");
        }

        dl.AddRect(origin, max, frozen ? 0xFFFFCC66 : PatchTheme.MeterBorder, 3f);
    }
}
