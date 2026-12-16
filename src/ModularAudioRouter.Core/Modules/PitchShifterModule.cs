using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

/// <summary>
/// Real-time Stereo Dual-Head Hann-Windowed Granular Pitch Shifter &amp; Shimmer Harmonizer.
/// Uses two 180-degree phase-offset fractional delay readers per channel with sin^2 / cos^2
/// complementary Hann crossfading (strict unity sum = 1.0), 1V/Oct Pitch CV, Stereo MicroPitch detune,
/// and damped feedback for ascending/descending shimmer trails.
/// </summary>
public sealed class PitchShifterModule : ModuleBase
{
    public const int InAudio = 0;
    public const int InPitchCv = 1;
    public const int InMixCv = 2;
    public const int OutAudio = 0;

    public const int ParamSemitones = 0;
    public const int ParamFineCents = 1;
    public const int ParamWindowMs = 2;
    public const int ParamFeedback = 3;
    public const int ParamMix = 4;
    public const int ParamPitchCvDepth = 5;
    public const int ParamStereoDetune = 6;

    private const float MaxWindowMs = 140f;
    private const float MinDelaySamples = 4f;

    private readonly FractionalDelayLine _delayL;
    private readonly FractionalDelayLine _delayR;
    private double _phaseL;
    private double _phaseR;
    private float _fbL;
    private float _fbR;
    private float _fbLpL;
    private float _fbLpR;

    private ParameterSmoother _windowSmoother;
    private ParameterSmoother _mixSmoother;
    private ParameterSmoother _pitchSmoother;
    private float _liveSemitones;
    private float _livePhase;

    public override string TypeId => "pitch_shifter";
    public override string DisplayName => "Pitch Shifter";
    public override ModuleCategory Category => ModuleCategory.Effect;
    public override bool SupportsBypass => true;

    public float LiveSemitones => Volatile.Read(ref _liveSemitones);
    public float LivePhase => Volatile.Read(ref _livePhase);

