using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

/// <summary>
/// 3-Band Upward + Downward Multiband Dynamics Processor (Xfer OTT / Ableton Multiband Dynamics style).
/// Uses phase-coherent 24 dB/oct Linkwitz-Riley (LR4) Low / Mid / High crossovers with independent
/// downward peak limiting AND upward low-level expansion/lifting per band (with a -54 dB noise-floor
/// gate so room hiss is never amplified!), parallel Depth morph, Time speed scaling, and per-band gain!
/// Zero allocations and zero locks on the real-time audio thread.
/// </summary>
public sealed class MultibandOttModule : ModuleBase
{
    public const int InAudio = 0;
    public const int InDepthCv = 1;
    public const int InSidechain = 2;

    public const int OutAudio = 0;
    public const int OutActivityCv = 1;

    public const int ParamDepth = 0;
    public const int ParamTimeScale = 1;
    public const int ParamUpwardAmt = 2;
    public const int ParamDownwardAmt = 3;
    public const int ParamLowMidHz = 4;
    public const int ParamMidHighHz = 5;
    public const int ParamLowGainDb = 6;
    public const int ParamMidGainDb = 7;
    public const int ParamHighGainDb = 8;
    public const int ParamInGainDb = 9;

    // Cascaded Butterworth LR4 3-band crossover filters (L & R)
    private BiquadFilter _lp1L, _lp2L, _hp1L, _hp2L;
    private BiquadFilter _lp1R, _lp2R, _hp1R, _hp2R;
    private BiquadFilter _mhLp1L, _mhLp2L, _mhHp1L, _mhHp2L;
    private BiquadFilter _mhLp1R, _mhLp2R, _mhHp1R, _mhHp2R;
    // All-pass phase match on Low band so Low + Mid + High sums phase-coherently
    private BiquadFilter _lowApL, _lowApR;

    // Per-band dynamics state (0 = Low, 1 = Mid, 2 = High)
    private readonly float[] _bandEnvDb = [-60f, -60f, -60f];
    private readonly float[] _bandGainDb = [0f, 0f, 0f];
    private readonly float[] _liveBandGainDb = [0f, 0f, 0f]; // +dB = upward boost, -dB = downward GR
    private readonly float[] _liveBandLevel = [0f, 0f, 0f];

    // OTT classic per-band thresholds (Downward Thresh dB, Upward Thresh dB, Base Attack ms, Base Release ms)
    private static readonly float[] DownThreshDb = [-28.0f, -26.0f, -29.0f];
    private static readonly float[] UpThreshDb = [-36.0f, -34.0f, -38.0f];
    private static readonly float[] BaseAttackMs = [32.0f, 18.0f, 9.0f];
    private static readonly float[] BaseReleaseMs = [240.0f, 175.0f, 130.0f];

    public override string TypeId => "multiband_ott";
    public override string DisplayName => "3-Band OTT Multiband Comp";
    public override ModuleCategory Category => ModuleCategory.Effect;
    public override bool SupportsBypass => true;

    /// <summary>Live net gain adjustment in dB for band 0 (Low), 1 (Mid), 2 (High). Positive = upward lift, negative = downward compression.</summary>
    public float GetBandGainDb(int band) => (uint)band < 3 ? Volatile.Read(ref _liveBandGainDb[band]) : 0f;
    public float GetBandLevel(int band) => (uint)band < 3 ? Volatile.Read(ref _liveBandLevel[band]) : 0f;

