using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

public readonly record struct EqBandVisualState(
    BiquadFilterType FilterType,
    float EffectiveFreqHz,
    float EffectiveGainDb,
    float Q);

/// <summary>
/// 5-Band Parametric/Shelf Equalizer with full Control Voltage modulation:
/// - Spread CV ("Pitch Separation"): expands/contracts band spacing in log-frequency around a 1 kHz pivot.
/// - Shift CV: sweeps all 5 band center frequencies together in octaves.
/// - Band 1..5 Gain CV: modulates individual band loudness (+/- 18 dB at full depth).
/// </summary>
public sealed class EqualizerModule : ModuleBase
{
    public const int BandCount = 5;
    public const float PivotFreqHz = 1000f;

    // Input Ports
    public const int InAudio = 0;
    public const int InSpreadCv = 1;
    public const int InShiftCv = 2;
    public const int InBand1GainCv = 3;
    public const int InBand2GainCv = 4;
    public const int InBand3GainCv = 5;
    public const int InBand4GainCv = 6;
    public const int InBand5GainCv = 7;

    // Output Ports
    public const int OutAudio = 0;

    // Parameter index helpers (3 params per band: Freq, Gain, Q => indices 0..14)
    public static int BandFreqParam(int band) => band * 3;
    public static int BandGainParam(int band) => band * 3 + 1;
    public static int BandQParam(int band) => band * 3 + 2;

    public const int ParamSpreadBase = 15;
    public const int ParamSpreadCvDepth = 16;
    public const int ParamShiftCvDepth = 17;
    public const int ParamBandGainCvDepth = 18;

    private static readonly BiquadFilterType[] BandTypes =
    [
        BiquadFilterType.LowShelf,
        BiquadFilterType.Peaking,
        BiquadFilterType.Peaking,
        BiquadFilterType.Peaking,
        BiquadFilterType.HighShelf,
    ];

    private static readonly float[] DefaultFreqs = [80f, 250f, 1000f, 3500f, 10000f];
    private static readonly float[] DefaultQs = [0.707f, 1.2f, 1.2f, 1.2f, 0.707f];

    private readonly BiquadFilter[] _filtersL = new BiquadFilter[BandCount];
    private readonly BiquadFilter[] _filtersR = new BiquadFilter[BandCount];

    // Live effective modulated values published for the UI frequency response curve (zero lock)
    private readonly float[] _liveFreqs = new float[BandCount];
    private readonly float[] _liveGains = new float[BandCount];
    private readonly float[] _liveQs = new float[BandCount];

    public override string TypeId => "equalizer";
    public override string DisplayName => "5-Band CV Equalizer";
    public override ModuleCategory Category => ModuleCategory.Effect;
    public override bool SupportsBypass => true;

