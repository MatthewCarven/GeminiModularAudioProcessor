using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

public enum CvMathOperation
{
    Add = 0,
    Subtract = 1,
    Multiply = 2,
    Min = 3,
    Max = 4,
}

public enum CvClampMode
{
    None = 0,
    Bipolar = 1,
    Unipolar = 2,
}

/// <summary>
/// Dual-function CV toolbox:
/// (1) Envelope Follower extracting smooth [0, 1] CV from any stereo Audio In;
/// (2) CV Math / Attenuverter combining CV In A &amp; CV In B with scale, offset, and clamping.
/// </summary>
public sealed class CvUtilityModule : ModuleBase
{
    public const int InAudio = 0;
    public const int InCvA = 1;
    public const int InCvB = 2;

    public const int OutEnvCv = 0;
    public const int OutMathCv = 1;

    public const int ParamAttackMs = 0;
    public const int ParamReleaseMs = 1;
    public const int ParamEnvGain = 2;
    public const int ParamMathOp = 3;
    public const int ParamScale = 4;
    public const int ParamOffset = 5;
    public const int ParamClamp = 6;

    private static readonly string[] MathOpLabels = ["A + B", "A - B", "A * B", "Min(A, B)", "Max(A, B)"];
    private static readonly string[] ClampLabels = ["None", "Bipolar [-1,+1]", "Unipolar [0,+1]"];

    private float _envState;

    public override string TypeId => "cv_utility";
    public override string DisplayName => "Env Follower & CV Math";
    public override ModuleCategory Category => ModuleCategory.Cv;

    public CvUtilityModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InAudio, "Audio In", PortKind.Audio, PortDirection.Input, "Audio signal for Envelope Follower"),
                new PortDescriptor(InCvA, "CV In A", PortKind.Cv, PortDirection.Input, "Primary CV input for Attenuverter/Math"),
                new PortDescriptor(InCvB, "CV In B", PortKind.Cv, PortDirection.Input, "Secondary CV input for Math operations"),
            ],
            [
                new PortDescriptor(OutEnvCv, "Env CV Out", PortKind.Cv, PortDirection.Output, "Unipolar [0, 1] envelope follower CV"),
                new PortDescriptor(OutMathCv, "Math CV Out", PortKind.Cv, PortDirection.Output, "Scaled/offset combined CV output"),
            ],
            [
                new ParameterDescriptor(ParamAttackMs, "env_attack_ms", "Env Attack", 1f, 500f, 12f, "ms", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamReleaseMs, "env_release_ms", "Env Release", 5f, 2000f, 150f, "ms", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamEnvGain, "env_gain", "Env Sensitivity", 0.1f, 10f, 2.5f, "x"),
                new ParameterDescriptor(ParamMathOp, "math_op", "CV Operation", 0f, 4f, 0f, "", ParameterScale.Enum, MathOpLabels),
                new ParameterDescriptor(ParamScale, "scale", "Attenuverter", -2f, 2f, 1f, "x"),
                new ParameterDescriptor(ParamOffset, "offset", "DC Offset", -1f, 1f, 0f),
                new ParameterDescriptor(ParamClamp, "clamp", "Output Clamp", 0f, 2f, 0f, "", ParameterScale.Enum, ClampLabels),
            ])
    { }

    public override void Reset()
    {
        base.Reset();
        _envState = 0f;
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer audioIn = ctx.GetAudioIn(InAudio);
        CvBuffer cvA = ctx.GetCvIn(InCvA);
        CvBuffer cvB = ctx.GetCvIn(InCvB);
        CvBuffer envOut = ctx.GetCvOut(OutEnvCv);
        CvBuffer mathOut = ctx.GetCvOut(OutMathCv);

        float attackMs = GetParameter(ParamAttackMs);
        float releaseMs = GetParameter(ParamReleaseMs);
        float envGain = GetParameter(ParamEnvGain);
        var op = (CvMathOperation)Math.Clamp((int)MathF.Round(GetParameter(ParamMathOp)), 0, 4);
        float scale = GetParameter(ParamScale);
        float offset = GetParameter(ParamOffset);
        var clamp = (CvClampMode)Math.Clamp((int)MathF.Round(GetParameter(ParamClamp)), 0, 2);

        float attackCoeff = (float)(1.0 - Math.Exp(-1.0 / Math.Max(1.0, ctx.SampleRate * (attackMs * 0.001))));
        float releaseCoeff = (float)(1.0 - Math.Exp(-1.0 / Math.Max(1.0, ctx.SampleRate * (releaseMs * 0.001))));

        float[] inL = audioIn.Left;
        float[] inR = audioIn.Right;
        float[] aVals = cvA.Values;
        float[] bVals = cvB.Values;
        float[] envDst = envOut.Values;
        float[] mathDst = mathOut.Values;

        bool hasB = ctx.IsInputConnected(InCvB);

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            // 1. Envelope Follower
            float rect = 0.5f * (MathF.Abs(inL[i]) + MathF.Abs(inR[i]));
            float coeff = rect > _envState ? attackCoeff : releaseCoeff;
            _envState += coeff * (rect - _envState);
            if (_envState < 1e-18f) _envState = 0f;
            envDst[i] = Math.Clamp(_envState * envGain, 0f, 1f);

            // 2. CV Math / Attenuverter
            float a = aVals[i];
            float b = hasB ? bVals[i] : 0f;
            float combined = op switch
            {
                CvMathOperation.Add => a + b,
                CvMathOperation.Subtract => a - b,
                CvMathOperation.Multiply => hasB ? a * b : a,
                CvMathOperation.Min => hasB ? MathF.Min(a, b) : a,
                CvMathOperation.Max => hasB ? MathF.Max(a, b) : a,
                _ => a,
            };

            float result = combined * scale + offset;
            if (clamp == CvClampMode.Bipolar)
            {
                result = Math.Clamp(result, -1f, 1f);
            }
            else if (clamp == CvClampMode.Unipolar)
            {
                result = Math.Clamp(result, 0f, 1f);
            }
            mathDst[i] = result;
        }

        UpdateCvMeter(ctx.IsInputConnected(InAudio) ? envOut : mathOut);
    }
}
