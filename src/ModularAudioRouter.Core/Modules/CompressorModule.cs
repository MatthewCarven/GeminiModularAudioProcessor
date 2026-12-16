using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

/// <summary>
/// Studio Stereo Dynamics Compressor / Limiter with External Sidechain Input,
/// soft-knee transfer curve, internal sidechain HPF, New York parallel dry/wet mix,
/// Gain-Reduction CV output, and live GR meter telemetry.
/// </summary>
public sealed class CompressorModule : ModuleBase
{
    public const int InAudio = 0;
    public const int InSidechain = 1;
    public const int InThresholdCv = 2;

    public const int OutAudio = 0;
    public const int OutGrCv = 1;

    public const int ParamThresholdDb = 0;
    public const int ParamRatio = 1;
    public const int ParamAttackMs = 2;
    public const int ParamReleaseMs = 3;
    public const int ParamKneeDb = 4;
    public const int ParamMakeupDb = 5;
    public const int ParamMix = 6;
    public const int ParamSidechainHpHz = 7;

    private float _envGrDb; // Current smoothed gain reduction in dB (>= 0, where 6 means -6 dB)
    private float _scHpStateL;
    private float _scHpStateR;
    private float _scPrevInL;
    private float _scPrevInR;
    private ParameterSmoother _makeupSmoother;
    private ParameterSmoother _mixSmoother;
    private float _liveGrDb;
    private float _liveInputDb = -60f;

    public override string TypeId => "compressor";
    public override string DisplayName => "Sidechain Compressor";
    public override ModuleCategory Category => ModuleCategory.Effect;
    public override bool SupportsBypass => true;

    /// <summary>Current gain reduction in positive dB (e.g. 6.0 means -6.0 dB reduction).</summary>
    public float LiveGainReductionDb => Volatile.Read(ref _liveGrDb);
    public float LiveDetectorDb => Volatile.Read(ref _liveInputDb);

