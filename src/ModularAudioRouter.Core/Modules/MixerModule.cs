using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

public sealed class MixerModule : ModuleBase
{
    public const int ChannelCount = 4;
    public const int OutMaster = 0;

    public static int ChGainParam(int ch) => ch * 4;
    public static int ChPanParam(int ch) => ch * 4 + 1;
    public static int ChMuteParam(int ch) => ch * 4 + 2;
    public static int ChSoloParam(int ch) => ch * 4 + 3;
    public const int ParamMasterGainDb = 16;

    private readonly ParameterSmoother[] _chGainSmoothers = new ParameterSmoother[ChannelCount];
    private ParameterSmoother _masterSmoother;
    private readonly float[] _channelPeaks = new float[ChannelCount];

    public override string TypeId => "mixer";
    public override string DisplayName => "4-Ch Stereo Mixer";
    public override ModuleCategory Category => ModuleCategory.Utility;

    public float GetChannelPeak(int channel) => Volatile.Read(ref _channelPeaks[channel]);

    public MixerModule(int id)
        : base(
            id,
            [
                new PortDescriptor(0, "Ch 1 In", PortKind.Audio, PortDirection.Input),
                new PortDescriptor(1, "Ch 2 In", PortKind.Audio, PortDirection.Input),
                new PortDescriptor(2, "Ch 3 In", PortKind.Audio, PortDirection.Input),
                new PortDescriptor(3, "Ch 4 In", PortKind.Audio, PortDirection.Input),
            ],
            [
                new PortDescriptor(OutMaster, "Master Out", PortKind.Audio, PortDirection.Output),
            ],
            BuildParameters())
    {
        Prepare(SampleRate, BlockSize);
        Reset();
    }

    private static ParameterDescriptor[] BuildParameters()
    {
        var list = new List<ParameterDescriptor>(17);
        for (int ch = 0; ch < ChannelCount; ch++)
        {
            int num = ch + 1;
            list.Add(new ParameterDescriptor(ChGainParam(ch), $"ch{num}_gain_db", $"Ch {num} Gain", -60f, 12f, 0f, "dB"));
            list.Add(new ParameterDescriptor(ChPanParam(ch), $"ch{num}_pan", $"Ch {num} Pan", -1f, 1f, 0f));
            list.Add(new ParameterDescriptor(ChMuteParam(ch), $"ch{num}_mute", $"Ch {num} Mute", 0f, 1f, 0f, "", ParameterScale.Bool));
            list.Add(new ParameterDescriptor(ChSoloParam(ch), $"ch{num}_solo", $"Ch {num} Solo", 0f, 1f, 0f, "", ParameterScale.Bool));
        }

        list.Add(new ParameterDescriptor(ParamMasterGainDb, "master_gain_db", "Master Gain", -60f, 12f, 0f, "dB"));
        return list.ToArray();
    }

    public override void Prepare(int sampleRate, int blockSize)
    {
        base.Prepare(sampleRate, blockSize);
        for (int ch = 0; ch < ChannelCount; ch++)
        {
            _chGainSmoothers[ch].Prepare(sampleRate, 8f);
        }
        _masterSmoother.Prepare(sampleRate, 8f);
    }

    public override void Reset()
    {
        base.Reset();
        bool anySolo = false;
        for (int ch = 0; ch < ChannelCount; ch++)
        {
            if (GetParameter(ChSoloParam(ch)) >= 0.5f)
            {
                anySolo = true;
                break;
            }
        }

        for (int ch = 0; ch < ChannelCount; ch++)
        {
            bool mute = GetParameter(ChMuteParam(ch)) >= 0.5f;
            bool solo = GetParameter(ChSoloParam(ch)) >= 0.5f;
            bool active = anySolo ? solo : !mute;
            _chGainSmoothers[ch].Reset(active ? AudioConstants.DbToLinear(GetParameter(ChGainParam(ch))) : 0f);
            Volatile.Write(ref _channelPeaks[ch], 0f);
        }
        _masterSmoother.Reset(AudioConstants.DbToLinear(GetParameter(ParamMasterGainDb)));
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer masterOut = ctx.GetAudioOut(OutMaster);
        masterOut.Clear();

        bool anySolo = false;
        for (int ch = 0; ch < ChannelCount; ch++)
        {
            if (GetParameter(ChSoloParam(ch)) >= 0.5f)
            {
                anySolo = true;
                break;
            }
        }

        float[] outL = masterOut.Left;
        float[] outR = masterOut.Right;
        const float sqrt2 = 1.41421356f;

        for (int ch = 0; ch < ChannelCount; ch++)
        {
            bool mute = GetParameter(ChMuteParam(ch)) >= 0.5f;
            bool solo = GetParameter(ChSoloParam(ch)) >= 0.5f;
            bool active = anySolo ? solo : !mute;

            float targetGain = active ? AudioConstants.DbToLinear(GetParameter(ChGainParam(ch))) : 0f;
            float pan = Math.Clamp(GetParameter(ChPanParam(ch)), -1f, 1f);
            float angle = (pan + 1f) * 0.25f * MathF.PI;
            float panL = MathF.Cos(angle) * sqrt2;
            float panR = MathF.Sin(angle) * sqrt2;

            AudioBuffer chIn = ctx.GetAudioIn(ch);
            float[] inL = chIn.Left;
            float[] inR = chIn.Right;
            float peak = 0f;

            for (int i = 0; i < ctx.BlockSize; i++)
            {
                float g = _chGainSmoothers[ch].Next(targetGain);
                float sl = inL[i] * g * panL;
                float sr = inR[i] * g * panR;
                outL[i] += sl;
                outR[i] += sr;
                peak = MathF.Max(peak, MathF.Max(MathF.Abs(sl), MathF.Abs(sr)));
            }

            float prev = Volatile.Read(ref _channelPeaks[ch]);
            Volatile.Write(ref _channelPeaks[ch], MathF.Max(peak, prev * 0.88f));
        }

        float masterTarget = AudioConstants.DbToLinear(GetParameter(ParamMasterGainDb));
        for (int i = 0; i < ctx.BlockSize; i++)
        {
            float m = _masterSmoother.Next(masterTarget);
            outL[i] *= m;
            outR[i] *= m;
        }

        UpdateAudioMeters(masterOut);
    }
}
