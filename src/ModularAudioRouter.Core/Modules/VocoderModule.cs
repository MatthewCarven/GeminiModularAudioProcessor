using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

/// <summary>
/// 16-Band Analog Channel Vocoder built from cascaded zero-delay feedback Cytomic TPT SVF
/// bandpass filterbanks (24 dB/oct per channel), asymmetric envelope followers,
/// CV-modulatable Formant Shift, Formant Freeze/Hold, and unvoiced consonant sibilance pass-through.
/// </summary>
public sealed class VocoderModule : ModuleBase
{
    public const int BandCount = 16;

    public const int InCarrier = 0;
    public const int InModulator = 1;
    public const int InShiftCv = 2;
    public const int InFreezeCv = 3;
    public const int OutAudio = 0;

    public const int ParamFormantShift = 0;
    public const int ParamBandQ = 1;
    public const int ParamAttackMs = 2;
    public const int ParamReleaseMs = 3;
    public const int ParamSibilance = 4;
    public const int ParamModGainDb = 5;
    public const int ParamOutputDb = 6;
    public const int ParamMix = 7;
    public const int ParamHold = 8;
    public const int ParamShiftCvDepth = 9;

    private const double MinBandHz = 80.0;
    private const double MaxBandHz = 10500.0;

    // 16 log-spaced analysis & stereo synthesis 4-pole (2x cascaded 2-pole) SVF bandpass banks
    private readonly TptSvfFilter[] _modStage1 = new TptSvfFilter[BandCount];
    private readonly TptSvfFilter[] _modStage2 = new TptSvfFilter[BandCount];
    private readonly TptSvfFilter[] _carLStage1 = new TptSvfFilter[BandCount];
    private readonly TptSvfFilter[] _carLStage2 = new TptSvfFilter[BandCount];
    private readonly TptSvfFilter[] _carRStage1 = new TptSvfFilter[BandCount];
    private readonly TptSvfFilter[] _carRStage2 = new TptSvfFilter[BandCount];
    private readonly float[] _bandEnvelopes = new float[BandCount];
    private readonly float[] _liveBandLevels = new float[BandCount];

    // High-pass consonant/sibilance detector & pass-through filter (~4.8 kHz)
    private TptSvfFilter _sibilanceHp;

    private ParameterSmoother _mixSmoother;
    private ParameterSmoother _outGainSmoother;
    private float _cachedQ = -1f;
    private float _cachedShiftOct = float.NaN;
    private float _liveFormantShiftOct;
    private int _liveFrozen;

    public override string TypeId => "vocoder";
    public override string DisplayName => "16-Band Analog Vocoder";
    public override ModuleCategory Category => ModuleCategory.Effect;
    public override bool SupportsBypass => true;

    public float LiveFormantShiftOct => Volatile.Read(ref _liveFormantShiftOct);
    public bool LiveFrozen => Volatile.Read(ref _liveFrozen) != 0;

