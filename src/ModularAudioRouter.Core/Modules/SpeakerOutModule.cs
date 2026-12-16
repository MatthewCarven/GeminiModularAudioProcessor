using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

public sealed class SpeakerOutModule : ModuleBase, ISpeakerSinkModule
{
    public const int InAudio = 0;

    public const int ParamVolumeDb = 0;
    public const int ParamMute = 1;
    public const int ParamSoftLimit = 2;

    private float[] _renderedL = new float[AudioConstants.DefaultBlockSize];
    private float[] _renderedR = new float[AudioConstants.DefaultBlockSize];
    private ParameterSmoother _volSmoother;
    private volatile bool _clipped;

    public override string TypeId => "speaker_out";
    public override string DisplayName => "Speaker Out";
    public override ModuleCategory Category => ModuleCategory.Output;

    public bool Clipped => _clipped;
    public void ResetClip() => _clipped = false;

    public SpeakerOutModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InAudio, "Audio In", PortKind.Audio, PortDirection.Input, "Stereo audio routed to speakers"),
            ],
            [],
            [
                new ParameterDescriptor(ParamVolumeDb, "volume_db", "Volume", -60f, 6f, 0f, "dB"),
                new ParameterDescriptor(ParamMute, "mute", "Mute", 0f, 1f, 0f, "", ParameterScale.Bool),
                new ParameterDescriptor(ParamSoftLimit, "soft_limit", "Soft Limiter", 0f, 1f, 1f, "", ParameterScale.Bool),
            ])
    {
        Prepare(SampleRate, BlockSize);
        Reset();
    }

    public override void Prepare(int sampleRate, int blockSize)
    {
        base.Prepare(sampleRate, blockSize);
        _volSmoother.Prepare(sampleRate, 8f);
        if (_renderedL.Length != blockSize)
        {
            _renderedL = new float[blockSize];
            _renderedR = new float[blockSize];
        }
    }

    public override void Reset()
    {
        base.Reset();
        Array.Clear(_renderedL);
        Array.Clear(_renderedR);
        _volSmoother.Reset(AudioConstants.DbToLinear(GetParameter(ParamVolumeDb)));
        _clipped = false;
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer input = ctx.GetAudioIn(InAudio);
        bool muted = GetParameter(ParamMute) >= 0.5f;
        bool softLimit = GetParameter(ParamSoftLimit) >= 0.5f;
        float targetVol = muted ? 0f : AudioConstants.DbToLinear(GetParameter(ParamVolumeDb));

        float[] srcL = input.Left;
        float[] srcR = input.Right;
        float peakL = 0f;
        float peakR = 0f;

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            float v = _volSmoother.Next(targetVol);
            float l = srcL[i] * v;
            float r = srcR[i] * v;

            if (MathF.Abs(l) > 1.0f || MathF.Abs(r) > 1.0f)
            {
                _clipped = true;
            }

            if (softLimit)
            {
                l = AudioConstants.SoftLimit(l);
                r = AudioConstants.SoftLimit(r);
            }
            else
            {
                l = Math.Clamp(l, -1f, 1f);
                r = Math.Clamp(r, -1f, 1f);
            }

            _renderedL[i] = l;
            _renderedR[i] = r;
            peakL = MathF.Max(peakL, MathF.Abs(l));
            peakR = MathF.Max(peakR, MathF.Abs(r));
        }

        SetRawAudioMeterPeaks(peakL, peakR);
    }

    public void ConsumeRenderedOutput(Span<float> mixLeft, Span<float> mixRight)
    {
        int n = Math.Min(_renderedL.Length, Math.Min(mixLeft.Length, mixRight.Length));
        for (int i = 0; i < n; i++)
        {
            mixLeft[i] += _renderedL[i];
            mixRight[i] += _renderedR[i];
        }
    }
}