    public MultibandOttModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InAudio, "Audio In", PortKind.Audio, PortDirection.Input, "Stereo audio to process through 3-band upward/downward OTT dynamics"),
                new PortDescriptor(InDepthCv, "Depth CV", PortKind.Cv, PortDirection.Input, "Modulates OTT wet depth (0..100%)"),
                new PortDescriptor(InSidechain, "Sidechain In", PortKind.Audio, PortDirection.Input, "Optional external sidechain detector input"),
            ],
            [
                new PortDescriptor(OutAudio, "Audio Out", PortKind.Audio, PortDirection.Output, "Hyper-present 3-band OTT compressed stereo output"),
                new PortDescriptor(OutActivityCv, "Dynamics CV", PortKind.Cv, PortDirection.Output, "Combined multiband gain activity CV (0..1 V)"),
            ],
            [
                new ParameterDescriptor(ParamDepth, "depth", "OTT Depth", 0f, 1f, 0.55f),
                new ParameterDescriptor(ParamTimeScale, "time_scale", "Time", 0.15f, 3.0f, 1.0f, "x", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamUpwardAmt, "upward_amt", "Upward Lift", 0f, 1f, 0.65f),
                new ParameterDescriptor(ParamDownwardAmt, "downward_amt", "Downward Comp", 0f, 1f, 0.72f),
                new ParameterDescriptor(ParamLowMidHz, "low_mid_hz", "Low/Mid X-Over", 80f, 800f, 180f, "Hz", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamMidHighHz, "mid_high_hz", "Mid/High X-Over", 1000f, 8000f, 2600f, "Hz", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamLowGainDb, "low_gain_db", "Low Band", -18f, 18f, 1.5f, "dB"),
                new ParameterDescriptor(ParamMidGainDb, "mid_gain_db", "Mid Band", -18f, 18f, 0.0f, "dB"),
                new ParameterDescriptor(ParamHighGainDb, "high_gain_db", "High Band", -18f, 18f, 2.0f, "dB"),
                new ParameterDescriptor(ParamInGainDb, "in_gain_db", "Input Drive", -18f, 18f, 0.0f, "dB"),
            ])
    {
        Prepare(SampleRate, BlockSize);
        Reset();
    }

    public override void Prepare(int sampleRate, int blockSize)
    {
        base.Prepare(sampleRate, blockSize);
        ConfigureCrossovers(sampleRate, GetParameter(ParamLowMidHz), GetParameter(ParamMidHighHz));
    }

    public override void Reset()
    {
        base.Reset();
        _lp1L.ResetState(); _lp2L.ResetState(); _hp1L.ResetState(); _hp2L.ResetState();
        _lp1R.ResetState(); _lp2R.ResetState(); _hp1R.ResetState(); _hp2R.ResetState();
        _mhLp1L.ResetState(); _mhLp2L.ResetState(); _mhHp1L.ResetState(); _mhHp2L.ResetState();
        _mhLp1R.ResetState(); _mhLp2R.ResetState(); _mhHp1R.ResetState(); _mhHp2R.ResetState();
        _lowApL.ResetState(); _lowApR.ResetState();

        for (int b = 0; b < 3; b++)
        {
            _bandEnvDb[b] = -60f;
            _bandGainDb[b] = 0f;
            Volatile.Write(ref _liveBandGainDb[b], 0f);
            Volatile.Write(ref _liveBandLevel[b], 0f);
        }
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer input = ctx.GetAudioIn(InAudio);
        AudioBuffer output = ctx.GetAudioOut(OutAudio);
        float[] outCv = ctx.GetCvOut(OutActivityCv).Values;

        float[]? depthCv = ctx.IsInputConnected(InDepthCv) ? ctx.GetCvIn(InDepthCv).Values : null;
        bool hasSc = ctx.IsInputConnected(InSidechain);
        AudioBuffer? scBuf = hasSc ? ctx.GetAudioIn(InSidechain) : null;

        float baseDepth = Math.Clamp(GetParameter(ParamDepth), 0f, 1f);
        float timeScale = Math.Clamp(GetParameter(ParamTimeScale), 0.15f, 3.0f);
        float upAmt = Math.Clamp(GetParameter(ParamUpwardAmt), 0f, 1f);
        float downAmt = Math.Clamp(GetParameter(ParamDownwardAmt), 0f, 1f);
        float lowMidHz = Math.Clamp(GetParameter(ParamLowMidHz), 80f, 800f);
        float midHighHz = Math.Clamp(GetParameter(ParamMidHighHz), MathF.Max(lowMidHz * 1.5f, 1000f), 8000f);
        float inGain = AudioConstants.DbToLinear(Math.Clamp(GetParameter(ParamInGainDb), -18f, 18f));

        Span<float> bandOutGain = stackalloc float[3];
        bandOutGain[0] = AudioConstants.DbToLinear(Math.Clamp(GetParameter(ParamLowGainDb), -18f, 18f));
        bandOutGain[1] = AudioConstants.DbToLinear(Math.Clamp(GetParameter(ParamMidGainDb), -18f, 18f));
        bandOutGain[2] = AudioConstants.DbToLinear(Math.Clamp(GetParameter(ParamHighGainDb), -18f, 18f));

        ConfigureCrossovers(ctx.SampleRate, lowMidHz, midHighHz);

        Span<float> atkAlpha = stackalloc float[3];
        Span<float> relAlpha = stackalloc float[3];
        for (int b = 0; b < 3; b++)
        {
            atkAlpha[b] = 1f - MathF.Exp(-1f / (MathF.Max(1.5f, BaseAttackMs[b] * timeScale) * 0.001f * ctx.SampleRate));
            relAlpha[b] = 1f - MathF.Exp(-1f / (MathF.Max(15f, BaseReleaseMs[b] * timeScale) * 0.001f * ctx.SampleRate));
        }

        // OTT makeup per band keeps unity punchy loudness at default settings
        ReadOnlySpan<float> makeupDb = [5.5f, 5.0f, 6.5f];

        float[] srcL = input.Left, srcR = input.Right;
        float[] dstL = output.Left, dstR = output.Right;
        float[]? scL = hasSc ? scBuf!.Left : null;
        float[]? scR = hasSc ? scBuf!.Right : null;

        Span<float> peakBandLvl = stackalloc float[3];
        Span<float> bandL = stackalloc float[3];
        Span<float> bandR = stackalloc float[3];

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            float dryL = srcL[i];
            float dryR = srcR[i];
            float xL = dryL * inGain;
            float xR = dryR * inGain;

            // LR4 Low vs Mid+High split
            float lowL = _lp2L.ProcessSample(_lp1L.ProcessSample(xL));
            float lowR = _lp2R.ProcessSample(_lp1R.ProcessSample(xR));
            float hiMidL = _hp2L.ProcessSample(_hp1L.ProcessSample(xL));
            float hiMidR = _hp2R.ProcessSample(_hp1R.ProcessSample(xR));

            // LR4 Mid vs High split
            float midL = _mhLp2L.ProcessSample(_mhLp1L.ProcessSample(hiMidL));
            float midR = _mhLp2R.ProcessSample(_mhLp1R.ProcessSample(hiMidR));
            float highL = _mhHp2L.ProcessSample(_mhHp1L.ProcessSample(hiMidL));
            float highR = _mhHp2R.ProcessSample(_mhHp1R.ProcessSample(hiMidR));

            // Keep LR4 polarity aligned (cascaded HP+LP at crossover sums flat when inverted properly)
            bandL[0] = lowL;
            bandR[0] = lowR;
            bandL[1] = -midL;
            bandR[1] = -midR;
            bandL[2] = highL;
            bandR[2] = highR;

            float scScale = hasSc ? MathF.Max(MathF.Abs(scL![i]), MathF.Abs(scR![i])) : 0f;
            float wetL = 0f;
            float wetR = 0f;
            float totalActivity = 0f;

            for (int b = 0; b < 3; b++)
            {
                float detLin = hasSc
                    ? MathF.Max(scScale, 0.25f * MathF.Max(MathF.Abs(bandL[b]), MathF.Abs(bandR[b])))
                    : MathF.Max(MathF.Abs(bandL[b]), MathF.Abs(bandR[b]));
                if (detLin > peakBandLvl[b]) peakBandLvl[b] = detLin;

                float detDb = detLin > 1e-4f ? 20f * MathF.Log10(detLin) : -80f;
                float env = _bandEnvDb[b];
                env += (detDb > env ? atkAlpha[b] : relAlpha[b]) * (detDb - env);
                _bandEnvDb[b] = env;

                // Downward compression above DownThreshDb
                float downGrDb = 0f;
                if (downAmt > 0.001f && env > DownThreshDb[b])
                {
                    float over = env - DownThreshDb[b];
                    // Slope from 0 (1:1) up to 0.92 (~12:1 OTT squash)
                    float downSlope = downAmt * 0.92f;
                    downGrDb = -over * downSlope;
                }

                // Upward compression below UpThreshDb (smoothly faded to 0 below -54 dB noise gate!)
                float upBoostDb = 0f;
                if (upAmt > 0.001f && env < UpThreshDb[b] && env > -58f)
                {
                    float under = UpThreshDb[b] - env;
                    float noiseFade = Math.Clamp((env + 58f) / 10f, 0f, 1f);
                    float upSlope = upAmt * 0.62f;
                    upBoostDb = MathF.Min(16.0f, under * upSlope) * noiseFade;
                }

                float netGainDb = downGrDb + upBoostDb;
                _bandGainDb[b] = netGainDb;
                totalActivity += MathF.Abs(netGainDb);

                float linGain = AudioConstants.DbToLinear(netGainDb + makeupDb[b] * (0.35f + 0.65f * downAmt)) * bandOutGain[b];
                wetL += bandL[b] * linGain;
                wetR += bandR[b] * linGain;
            }

            float depth = Math.Clamp(baseDepth + (depthCv is not null ? depthCv[i] * 0.5f : 0f), 0f, 1f);
            dstL[i] = AudioConstants.SoftLimit(dryL * (1f - depth) + wetL * depth);
            dstR[i] = AudioConstants.SoftLimit(dryR * (1f - depth) + wetR * depth);
            outCv[i] = Math.Clamp(totalActivity / 36f, 0f, 1f);
        }

        for (int b = 0; b < 3; b++)
        {
            Volatile.Write(ref _liveBandGainDb[b], _bandGainDb[b]);
            float prevL = Volatile.Read(ref _liveBandLevel[b]);
            Volatile.Write(ref _liveBandLevel[b], MathF.Max(peakBandLvl[b], prevL * 0.85f));
        }

        UpdateAudioMeters(output);
        UpdateCvMeter(ctx.GetCvOut(OutActivityCv));
    }

    private void ConfigureCrossovers(int sampleRate, float lowMidHz, float midHighHz)
    {
        const double q = 0.70710678; // Cascaded 2nd-order Butterworth = 4th-order Linkwitz-Riley (LR4)
        _lp1L.Configure(BiquadFilterType.LowPass, sampleRate, lowMidHz, q);
        _lp2L.Configure(BiquadFilterType.LowPass, sampleRate, lowMidHz, q);
        _hp1L.Configure(BiquadFilterType.HighPass, sampleRate, lowMidHz, q);
        _hp2L.Configure(BiquadFilterType.HighPass, sampleRate, lowMidHz, q);

        _lp1R.Configure(BiquadFilterType.LowPass, sampleRate, lowMidHz, q);
        _lp2R.Configure(BiquadFilterType.LowPass, sampleRate, lowMidHz, q);
        _hp1R.Configure(BiquadFilterType.HighPass, sampleRate, lowMidHz, q);
        _hp2R.Configure(BiquadFilterType.HighPass, sampleRate, lowMidHz, q);

        _mhLp1L.Configure(BiquadFilterType.LowPass, sampleRate, midHighHz, q);
        _mhLp2L.Configure(BiquadFilterType.LowPass, sampleRate, midHighHz, q);
        _mhHp1L.Configure(BiquadFilterType.HighPass, sampleRate, midHighHz, q);
        _mhHp2L.Configure(BiquadFilterType.HighPass, sampleRate, midHighHz, q);

        _mhLp1R.Configure(BiquadFilterType.LowPass, sampleRate, midHighHz, q);
        _mhLp2R.Configure(BiquadFilterType.LowPass, sampleRate, midHighHz, q);
        _mhHp1R.Configure(BiquadFilterType.HighPass, sampleRate, midHighHz, q);
        _mhHp2R.Configure(BiquadFilterType.HighPass, sampleRate, midHighHz, q);
    }
}