    public PitchShifterModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InAudio, "Audio In", PortKind.Audio, PortDirection.Input, "Stereo audio input"),
                new PortDescriptor(InPitchCv, "Pitch CV (1V/Oct)", PortKind.Cv, PortDirection.Input, "Modulates pitch shift in octaves (1V = +12 semitones)"),
                new PortDescriptor(InMixCv, "Mix CV", PortKind.Cv, PortDirection.Input, "Modulates wet/dry blend"),
            ],
            [
                new PortDescriptor(OutAudio, "Audio Out", PortKind.Audio, PortDirection.Output, "Pitch-shifted / harmonized stereo output"),
            ],
            [
                new ParameterDescriptor(ParamSemitones, "semitones", "Semitones", -24.0f, 24.0f, 12.0f, "st"),
                new ParameterDescriptor(ParamFineCents, "fine_cents", "Fine Tune", -100.0f, 100.0f, 0.0f, "ct"),
                new ParameterDescriptor(ParamWindowMs, "window_ms", "Grain Window", 15.0f, 120.0f, 45.0f, "ms", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamFeedback, "feedback", "Shimmer Feedback", 0.0f, 0.75f, 0.0f),
                new ParameterDescriptor(ParamMix, "mix", "Wet/Dry Mix", 0.0f, 1.0f, 0.55f),
                new ParameterDescriptor(ParamPitchCvDepth, "pitch_cv_depth", "Pitch CV Depth", -2.0f, 2.0f, 1.0f, "oct"),
                new ParameterDescriptor(ParamStereoDetune, "stereo_detune", "Stereo Detune", 0.0f, 25.0f, 0.0f, "ct"),
            ])
    {
        int cap = (int)Math.Ceiling(SampleRate * (MaxWindowMs * 0.001 + 0.04));
        _delayL = new FractionalDelayLine(cap);
        _delayR = new FractionalDelayLine(cap);
        Prepare(SampleRate, BlockSize);
        Reset();
    }

    public override void Prepare(int sampleRate, int blockSize)
    {
        base.Prepare(sampleRate, blockSize);
        int cap = (int)Math.Ceiling(sampleRate * (MaxWindowMs * 0.001 + 0.04));
        _delayL.Resize(cap);
        _delayR.Resize(cap);
        _windowSmoother.Prepare(sampleRate, 20f);
        _mixSmoother.Prepare(sampleRate, 10f);
        _pitchSmoother.Prepare(sampleRate, 8f);
    }

    public override void Reset()
    {
        base.Reset();
        _delayL.Clear();
        _delayR.Clear();
        _phaseL = 0.0;
        _phaseR = 0.0;
        _fbL = 0f;
        _fbR = 0f;
        _fbLpL = 0f;
        _fbLpR = 0f;
        _windowSmoother.Reset(GetParameter(ParamWindowMs));
        _mixSmoother.Reset(GetParameter(ParamMix));
        float initialSemi = GetParameter(ParamSemitones) + GetParameter(ParamFineCents) * 0.01f;
        _pitchSmoother.Reset(initialSemi);
        Volatile.Write(ref _liveSemitones, initialSemi);
        Volatile.Write(ref _livePhase, 0f);
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer input = ctx.GetAudioIn(InAudio);
        AudioBuffer output = ctx.GetAudioOut(OutAudio);

        float baseSemi = GetParameter(ParamSemitones) + GetParameter(ParamFineCents) * 0.01f;
        float windowMsTarget = Math.Clamp(GetParameter(ParamWindowMs), 15.0f, 120.0f);
        float feedback = Math.Clamp(GetParameter(ParamFeedback), 0.0f, 0.75f);
        float baseMix = Math.Clamp(GetParameter(ParamMix), 0.0f, 1.0f);
        float pitchCvDepth = GetParameter(ParamPitchCvDepth);
        float stereoDetuneSemi = Math.Clamp(GetParameter(ParamStereoDetune), 0.0f, 25.0f) * 0.01f;

        float[]? pitchCv = ctx.IsInputConnected(InPitchCv) ? ctx.GetCvIn(InPitchCv).Values : null;
        float[]? mixCv = ctx.IsInputConnected(InMixCv) ? ctx.GetCvIn(InMixCv).Values : null;

        float[] srcL = input.Left;
        float[] srcR = input.Right;
        float[] dstL = output.Left;
        float[] dstR = output.Right;

        float msToSamples = ctx.SampleRate * 0.001f;
        float maxDelay = _delayL.MaxDelaySamples;
        // Gentle 11 kHz damping on shimmer feedback prevents harsh Nyquist aliasing buildup
        float fbLpCoeff = 1.0f - MathF.Exp(-2.0f * MathF.PI * 11000f / ctx.SampleRate);

        float lastSemi = baseSemi;

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            float targetSemi = baseSemi + (pitchCv is not null ? pitchCv[i] * pitchCvDepth * 12.0f : 0f);
            targetSemi = Math.Clamp(targetSemi, -36.0f, 36.0f);
            float smoothSemi = _pitchSmoother.Next(targetSemi);
            lastSemi = smoothSemi;

            float winSamples = Math.Clamp(_windowSmoother.Next(windowMsTarget) * msToSamples, 64f, maxDelay - MinDelaySamples - 4f);

            // Compute L and R pitch ratios (identical when stereoDetuneSemi == 0)
            double ratioL = Math.Pow(2.0, (smoothSemi - stereoDetuneSemi) / 12.0);
            double ratioR = stereoDetuneSemi > 1e-5f
                ? Math.Pow(2.0, (smoothSemi + stereoDetuneSemi) / 12.0)
                : ratioL;

            // Read dual 180-degree Hann-windowed heads for Left channel
            double pLA = _phaseL;
            double pLB = pLA + 0.5;
            if (pLB >= 1.0) pLB -= 1.0;

            float sL = (float)Math.Sin(Math.PI * pLA);
            float wLA = sL * sL; // sin^2(pi*pA)
            float wLB = 1.0f - wLA; // cos^2(pi*pA) = sin^2(pi*(pA+0.5))

            float dLA = Math.Clamp(MinDelaySamples + (float)(pLA * winSamples), 1f, maxDelay);
            float dLB = Math.Clamp(MinDelaySamples + (float)(pLB * winSamples), 1f, maxDelay);
            float wetL = _delayL.Read(dLA) * wLA + _delayL.Read(dLB) * wLB;

            // Read dual 180-degree Hann-windowed heads for Right channel
            float wetR;
            if (stereoDetuneSemi <= 1e-5f)
            {
                wetR = _delayR.Read(dLA) * wLA + _delayR.Read(dLB) * wLB;
                _phaseR = _phaseL;
            }
            else
            {
                double pRA = _phaseR;
                double pRB = pRA + 0.5;
                if (pRB >= 1.0) pRB -= 1.0;

                float sR = (float)Math.Sin(Math.PI * pRA);
                float wRA = sR * sR;
                float wRB = 1.0f - wRA;

                float dRA = Math.Clamp(MinDelaySamples + (float)(pRA * winSamples), 1f, maxDelay);
                float dRB = Math.Clamp(MinDelaySamples + (float)(pRB * winSamples), 1f, maxDelay);
                wetR = _delayR.Read(dRA) * wRA + _delayR.Read(dRB) * wRB;
            }

            // Write dry input + soft-limited damped shimmer feedback into delay lines
            float inL = srcL[i];
            float inR = srcR[i];
            if (feedback > 1e-4f)
            {
                _fbLpL += fbLpCoeff * (wetL - _fbLpL);
                _fbLpR += fbLpCoeff * (wetR - _fbLpR);
                _fbL = AudioConstants.SoftLimit(inL + _fbLpL * feedback, 0.94f);
                _fbR = AudioConstants.SoftLimit(inR + _fbLpR * feedback, 0.94f);
            }
            else
            {
                _fbL = inL;
                _fbR = inR;
                _fbLpL = 0f;
                _fbLpR = 0f;
            }

            _delayL.Write(_fbL);
            _delayR.Write(_fbR);

            // Advance head phases by (1 - R) / winSamples so delay drifts at rate (1 - R) -> playback rate R
            double stepL = (1.0 - ratioL) / winSamples;
            _phaseL += stepL;
            _phaseL -= Math.Floor(_phaseL);

            if (stereoDetuneSemi > 1e-5f)
            {
                double stepR = (1.0 - ratioR) / winSamples;
                _phaseR += stepR;
                _phaseR -= Math.Floor(_phaseR);
            }
            else
            {
                _phaseR = _phaseL;
            }

            float targetMix = Math.Clamp(baseMix + (mixCv is not null ? mixCv[i] * 0.5f : 0f), 0f, 1f);
            float mix = _mixSmoother.Next(targetMix);
            float dry = 1f - mix;
            dstL[i] = inL * dry + wetL * mix;
            dstR[i] = inR * dry + wetR * mix;
        }

        Volatile.Write(ref _liveSemitones, lastSemi);
        Volatile.Write(ref _livePhase, (float)_phaseL);
        UpdateAudioMeters(output);
    }
}
