using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

public enum AutoPanShape
{
    Sine = 0,
    Triangle = 1,
    Saw = 2,
    Square = 3,
    SmoothRandom = 4,
}

/// <summary>
/// Stereo Auto-Panner, Tremolo &amp; Haas Psychoacoustic Spatializer.
/// Sweeps constant-power stereo panning via 5 LFO shapes + Pan/Rate CV, and adds an
/// optional Haas arrival-time delay (-25..+25 ms) with mono-safe sub-bass protection.
/// </summary>
public sealed class SpatialPannerModule : ModuleBase
{
    public const int InAudio = 0;
    public const int InPanCv = 1;
    public const int InRateCv = 2;
    public const int OutAudio = 0;

    public const int ParamShape = 0;
    public const int ParamRateHz = 1;
    public const int ParamDepth = 2;
    public const int ParamStereoPhaseDeg = 3;
    public const int ParamHaasMs = 4;
    public const int ParamHaasBassSafeHz = 5;
    public const int ParamMix = 6;

    private static readonly string[] ShapeLabels = ["Sine", "Triangle", "Sawtooth", "Square", "Smooth Random"];
    private const double ButterworthRes = 1.0 - 0.7071067811865475;

    private readonly FractionalDelayLine _haasDelayL;
    private readonly FractionalDelayLine _haasDelayR;
    private TptSvfFilter _bassSplitL;
    private TptSvfFilter _bassSplitR;
    private float _cachedBassHz = -1f;

    private double _lfoPhase;
    private float _randPrev;
    private float _randNext;
    private FastXorShiftRandom _rng;
    private ParameterSmoother _haasSmoother;
    private ParameterSmoother _mixSmoother;

    private float _livePan;
    private float _liveGainL = 1f;
    private float _liveGainR = 1f;

    public override string TypeId => "spatial_panner";
    public override string DisplayName => "Auto-Panner & Haas";
    public override ModuleCategory Category => ModuleCategory.Effect;
    public override bool SupportsBypass => true;

    public float LivePan => Volatile.Read(ref _livePan);
    public float LiveGainL => Volatile.Read(ref _liveGainL);
    public float LiveGainR => Volatile.Read(ref _liveGainR);

