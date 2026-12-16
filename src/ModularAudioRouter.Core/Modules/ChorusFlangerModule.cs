using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

public enum ChorusMode
{
    LushChorus2Voice = 0,
    Ensemble4Voice = 1,
    JetFlanger = 2,
}

/// <summary>
/// Multi-voice Stereo Chorus &amp; Bipolar-Feedback Flanger using Cubic Hermite fractional delay lines
/// with quadrature LFO modulation and Rate/Depth/Feedback CV inputs.
/// </summary>
public sealed class ChorusFlangerModule : ModuleBase
{
    public const int InAudio = 0;
    public const int InRateCv = 1;
    public const int InDepthCv = 2;
    public const int InFeedbackCv = 3;
    public const int OutAudio = 0;

    public const int ParamMode = 0;
    public const int ParamRateHz = 1;
    public const int ParamDepthMs = 2;
    public const int ParamBaseDelayMs = 3;
    public const int ParamFeedback = 4;
    public const int ParamStereoSpread = 5;
    public const int ParamMix = 6;

    private static readonly string[] ModeLabels = ["Lush Chorus (2-V)", "Ensemble (4-V)", "Jet Flanger"];

    private FractionalDelayLine _delayL;
    private FractionalDelayLine _delayR;
    private double _lfoPhase;
    private float _fbL;
    private float _fbR;
    private ParameterSmoother _mixSmoother;

    public override string TypeId => "chorus";
    public override string DisplayName => "Chorus / Flanger";
    public override ModuleCategory Category => ModuleCategory.Effect;
    public override bool SupportsBypass => true;

