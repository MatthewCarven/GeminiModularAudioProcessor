using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

public sealed class EchoModule : ModuleBase
{
    public const int InAudio = 0;
    public const int InTimeCv = 1;
    public const int InFeedbackCv = 2;
    public const int InMixCv = 3;
    public const int OutAudio = 0;

    public const int ParamDelayMs = 0;
    public const int ParamFeedback = 1;
    public const int ParamPingPong = 2;
    public const int ParamDampingHz = 3;
    public const int ParamMix = 4;
    public const int ParamTimeCvDepthMs = 5;
    public const int ParamFeedbackCvDepth = 6;
    public const int ParamMixCvDepth = 7;

    private const float MaxDelayMs = 2000f;

    private FractionalDelayLine _delayL;
    private FractionalDelayLine _delayR;
    private ParameterSmoother _delaySamplesSmoother;
    private ParameterSmoother _feedbackSmoother;
    private ParameterSmoother _mixSmoother;
    private float _dampStateL;
    private float _dampStateR;

    public override string TypeId => "echo";
    public override string DisplayName => "Echo / Stereo Delay";
    public override ModuleCategory Category => ModuleCategory.Effect;
    public override bool SupportsBypass => true;

    public EchoModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InAudio, "Audio In", PortKind.Audio, PortDirection.Input, "Stereo audio input"),
                new PortDescriptor(InTimeCv, "Time CV", PortKind.Cv, PortDirection.Input, "Modulates delay time (smooth tape warble)"),
                new PortDescriptor(InFeedbackCv, "Feedback CV", PortKind.Cv, PortDirection.Input, "Modulates echo feedback amount"),
                new PortDescriptor(InMixCv, "Mix CV", PortKind.Cv, PortDirection.Input, "Modulates wet/dry mix"),
            ],
            [
                new PortDescriptor(OutAudio, "Audio Out", PortKind.Audio, PortDirection.Output, "Delayed stereo output"),
            ],
            [
                new ParameterDescriptor(ParamDelayMs, "delay_ms", "Delay Time", 1f, MaxDelayMs, 320f, "ms", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamFeedback, "feedback", "Feedback", 0f, 0.95f, 0.45f),
                new ParameterDescriptor(ParamPingPong, "ping_pong", "Ping-Pong", 0f, 1f, 0f, "", ParameterScale.Bool),
                new ParameterDescriptor(ParamDampingHz, "damping_hz", "High-Cut Damp", 500f, 20000f, 6000f, "Hz", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamMix, "mix", "Wet/Dry Mix", 0f, 1f, 0.35f),
                new ParameterDescriptor(ParamTimeCvDepthMs, "time_cv_depth_ms", "Time CV Depth", -500f, 500f, 200f, "ms"),
                new ParameterDescriptor(ParamFeedbackCvDepth, "fb_cv_depth", "FB CV Depth", -0.5f, 0.5f, 0.3f),
                new ParameterDescriptor(ParamMixCvDepth, "mix_cv_depth", "Mix CV Depth", -0.5f, 0.5f, 0.3f),
            ])
    {
        int maxSamples = (int)Math.Ceiling(SampleRate * (MaxDelayMs * 0.001 + 0.25));
        _delayL = new FractionalDelayLine(maxSamples);
        _delayR = new FractionalDelayLine(maxSamples);
        Prepare(SampleRate, BlockSize);
        Reset();
    }

    public override void Prepare(int sampleRate, int blockSize)
    {
        base.Prepare(sampleRate, blockSize);
        int maxSamples = (int)Math.Ceiling(sampleRate * (MaxDelayMs * 0.001 + 0.25));
        _delayL.Resize(maxSamples);
        _delayR.Resize(maxSamples);
        _delaySamplesSmoother.Prepare(sampleRate, 25f);
        _feedbackSmoother.Prepare(sampleRate, 10f);
        _mixSmoother.Prepare(sampleRate, 10f);
    }

    public override void Reset()
    {
        base.Reset();
        _delayL.Clear();
        _delayR.Clear();
        _dampStateL = 0f;
        _dampStateR = 0f;
        _delaySamplesSmoother.Reset(GetParameter(ParamDelayMs) * 0.001f * SampleRate);
        _feedbackSmoother.Reset(GetParameter(ParamFeedback));
        _mixSmoother.Reset(GetParameter(ParamMix));
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer input = ctx.GetAudioIn(InAudio);
        AudioBuffer output = ctx.GetAudioOut(OutAudio);

        float baseDelayMs = GetParameter(ParamDelayMs);
        float baseFb = GetParameter(ParamFeedback);
        bool pingPong = GetParameter(ParamPingPong) >= 0.5f;
        float dampHz = GetParameter(ParamDampingHz);
        float baseMix = GetParameter(ParamMix);

        float timeCvDepthMs = GetParameter(ParamTimeCvDepthMs);
        float fbCvDepth = GetParameter(ParamFeedbackCvDepth);
        float mixCvDepth = GetParameter(ParamMixCvDepth);

        float[]? timeCv = ctx.IsInputConnected(InTimeCv) ? ctx.GetCvIn(InTimeCv).Values : null;
        float[]? fbCv = ctx.IsInputConnected(InFeedbackCv) ? ctx.GetCvIn(InFeedbackCv).Values : null;
        float[]? mixCv = ctx.IsInputConnected(InMixCv) ? ctx.GetCvIn(InMixCv).Values : null;

        // 1-pole lowpass damping coefficient in feedback path
        float lpAlpha = (float)(1.0 - Math.Exp(-2.0 * Math.PI * Math.Clamp(dampHz, 200f, ctx.SampleRate * 0.45f) / ctx.SampleRate));
        float msToSamples = ctx.SampleRate * 0.001f;
        float maxSamples = _delayL.MaxDelaySamples;

        float[] srcL = input.Left;
        float[] srcR = input.Right;
        float[] dstL = output.Left;
        float[] dstR = output.Right;

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            float targetDelayMs = baseDelayMs + (timeCv is not null ? timeCv[i] * timeCvDepthMs : 0f);
            float delaySamples = _delaySamplesSmoother.Next(Math.Clamp(targetDelayMs * msToSamples, 1f, maxSamples));

            float fb = Math.Clamp(_feedbackSmoother.Next(baseFb) + (fbCv is not null ? fbCv[i] * fbCvDepth : 0f), 0f, 0.98f);
            float mix = Math.Clamp(_mixSmoother.Next(baseMix) + (mixCv is not null ? mixCv[i] * mixCvDepth : 0f), 0f, 1f);

            float delayedL = _delayL.Read(delaySamples);
            float delayedR = _delayR.Read(delaySamples);

            // High-cut damping inside feedback loop
            _dampStateL += lpAlpha * (delayedL - _dampStateL);
            _dampStateR += lpAlpha * (delayedR - _dampStateR);
            if (MathF.Abs(_dampStateL) < 1e-20f) _dampStateL = 0f;
            if (MathF.Abs(_dampStateR) < 1e-20f) _dampStateR = 0f;

            float inL = srcL[i];
            float inR = srcR[i];

            float writeL;
            float writeR;
            if (pingPong)
            {
                float monoIn = 0.5f * (inL + inR);
                writeL = AudioConstants.SoftLimit(monoIn + _dampStateR * fb, 0.92f);
                writeR = AudioConstants.SoftLimit(_dampStateL * fb, 0.92f);
            }
            else
            {
                writeL = AudioConstants.SoftLimit(inL + _dampStateL * fb, 0.92f);
                writeR = AudioConstants.SoftLimit(inR + _dampStateR * fb, 0.92f);
            }

            _delayL.Write(writeL);
            _delayR.Write(writeR);

            float dry = 1f - mix;
            dstL[i] = inL * dry + delayedL * mix;
            dstR[i] = inR * dry + delayedR * mix;
        }

        UpdateAudioMeters(output);
    }
}
