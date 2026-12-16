using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

/// <summary>
/// Stereo Resonant Zero-Delay Feedback State-Variable Filter (Cytomic TPT SVF).
/// Features 1V/Oct Cutoff CV, Resonance CV, pre-filter Drive saturation,
/// simultaneous LP/BP/HP outputs, and live modulated frequency response telemetry.
/// </summary>
public sealed class SvfFilterModule : ModuleBase
{
    public const int InAudio = 0;
    public const int InCutoffCv = 1;
    public const int InResonanceCv = 2;
    public const int InDriveCv = 3;

    public const int OutMain = 0;
    public const int OutLowPass = 1;
    public const int OutBandPass = 2;
    public const int OutHighPass = 3;

    public const int ParamMode = 0;
    public const int ParamCutoffHz = 1;
    public const int ParamResonance = 2;
    public const int ParamDrive = 3;
    public const int ParamCutoffCvDepth = 4;
    public const int ParamResCvDepth = 5;

    private static readonly string[] ModeLabels = ["Low-Pass", "Band-Pass", "High-Pass", "Notch"];

    private TptSvfFilter _filterL;
    private TptSvfFilter _filterR;
    private ParameterSmoother _cutoffSmoother;
    private ParameterSmoother _resSmoother;
    private ParameterSmoother _driveSmoother;

    private float _liveCutoffHz = 1200f;
    private float _liveResonance = 0.35f;

    public override string TypeId => "svf_filter";
    public override string DisplayName => "Resonant SVF Filter";
    public override ModuleCategory Category => ModuleCategory.Effect;
    public override bool SupportsBypass => true;

    public float LiveCutoffHz => Volatile.Read(ref _liveCutoffHz);
    public float LiveResonance => Volatile.Read(ref _liveResonance);

