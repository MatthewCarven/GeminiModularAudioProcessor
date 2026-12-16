using System.Text.Json;
using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

/// <summary>
/// PossibilityAudioRouter — collapses a stereo Audio stream across 4 stereo Audio outputs
/// on every clock step using the exact same PossibilityRouteEngine register ("0", "1".."4", subsets, "?"),
/// with smooth click-free crossfade transitions so you can route live music dynamically across 4 FX chains!
/// </summary>
public sealed class PossibilityAudioRouterModule : ModuleBase
{
    public const int InAudio = 0;
    public const int InClock = 1;
    public const int InReset = 2;
    public const int InReroll = 3;

    public const int OutAudio1 = 0;
    public const int OutAudio2 = 1;
    public const int OutAudio3 = 2;
    public const int OutAudio4 = 3;

    public const int ParamSteps = 0;
    public const int ParamMode = 1;
    public const int ParamBalanced = 2;
    public const int ParamSeed = 3;
    public const int ParamCrossfadeMs = 4;
    public const int ParamWeight1 = 5;
    public const int ParamWeight2 = 6;
    public const int ParamWeight3 = 7;
    public const int ParamWeight4 = 8;

    private readonly ParameterSmoother[] _outSmoothers = new ParameterSmoother[PossibilityMath.RouteOutputCount];

    public PossibilityRouteEngine RouteEngine { get; } = new();

    public override string TypeId => "possibility_audio_router";
    public override string DisplayName => "Possibility Audio Router";
    public override ModuleCategory Category => ModuleCategory.Utility;

