using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

/// <summary>
/// 4/6/8/12-Stage Stereo Analog All-Pass Phaser with quadrature stereo LFO,
/// bipolar resonant feedback (hollow vs lush jet sweeps), and Rate/Center/Feedback CV inputs.
/// </summary>
public sealed class PhaserModule : ModuleBase
{
    public const int MaxStages = 12;

    public const int InAudio = 0;
    public const int InRateCv = 1;
    public const int InCenterCv = 2;
    public const int InFeedbackCv = 3;
    public const int OutAudio = 0;

    public const int ParamStages = 0;
    public const int ParamRateHz = 1;
    public const int ParamCenterHz = 2;
    public const int ParamDepthOct = 3;
    public const int ParamFeedback = 4;
    public const int ParamStereoPhaseDeg = 5;
    public const int ParamMix = 6;

    private static readonly string[] StageLabels = ["4-Stage (2 Notches)", "6-Stage (3 Notches)", "8-Stage (4 Notches)", "12-Stage (6 Notches)"];
    private static readonly int[] StageCounts = [4, 6, 8, 12];

    private readonly double[] _zL = new double[MaxStages];
    private readonly double[] _zR = new double[MaxStages];
    private double _fbL;
    private double _fbR;
    private double _lfoPhase;
    private ParameterSmoother _mixSmoother;

    private float _liveFreqL = 800f;
    private float _liveFreqR = 800f;
    private int _liveStages = 6;

    public override string TypeId => "phaser";
    public override string DisplayName => "12-Stage Analog Phaser";
    public override ModuleCategory Category => ModuleCategory.Effect;
    public override bool SupportsBypass => true;

    public float LiveFreqL => Volatile.Read(ref _liveFreqL);
    public float LiveFreqR => Volatile.Read(ref _liveFreqR);
    public int LiveStages => Volatile.Read(ref _liveStages);