    public ChorusFlangerModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InAudio, "Audio In", PortKind.Audio, PortDirection.Input, "Stereo audio input"),
                new PortDescriptor(InRateCv, "Rate CV", PortKind.Cv, PortDirection.Input, "Modulates LFO rate (+/- 2 oct)"),
                new PortDescriptor(InDepthCv, "Depth CV", PortKind.Cv, PortDirection.Input, "Modulates modulation depth"),
                new PortDescriptor(InFeedbackCv, "Feedback CV", PortKind.Cv, PortDirection.Input, "Modulates bipolar flanger/chorus feedback"),
            ],
            [
                new PortDescriptor(OutAudio, "Audio Out", PortKind.Audio, PortDirection.Output, "Modulated stereo output"),
            ],
            [
                new ParameterDescriptor(ParamMode, "mode", "Mode", 0f, 2f, 0f, "", ParameterScale.Enum, ModeLabels),
                new ParameterDescriptor(ParamRateHz, "rate_hz", "Rate", 0.05f, 10f, 0.65f, "Hz", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamDepthMs, "depth_ms", "Depth", 0.1f, 12f, 3.2f, "ms", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamBaseDelayMs, "base_delay_ms", "Center Delay", 0.5f, 25f, 9.0f, "ms", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamFeedback, "feedback", "Feedback", -0.90f, 0.90f, 0.15f),
                new ParameterDescriptor(ParamStereoSpread, "stereo_spread", "Stereo Spread", 0f, 1f, 0.85f),
                new ParameterDescriptor(ParamMix, "mix", "Wet/Dry Mix", 0f, 1f, 0.50f),
            ])
    {
        int cap = (int)Math.Ceiling(SampleRate * 0.08);
        _delayL = new FractionalDelayLine(cap);
        _delayR = new FractionalDelayLine(cap);
        Prepare(SampleRate, BlockSize);
        Reset();
    }

    public override void Prepare(int sampleRate, int blockSize)
    {
        base.Prepare(sampleRate, blockSize);
        int cap = (int)Math.Ceiling(sampleRate * 0.08);
        _delayL.Resize(cap);
        _delayR.Resize(cap);
        _mixSmoother.Prepare(sampleRate, 10f);
    }

    public override void Reset()
    {
        base.Reset();
        _delayL.Clear();
        _delayR.Clear();
        _lfoPhase = 0.0;
        _fbL = 0f;
        _fbR = 0f;
        _mixSmoother.Reset(GetParameter(ParamMix));
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer input = ctx.GetAudioIn(InAudio);
        AudioBuffer output = ctx.GetAudioOut(OutAudio);

        var mode = (ChorusMode)Math.Clamp((int)MathF.Round(GetParameter(ParamMode)), 0, 2);
        float baseRate = GetParameter(ParamRateHz);
        float baseDepthMs = GetParameter(ParamDepthMs);
        float baseDelayMs = GetParameter(ParamBaseDelayMs);
        float baseFb = GetParameter(ParamFeedback);
        float spread = Math.Clamp(GetParameter(ParamStereoSpread), 0f, 1f);
        float baseMix = GetParameter(ParamMix);

        float[]? rateCv = ctx.IsInputConnected(InRateCv) ? ctx.GetCvIn(InRateCv).Values : null;
        float[]? depthCv = ctx.IsInputConnected(InDepthCv) ? ctx.GetCvIn(InDepthCv).Values : null;
        float[]? fbCv = ctx.IsInputConnected(InFeedbackCv) ? ctx.GetCvIn(InFeedbackCv).Values : null;

        float[] srcL = input.Left;
        float[] srcR = input.Right;
        float[] dstL = output.Left;
        float[] dstR = output.Right;

        double invSr = 1.0 / ctx.SampleRate;
        float msToSamples = ctx.SampleRate * 0.001f;
        float maxDelay = _delayL.MaxDelaySamples;

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            double rate = baseRate;
            if (rateCv is not null)
            {
                rate *= Math.Pow(2.0, Math.Clamp(rateCv[i] * 2.0, -4.0, 4.0));
            }
            rate = Math.Clamp(rate, 0.02, 20.0);

            float depthMs = Math.Clamp(baseDepthMs + (depthCv is not null ? depthCv[i] * 5f : 0f), 0.05f, 15f);
            float fb = Math.Clamp(baseFb + (fbCv is not null ? fbCv[i] * 0.5f : 0f), -0.92f, 0.92f);

            // In Jet Flanger mode, tighten center delay & depth into authentic short comb-filter zone
            float centerMs = mode == ChorusMode.JetFlanger ? Math.Clamp(baseDelayMs * 0.25f, 0.5f, 5.5f) : baseDelayMs;
            float effDepth = mode == ChorusMode.JetFlanger ? Math.Min(depthMs * 0.45f, centerMs * 0.92f) : depthMs;

            double p0 = _lfoPhase * 2.0 * Math.PI;
            double phaseOffsetR = spread * Math.PI * 0.5; // Quadrature 90 deg stereo spread at full spread

            float wetL;
            float wetR;

            if (mode == ChorusMode.Ensemble4Voice)
            {
                // 4 quadrature voices per channel (Roland Dimension/Juno ensemble richness)
                float l1 = _delayL.Read(Math.Clamp((centerMs + effDepth * (float)Math.Sin(p0)) * msToSamples, 1f, maxDelay));
                float l2 = _delayL.Read(Math.Clamp((centerMs * 1.18f + effDepth * 0.85f * (float)Math.Sin(p0 + Math.PI)) * msToSamples, 1f, maxDelay));
                float r1 = _delayR.Read(Math.Clamp((centerMs + effDepth * (float)Math.Sin(p0 + phaseOffsetR)) * msToSamples, 1f, maxDelay));
                float r2 = _delayR.Read(Math.Clamp((centerMs * 1.18f + effDepth * 0.85f * (float)Math.Sin(p0 + phaseOffsetR + Math.PI)) * msToSamples, 1f, maxDelay));
                wetL = 0.5f * (l1 + l2);
                wetR = 0.5f * (r1 + r2);
            }
            else
            {
                float dL = Math.Clamp((centerMs + effDepth * (float)Math.Sin(p0)) * msToSamples, 1f, maxDelay);
                float dR = Math.Clamp((centerMs + effDepth * (float)Math.Sin(p0 + phaseOffsetR)) * msToSamples, 1f, maxDelay);
                wetL = _delayL.Read(dL);
                wetR = _delayR.Read(dR);
            }

            _fbL = AudioConstants.SoftLimit(srcL[i] + wetL * fb, 0.92f);
            _fbR = AudioConstants.SoftLimit(srcR[i] + wetR * fb, 0.92f);
            _delayL.Write(_fbL);
            _delayR.Write(_fbR);

            float mix = _mixSmoother.Next(baseMix);
            float dry = 1f - mix;
            dstL[i] = srcL[i] * dry + wetL * mix;
            dstR[i] = srcR[i] * dry + wetR * mix;

            _lfoPhase += rate * invSr;
            if (_lfoPhase >= 1.0) _lfoPhase -= Math.Floor(_lfoPhase);
        }

        UpdateAudioMeters(output);
    }
}
