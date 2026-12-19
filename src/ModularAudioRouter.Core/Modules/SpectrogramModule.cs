using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

public enum SpectrogramPalette
{
    Magma = 0,
    Viridis = 1,
    CyberCyan = 2,
    Phosphor = 3,
}

/// <summary>
/// Real-Time Scrolling Spectrogram Waterfall Monitor (pass-through stereo audio).
/// Captures mono audio on the audio thread via a lock-free SPSC ring buffer (near-0% audio CPU)
/// and computes 1024-pt Hann-windowed FFT columns mapped onto 64 perceptual log-frequency bands (40 Hz - 18 kHz)
/// across a 96-column scrolling time-frequency heat-map.
/// </summary>
public sealed class SpectrogramModule : ModuleBase
{
    public const int InAudio = 0;
    public const int OutAudio = 0;

    public const int ParamPalette = 0;
    public const int ParamFloorDb = 1;
    public const int ParamScrollSpeed = 2;
    public const int ParamFreeze = 3;

    public const int FftSize = 1024;
    public const int HistoryColumns = 96;
    public const int FreqRows = 64;
    public const float MinFreqHz = 40f;
    public const float MaxFreqHz = 18000f;

    public static readonly string[] PaletteLabels =
    [
        "Magma / Inferno",
        "Studio Viridis",
        "Cyber Cyan",
        "Classic Phosphor",
    ];

    private readonly SpscRingBuffer _ring = new(16384);
    private float[] _monoScratch = new float[AudioConstants.DefaultBlockSize];

    // Analysis buffers (consumed strictly on UI thread / test caller via DrainAndAnalyze!)
    private readonly float[] _fftWindow = new float[FftSize];
    private readonly float[] _hann = new float[FftSize];
    private readonly float[] _workRe = new float[FftSize];
    private readonly float[] _workIm = new float[FftSize];
    private readonly float[] _magsDb = new float[FftSize / 2];
    private readonly float[] _pullChunk = new float[2048];

    // 96-column circular waterfall matrix [col * FreqRows + row], normalized 0..255 heat intensity
    private readonly byte[] _waterfall = new byte[HistoryColumns * FreqRows];
    private int _writeCol;
    private int _hopAccum;
    private float _peakHz;

    public override string TypeId => "spectrogram";
    public override string DisplayName => "Spectrogram Waterfall";
    public override ModuleCategory Category => ModuleCategory.Monitor;

    public float LivePeakHz => Volatile.Read(ref _peakHz);

