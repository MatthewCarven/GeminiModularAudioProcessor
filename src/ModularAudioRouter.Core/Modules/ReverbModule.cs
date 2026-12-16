using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

public sealed class ReverbModule : ModuleBase
{
    public const int InAudio = 0;
    public const int InRoomCv = 1;
    public const int InMixCv = 2;
    public const int OutAudio = 0;

    public const int ParamRoomSize = 0;
    public const int ParamDamping = 1;
    public const int ParamPreDelayMs = 2;
    public const int ParamWidth = 3;
    public const int ParamMix = 4;
    public const int ParamFreeze = 5;
    public const int ParamRoomCvDepth = 6;
    public const int ParamMixCvDepth = 7;

    private readonly FreeverbCore _reverb;
    private ParameterSmoother _mixSmoother;

    public override string TypeId => "reverb";
    public override string DisplayName => "Stereo Reverb";
    public override ModuleCategory Category => ModuleCategory.Effect;
    public override bool SupportsBypass => true;

    public ReverbModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InAudio, "Audio In", PortKind.Audio, PortDirection.Input, "Stereo audio input"),
                new PortDescriptor(InRoomCv, "Room CV", PortKind.Cv, PortDirection.Input, "Modulates reverb room size / decay"),
                new PortDescriptor(InMixCv, "Mix CV", PortKind.Cv, PortDirection.Input, "Modulates wet/dry mix"),
            ],
            [
                new PortDescriptor(OutAudio, "Audio Out", PortKind.Audio, PortDirection.Output, "Reverberated stereo output"),
            ],
            [
                new ParameterDescriptor(ParamRoomSize, "room_size", "Room Size", 0f, 0.98f, 0.72f),
                new ParameterDescriptor(ParamDamping, "damping", "Damping", 0f, 1f, 0.45f),
                new ParameterDescriptor(ParamPreDelayMs, "pre_delay_ms", "Pre-Delay", 0f, 100f, 12f, "ms"),
                new ParameterDescriptor(ParamWidth, "width", "Stereo Width", 0f, 1f, 1f),
                new ParameterDescriptor(ParamMix, "mix", "Wet/Dry Mix", 0f, 1f, 0.30f),
                new ParameterDescriptor(ParamFreeze, "freeze", "Freeze", 0f, 1f, 0f, "", ParameterScale.Bool),
                new ParameterDescriptor(ParamRoomCvDepth, "room_cv_depth", "Room CV Depth", -0.5f, 0.5f, 0.25f),
                new ParameterDescriptor(ParamMixCvDepth, "mix_cv_depth", "Mix CV Depth", -0.5f, 0.5f, 0.35f),
            ])
    {
        _reverb = new FreeverbCore(SampleRate);
        _mixSmoother.Prepare(SampleRate, 10f);
        _mixSmoother.Reset(GetParameter(ParamMix));
    }

    public override void Prepare(int sampleRate, int blockSize)
    {
        base.Prepare(sampleRate, blockSize);
        _reverb.Prepare(sampleRate);
        _mixSmoother.Prepare(sampleRate, 10f);
    }

    public override void Reset()
    {
        base.Reset();
        _reverb.Reset();
        _mixSmoother.Reset(GetParameter(ParamMix));
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer input = ctx.GetAudioIn(InAudio);
        AudioBuffer output = ctx.GetAudioOut(OutAudio);

        float baseRoom = GetParameter(ParamRoomSize);
        float damping = GetParameter(ParamDamping);
        float preDelayMs = GetParameter(ParamPreDelayMs);
        float width = GetParameter(ParamWidth);
        float baseMix = GetParameter(ParamMix);
        bool freeze = GetParameter(ParamFreeze) >= 0.5f;
        float roomCvDepth = GetParameter(ParamRoomCvDepth);
        float mixCvDepth = GetParameter(ParamMixCvDepth);

        float[]? roomCv = ctx.IsInputConnected(InRoomCv) ? ctx.GetCvIn(InRoomCv).Values : null;
        float[]? mixCv = ctx.IsInputConnected(InMixCv) ? ctx.GetCvIn(InMixCv).Values : null;

        float[] srcL = input.Left;
        float[] srcR = input.Right;
        float[] dstL = output.Left;
        float[] dstR = output.Right;

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            float room = Math.Clamp(baseRoom + (roomCv is not null ? roomCv[i] * roomCvDepth : 0f), 0f, 0.99f);
            float mix = Math.Clamp(_mixSmoother.Next(baseMix) + (mixCv is not null ? mixCv[i] * mixCvDepth : 0f), 0f, 1f);

            _reverb.ProcessSample(srcL[i], srcR[i], room, damping, width, preDelayMs, freeze, out float wetL, out float wetR);

            float dry = 1f - mix;
            dstL[i] = srcL[i] * dry + wetL * mix;
            dstR[i] = srcR[i] * dry + wetR * mix;
        }

        UpdateAudioMeters(output);
    }
}
