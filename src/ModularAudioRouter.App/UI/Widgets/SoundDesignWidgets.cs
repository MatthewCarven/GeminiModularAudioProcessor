using System.Numerics;
using Hexa.NET.ImGui;
using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Modules;

namespace ModularAudioRouter.App.UI.Widgets;

/// <summary>
/// Custom ImGui DrawList visualizers for Milestone 14 Sound Design Pack:
/// 8-Slice Transient Waveform display, Convolution IR Envelope &amp; Trim preview,
/// and 4-Palette Scrolling Spectrogram Waterfall with live hover Hz/Note crosshair.
/// </summary>
public static class SoundDesignWidgets
{
    private static readonly uint[][] PaletteLuts = BuildPaletteLuts();

    public static void DrawSliceSamplerWaveform(SliceSamplerModule sampler, float width, float height = 56f)
    {
        Span<float> wf = stackalloc float[SliceSamplerModule.WaveformBins];
        Span<float> sliceStarts = stackalloc float[SliceSamplerModule.PadCount];
        sampler.CopyWaveformAndSlices(wf, sliceStarts);

        int activePad = sampler.LiveActivePad;
        float playhead = sampler.LivePlayheadNorm;
        bool recording = sampler.IsRecording;

        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, height));

        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        Vector2 max = origin + new Vector2(width, height);
        dl.AddRectFilled(origin, max, PatchTheme.ScopeBg, 3f);

        float padX = 3f;
        float innerW = MathF.Max(10f, width - padX * 2f);
        float midY = origin.Y + height * 0.56f;
        float halfH = (height - 18f) * 0.45f;

        // Highlight active slice region softly
        if (activePad >= 0 && activePad < SliceSamplerModule.PadCount)
        {
            float sx0 = origin.X + padX + sliceStarts[activePad] * innerW;
            float sx1 = activePad + 1 < SliceSamplerModule.PadCount
                ? origin.X + padX + sliceStarts[activePad + 1] * innerW
                : origin.X + padX + innerW;
            dl.AddRectFilled(new Vector2(sx0, origin.Y + 14f), new Vector2(sx1, max.Y - 2f), 0x2A40D0FFu);
        }

        // Draw waveform bars
        dl.AddLine(new Vector2(origin.X + padX, midY), new Vector2(origin.X + padX + innerW, midY), PatchTheme.ScopeGrid, 1f);
        float binW = innerW / SliceSamplerModule.WaveformBins;
        for (int i = 0; i < SliceSamplerModule.WaveformBins; i++)
        {
            float amp = Math.Clamp(wf[i], 0f, 1f);
            if (amp < 0.01f) continue;
            float bx = origin.X + padX + i * binW;
            float bh = MathF.Max(1.5f, amp * halfH);
            dl.AddRectFilled(
                new Vector2(bx, midY - bh),
                new Vector2(bx + MathF.Max(1.4f, binW - 0.7f), midY + bh),
                recording ? PatchTheme.MeterRed : PatchTheme.ScopeAudioTrace);
        }

        // Draw 8 transient slice markers
        for (int s = 0; s < SliceSamplerModule.PadCount; s++)
        {
            float mx = origin.X + padX + sliceStarts[s] * innerW;
            uint mCol = s == activePad ? PatchTheme.ScopeCvTrace : 0x88E8C840u;
            dl.AddLine(new Vector2(mx, origin.Y + 14f), new Vector2(mx, max.Y - 2f), mCol, s == activePad ? 1.8f : 1.0f);
            dl.AddText(new Vector2(mx + 2f, origin.Y + 13f), mCol, $"{s + 1}");
        }

        // Active voice playhead
        if (playhead >= 0f && playhead <= 1f)
        {
            float px = origin.X + padX + playhead * innerW;
            dl.AddLine(new Vector2(px, origin.Y + 14f), new Vector2(px, max.Y - 2f), PatchTheme.MeterHold, 1.8f);
        }

        // Header status
        string hdr = recording
            ? "RECORDING LIVE TAKE..."
            : $"{sampler.SampleLabel} ({sampler.SampleDurationSeconds:0.1}s)";
        dl.AddText(new Vector2(origin.X + 5f, origin.Y + 1f), recording ? PatchTheme.MeterRed : 0xFFD0D8E6u, hdr);
        dl.AddRect(origin, max, recording ? PatchTheme.MeterRed : PatchTheme.MeterBorder, 3f);
    }

    public static void DrawConvolutionIrWaveform(ConvolutionReverbModule conv, float width, float height = 48f)
    {
        Span<float> env = stackalloc float[CompiledImpulseResponse.PreviewBins];
        conv.CopyIrPreview(env);
        float trim = Math.Clamp(conv.GetParameter(ConvolutionReverbModule.ParamIrTrim), 0.15f, 1f);

        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, height));

        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        Vector2 max = origin + new Vector2(width, height);
        dl.AddRectFilled(origin, max, PatchTheme.ScopeBg, 3f);

        float padX = 4f;
        float innerW = MathF.Max(10f, width - padX * 2f);
        float gy0 = origin.Y + 15f;
        float gy1 = max.Y - 3f;
        float gh = MathF.Max(6f, gy1 - gy0);
        float binW = innerW / CompiledImpulseResponse.PreviewBins;

        for (int i = 0; i < CompiledImpulseResponse.PreviewBins; i++)
        {
            float normX = (i + 0.5f) / CompiledImpulseResponse.PreviewBins;
            float amp = Math.Clamp(env[i], 0f, 1f);
            float bh = MathF.Max(1.5f, amp * gh);
            float bx = origin.X + padX + i * binW;
            uint col = normX <= trim ? PatchTheme.ScopeAudioTrace : 0x44606A7Cu;
            dl.AddRectFilled(new Vector2(bx, gy1 - bh), new Vector2(bx + MathF.Max(1.4f, binW - 0.6f), gy1), col);
        }

        // IR tail trim line
        float trimX = origin.X + padX + trim * innerW;
        dl.AddLine(new Vector2(trimX, gy0), new Vector2(trimX, gy1), PatchTheme.ScopeCvTrace, 1.5f);

        string info = $"{conv.ActiveIrName} ({conv.ActiveIrDurationSeconds * trim:0.2}s)";
        dl.AddText(new Vector2(origin.X + 5f, origin.Y + 1f), 0xFFD0D8E6u, info);
        dl.AddRect(origin, max, PatchTheme.MeterBorder, 3f);
    }

    public static void DrawSpectrogramWaterfall(SpectrogramModule spec, int sampleRate, float width, float height = 150f)
    {
        spec.DrainAndAnalyze(sampleRate);

        int palIdx = Math.Clamp((int)MathF.Round(spec.GetParameter(SpectrogramModule.ParamPalette)), 0, PaletteLuts.Length - 1);
        uint[] lut = PaletteLuts[palIdx];

        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.InvisibleButton("##spec_waterfall", new Vector2(width, height));
        bool hovered = ImGui.IsItemHovered();

        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        Vector2 max = origin + new Vector2(width, height);
        dl.AddRectFilled(origin, max, 0xFF0A0C12u, 3f);

        float plotW = width - 2f;
        float plotH = height - 2f;
        float cellW = plotW / SpectrogramModule.HistoryColumns;
        float cellH = plotH / SpectrogramModule.FreqRows;

        for (int col = 0; col < SpectrogramModule.HistoryColumns; col++)
        {
            float x0 = origin.X + 1f + col * cellW;
            float x1 = x0 + cellW + 0.35f;
            for (int row = 0; row < SpectrogramModule.FreqRows; row++)
            {
                byte v = spec.GetWaterfallCell(col, row);
                if (v < 4) continue; // Skip silent background cells for crisp 60fps rendering!

                // row 0 = low freq (bottom), row 63 = high freq (top)
                float y1 = max.Y - 1f - row * cellH;
                float y0 = y1 - cellH - 0.35f;
                dl.AddRectFilled(new Vector2(x0, y0), new Vector2(x1, y1), lut[v]);
            }
        }

        // Subtle frequency reference grid & right-edge labels (80, 300, 1k, 3k, 10k Hz)
        (float Hz, string Label)[] ticks =
        [
            (10000f, "10k"),
            (3000f, "3k"),
            (1000f, "1k"),
            (300f, "300"),
            (80f, "80"),
        ];

        double logMin = Math.Log(SpectrogramModule.MinFreqHz);
        double logMax = Math.Log(Math.Min(SpectrogramModule.MaxFreqHz, Math.Max(8000, sampleRate) * 0.46));
        for (int t = 0; t < ticks.Length; t++)
        {
            float normY = Math.Clamp((float)((Math.Log(ticks[t].Hz) - logMin) / (logMax - logMin)), 0.04f, 0.96f);
            float ty = max.Y - 1f - normY * plotH;
            dl.AddLine(new Vector2(origin.X + 2f, ty), new Vector2(max.X - 28f, ty), 0x26FFFFFFu, 1f);
            dl.AddText(new Vector2(max.X - 25f, ty - 6f), 0xCCDFE6F2u, ticks[t].Label);
        }

        // Live hover crosshair with Hz & Musical Note readout!
        if (hovered)
        {
            Vector2 mouse = ImGui.GetIO().MousePos;
            float rowNorm = Math.Clamp((max.Y - 1f - mouse.Y) / MathF.Max(1f, plotH), 0f, 1f);
            float hoverHz = SpectrogramModule.RowToFrequencyHz(rowNorm, sampleRate);
            dl.AddLine(new Vector2(origin.X + 1f, mouse.Y), new Vector2(max.X - 1f, mouse.Y), 0x88FFFFFFu, 1f);
            ImGui.SetTooltip(Radix2Fft.FormatFrequencyWithNote(hoverHz));
        }

        dl.AddRect(origin, max, PatchTheme.MeterBorder, 3f);
    }

    private static uint[][] BuildPaletteLuts()
    {
        var luts = new uint[4][];

        // 0: Magma / Inferno (deep indigo -> magenta -> fiery orange -> blazing yellow-white)
        luts[0] = BuildGradient([
            (0.00f, 10, 10, 20),
            (0.25f, 65, 18, 118),
            (0.55f, 198, 56, 110),
            (0.80f, 250, 148, 42),
            (1.00f, 254, 246, 190),
        ]);

        // 1: Studio Viridis (navy -> teal -> emerald -> bright lemon)
        luts[1] = BuildGradient([
            (0.00f, 12, 16, 36),
            (0.30f, 38, 88, 138),
            (0.60f, 34, 168, 132),
            (0.85f, 142, 214, 68),
            (1.00f, 252, 238, 60),
        ]);

        // 2: Cyber Cyan (black -> royal blue -> neon cyan -> crisp white)
        luts[2] = BuildGradient([
            (0.00f, 8, 12, 20),
            (0.35f, 18, 68, 170),
            (0.70f, 40, 210, 245),
            (1.00f, 235, 252, 255),
        ]);

        // 3: Classic Phosphor (black -> deep emerald -> glowing CRT green -> white)
        luts[3] = BuildGradient([
            (0.00f, 6, 14, 8),
            (0.40f, 20, 118, 48),
            (0.78f, 84, 240, 110),
            (1.00f, 230, 255, 232),
        ]);

        return luts;
    }

    private static uint[] BuildGradient((float Pos, int R, int G, int B)[] stops)
    {
        uint[] lut = new uint[256];
        for (int i = 0; i < 256; i++)
        {
            float t = i / 255f;
            int s = 0;
            while (s + 1 < stops.Length - 1 && t > stops[s + 1].Pos) s++;
            var a = stops[s];
            var b = stops[s + 1];
            float f = Math.Clamp((t - a.Pos) / MathF.Max(1e-5f, b.Pos - a.Pos), 0f, 1f);
            uint r = (uint)(a.R + (b.R - a.R) * f);
            uint g = (uint)(a.G + (b.G - a.G) * f);
            uint bl = (uint)(a.B + (b.B - a.B) * f);
            // ImGui packed color is ABGR
            lut[i] = 0xFF000000u | (bl << 16) | (g << 8) | r;
        }
        return lut;
    }
}
