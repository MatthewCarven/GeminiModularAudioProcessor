using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

public enum LfoWaveform
{
    Sine = 0,
    Triangle = 1,
    SawUp = 2,
    SawDown = 3,
    Square = 4,
    SampleAndHold = 5,
}

public sealed class LfoModule : ModuleBase
{
    public const int InRateCv = 0;
    public const int InDepthCv = 1;
    public const int OutCv = 0;
    public const int OutInvCv = 1;

    public const int ParamWaveform = 0;
    public const int ParamRateHz = 1;
    public const int ParamDepth = 2;
    public const int ParamPolarity = 3;
    public const int ParamRateCvDepth = 4;
    public const int ParamPhaseDeg = 5;

    private static readonly string[] WaveformLabels = ["Sine", "Triangle", "Saw Up", "Saw Down", "Square", "Sample & Hold"];
    private static readonly string[] PolarityLabels = ["Bipolar [-1,+1]", "Unipolar [0,+1]"];

    private double _phase;
    private float _heldSample;
    private FastXorShiftRandom _rng;
    private ParameterSmoother _rateSmoother;
    private ParameterSmoother _depthSmoother;

    public override string TypeId => "lfo";
    public override string DisplayName => "LFO";
    public override ModuleCategory Category => ModuleCategory.Cv;

    public LfoModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InRateCv, "Rate CV", PortKind.Cv, PortDirection.Input, "Modulates LFO rate in octaves"),
                new PortDescriptor(InDepthCv, "Depth CV", PortKind.Cv, PortDirection.Input, "Scales LFO output amplitude"),
            ],
            [
                new PortDescriptor(OutCv, "CV Out", PortKind.Cv, PortDirection.Output, "Primary control voltage output"),
                new PortDescriptor(OutInvCv, "Inv CV Out", PortKind.Cv, PortDirection.Output, "Inverted control voltage output"),
            ],
            [
                new ParameterDescriptor(ParamWaveform, "waveform", "Shape", 0f, 5f, 0f, "", ParameterScale.Enum, WaveformLabels),
                new ParameterDescriptor(ParamRateHz, "rate_hz", "Rate", 0.02f, 40f, 1.5f, "Hz", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamDepth, "depth", "Depth", 0f, 1f, 1f),
                new ParameterDescriptor(ParamPolarity, "polarity", "Polarity", 0f, 1f, 0f, "", ParameterScale.Enum, PolarityLabels),
                new ParameterDescriptor(ParamRateCvDepth, "rate_cv_depth", "Rate CV Depth", -4f, 4f, 1f, "oct"),
                new ParameterDescriptor(ParamPhaseDeg, "phase_deg", "Phase Offset", 0f, 360f, 0f, "deg"),
            ])
    {
        _rng = new FastXorShiftRandom((uint)(0x51F15E11u ^ (id * 1664525u)));
        _heldSample = _rng.NextBipolar();
        Prepare(SampleRate, BlockSize);
        Reset();
    }

    public override void Prepare(int sampleRate, int blockSize)
    {
        base.Prepare(sampleRate, blockSize);
        _rateSmoother.Prepare(sampleRate, 8f);
        _depthSmoother.Prepare(sampleRate, 8f);
    }

    public override void Reset()
    {
        base.Reset();
        _phase = 0.0;
        _heldSample = _rng.NextBipolar();
        _rateSmoother.Reset(GetParameter(ParamRateHz));
        _depthSmoother.Reset(GetParameter(ParamDepth));
    }

    public override void Process(in ProcessContext ctx)
    {
        CvBuffer cvOut = ctx.GetCvOut(OutCv);
        CvBuffer invOut = ctx.GetCvOut(OutInvCv);

        var shape = (LfoWaveform)Math.Clamp((int)MathF.Round(GetParameter(ParamWaveform)), 0, 5);
        float rateTarget = GetParameter(ParamRateHz);
        float depthTarget = GetParameter(ParamDepth);
        bool unipolar = GetParameter(ParamPolarity) >= 0.5f;
        float rateCvDepth = GetParameter(ParamRateCvDepth);
        double phaseOffset = GetParameter(ParamPhaseDeg) / 360.0;

        float[]? rateCv = ctx.IsInputConnected(InRateCv) ? ctx.GetCvIn(InRateCv).Values : null;
        float[]? depthCv = ctx.IsInputConnected(InDepthCv) ? ctx.GetCvIn(InDepthCv).Values : null;

        float[] dst = cvOut.Values;
        float[] inv = invOut.Values;
        double invSr = 1.0 / ctx.SampleRate;

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            double rate = _rateSmoother.Next(rateTarget);
            if (rateCv is not null && rateCvDepth != 0f)
            {
                double oct = Math.Clamp(rateCv[i] * rateCvDepth, -6.0, 6.0);
                rate *= Math.Pow(2.0, oct);
            }
            rate = Math.Clamp(rate, 0.005, 80.0);

            double p = _phase + phaseOffset;
            if (p >= 1.0) p -= Math.Floor(p);

            float raw = shape switch
            {
                LfoWaveform.Sine => (float)Math.Sin(2.0 * Math.PI * p),
                LfoWaveform.Triangle => PolyBlep.Triangle(p),
                LfoWaveform.SawUp => (float)(2.0 * p - 1.0),
                LfoWaveform.SawDown => (float)(1.0 - 2.0 * p),
                LfoWaveform.Square => p < 0.5 ? 1f : -1f,
                LfoWaveform.SampleAndHold => _heldSample,
                _ => 0f,
            };

            float depth = _depthSmoother.Next(depthTarget);
            if (depthCv is not null)
            {
                depth *= Math.Clamp(depthCv[i], -2f, 2f);
            }

            float val;
            float invVal;
            if (unipolar)
            {
                float uni = (raw * 0.5f + 0.5f) * depth;
                val = uni;
                invVal = Math.Clamp(depth, 0f, 2f) - uni;
            }
            else
            {
                val = raw * depth;
                invVal = -val;
            }

            dst[i] = val;
            inv[i] = invVal;

            _phase += rate * invSr;
            if (_phase >= 1.0)
            {
                _phase -= Math.Floor(_phase);
                _heldSample = _rng.NextBipolar();
            }
        }

        UpdateCvMeter(cvOut);
    }
}
