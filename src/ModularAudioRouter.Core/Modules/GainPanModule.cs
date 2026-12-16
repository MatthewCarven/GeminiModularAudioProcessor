using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

public enum GainCvMode
{
    Off = 0,
    VcaMultiply = 1,
    DbOffset = 2,
}

public sealed class GainPanModule : ModuleBase
{
    public const int InAudio = 0;
    public const int InGainCv = 1;
    public const int InPanCv = 2;
    public const int OutAudio = 0;

    public const int ParamGainDb = 0;
    public const int ParamPan = 1;
    public const int ParamGainCvMode = 2;
    public const int ParamGainCvDepth = 3;
    public const int ParamPanCvDepth = 4;
    public const int ParamMute = 5;
    public const int ParamPhaseInvert = 6;

    private static readonly string[] GainCvModeLabels = ["Off", "VCA Multiply", "dB Offset"];

    private ParameterSmoother _gainSmoother;
    private ParameterSmoother _panSmoother;

    public override string TypeId => "gain_pan";
    public override string DisplayName => "Gain / Pan / VCA";
    public override ModuleCategory Category => ModuleCategory.Utility;
    public override bool SupportsBypass => true;

    public GainPanModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InAudio, "Audio In", PortKind.Audio, PortDirection.Input, "Stereo audio input"),
                new PortDescriptor(InGainCv, "Gain CV", PortKind.Cv, PortDirection.Input, "VCA / Tremolo gain modulation"),
                new PortDescriptor(InPanCv, "Pan CV", PortKind.Cv, PortDirection.Input, "Auto-pan stereo modulation"),
            ],
            [
                new PortDescriptor(OutAudio, "Audio Out", PortKind.Audio, PortDirection.Output, "Processed stereo output"),
            ],
            [
                new ParameterDescriptor(ParamGainDb, "gain_db", "Gain", -60f, 24f, 0f, "dB"),
                new ParameterDescriptor(ParamPan, "pan", "Pan", -1f, 1f, 0f),
                new ParameterDescriptor(ParamGainCvMode, "gain_cv_mode", "Gain CV Mode", 0f, 2f, 1f, "", ParameterScale.Enum, GainCvModeLabels),
                new ParameterDescriptor(ParamGainCvDepth, "gain_cv_depth", "Gain CV Depth", -1f, 1f, 1f),
                new ParameterDescriptor(ParamPanCvDepth, "pan_cv_depth", "Pan CV Depth", -1f, 1f, 1f),
                new ParameterDescriptor(ParamMute, "mute", "Mute", 0f, 1f, 0f, "", ParameterScale.Bool),
                new ParameterDescriptor(ParamPhaseInvert, "invert_phase", "Phase Invert", 0f, 1f, 0f, "", ParameterScale.Bool),
            ])
    {
        Prepare(SampleRate, BlockSize);
        Reset();
    }

    public override void Prepare(int sampleRate, int blockSize)
    {
        base.Prepare(sampleRate, blockSize);
        _gainSmoother.Prepare(sampleRate, 8f);
        _panSmoother.Prepare(sampleRate, 8f);
    }

    public override void Reset()
    {
        base.Reset();
        _gainSmoother.Reset(AudioConstants.DbToLinear(GetParameter(ParamGainDb)));
        _panSmoother.Reset(GetParameter(ParamPan));
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer input = ctx.GetAudioIn(InAudio);
        AudioBuffer output = ctx.GetAudioOut(OutAudio);

        bool muted = GetParameter(ParamMute) >= 0.5f;
        if (muted)
        {
            output.Clear();
            UpdateAudioMeters(output);
            return;
        }

        float targetGainLin = AudioConstants.DbToLinear(GetParameter(ParamGainDb));
        float targetPan = GetParameter(ParamPan);
        var gainCvMode = (GainCvMode)Math.Clamp((int)MathF.Round(GetParameter(ParamGainCvMode)), 0, 2);
        float gainCvDepth = GetParameter(ParamGainCvDepth);
        float panCvDepth = GetParameter(ParamPanCvDepth);
        float sign = GetParameter(ParamPhaseInvert) >= 0.5f ? -1f : 1f;

        float[]? gainCv = ctx.IsInputConnected(InGainCv) ? ctx.GetCvIn(InGainCv).Values : null;
        float[]? panCv = ctx.IsInputConnected(InPanCv) ? ctx.GetCvIn(InPanCv).Values : null;

        float[] srcL = input.Left;
        float[] srcR = input.Right;
        float[] dstL = output.Left;
        float[] dstR = output.Right;

        const float sqrt2 = 1.41421356f;

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            float g = _gainSmoother.Next(targetGainLin);
            if (gainCv is not null && gainCvMode != GainCvMode.Off)
            {
                if (gainCvMode == GainCvMode.VcaMultiply)
                {
                    // Bipolar or unipolar VCA scaling: depth blends between unity and CV multiplier
                    float mod = (1f - MathF.Abs(gainCvDepth)) + gainCv[i] * gainCvDepth;
                    g *= mod;
                }
                else if (gainCvMode == GainCvMode.DbOffset)
                {
                    float dbDelta = gainCv[i] * gainCvDepth * 24f;
                    g *= MathF.Pow(10f, dbDelta * 0.05f);
                }
            }

            float pan = Math.Clamp(_panSmoother.Next(targetPan) + (panCv is not null ? panCv[i] * panCvDepth : 0f), -1f, 1f);
            // Constant-power pan law normalized so center (pan=0) gives unity gain (1.0 L, 1.0 R)
            float angle = (pan + 1f) * 0.25f * MathF.PI;
            float panL = MathF.Cos(angle) * sqrt2;
            float panR = MathF.Sin(angle) * sqrt2;

            dstL[i] = srcL[i] * g * panL * sign;
            dstR[i] = srcR[i] * g * panR * sign;
        }

        UpdateAudioMeters(output);
    }
}