    public PossibilityAudioRouterModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InAudio, "Audio In", PortKind.Audio, PortDirection.Input, "Stereo audio routed across Outputs 1..4"),
                new PortDescriptor(InClock, "Clock In", PortKind.Cv, PortDirection.Input, "Rising edge (>0.5) advances route register"),
                new PortDescriptor(InReset, "Reset In", PortKind.Cv, PortDirection.Input, "Rising edge rewinds to step 1 without rerolling"),
                new PortDescriptor(InReroll, "Reroll In", PortKind.Cv, PortDirection.Input, "Rising edge draws a fresh take for all open steps"),
            ],
            [
                new PortDescriptor(OutAudio1, "Audio Out 1", PortKind.Audio, PortDirection.Output, "Stereo routed output 1"),
                new PortDescriptor(OutAudio2, "Audio Out 2", PortKind.Audio, PortDirection.Output, "Stereo routed output 2"),
                new PortDescriptor(OutAudio3, "Audio Out 3", PortKind.Audio, PortDirection.Output, "Stereo routed output 3"),
                new PortDescriptor(OutAudio4, "Audio Out 4", PortKind.Audio, PortDirection.Output, "Stereo routed output 4"),
            ],
            [
                new ParameterDescriptor(ParamSteps, "steps", "Steps", 1f, 16f, 16f),
                new ParameterDescriptor(ParamMode, "mode", "Mode", 0f, 2f, 0f, "", ParameterScale.Enum, PossibilityMath.ModeLabels),
                new ParameterDescriptor(ParamBalanced, "balanced", "Balanced Bag", 0f, 1f, 0f, "", ParameterScale.Bool),
                new ParameterDescriptor(ParamSeed, "seed", "Seed", 0f, 9999f, 1f),
                new ParameterDescriptor(ParamCrossfadeMs, "crossfade_ms", "Crossfade", 1f, 50f, 6f, "ms"),
                new ParameterDescriptor(ParamWeight1, "weight1", "Weight 1", 0f, 1f, 1f),
                new ParameterDescriptor(ParamWeight2, "weight2", "Weight 2", 0f, 1f, 1f),
                new ParameterDescriptor(ParamWeight3, "weight3", "Weight 3", 0f, 1f, 1f),
                new ParameterDescriptor(ParamWeight4, "weight4", "Weight 4", 0f, 1f, 1f),
            ])
    {
        Prepare(SampleRate, BlockSize);
        Reset();
    }

    public override void Prepare(int sampleRate, int blockSize)
    {
        base.Prepare(sampleRate, blockSize);
        float fadeMs = GetParameter(ParamCrossfadeMs);
        for (int k = 0; k < PossibilityMath.RouteOutputCount; k++)
        {
            _outSmoothers[k].Prepare(sampleRate, fadeMs);
        }
    }

    public override void Reset()
    {
        base.Reset();
        RouteEngine.Reset(Math.Max(0, (int)MathF.Round(GetParameter(ParamSeed))));
        for (int k = 0; k < PossibilityMath.RouteOutputCount; k++)
        {
            _outSmoothers[k].Reset(k == 0 ? 1f : 0f);
        }
    }

    public override void Process(in ProcessContext ctx)
    {
        int steps = Math.Clamp((int)MathF.Round(GetParameter(ParamSteps)), 1, PossibilityMath.MaxSteps);
        var mode = (PossibilityMode)Math.Clamp((int)MathF.Round(GetParameter(ParamMode)), 0, 2);
        bool balanced = GetParameter(ParamBalanced) >= 0.5f;
        int seed = Math.Max(0, (int)MathF.Round(GetParameter(ParamSeed)));
        float fadeMs = GetParameter(ParamCrossfadeMs);

        RouteEngine.BeginBlock(seed);
        for (int k = 0; k < PossibilityMath.RouteOutputCount; k++)
        {
            _outSmoothers[k].Prepare(ctx.SampleRate, fadeMs);
        }

        Span<float> weights = stackalloc float[PossibilityMath.RouteOutputCount];
        weights[0] = GetParameter(ParamWeight1);
        weights[1] = GetParameter(ParamWeight2);
        weights[2] = GetParameter(ParamWeight3);
        weights[3] = GetParameter(ParamWeight4);

        AudioBuffer audioIn = ctx.GetAudioIn(InAudio);
        float[] srcL = audioIn.Left;
        float[] srcR = audioIn.Right;

        float[]? clockIn = ctx.IsInputConnected(InClock) ? ctx.GetCvIn(InClock).Values : null;
        float[]? resetIn = ctx.IsInputConnected(InReset) ? ctx.GetCvIn(InReset).Values : null;
        float[]? rerollIn = ctx.IsInputConnected(InReroll) ? ctx.GetCvIn(InReroll).Values : null;

        AudioBuffer out1 = ctx.GetAudioOut(OutAudio1);
        AudioBuffer out2 = ctx.GetAudioOut(OutAudio2);
        AudioBuffer out3 = ctx.GetAudioOut(OutAudio3);
        AudioBuffer out4 = ctx.GetAudioOut(OutAudio4);

        for (int n = 0; n < ctx.BlockSize; n++)
        {
            bool stepHigh = clockIn is not null && clockIn[n] >= 0.5f;
            bool resetHigh = resetIn is not null && resetIn[n] >= 0.5f;
            bool rerollHigh = rerollIn is not null && rerollIn[n] >= 0.5f;

            // If no clock is patched yet, default transparently to Out 1 so audio auditions immediately
            int activeRoute = clockIn is not null
                ? RouteEngine.StepSample(stepHigh, resetHigh, rerollHigh, steps, mode, balanced, weights)
                : 1;

            float g1 = _outSmoothers[0].Next(activeRoute == 1 ? 1f : 0f);
            float g2 = _outSmoothers[1].Next(activeRoute == 2 ? 1f : 0f);
            float g3 = _outSmoothers[2].Next(activeRoute == 3 ? 1f : 0f);
            float g4 = _outSmoothers[3].Next(activeRoute == 4 ? 1f : 0f);

            float l = srcL[n];
            float r = srcR[n];

            out1.Left[n] = l * g1; out1.Right[n] = r * g1;
            out2.Left[n] = l * g2; out2.Right[n] = r * g2;
            out3.Left[n] = l * g3; out3.Right[n] = r * g3;
            out4.Left[n] = l * g4; out4.Right[n] = r * g4;
        }

        RouteEngine.PublishTelemetry();
        UpdateAudioMeters(audioIn);
    }

    public override void WriteCustomState(Utf8JsonWriter writer) => RouteEngine.WriteJson(writer);
    public override void ReadCustomState(JsonElement element) => RouteEngine.ReadJson(element);
}
