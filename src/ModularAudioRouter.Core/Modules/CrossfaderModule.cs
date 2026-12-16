using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

public enum CrossfadeCurve
{
    EqualPower = 0,
    Linear = 1,
    FastCut = 2,
}

/// <summary>
/// CV-Controllable Stereo Audio &amp; CV A/B Crossfader / Morph module.
/// Blends smoothly between Audio A/B (and CV A/B) manually or via Morph CV (LFO/ADSR/Env Follower).
/// </summary>
public sealed class CrossfaderModule : ModuleBase
{
    public const int InAudioA = 0;
    public const int InAudioB = 1;
    public const int InCvA = 2;
    public const int InCvB = 3;
    public const int InMorphCv = 4;

    public const int OutAudio = 0;
    public const int OutCv = 1;

    public const int ParamPosition = 0;
    public const int ParamCurve = 1;
    public const int ParamMorphCvDepth = 2;

    private static readonly string[] CurveLabels = ["Equal Power", "Linear", "Fast DJ Cut"];

    private ParameterSmoother _posSmoother;
    private float _livePosition = 0.5f;

    public override string TypeId => "crossfader";
    public override string DisplayName => "A/B Crossfader";
    public override ModuleCategory Category => ModuleCategory.Utility;

    public float LivePosition => Volatile.Read(ref _livePosition);

    public CrossfaderModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InAudioA, "Audio A In", PortKind.Audio, PortDirection.Input, "Stereo audio source A (position = 0)"),
                new PortDescriptor(InAudioB, "Audio B In", PortKind.Audio, PortDirection.Input, "Stereo audio source B (position = 1)"),
                new PortDescriptor(InCvA, "CV A In", PortKind.Cv, PortDirection.Input, "Optional CV source A"),
                new PortDescriptor(InCvB, "CV B In", PortKind.Cv, PortDirection.Input, "Optional CV source B"),
                new PortDescriptor(InMorphCv, "Morph CV", PortKind.Cv, PortDirection.Input, "Modulates A <-> B blend position"),
            ],
            [
                new PortDescriptor(OutAudio, "Audio Out", PortKind.Audio, PortDirection.Output, "Crossfaded stereo audio output"),
                new PortDescriptor(OutCv, "CV Out", PortKind.Cv, PortDirection.Output, "Crossfaded CV output"),
            ],
            [
                new ParameterDescriptor(ParamPosition, "position", "A <-> B", 0f, 1f, 0.5f),
                new ParameterDescriptor(ParamCurve, "curve", "Law", 0f, 2f, 0f, "", ParameterScale.Enum, CurveLabels),
                new ParameterDescriptor(ParamMorphCvDepth, "morph_cv_depth", "Morph CV Depth", -1f, 1f, 0.5f),
            ])
    {
        Prepare(SampleRate, BlockSize);
        Reset();
    }

    public override void Prepare(int sampleRate, int blockSize)
    {
        base.Prepare(sampleRate, blockSize);
        _posSmoother.Prepare(sampleRate, 8f);
    }

    public override void Reset()
    {
        base.Reset();
        _posSmoother.Reset(GetParameter(ParamPosition));
        Volatile.Write(ref _livePosition, GetParameter(ParamPosition));
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer aIn = ctx.GetAudioIn(InAudioA);
        AudioBuffer bIn = ctx.GetAudioIn(InAudioB);
        CvBuffer cvA = ctx.GetCvIn(InCvA);
        CvBuffer cvB = ctx.GetCvIn(InCvB);
        AudioBuffer audioOut = ctx.GetAudioOut(OutAudio);
        CvBuffer cvOut = ctx.GetCvOut(OutCv);

        float basePos = GetParameter(ParamPosition);
        var curve = (CrossfadeCurve)Math.Clamp((int)MathF.Round(GetParameter(ParamCurve)), 0, 2);
        float cvDepth = GetParameter(ParamMorphCvDepth);
        float[]? morphCv = ctx.IsInputConnected(InMorphCv) ? ctx.GetCvIn(InMorphCv).Values : null;

        float[] aL = aIn.Left; float[] aR = aIn.Right;
        float[] bL = bIn.Left; float[] bR = bIn.Right;
        float[] oL = audioOut.Left; float[] oR = audioOut.Right;
        float[] ca = cvA.Values; float[] cb = cvB.Values; float[] co = cvOut.Values;

        float lastPos = basePos;

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            float p = _posSmoother.Next(basePos);
            if (morphCv is not null && cvDepth != 0f)
            {
                p += morphCv[i] * cvDepth;
            }
            p = Math.Clamp(p, 0f, 1f);
            lastPos = p;

            float gA;
            float gB;
            switch (curve)
            {
                case CrossfadeCurve.EqualPower:
                    gA = MathF.Cos(p * (MathF.PI * 0.5f));
                    gB = MathF.Sin(p * (MathF.PI * 0.5f));
                    break;
                case CrossfadeCurve.FastCut:
                {
                    // S-curve sharp cut near center
                    float s = Math.Clamp((p - 0.5f) * 3.5f + 0.5f, 0f, 1f);
                    gA = 1f - s;
                    gB = s;
                    break;
                }
                default:
                    gA = 1f - p;
                    gB = p;
                    break;
            }

            oL[i] = aL[i] * gA + bL[i] * gB;
            oR[i] = aR[i] * gA + bR[i] * gB;
            co[i] = ca[i] * (1f - p) + cb[i] * p;
        }

        Volatile.Write(ref _livePosition, lastPos);
        UpdateAudioMeters(audioOut);
        UpdateCvMeter(cvOut);
    }
}