    public SvfFilterModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InAudio, "Audio In", PortKind.Audio, PortDirection.Input, "Stereo audio input"),
                new PortDescriptor(InCutoffCv, "Cutoff CV", PortKind.Cv, PortDirection.Input, "1V/Oct filter cutoff modulation"),
                new PortDescriptor(InResonanceCv, "Res CV", PortKind.Cv, PortDirection.Input, "Resonance modulation"),
                new PortDescriptor(InDriveCv, "Drive CV", PortKind.Cv, PortDirection.Input, "Input saturation drive modulation"),
            ],
            [
                new PortDescriptor(OutMain, "Main Out", PortKind.Audio, PortDirection.Output, "Selected filter mode output (LP/BP/HP/Notch)"),
                new PortDescriptor(OutLowPass, "LP Out", PortKind.Audio, PortDirection.Output, "Simultaneous 12 dB/oct Low-Pass output"),
                new PortDescriptor(OutBandPass, "BP Out", PortKind.Audio, PortDirection.Output, "Simultaneous Band-Pass output"),
                new PortDescriptor(OutHighPass, "HP Out", PortKind.Audio, PortDirection.Output, "Simultaneous High-Pass output"),
            ],
            [
                new ParameterDescriptor(ParamMode, "mode", "Main Mode", 0f, 3f, 0f, "", ParameterScale.Enum, ModeLabels),
                new ParameterDescriptor(ParamCutoffHz, "cutoff_hz", "Cutoff", 20f, 18000f, 1200f, "Hz", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamResonance, "resonance", "Resonance", 0f, 0.98f, 0.35f),
                new ParameterDescriptor(ParamDrive, "drive", "Drive", 1f, 8f, 1f, "x"),
                new ParameterDescriptor(ParamCutoffCvDepth, "cutoff_cv_depth", "Cutoff CV Depth", -4f, 4f, 2f, "oct"),
                new ParameterDescriptor(ParamResCvDepth, "res_cv_depth", "Res CV Depth", -0.5f, 0.5f, 0.35f),
            ])
    {
        Prepare(SampleRate, BlockSize);
        Reset();
    }

    public override void Prepare(int sampleRate, int blockSize)
    {
        base.Prepare(sampleRate, blockSize);
        _cutoffSmoother.Prepare(sampleRate, 6f);
        _resSmoother.Prepare(sampleRate, 6f);
        _driveSmoother.Prepare(sampleRate, 8f);
    }

    public override void Reset()
    {
        base.Reset();
        _filterL.Reset();
        _filterR.Reset();
        _cutoffSmoother.Reset(GetParameter(ParamCutoffHz));
        _resSmoother.Reset(GetParameter(ParamResonance));
        _driveSmoother.Reset(GetParameter(ParamDrive));
        Volatile.Write(ref _liveCutoffHz, GetParameter(ParamCutoffHz));
        Volatile.Write(ref _liveResonance, GetParameter(ParamResonance));
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer input = ctx.GetAudioIn(InAudio);
        AudioBuffer outMain = ctx.GetAudioOut(OutMain);
        AudioBuffer outLp = ctx.GetAudioOut(OutLowPass);
        AudioBuffer outBp = ctx.GetAudioOut(OutBandPass);
        AudioBuffer outHp = ctx.GetAudioOut(OutHighPass);

        var mode = (SvfFilterMode)Math.Clamp((int)MathF.Round(GetParameter(ParamMode)), 0, 3);
        float baseCutoff = GetParameter(ParamCutoffHz);
        float baseRes = GetParameter(ParamResonance);
        float baseDrive = GetParameter(ParamDrive);
        float cutoffCvDepth = GetParameter(ParamCutoffCvDepth);
        float resCvDepth = GetParameter(ParamResCvDepth);

        float[]? cutoffCv = ctx.IsInputConnected(InCutoffCv) ? ctx.GetCvIn(InCutoffCv).Values : null;
        float[]? resCv = ctx.IsInputConnected(InResonanceCv) ? ctx.GetCvIn(InResonanceCv).Values : null;
        float[]? driveCv = ctx.IsInputConnected(InDriveCv) ? ctx.GetCvIn(InDriveCv).Values : null;

        float[] srcL = input.Left;
        float[] srcR = input.Right;
        double maxFreq = ctx.SampleRate * 0.45;
        float lastFc = baseCutoff;
        float lastRes = baseRes;

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            double fc = _cutoffSmoother.Next(baseCutoff);
            if (cutoffCv is not null && cutoffCvDepth != 0f)
            {
                double oct = Math.Clamp(cutoffCv[i] * cutoffCvDepth, -6.0, 6.0);
                fc *= Math.Pow(2.0, oct);
            }
            fc = Math.Clamp(fc, 16.0, maxFreq);

            double res = _resSmoother.Next(baseRes);
            if (resCv is not null && resCvDepth != 0f)
            {
                res += resCv[i] * resCvDepth;
            }
            res = Math.Clamp(res, 0.0, 0.985);

            float drv = _driveSmoother.Next(baseDrive);
            if (driveCv is not null)
            {
                drv += driveCv[i] * 3f;
            }
            drv = Math.Clamp(drv, 1f, 10f);

            _filterL.Configure(ctx.SampleRate, fc, res);
            _filterR.Configure(ctx.SampleRate, fc, res);

            float xL = drv > 1.01f ? MathF.Tanh(srcL[i] * drv) / MathF.Tanh(drv) : srcL[i];
            float xR = drv > 1.01f ? MathF.Tanh(srcR[i] * drv) / MathF.Tanh(drv) : srcR[i];

            _filterL.ProcessSample(xL, out float lpL, out float bpL, out float hpL, out float nL);
            _filterR.ProcessSample(xR, out float lpR, out float bpR, out float hpR, out float nR);

            outLp.Left[i] = lpL; outLp.Right[i] = lpR;
            outBp.Left[i] = bpL; outBp.Right[i] = bpR;
            outHp.Left[i] = hpL; outHp.Right[i] = hpR;

            (outMain.Left[i], outMain.Right[i]) = mode switch
            {
                SvfFilterMode.LowPass => (lpL, lpR),
                SvfFilterMode.BandPass => (bpL, bpR),
                SvfFilterMode.HighPass => (hpL, hpR),
                SvfFilterMode.Notch => (nL, nR),
                _ => (lpL, lpR),
            };

            lastFc = (float)fc;
            lastRes = (float)res;
        }

        Volatile.Write(ref _liveCutoffHz, lastFc);
        Volatile.Write(ref _liveResonance, lastRes);
        UpdateAudioMeters(outMain);
    }
}