    public VocoderModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InCarrier, "Carrier In", PortKind.Audio, PortDirection.Input, "Harmonic carrier audio (e.g. Saw synth, chord, noise)"),
                new PortDescriptor(InModulator, "Modulator In", PortKind.Audio, PortDirection.Input, "Modulator audio whose spectral envelope shapes the carrier (Mic, File, Drums)"),
                new PortDescriptor(InShiftCv, "Formant Shift CV", PortKind.Cv, PortDirection.Input, "Shifts synthesis formant frequencies relative to modulator (+/- octaves)"),
                new PortDescriptor(InFreezeCv, "Freeze CV", PortKind.Cv, PortDirection.Input, "Freezes all 16 band envelopes when >= 0.5 V (Vowel Hold)"),
            ],
            [
                new PortDescriptor(OutAudio, "Audio Out", PortKind.Audio, PortDirection.Output, "Stereo vocoded audio output"),
            ],
            [
                new ParameterDescriptor(ParamFormantShift, "formant_shift", "Formant Shift", -1.5f, 1.5f, 0.0f, "oct"),
                new ParameterDescriptor(ParamBandQ, "band_q", "Band Sharpness (Q)", 2.0f, 12.0f, 5.0f, "", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamAttackMs, "attack_ms", "Env Attack", 1.0f, 80.0f, 6.0f, "ms", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamReleaseMs, "release_ms", "Env Release", 8.0f, 500.0f, 45.0f, "ms", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamSibilance, "sibilance", "Consonant HP", 0.0f, 1.0f, 0.30f),
                new ParameterDescriptor(ParamModGainDb, "mod_gain_db", "Modulator Drive", -12.0f, 24.0f, 6.0f, "dB"),
                new ParameterDescriptor(ParamOutputDb, "output_db", "Output Gain", -12.0f, 24.0f, 6.0f, "dB"),
                new ParameterDescriptor(ParamMix, "mix", "Wet/Dry Mix", 0.0f, 1.0f, 1.0f),
                new ParameterDescriptor(ParamHold, "hold", "Freeze Formants", 0.0f, 1.0f, 0.0f, "", ParameterScale.Bool),
                new ParameterDescriptor(ParamShiftCvDepth, "shift_cv_depth", "Shift CV Depth", -1.5f, 1.5f, 1.0f, "oct"),
            ])
    {
        Prepare(SampleRate, BlockSize);
        Reset();
    }

    public static double GetBandCenterHz(int band)
    {
        int clamped = Math.Clamp(band, 0, BandCount - 1);
        double t = clamped / (double)(BandCount - 1);
        return MinBandHz * Math.Pow(MaxBandHz / MinBandHz, t);
    }

    public void CopyBandLevels(Span<float> dest)
    {
        int count = Math.Min(dest.Length, BandCount);
        for (int b = 0; b < count; b++)
        {
            dest[b] = Volatile.Read(ref _liveBandLevels[b]);
        }
    }

    public override void Prepare(int sampleRate, int blockSize)
    {
        base.Prepare(sampleRate, blockSize);
        _mixSmoother.Prepare(sampleRate, 10f);
        _outGainSmoother.Prepare(sampleRate, 10f);
        _sibilanceHp.Configure(sampleRate, 4800.0, 0.25);
        _cachedQ = -1f;
        _cachedShiftOct = float.NaN;
    }

    public override void Reset()
    {
        base.Reset();
        for (int b = 0; b < BandCount; b++)
        {
            _modStage1[b].Reset();
            _modStage2[b].Reset();
            _carLStage1[b].Reset();
            _carLStage2[b].Reset();
            _carRStage1[b].Reset();
            _carRStage2[b].Reset();
            _bandEnvelopes[b] = 0f;
            Volatile.Write(ref _liveBandLevels[b], 0f);
        }

        _sibilanceHp.Reset();
        _mixSmoother.Reset(GetParameter(ParamMix));
        _outGainSmoother.Reset(AudioConstants.DbToLinear(GetParameter(ParamOutputDb)));
        _cachedQ = -1f;
        _cachedShiftOct = float.NaN;
        Volatile.Write(ref _liveFormantShiftOct, GetParameter(ParamFormantShift));
        Volatile.Write(ref _liveFrozen, GetParameter(ParamHold) >= 0.5f ? 1 : 0);
    }

    private void UpdateFilterCoefficients(int sampleRate, float q, float shiftOct, bool updateModulator)
    {
        // TptSvfFilter damping k = 2 - 2*res = 1/Q  =>  res = 1 - 0.5/Q
        double res = Math.Clamp(1.0 - 0.5 / Math.Clamp(q, 1.5, 16.0), 0.5, 0.975);
        double shiftRatio = Math.Pow(2.0, Math.Clamp(shiftOct, -2.5, 2.5));
        double maxFreq = sampleRate * 0.44;

        for (int b = 0; b < BandCount; b++)
        {
            double analysisHz = Math.Clamp(GetBandCenterHz(b), 30.0, maxFreq);
            if (updateModulator)
            {
                _modStage1[b].Configure(sampleRate, analysisHz, res);
                _modStage2[b].Configure(sampleRate, analysisHz, res);
            }

            double synthHz = Math.Clamp(analysisHz * shiftRatio, 30.0, maxFreq);
            _carLStage1[b].Configure(sampleRate, synthHz, res);
            _carLStage2[b].Configure(sampleRate, synthHz, res);
            _carRStage1[b].Configure(sampleRate, synthHz, res);
            _carRStage2[b].Configure(sampleRate, synthHz, res);
        }
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer carrier = ctx.GetAudioIn(InCarrier);
        AudioBuffer modulator = ctx.GetAudioIn(InModulator);
        AudioBuffer output = ctx.GetAudioOut(OutAudio);

        float baseShiftOct = GetParameter(ParamFormantShift);
        float bandQ = Math.Clamp(GetParameter(ParamBandQ), 2.0f, 12.0f);
        float attackMs = Math.Clamp(GetParameter(ParamAttackMs), 1.0f, 80.0f);
        float releaseMs = Math.Clamp(GetParameter(ParamReleaseMs), 8.0f, 500.0f);
        float sibilanceAmt = Math.Clamp(GetParameter(ParamSibilance), 0.0f, 1.0f);
        float modGain = AudioConstants.DbToLinear(GetParameter(ParamModGainDb));
        float outGainTarget = AudioConstants.DbToLinear(GetParameter(ParamOutputDb));
        float mixTarget = Math.Clamp(GetParameter(ParamMix), 0.0f, 1.0f);
        bool paramHold = GetParameter(ParamHold) >= 0.5f;
        float shiftCvDepth = GetParameter(ParamShiftCvDepth);

        float[]? shiftCv = ctx.IsInputConnected(InShiftCv) ? ctx.GetCvIn(InShiftCv).Values : null;
        float[]? freezeCv = ctx.IsInputConnected(InFreezeCv) ? ctx.GetCvIn(InFreezeCv).Values : null;

        float[] carL = carrier.Left;
        float[] carR = carrier.Right;
        float[] modL = modulator.Left;
        float[] modR = modulator.Right;
        float[] dstL = output.Left;
        float[] dstR = output.Right;

        // Exponential attack/release smoothing coefficients for envelope followers
        float attackCoeff = 1.0f - MathF.Exp(-1.0f / (Math.Max(0.5f, attackMs) * 0.001f * ctx.SampleRate));
        float releaseCoeff = 1.0f - MathF.Exp(-1.0f / (Math.Max(2.0f, releaseMs) * 0.001f * ctx.SampleRate));

        // Pre-scaling BP input by k = 1/Q gives exact 0 dB unity peak at band center frequency and prevents internal SVF saturation
        float bpUnityScale = 1.0f / bandQ;

        // Compensates for 16-band energy partition + rectified envelope average so vocoder output sits at musical studio levels
        const float bandMakeup = 2.6f;

        bool qChanged = MathF.Abs(bandQ - _cachedQ) > 1e-4f;
        float initialShift = Math.Clamp(baseShiftOct + (shiftCv is not null ? shiftCv[0] * shiftCvDepth : 0f), -2.5f, 2.5f);
        if (qChanged || float.IsNaN(_cachedShiftOct) || MathF.Abs(initialShift - _cachedShiftOct) > 1e-4f)
        {
            UpdateFilterCoefficients(ctx.SampleRate, bandQ, initialShift, updateModulator: qChanged || float.IsNaN(_cachedShiftOct));
            _cachedQ = bandQ;
            _cachedShiftOct = initialShift;
        }

        float lastShift = initialShift;
        bool lastFrozen = paramHold;

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            // Refresh formant-shifted synthesis filters every 32 samples when Shift CV is active
            if (shiftCv is not null && (i & 31) == 0 && i > 0)
            {
                float nextShift = Math.Clamp(baseShiftOct + shiftCv[i] * shiftCvDepth, -2.5f, 2.5f);
                if (MathF.Abs(nextShift - _cachedShiftOct) > 1e-3f)
                {
                    UpdateFilterCoefficients(ctx.SampleRate, bandQ, nextShift, updateModulator: false);
                    _cachedShiftOct = nextShift;
                }
                lastShift = nextShift;
            }

            bool frozen = paramHold || (freezeCv is not null && freezeCv[i] >= 0.5f);
            lastFrozen = frozen;

            float dryModL = modL[i];
            float dryModR = modR[i];
            float modMono = 0.5f * (dryModL + dryModR) * modGain;
            float inCarL = carL[i];
            float inCarR = carR[i];

            float sumL = 0f;
            float sumR = 0f;

            for (int b = 0; b < BandCount; b++)
            {
                // 1. Analyze modulator band energy (unless frozen)
                float env = _bandEnvelopes[b];
                if (!frozen)
                {
                    _modStage1[b].ProcessSample(modMono * bpUnityScale, out _, out float m1, out _, out _);
                    _modStage2[b].ProcessSample(m1 * bpUnityScale, out _, out float m2, out _, out _);
                    float rect = MathF.Abs(m2);
                    float coeff = rect > env ? attackCoeff : releaseCoeff;
                    env += coeff * (rect - env);
                    if (env < 1e-7f) env = 0f;
                    _bandEnvelopes[b] = env;
                }

                // 2. Filter stereo carrier and modulate amplitude by band envelope
                _carLStage1[b].ProcessSample(inCarL * bpUnityScale, out _, out float cL1, out _, out _);
                _carLStage2[b].ProcessSample(cL1 * bpUnityScale, out _, out float cL2, out _, out _);

                _carRStage1[b].ProcessSample(inCarR * bpUnityScale, out _, out float cR1, out _, out _);
                _carRStage2[b].ProcessSample(cR1 * bpUnityScale, out _, out float cR2, out _, out _);

                sumL += cL2 * env;
                sumR += cR2 * env;
            }

            // 3. Optional unvoiced consonant / sibilance pass-through (> 4.8 kHz) for crisp vocal intelligibility
            _sibilanceHp.ProcessSample(modMono, out _, out _, out float sibHp, out _);
            float sib = frozen ? 0f : sibHp * sibilanceAmt * 0.45f;

            float outGain = _outGainSmoother.Next(outGainTarget);
            float wetL = AudioConstants.SoftLimit((sumL * bandMakeup + sib) * outGain, 0.96f);
            float wetR = AudioConstants.SoftLimit((sumR * bandMakeup + sib) * outGain, 0.96f);

            float mix = _mixSmoother.Next(mixTarget);
            float dry = 1f - mix;
            dstL[i] = dryModL * dry + wetL * mix;
            dstR[i] = dryModR * dry + wetR * mix;
        }

        // Publish lock-free telemetry for UI 16-band glowing spectrum bars
        for (int b = 0; b < BandCount; b++)
        {
            float scaled = Math.Clamp(_bandEnvelopes[b] * 2.5f, 0f, 1.25f);
            Volatile.Write(ref _liveBandLevels[b], scaled);
        }
        Volatile.Write(ref _liveFormantShiftOct, lastShift);
        Volatile.Write(ref _liveFrozen, lastFrozen ? 1 : 0);

        UpdateAudioMeters(output);
    }
}