    public SpectrogramModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InAudio, "Audio In", PortKind.Audio, PortDirection.Input, "Stereo audio to visualize in scrolling time-frequency heat-map"),
            ],
            [
                new PortDescriptor(OutAudio, "Audio Thru", PortKind.Audio, PortDirection.Output, "Bit-exact stereo audio pass-through"),
            ],
            [
                new ParameterDescriptor(ParamPalette, "palette", "Color Map", 0f, 3f, 0f, "", ParameterScale.Enum, PaletteLabels),
                new ParameterDescriptor(ParamFloorDb, "floor_db", "Noise Floor", -90f, -36f, -72f, "dB"),
                new ParameterDescriptor(ParamScrollSpeed, "scroll_speed", "Scroll Speed", 1f, 4f, 2f, "x"),
                new ParameterDescriptor(ParamFreeze, "freeze", "Freeze", 0f, 1f, 0f, "", ParameterScale.Bool),
            ])
    {
        Radix2Fft.ComputeHannWindow(_hann);
        Prepare(SampleRate, BlockSize);
        Reset();
    }

    public override void Prepare(int sampleRate, int blockSize)
    {
        base.Prepare(sampleRate, blockSize);
        if (_monoScratch.Length < blockSize)
        {
            _monoScratch = new float[blockSize];
        }
    }

    public override void Reset()
    {
        base.Reset();
        _ring.Clear();
        Array.Clear(_fftWindow);
        Array.Clear(_waterfall);
        _writeCol = 0;
        _hopAccum = 0;
        Volatile.Write(ref _peakHz, 0f);
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer input = ctx.GetAudioIn(InAudio);
        AudioBuffer output = ctx.GetAudioOut(OutAudio);

        float[] srcL = input.Left;
        float[] srcR = input.Right;
        float[] dstL = output.Left;
        float[] dstR = output.Right;

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            float l = srcL[i];
            float r = srcR[i];
            dstL[i] = l;
            dstR[i] = r;
            _monoScratch[i] = 0.5f * (l + r);
        }

        if (!ctx.IsOfflineRender && GetParameter(ParamFreeze) < 0.5f)
        {
            _ring.Write(_monoScratch.AsSpan(0, ctx.BlockSize));
        }

        UpdateAudioMeters(output);
    }

    /// <summary>
    /// Drains queued mono samples on the UI thread (or test caller) and pushes fresh 64-band log-frequency FFT columns.
    /// Zero audio-thread FFT cost!
    /// </summary>
    public int DrainAndAnalyze(int sampleRate)
    {
        if (GetParameter(ParamFreeze) >= 0.5f)
        {
            _ring.Clear();
            return 0;
        }

        int speed = Math.Clamp((int)MathF.Round(GetParameter(ParamScrollSpeed)), 1, 4);
        // Hop size controls scroll speed: 1x = 1024 samples (~47 col/s), 4x = 256 samples (~187 col/s)
        int hop = speed switch
        {
            1 => 1024,
            2 => 640,
            3 => 384,
            _ => 256,
        };

        float floorDb = Math.Clamp(GetParameter(ParamFloorDb), -90f, -36f);
        float invSpanDb = 1.0f / MathF.Max(12f, -floorDb);
        int sr = Math.Max(8000, sampleRate);
        int colsPushed = 0;

        int avail = _ring.AvailableToRead;
        while (avail > 0)
        {
            int toRead = Math.Min(avail, _pullChunk.Length);
            int read = _ring.Read(_pullChunk.AsSpan(0, toRead));
            if (read <= 0) break;
            avail -= read;

            for (int i = 0; i < read; i++)
            {
                // Shift sliding window when hop completes
                _fftWindow[_hopAccum % FftSize] = _pullChunk[i];
                _hopAccum++;

                if ((_hopAccum % hop) == 0)
                {
                    PushColumnFromRingWindow(sr, floorDb, invSpanDb);
                    colsPushed++;
                }
            }
        }

        return colsPushed;
    }

    private void PushColumnFromRingWindow(int sr, float floorDb, float invSpanDb)
    {
        // Unwrap circular _fftWindow into _workRe so Hann window aligns chronologically
        int start = _hopAccum % FftSize;
        for (int i = 0; i < FftSize; i++)
        {
            int idx = (start + i) % FftSize;
            _workRe[i] = _fftWindow[idx] * _hann[i];
            _workIm[i] = 0f;
        }

        Radix2Fft.Forward(_workRe, _workIm);

        float normScale = 4.0f / FftSize;
        int half = FftSize / 2;
        int peakBin = 1;
        float bestMag = 0f;

        for (int k = 0; k < half; k++)
        {
            float re = _workRe[k];
            float im = _workIm[k];
            float mag = MathF.Sqrt(re * re + im * im) * normScale;
            _magsDb[k] = mag > 1e-6f ? 20f * MathF.Log10(mag) : -120f;
            if (k >= 1 && mag > bestMag)
            {
                bestMag = mag;
                peakBin = k;
            }
        }

        Volatile.Write(ref _peakHz, bestMag > 1e-4f ? (float)peakBin * sr / FftSize : 0f);

        // Map onto 64 perceptual log-frequency rows (row 0 = 40 Hz bottom, row 63 = 18 kHz top)
        double logMin = Math.Log(MinFreqHz);
        double logMax = Math.Log(Math.Min(MaxFreqHz, sr * 0.46));
        int colOffset = _writeCol * FreqRows;

        for (int row = 0; row < FreqRows; row++)
        {
            double f0 = Math.Exp(logMin + (logMax - logMin) * row / FreqRows);
            double f1 = Math.Exp(logMin + (logMax - logMin) * (row + 1) / FreqRows);
            int b0 = Math.Clamp((int)Math.Floor(f0 * FftSize / sr), 1, half - 1);
            int b1 = Math.Clamp((int)Math.Ceiling(f1 * FftSize / sr), b0, half - 1);

            float maxDb = -120f;
            for (int b = b0; b <= b1; b++)
            {
                if (_magsDb[b] > maxDb) maxDb = _magsDb[b];
            }

            float norm = Math.Clamp((maxDb - floorDb) * invSpanDb, 0f, 1f);
            _waterfall[colOffset + row] = (byte)(norm * 255f);
        }

        _writeCol = (_writeCol + 1) % HistoryColumns;
    }

    public byte GetWaterfallCell(int chronologicalCol, int freqRow)
    {
        if ((uint)chronologicalCol >= HistoryColumns || (uint)freqRow >= FreqRows) return 0;
        int ringCol = (_writeCol + chronologicalCol) % HistoryColumns;
        return _waterfall[ringCol * FreqRows + freqRow];
    }

    public static float RowToFrequencyHz(float rowNorm01, int sampleRate)
    {
        double logMin = Math.Log(MinFreqHz);
        double logMax = Math.Log(Math.Min(MaxFreqHz, Math.Max(8000, sampleRate) * 0.46));
        return (float)Math.Exp(logMin + (logMax - logMin) * Math.Clamp(rowNorm01, 0f, 1f));
    }
}