    public CompressorModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InAudio, "Audio In", PortKind.Audio, PortDirection.Input, "Stereo audio to compress"),
                new PortDescriptor(InSidechain, "Sidechain In", PortKind.Audio, PortDirection.Input, "Optional external key signal (e.g. Kick Drum for ducking)"),
                new PortDescriptor(InThresholdCv, "Thresh CV", PortKind.Cv, PortDirection.Input, "Modulates threshold (+/- 24 dB)"),
            ],
            [
                new PortDescriptor(OutAudio, "Audio Out", PortKind.Audio, PortDirection.Output, "Compressed stereo audio output"),
                new PortDescriptor(OutGrCv, "GR Env CV", PortKind.Cv, PortDirection.Output, "Unipolar [0, 1] CV tracking Gain Reduction (0..24 dB)"),
            ],
            [
                new ParameterDescriptor(ParamThresholdDb, "threshold_db", "Threshold", -48f, 0f, -18f, "dB"),
                new ParameterDescriptor(ParamRatio, "ratio", "Ratio", 1f, 20f, 4f, ":1", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamAttackMs, "attack_ms", "Attack", 0.5f, 200f, 8f, "ms", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamReleaseMs, "release_ms", "Release", 10f, 1500f, 140f, "ms", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamKneeDb, "knee_db", "Soft Knee", 0f, 18f, 6f, "dB"),
                new ParameterDescriptor(ParamMakeupDb, "makeup_db", "Makeup Gain", -12f, 24f, 0f, "dB"),
                new ParameterDescriptor(ParamMix, "mix", "Wet/Dry Mix", 0f, 1f, 1f),
                new ParameterDescriptor(ParamSidechainHpHz, "sc_hp_hz", "SC High-Pass", 20f, 400f, 60f, "Hz", ParameterScale.Logarithmic),
            ])
    {
        Prepare(SampleRate, BlockSize);
        Reset();
    }

    public override void Prepare(int sampleRate, int blockSize)
    {
        base.Prepare(sampleRate, blockSize);
        _makeupSmoother.Prepare(sampleRate, 8f);
        _mixSmoother.Prepare(sampleRate, 8f);
    }

    public override void Reset()
    {
        base.Reset();
        _envGrDb = 0f;
        _scHpStateL = _scHpStateR = 0f;
        _scPrevInL = _scPrevInR = 0f;
        _makeupSmoother.Reset(AudioConstants.DbToLinear(GetParameter(ParamMakeupDb)));
        _mixSmoother.Reset(GetParameter(ParamMix));
        Volatile.Write(ref _liveGrDb, 0f);
        Volatile.Write(ref _liveInputDb, -60f);
    }

    /// <summary>
    /// Computes static soft-knee compression gain reduction in positive dB (>= 0) for a given detector level.
    /// </summary>
    public static float ComputeStaticReductionDb(float inputDb, float thresholdDb, float ratio, float kneeDb)
    {
        float r = Math.Max(1.0f, ratio);
        float slope = 1.0f - (1.0f / r);
        float w = Math.Max(0f, kneeDb);
        float over = inputDb - thresholdDb;

        if (w <= 0.01f)
        {
            return over > 0f ? over * slope : 0f;
        }

        float halfW = w * 0.5f;
        if (over <= -halfW)
        {
            return 0f;
        }
        if (over >= halfW)
        {
            return over * slope;
        }

        float d = over + halfW;
        return (slope * d * d) / (2.0f * w);
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer input = ctx.GetAudioIn(InAudio);
        AudioBuffer output = ctx.GetAudioOut(OutAudio);
        CvBuffer grCvOut = ctx.GetCvOut(OutGrCv);

        bool hasSidechain = ctx.IsInputConnected(InSidechain);
        AudioBuffer detectorSrc = hasSidechain ? ctx.GetAudioIn(InSidechain) : input;
        float[]? threshCv = ctx.IsInputConnected(InThresholdCv) ? ctx.GetCvIn(InThresholdCv).Values : null;

        float baseThresh = GetParameter(ParamThresholdDb);
        float ratio = GetParameter(ParamRatio);
        float attackMs = GetParameter(ParamAttackMs);
        float releaseMs = GetParameter(ParamReleaseMs);
        float kneeDb = GetParameter(ParamKneeDb);
        float makeupTarget = AudioConstants.DbToLinear(GetParameter(ParamMakeupDb));
        float mixTarget = GetParameter(ParamMix);
        float scHpHz = GetParameter(ParamSidechainHpHz);

        float attackCoeff = (float)(1.0 - Math.Exp(-1.0 / Math.Max(1.0, ctx.SampleRate * attackMs * 0.001)));
        float releaseCoeff = (float)(1.0 - Math.Exp(-1.0 / Math.Max(1.0, ctx.SampleRate * releaseMs * 0.001)));

        // 1-pole high-pass filter for detector sidechain (skipped when external sidechain is active or HPF <= 22 Hz)
        bool useScHp = !hasSidechain && scHpHz > 22f;
        float rc = 1.0f / (2.0f * MathF.PI * Math.Clamp(scHpHz, 20f, 500f));
        float dt = 1.0f / ctx.SampleRate;
        float hpAlpha = rc / (rc + dt);

        float[] inL = input.Left;
        float[] inR = input.Right;
        float[] detL = detectorSrc.Left;
        float[] detR = detectorSrc.Right;
        float[] outL = output.Left;
        float[] outR = output.Right;
        float[] grDst = grCvOut.Values;

        float peakGr = 0f;
        float peakDetDb = -60f;

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            float dL = detL[i];
            float dR = detR[i];
            if (useScHp)
            {
                _scHpStateL = hpAlpha * (_scHpStateL + dL - _scPrevInL);
                _scHpStateR = hpAlpha * (_scHpStateR + dR - _scPrevInR);
                _scPrevInL = dL;
                _scPrevInR = dR;
                dL = _scHpStateL;
                dR = _scHpStateR;
            }

            float linkedPeak = MathF.Max(MathF.Abs(dL), MathF.Abs(dR));
            float detDb = linkedPeak > 1e-5f ? 20f * MathF.Log10(linkedPeak) : -100f;
            if (detDb > peakDetDb) peakDetDb = detDb;

            float effThresh = Math.Clamp(baseThresh + (threshCv is not null ? threshCv[i] * 24f : 0f), -60f, 0f);
            float targetGrDb = ComputeStaticReductionDb(detDb, effThresh, ratio, kneeDb);

            float coeff = targetGrDb > _envGrDb ? attackCoeff : releaseCoeff;
            _envGrDb += coeff * (targetGrDb - _envGrDb);
            if (_envGrDb < 1e-5f) _envGrDb = 0f;

            if (_envGrDb > peakGr) peakGr = _envGrDb;

            float compGain = MathF.Pow(10f, -_envGrDb * 0.05f);
            float makeup = _makeupSmoother.Next(makeupTarget);
            float mix = _mixSmoother.Next(mixTarget);
            float dry = 1f - mix;

            float wetL = inL[i] * compGain * makeup;
            float wetR = inR[i] * compGain * makeup;

            outL[i] = inL[i] * dry + wetL * mix;
            outR[i] = inR[i] * dry + wetR * mix;
            grDst[i] = Math.Clamp(_envGrDb / 24.0f, 0f, 1f);
        }

        float prevGr = Volatile.Read(ref _liveGrDb);
        Volatile.Write(ref _liveGrDb, MathF.Max(peakGr, prevGr * 0.88f));
        Volatile.Write(ref _liveInputDb, Math.Clamp(peakDetDb, -60f, 6f));
        UpdateAudioMeters(output);
        UpdateCvMeter(grCvOut);
    }
}