    public PhaserModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InAudio, "Audio In", PortKind.Audio, PortDirection.Input, "Stereo audio input"),
                new PortDescriptor(InRateCv, "Rate CV", PortKind.Cv, PortDirection.Input, "Modulates phaser LFO sweep rate (+/- 2 oct)"),
                new PortDescriptor(InCenterCv, "Center Freq CV", PortKind.Cv, PortDirection.Input, "Modulates all-pass notch center frequency (+/- 2 oct)"),
                new PortDescriptor(InFeedbackCv, "Feedback CV", PortKind.Cv, PortDirection.Input, "Modulates bipolar phaser resonance feedback"),
            ],
            [
                new PortDescriptor(OutAudio, "Audio Out", PortKind.Audio, PortDirection.Output, "Stereo phased audio output"),
            ],
            [
                new ParameterDescriptor(ParamStages, "stages", "Stages", 0f, 3f, 1f, "", ParameterScale.Enum, StageLabels),
                new ParameterDescriptor(ParamRateHz, "rate_hz", "LFO Rate", 0.03f, 12.0f, 0.45f, "Hz", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamCenterHz, "center_hz", "Center Freq", 120.0f, 4500.0f, 820.0f, "Hz", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamDepthOct, "depth_oct", "Sweep Depth", 0.0f, 3.5f, 1.85f, "oct"),
                new ParameterDescriptor(ParamFeedback, "feedback", "Feedback", -0.92f, 0.92f, 0.55f),
                new ParameterDescriptor(ParamStereoPhaseDeg, "stereo_phase", "Stereo Phase", 0.0f, 180.0f, 90.0f, "deg"),
                new ParameterDescriptor(ParamMix, "mix", "Wet/Dry Mix", 0.0f, 1.0f, 0.55f),
            ])
    {
        Prepare(SampleRate, BlockSize);
        Reset();
    }

    public override void Prepare(int sampleRate, int blockSize)
    {
        base.Prepare(sampleRate, blockSize);
        _mixSmoother.Prepare(sampleRate, 10f);
    }

    public override void Reset()
    {
        base.Reset();
        Array.Clear(_zL);
        Array.Clear(_zR);
        _fbL = 0.0;
        _fbR = 0.0;
        _lfoPhase = 0.0;
        _mixSmoother.Reset(GetParameter(ParamMix));
        float cHz = GetParameter(ParamCenterHz);
        Volatile.Write(ref _liveFreqL, cHz);
        Volatile.Write(ref _liveFreqR, cHz);
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer input = ctx.GetAudioIn(InAudio);
        AudioBuffer output = ctx.GetAudioOut(OutAudio);

        int stageIdx = Math.Clamp((int)MathF.Round(GetParameter(ParamStages)), 0, StageCounts.Length - 1);
        int stages = StageCounts[stageIdx];
        float baseRate = Math.Clamp(GetParameter(ParamRateHz), 0.03f, 12.0f);
        float baseCenter = Math.Clamp(GetParameter(ParamCenterHz), 120f, 4500f);
        float depthOct = Math.Clamp(GetParameter(ParamDepthOct), 0f, 3.5f);
        float baseFb = Math.Clamp(GetParameter(ParamFeedback), -0.92f, 0.92f);
        double stereoRad = Math.Clamp(GetParameter(ParamStereoPhaseDeg), 0f, 180f) * (Math.PI / 180.0);
        float mixTarget = Math.Clamp(GetParameter(ParamMix), 0f, 1f);

        float[]? rateCv = ctx.IsInputConnected(InRateCv) ? ctx.GetCvIn(InRateCv).Values : null;
        float[]? centerCv = ctx.IsInputConnected(InCenterCv) ? ctx.GetCvIn(InCenterCv).Values : null;
        float[]? fbCv = ctx.IsInputConnected(InFeedbackCv) ? ctx.GetCvIn(InFeedbackCv).Values : null;

        float[] srcL = input.Left;
        float[] srcR = input.Right;
        float[] dstL = output.Left;
        float[] dstR = output.Right;

        double sr = ctx.SampleRate;
        double invSr = 1.0 / sr;
        double maxFreq = sr * 0.42;
        const double twoPi = 2.0 * Math.PI;

        double lastFreqL = baseCenter;
        double lastFreqR = baseCenter;

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            double rate = baseRate;
            if (rateCv is not null)
            {
                rate *= Math.Pow(2.0, Math.Clamp(rateCv[i] * 2.0, -4.0, 4.0));
            }
            rate = Math.Clamp(rate, 0.01, 25.0);

            double centerMul = centerCv is not null ? Math.Pow(2.0, Math.Clamp(centerCv[i] * 2.0, -3.0, 3.0)) : 1.0;
            double fb = Math.Clamp(baseFb + (fbCv is not null ? fbCv[i] * 0.5 : 0.0), -0.94, 0.94);

            double pL = _lfoPhase * twoPi;
            double lfoL = Math.Sin(pL);
            double lfoR = Math.Sin(pL + stereoRad);

            double freqL = Math.Clamp(baseCenter * centerMul * Math.Pow(2.0, lfoL * depthOct * 0.5), 40.0, maxFreq);
            double freqR = Math.Clamp(baseCenter * centerMul * Math.Pow(2.0, lfoR * depthOct * 0.5), 40.0, maxFreq);
            lastFreqL = freqL;
            lastFreqR = freqR;

            // Exact 1st-order discrete all-pass coefficient a = (tan(pi*f/sr) - 1) / (tan(pi*f/sr) + 1)
            double tanL = Math.Tan(Math.PI * freqL * invSr);
            double aL = (tanL - 1.0) / (tanL + 1.0);

            double tanR = Math.Tan(Math.PI * freqR * invSr);
            double aR = (tanR - 1.0) / (tanR + 1.0);

            double xL = AudioConstants.SoftLimit((float)(srcL[i] + _fbL * fb), 1.4f);
            double xR = AudioConstants.SoftLimit((float)(srcR[i] + _fbR * fb), 1.4f);

            for (int s = 0; s < stages; s++)
            {
                double yL = aL * xL + _zL[s];
                _zL[s] = xL - aL * yL;
                if (Math.Abs(_zL[s]) < 1e-24) _zL[s] = 0.0;
                xL = yL;

                double yR = aR * xR + _zR[s];
                _zR[s] = xR - aR * yR;
                if (Math.Abs(_zR[s]) < 1e-24) _zR[s] = 0.0;
                xR = yR;
            }

            _fbL = xL;
            _fbR = xR;

            float mix = _mixSmoother.Next(mixTarget);
            float dry = 1.0f - mix;
            dstL[i] = AudioConstants.SoftLimit(srcL[i] * dry + (float)xL * mix, 0.98f);
            dstR[i] = AudioConstants.SoftLimit(srcR[i] * dry + (float)xR * mix, 0.98f);

            _lfoPhase += rate * invSr;
            if (_lfoPhase >= 1.0) _lfoPhase -= Math.Floor(_lfoPhase);
        }

        Volatile.Write(ref _liveFreqL, (float)lastFreqL);
        Volatile.Write(ref _liveFreqR, (float)lastFreqR);
        Volatile.Write(ref _liveStages, stages);
        UpdateAudioMeters(output);
    }
}