    public EqualizerModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InAudio, "Audio In", PortKind.Audio, PortDirection.Input, "Stereo audio input"),
                new PortDescriptor(InSpreadCv, "Spread CV", PortKind.Cv, PortDirection.Input, "Pitch separation: scales octave spacing between EQ bands"),
                new PortDescriptor(InShiftCv, "Shift CV", PortKind.Cv, PortDirection.Input, "Sweeps all 5 band frequencies up/down in octaves"),
                new PortDescriptor(InBand1GainCv, "Band 1 Gain CV", PortKind.Cv, PortDirection.Input, "Modulates Low-Shelf loudness"),
                new PortDescriptor(InBand2GainCv, "Band 2 Gain CV", PortKind.Cv, PortDirection.Input, "Modulates Low-Mid loudness"),
                new PortDescriptor(InBand3GainCv, "Band 3 Gain CV", PortKind.Cv, PortDirection.Input, "Modulates Mid loudness"),
                new PortDescriptor(InBand4GainCv, "Band 4 Gain CV", PortKind.Cv, PortDirection.Input, "Modulates High-Mid loudness"),
                new PortDescriptor(InBand5GainCv, "Band 5 Gain CV", PortKind.Cv, PortDirection.Input, "Modulates High-Shelf loudness"),
            ],
            [
                new PortDescriptor(OutAudio, "Audio Out", PortKind.Audio, PortDirection.Output, "Equalized stereo audio output"),
            ],
            BuildParameterDescriptors())
    {
        for (int b = 0; b < BandCount; b++)
        {
            _filtersL[b] = new BiquadFilter();
            _filtersR[b] = new BiquadFilter();
            _liveFreqs[b] = DefaultFreqs[b];
            _liveGains[b] = 0f;
            _liveQs[b] = DefaultQs[b];
        }
        ReconfigureAllFilters(SampleRate, spreadCv: 0f, shiftCv: 0f, bandGainCvs: stackalloc float[BandCount]);
    }

    private static ParameterDescriptor[] BuildParameterDescriptors()
    {
        var list = new List<ParameterDescriptor>(19);
        string[] bandNames = ["Low", "Low-Mid", "Mid", "High-Mid", "High"];
        for (int b = 0; b < BandCount; b++)
        {
            int idx = b + 1;
            list.Add(new ParameterDescriptor(BandFreqParam(b), $"b{idx}_freq", $"{bandNames[b]} Freq", 20f, 18000f, DefaultFreqs[b], "Hz", ParameterScale.Logarithmic));
            list.Add(new ParameterDescriptor(BandGainParam(b), $"b{idx}_gain", $"{bandNames[b]} Gain", -18f, 18f, 0f, "dB"));
            list.Add(new ParameterDescriptor(BandQParam(b), $"b{idx}_q", $"{bandNames[b]} Q", 0.3f, 10f, DefaultQs[b], "", ParameterScale.Logarithmic));
        }

        list.Add(new ParameterDescriptor(ParamSpreadBase, "spread_base", "Pitch Spread", -0.75f, 1.5f, 0f, "x"));
        list.Add(new ParameterDescriptor(ParamSpreadCvDepth, "spread_cv_depth", "Spread CV Depth", -1.5f, 1.5f, 0.75f));
        list.Add(new ParameterDescriptor(ParamShiftCvDepth, "shift_cv_depth", "Shift CV Depth", -3f, 3f, 1f, "oct"));
        list.Add(new ParameterDescriptor(ParamBandGainCvDepth, "band_gain_cv_depth", "Band Gain CV Depth", -1f, 1f, 1f));
        return list.ToArray();
    }

    public override void Prepare(int sampleRate, int blockSize)
    {
        base.Prepare(sampleRate, blockSize);
        ReconfigureAllFilters(sampleRate, 0f, 0f, stackalloc float[BandCount]);
    }

    public override void Reset()
    {
        base.Reset();
        for (int b = 0; b < BandCount; b++)
        {
            _filtersL[b].ResetState();
            _filtersR[b].ResetState();
        }
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer input = ctx.GetAudioIn(InAudio);
        AudioBuffer output = ctx.GetAudioOut(OutAudio);

        bool hasSpreadCv = ctx.IsInputConnected(InSpreadCv);
        bool hasShiftCv = ctx.IsInputConnected(InShiftCv);
        float[]? spreadCvBuf = hasSpreadCv ? ctx.GetCvIn(InSpreadCv).Values : null;
        float[]? shiftCvBuf = hasShiftCv ? ctx.GetCvIn(InShiftCv).Values : null;

        float[]? b0Cv = ctx.IsInputConnected(InBand1GainCv) ? ctx.GetCvIn(InBand1GainCv).Values : null;
        float[]? b1Cv = ctx.IsInputConnected(InBand2GainCv) ? ctx.GetCvIn(InBand2GainCv).Values : null;
        float[]? b2Cv = ctx.IsInputConnected(InBand3GainCv) ? ctx.GetCvIn(InBand3GainCv).Values : null;
        float[]? b3Cv = ctx.IsInputConnected(InBand4GainCv) ? ctx.GetCvIn(InBand4GainCv).Values : null;
        float[]? b4Cv = ctx.IsInputConnected(InBand5GainCv) ? ctx.GetCvIn(InBand5GainCv).Values : null;

        bool anyCvMod = hasSpreadCv || hasShiftCv || b0Cv is not null || b1Cv is not null || b2Cv is not null || b3Cv is not null || b4Cv is not null;

        float[] srcL = input.Left;
        float[] srcR = input.Right;
        float[] dstL = output.Left;
        float[] dstR = output.Right;

        Span<float> bandCvs = stackalloc float[BandCount];

        // Sub-block coefficient refresh (every 16 samples = 3 kHz at 48 kHz) keeps DF2T rock-solid and smooth under LFO/Env modulation
        const int subBlock = 16;
        int n = ctx.BlockSize;

        if (!anyCvMod)
        {
            bandCvs.Clear();
            ReconfigureAllFilters(ctx.SampleRate, 0f, 0f, bandCvs);
            for (int i = 0; i < n; i++)
            {
                float l = srcL[i];
                float r = srcR[i];
                for (int b = 0; b < BandCount; b++)
                {
                    l = _filtersL[b].ProcessSample(l);
                    r = _filtersR[b].ProcessSample(r);
                }
                dstL[i] = l;
                dstR[i] = r;
            }
        }
        else
        {
            for (int start = 0; start < n; start += subBlock)
            {
                int end = Math.Min(start + subBlock, n);
                float sp = spreadCvBuf is not null ? spreadCvBuf[start] : 0f;
                float sh = shiftCvBuf is not null ? shiftCvBuf[start] : 0f;
                bandCvs[0] = b0Cv is not null ? b0Cv[start] : 0f;
                bandCvs[1] = b1Cv is not null ? b1Cv[start] : 0f;
                bandCvs[2] = b2Cv is not null ? b2Cv[start] : 0f;
                bandCvs[3] = b3Cv is not null ? b3Cv[start] : 0f;
                bandCvs[4] = b4Cv is not null ? b4Cv[start] : 0f;

                ReconfigureAllFilters(ctx.SampleRate, sp, sh, bandCvs);

                for (int i = start; i < end; i++)
                {
                    float l = srcL[i];
                    float r = srcR[i];
                    for (int b = 0; b < BandCount; b++)
                    {
                        l = _filtersL[b].ProcessSample(l);
                        r = _filtersR[b].ProcessSample(r);
                    }
                    dstL[i] = l;
                    dstR[i] = r;
                }
            }
        }

        UpdateAudioMeters(output);
    }

    private void ReconfigureAllFilters(int sampleRate, float spreadCv, float shiftCv, ReadOnlySpan<float> bandGainCvs)
    {
        float spreadBase = GetParameter(ParamSpreadBase);
        float spreadDepth = GetParameter(ParamSpreadCvDepth);
        float shiftDepth = GetParameter(ParamShiftCvDepth);
        float gainCvDepth = GetParameter(ParamBandGainCvDepth);

        double spread = Math.Clamp(1.0 + spreadBase + spreadCv * spreadDepth, 0.25, 2.5);
        double shiftMul = Math.Pow(2.0, Math.Clamp(shiftCv * shiftDepth, -4.0, 4.0));
        double maxFreq = sampleRate * 0.45;

        for (int b = 0; b < BandCount; b++)
        {
            double baseFreq = GetParameter(BandFreqParam(b));
            double ratio = Math.Max(0.01, baseFreq / PivotFreqHz);
            double effFreq = Math.Clamp(PivotFreqHz * Math.Pow(ratio, spread) * shiftMul, 20.0, maxFreq);

            double baseGain = GetParameter(BandGainParam(b));
            double effGain = Math.Clamp(baseGain + bandGainCvs[b] * gainCvDepth * 18.0, -24.0, 24.0);
            double q = GetParameter(BandQParam(b));

            _filtersL[b].Configure(BandTypes[b], sampleRate, effFreq, q, effGain);
            _filtersR[b].Configure(BandTypes[b], sampleRate, effFreq, q, effGain);

            Volatile.Write(ref _liveFreqs[b], (float)effFreq);
            Volatile.Write(ref _liveGains[b], (float)effGain);
            Volatile.Write(ref _liveQs[b], (float)q);
        }
    }

    /// <summary>
    /// Reads the live (CV-modulated) band parameters for UI visualization without locking the audio thread.
    /// </summary>
    public void GetLiveBandVisuals(Span<EqBandVisualState> destination)
    {
        int count = Math.Min(BandCount, destination.Length);
        for (int b = 0; b < count; b++)
        {
            destination[b] = new EqBandVisualState(
                BandTypes[b],
                Volatile.Read(ref _liveFreqs[b]),
                Volatile.Read(ref _liveGains[b]),
                Volatile.Read(ref _liveQs[b]));
        }
    }

    /// <summary>
    /// Evaluates the exact composite magnitude response (dB) at <paramref name="freqHz"/> from a band snapshot.
    /// </summary>
    public static double EvaluateCompositeMagnitudeDb(ReadOnlySpan<EqBandVisualState> bands, double freqHz, int sampleRate)
    {
        double totalDb = 0.0;
        var temp = new BiquadFilter();
        for (int i = 0; i < bands.Length; i++)
        {
            ref readonly EqBandVisualState b = ref bands[i];
            temp.Configure(b.FilterType, sampleRate, b.EffectiveFreqHz, b.Q, b.EffectiveGainDb);
            totalDb += temp.GetMagnitudeDb(freqHz, sampleRate);
        }
        return totalDb;
    }
}