    public SpatialPannerModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InAudio, "Audio In", PortKind.Audio, PortDirection.Input, "Stereo audio input"),
                new PortDescriptor(InPanCv, "Pan CV", PortKind.Cv, PortDirection.Input, "External bipolar pan modulation (-1 Left .. +1 Right)"),
                new PortDescriptor(InRateCv, "Rate CV", PortKind.Cv, PortDirection.Input, "Modulates auto-pan LFO rate (+/- 2 oct)"),
            ],
            [
                new PortDescriptor(OutAudio, "Audio Out", PortKind.Audio, PortDirection.Output, "Auto-panned & Haas-widened stereo output"),
            ],
            [
                new ParameterDescriptor(ParamShape, "shape", "LFO Shape", 0f, 4f, 0f, "", ParameterScale.Enum, ShapeLabels),
                new ParameterDescriptor(ParamRateHz, "rate_hz", "Pan Rate", 0.05f, 20.0f, 1.2f, "Hz", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamDepth, "depth", "Pan Depth", 0.0f, 1.0f, 0.70f),
                new ParameterDescriptor(ParamStereoPhaseDeg, "stereo_phase", "L/R Phase (Pan->Trem)", 0.0f, 180.0f, 180.0f, "deg"),
                new ParameterDescriptor(ParamHaasMs, "haas_ms", "Haas Delay (L/R)", -25.0f, 25.0f, 0.0f, "ms"),
                new ParameterDescriptor(ParamHaasBassSafeHz, "haas_bass_hz", "Bass Anchor Below", 20.0f, 600.0f, 140.0f, "Hz", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamMix, "mix", "Wet/Dry Mix", 0.0f, 1.0f, 1.0f),
            ])
    {
        _rng = new FastXorShiftRandom((uint)(0x9E3779B9u ^ (id * 2246822519u)));
        int cap = (int)Math.Ceiling(SampleRate * 0.04);
        _haasDelayL = new FractionalDelayLine(cap);
        _haasDelayR = new FractionalDelayLine(cap);
        Prepare(SampleRate, BlockSize);
        Reset();
    }

    public override void Prepare(int sampleRate, int blockSize)
    {
        base.Prepare(sampleRate, blockSize);
        int cap = (int)Math.Ceiling(sampleRate * 0.04);
        _haasDelayL.Resize(cap);
        _haasDelayR.Resize(cap);
        _haasSmoother.Prepare(sampleRate, 18f);
        _mixSmoother.Prepare(sampleRate, 10f);
        _cachedBassHz = -1f;
    }

    public override void Reset()
    {
        base.Reset();
        _haasDelayL.Clear();
        _haasDelayR.Clear();
        _bassSplitL.Reset();
        _bassSplitR.Reset();
        _cachedBassHz = -1f;
        _lfoPhase = 0.0;
        _randPrev = 0f;
        _randNext = _rng.NextBipolar();
        _haasSmoother.Reset(GetParameter(ParamHaasMs));
        _mixSmoother.Reset(GetParameter(ParamMix));
        Volatile.Write(ref _livePan, 0f);
        Volatile.Write(ref _liveGainL, 1f);
        Volatile.Write(ref _liveGainR, 1f);
    }

    private float EvalLfo(AutoPanShape shape, double phase)
    {
        double p = phase - Math.Floor(phase);
        return shape switch
        {
            AutoPanShape.Sine => (float)Math.Sin(p * 2.0 * Math.PI),
            AutoPanShape.Triangle => (float)(1.0 - 4.0 * Math.Abs(p - 0.5)),
            AutoPanShape.Saw => (float)(2.0 * p - 1.0),
            AutoPanShape.Square => p < 0.5 ? 1.0f : -1.0f,
            AutoPanShape.SmoothRandom => _randPrev + (_randNext - _randPrev) * (float)(p * p * (3.0 - 2.0 * p)),
            _ => (float)Math.Sin(p * 2.0 * Math.PI),
        };
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer input = ctx.GetAudioIn(InAudio);
        AudioBuffer output = ctx.GetAudioOut(OutAudio);

        var shape = (AutoPanShape)Math.Clamp((int)MathF.Round(GetParameter(ParamShape)), 0, 4);
        float baseRate = Math.Clamp(GetParameter(ParamRateHz), 0.05f, 20.0f);
        float depth = Math.Clamp(GetParameter(ParamDepth), 0f, 1f);
        double phaseOffsetCycles = Math.Clamp(GetParameter(ParamStereoPhaseDeg), 0f, 180f) / 360.0;
        float haasTargetMs = Math.Clamp(GetParameter(ParamHaasMs), -25f, 25f);
        float bassHz = Math.Clamp(GetParameter(ParamHaasBassSafeHz), 20f, 600f);
        float mixTarget = Math.Clamp(GetParameter(ParamMix), 0f, 1f);

        bool bassSafe = bassHz > 21.0f;
        if (bassSafe && MathF.Abs(bassHz - _cachedBassHz) > 0.25f)
        {
            _bassSplitL.Configure(ctx.SampleRate, bassHz, ButterworthRes);
            _bassSplitR.Configure(ctx.SampleRate, bassHz, ButterworthRes);
            _cachedBassHz = bassHz;
        }

        float[]? panCv = ctx.IsInputConnected(InPanCv) ? ctx.GetCvIn(InPanCv).Values : null;
        float[]? rateCv = ctx.IsInputConnected(InRateCv) ? ctx.GetCvIn(InRateCv).Values : null;

        float[] srcL = input.Left, srcR = input.Right;
        float[] dstL = output.Left, dstR = output.Right;

        double invSr = 1.0 / ctx.SampleRate;
        float msToSamples = ctx.SampleRate * 0.001f;
        float maxDelay = _haasDelayL.MaxDelaySamples;

        float lastPan = 0f;
        float lastGL = 1f;
        float lastGR = 1f;

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            double rate = baseRate;
            if (rateCv is not null)
            {
                rate *= Math.Pow(2.0, Math.Clamp(rateCv[i] * 2.0, -4.0, 4.0));
            }
            rate = Math.Clamp(rate, 0.02, 40.0);

            float inL = srcL[i];
            float inR = srcR[i];

            // 1. Optional Haas arrival-time spatial delay (negative delays Left, positive delays Right)
            //    Splits sub-bass below bassHz so low-end stays mono-safe and punchy in the center!
            float haasMs = _haasSmoother.Next(haasTargetMs);
            float hL = inL;
            float hR = inR;

            if (MathF.Abs(haasMs) > 0.02f)
            {
                float lowL = 0f, lowR = 0f;
                float hiL = inL, hiR = inR;
                if (bassSafe)
                {
                    _bassSplitL.ProcessSample(inL, out lowL, out _, out hiL, out _);
                    _bassSplitR.ProcessSample(inR, out lowR, out _, out hiR, out _);
                }

                float delSamplesL = haasMs < 0f ? Math.Clamp(-haasMs * msToSamples, 1f, maxDelay) : 1f;
                float delSamplesR = haasMs > 0f ? Math.Clamp(haasMs * msToSamples, 1f, maxDelay) : 1f;

                float dHiL = haasMs < 0f ? _haasDelayL.Read(delSamplesL) : hiL;
                float dHiR = haasMs > 0f ? _haasDelayR.Read(delSamplesR) : hiR;
                _haasDelayL.Write(hiL);
                _haasDelayR.Write(hiR);

                hL = lowL + dHiL;
                hR = lowR + dHiR;
            }
            else
            {
                _haasDelayL.Write(inL);
                _haasDelayR.Write(inR);
            }

            // 2. Stereo Auto-Pan / Stereo Tremolo modulation (180 deg = classic opposite-channel auto-pan, 0 deg = stereo tremolo!)
            float modL = EvalLfo(shape, _lfoPhase);
            float modR = EvalLfo(shape, _lfoPhase + phaseOffsetCycles);
            float cvPan = panCv is not null ? Math.Clamp(panCv[i], -1f, 1f) : 0f;

            // Convert LFO modulation to smooth unipolar amplitude envelopes per channel
            float gL = 1.0f - depth * 0.5f * (1.0f - modL);
            float gR = 1.0f - depth * 0.5f * (1.0f - modR);

            // Apply optional external Pan CV via constant-power law
            if (MathF.Abs(cvPan) > 1e-4f)
            {
                float angle = (cvPan + 1.0f) * 0.25f * MathF.PI;
                gL *= MathF.Cos(angle) * 1.41421356f;
                gR *= MathF.Sin(angle) * 1.41421356f;
            }

            float wetL = hL * gL;
            float wetR = hR * gR;

            float mix = _mixSmoother.Next(mixTarget);
            float dry = 1.0f - mix;
            dstL[i] = AudioConstants.SoftLimit(inL * dry + wetL * mix, 0.98f);
            dstR[i] = AudioConstants.SoftLimit(inR * dry + wetR * mix, 0.98f);

            lastGL = gL;
            lastGR = gR;
            float gSum = gL + gR;
            lastPan = gSum > 1e-4f ? Math.Clamp((gR - gL) / gSum, -1f, 1f) : 0f;

            _lfoPhase += rate * invSr;
            if (_lfoPhase >= 1.0)
            {
                _lfoPhase -= Math.Floor(_lfoPhase);
                _randPrev = _randNext;
                _randNext = _rng.NextBipolar();
            }
        }

        Volatile.Write(ref _livePan, lastPan);
        Volatile.Write(ref _liveGainL, lastGL);
        Volatile.Write(ref _liveGainR, lastGR);
        UpdateAudioMeters(output);
    }
}
