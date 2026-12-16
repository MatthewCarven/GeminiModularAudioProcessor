using System.Numerics;
using Hexa.NET.ImGui;
using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Modules;

namespace ModularAudioRouter.App.UI.Widgets;

public static class SpectrumWidget
{
    private const int BandCount = 56;
    private const double MinFreq = 20.0;
    private const double MaxFreq = 20000.0;
    private const float FloorDb = -72f;

    private static readonly float[] HannWindow = BuildHann();
    private static readonly float[] TimeScratch = new float[SpectrumAnalyzerModule.FftSize];
    private static readonly float[] RealScratch = new float[SpectrumAnalyzerModule.FftSize];
    private static readonly float[] ImagScratch = new float[SpectrumAnalyzerModule.FftSize];
    private static readonly float[] MagDbScratch = new float[SpectrumAnalyzerModule.FftSize / 2];

    // Per-module visual smoothing & peak-hold state (UI thread only)
    private sealed class SpectrumUiState
    {
        public readonly float[] Smoothed = new float[BandCount];
        public readonly float[] PeakHold = new float[BandCount];
        public float PeakFreqHz;
        public float PeakDb = FloorDb;

        public SpectrumUiState()
        {
            Array.Fill(Smoothed, FloorDb);
            Array.Fill(PeakHold, FloorDb);
        }
    }

    private static readonly Dictionary<int, SpectrumUiState> States = [];
    private static readonly (double Freq, string Label)[] FreqTicks =
    [
        (50, "50"), (100, "100"), (250, "250"), (500, "500"),
        (1000, "1k"), (2000, "2k"), (5000, "5k"), (10000, "10k"),
    ];

    private static float[] BuildHann()
    {
        var w = new float[SpectrumAnalyzerModule.FftSize];
        Radix2Fft.ComputeHannWindow(w);
        return w;
    }

    public static void DrawSpectrum(SpectrumAnalyzerModule module, int sampleRate, float width, float height)
    {
        if (!States.TryGetValue(module.Id, out SpectrumUiState? ui))
        {
            ui = new SpectrumUiState();
            States[module.Id] = ui;
        }

        module.CopyTimeDomainSnapshot(TimeScratch);
        ui.PeakFreqHz = Radix2Fft.ComputeMagnitudeDb(
            TimeScratch, HannWindow, RealScratch, ImagScratch, MagDbScratch, sampleRate, out ui.PeakDb);

        int fftN = SpectrumAnalyzerModule.FftSize;
        int maxBin = MagDbScratch.Length - 1;

        for (int b = 0; b < BandCount; b++)
        {
            double f0 = MinFreq * Math.Pow(MaxFreq / MinFreq, (double)b / BandCount);
            double f1 = MinFreq * Math.Pow(MaxFreq / MinFreq, (double)(b + 1) / BandCount);
            int bin0 = Math.Clamp((int)Math.Floor(f0 * fftN / sampleRate), 1, maxBin);
            int bin1 = Math.Clamp((int)Math.Ceiling(f1 * fftN / sampleRate), bin0, maxBin);

            float bandMaxDb = FloorDb;
            for (int k = bin0; k <= bin1; k++)
            {
                if (MagDbScratch[k] > bandMaxDb) bandMaxDb = MagDbScratch[k];
            }

            // Fast rise, smooth decay
            ui.Smoothed[b] = bandMaxDb > ui.Smoothed[b]
                ? ui.Smoothed[b] * 0.25f + bandMaxDb * 0.75f
                : MathF.Max(FloorDb, ui.Smoothed[b] - 1.4f);

            ui.PeakHold[b] = ui.Smoothed[b] > ui.PeakHold[b]
                ? ui.Smoothed[b]
                : MathF.Max(FloorDb, ui.PeakHold[b] - 0.28f);
        }

        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, height));

        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        Vector2 max = origin + new Vector2(width, height);
        dl.AddRectFilled(origin, max, PatchTheme.ScopeBg, 3f);

        float plotH = height - 14f;
        float plotBottom = origin.Y + plotH;

        // Horizontal dB grid lines (-48, -24, -12 dB)
        foreach (float dbLine in new[] { -48f, -24f, -12f })
        {
            float y = DbToY(dbLine, origin.Y, plotH);
            dl.AddLine(new Vector2(origin.X, y), new Vector2(max.X, y), PatchTheme.EqGrid, 1f);
        }

        // Log-frequency vertical ticks + labels
        foreach (var (freq, lbl) in FreqTicks)
        {
            float nx = (float)(Math.Log(freq / MinFreq) / Math.Log(MaxFreq / MinFreq));
            float gx = origin.X + nx * width;
            dl.AddLine(new Vector2(gx, origin.Y), new Vector2(gx, plotBottom), PatchTheme.EqGrid, 1f);
            dl.AddText(new Vector2(gx - 6f, plotBottom + 1f), 0xFF9AA2B0, lbl);
        }

        // Draw spectrum bars + peak-hold ticks
        float barW = width / BandCount;
        for (int b = 0; b < BandCount; b++)
        {
            float x0 = origin.X + b * barW + 0.5f;
            float x1 = origin.X + (b + 1) * barW - 0.5f;
            float yTop = DbToY(ui.Smoothed[b], origin.Y, plotH);
            if (plotBottom - yTop > 1f)
            {
                uint col = ui.Smoothed[b] > -6f
                    ? PatchTheme.MeterRed
                    : ui.Smoothed[b] > -18f
                        ? PatchTheme.MeterYellow
                        : PatchTheme.ScopeAudioTrace;
                dl.AddRectFilled(new Vector2(x0, yTop), new Vector2(x1, plotBottom), col);
            }

            float yHold = DbToY(ui.PeakHold[b], origin.Y, plotH);
            if (yHold < plotBottom - 1f)
            {
                dl.AddLine(new Vector2(x0, yHold), new Vector2(x1, yHold), PatchTheme.MeterHold, 1.5f);
            }
        }

        dl.AddRect(origin, max, PatchTheme.MeterBorder, 3f);

        string peakText = ui.PeakDb > -60f
            ? $"Peak: {Radix2Fft.FormatFrequencyWithNote(ui.PeakFreqHz)} ({ui.PeakDb:0.0} dBFS)"
            : "Peak: -- Hz (silent)";
        ImGui.TextUnformatted(peakText);
    }

    private static float DbToY(float db, float originY, float plotH)
    {
        float norm = Math.Clamp((db - FloorDb) / (0f - FloorDb), 0f, 1f);
        return originY + (1f - norm) * (plotH - 4f) + 2f;
    }
}
