using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

/// <summary>
/// 8-Channel Studio Console Mixer with 2 Stereo Aux FX Send/Return buses (Aux A &amp; Aux B).
/// Patch ONE shared Stereo Reverb on Aux A Send -> Aux A Return and ONE shared Echo on Aux B Send -> Aux B Return
/// to dial in per-channel wet FX across Vocals, Playlist Decks, Synths, and Drums without duplicating effect modules!
/// </summary>
public sealed class StudioMixer8ChModule : ModuleBase
{
    public const int ChannelCount = 8;

    public const int InAuxAReturn = 8;
    public const int InAuxBReturn = 9;

    public const int OutMaster = 0;
    public const int OutAuxASend = 1;
    public const int OutAuxBSend = 2;

    // 6 parameters per channel (0..47): GainDb, Pan, AuxASend, AuxBSend, Mute, Solo
    public const int ParamsPerChannel = 6;
    public const int ParamAuxAReturnDb = ChannelCount * ParamsPerChannel;      // 48
    public const int ParamAuxBReturnDb = ChannelCount * ParamsPerChannel + 1;  // 49
    public const int ParamMasterGainDb = ChannelCount * ParamsPerChannel + 2;  // 50

    public static int ChGainParam(int ch) => ch * ParamsPerChannel + 0;
    public static int ChPanParam(int ch) => ch * ParamsPerChannel + 1;
    public static int ChAuxAParam(int ch) => ch * ParamsPerChannel + 2;
    public static int ChAuxBParam(int ch) => ch * ParamsPerChannel + 3;
    public static int ChMuteParam(int ch) => ch * ParamsPerChannel + 4;
    public static int ChSoloParam(int ch) => ch * ParamsPerChannel + 5;

    private readonly ParameterSmoother[] _chGainSmoothers = new ParameterSmoother[ChannelCount];
    private readonly ParameterSmoother[] _chPanSmoothers = new ParameterSmoother[ChannelCount];
    private readonly ParameterSmoother[] _chAuxASmoothers = new ParameterSmoother[ChannelCount];
    private readonly ParameterSmoother[] _chAuxBSmoothers = new ParameterSmoother[ChannelCount];
    private ParameterSmoother _auxARetSmoother;
    private ParameterSmoother _auxBRetSmoother;
    private ParameterSmoother _masterSmoother;

    private readonly float[] _channelPeaks = new float[ChannelCount];
    private float _auxAPeak;
    private float _auxBPeak;

    public override string TypeId => "studio_mixer_8ch";
    public override string DisplayName => "8-Ch Studio Aux Mixer";
    public override ModuleCategory Category => ModuleCategory.Utility;

    public float GetChannelPeak(int ch) =>
        (uint)ch < ChannelCount ? Volatile.Read(ref _channelPeaks[ch]) : 0f;

    public float LiveAuxAPeak => Volatile.Read(ref _auxAPeak);
    public float LiveAuxBPeak => Volatile.Read(ref _auxBPeak);

    public StudioMixer8ChModule(int id)
        : base(id, BuildInputPorts(), BuildOutputPorts(), BuildParameters())
    {
        Prepare(SampleRate, BlockSize);
        Reset();
    }

    private static IReadOnlyList<PortDescriptor> BuildInputPorts()
    {
        var list = new List<PortDescriptor>(ChannelCount + 2);
        for (int ch = 0; ch < ChannelCount; ch++)
        {
            list.Add(new PortDescriptor(ch, $"Ch {ch + 1} In", PortKind.Audio, PortDirection.Input, $"Stereo audio channel {ch + 1}"));
        }
        list.Add(new PortDescriptor(InAuxAReturn, "Aux A Return", PortKind.Audio, PortDirection.Input, "Wet stereo FX return from Aux A bus (e.g. Reverb)"));
        list.Add(new PortDescriptor(InAuxBReturn, "Aux B Return", PortKind.Audio, PortDirection.Input, "Wet stereo FX return from Aux B bus (e.g. Echo)"));
        return list;
    }

    private static IReadOnlyList<PortDescriptor> BuildOutputPorts() =>
    [
        new PortDescriptor(OutMaster, "Master Out", PortKind.Audio, PortDirection.Output, "Main stereo summed mix (Channels + Aux A/B Returns)"),
        new PortDescriptor(OutAuxASend, "Aux A Send", PortKind.Audio, PortDirection.Output, "Stereo Aux A send bus (patch to shared Reverb/FX)"),
        new PortDescriptor(OutAuxBSend, "Aux B Send", PortKind.Audio, PortDirection.Output, "Stereo Aux B send bus (patch to shared Echo/FX)"),
    ];

    private static IReadOnlyList<ParameterDescriptor> BuildParameters()
    {
        var list = new List<ParameterDescriptor>(ChannelCount * ParamsPerChannel + 3);
        for (int ch = 0; ch < ChannelCount; ch++)
        {
            int n = ch + 1;
            list.Add(new ParameterDescriptor(ChGainParam(ch), $"ch{n}_gain_db", $"Ch {n} Gain", -60f, 12f, 0f, "dB"));
            list.Add(new ParameterDescriptor(ChPanParam(ch), $"ch{n}_pan", $"Ch {n} Pan", -1f, 1f, 0f));
            list.Add(new ParameterDescriptor(ChAuxAParam(ch), $"ch{n}_aux_a", $"Ch {n} Aux A", 0f, 1f, 0f));
            list.Add(new ParameterDescriptor(ChAuxBParam(ch), $"ch{n}_aux_b", $"Ch {n} Aux B", 0f, 1f, 0f));
            list.Add(new ParameterDescriptor(ChMuteParam(ch), $"ch{n}_mute", $"Ch {n} Mute", 0f, 1f, 0f, "", ParameterScale.Bool));
            list.Add(new ParameterDescriptor(ChSoloParam(ch), $"ch{n}_solo", $"Ch {n} Solo", 0f, 1f, 0f, "", ParameterScale.Bool));
        }

        list.Add(new ParameterDescriptor(ParamAuxAReturnDb, "aux_a_ret_db", "Aux A Return", -60f, 12f, 0f, "dB"));
        list.Add(new ParameterDescriptor(ParamAuxBReturnDb, "aux_b_ret_db", "Aux B Return", -60f, 12f, 0f, "dB"));
        list.Add(new ParameterDescriptor(ParamMasterGainDb, "master_gain_db", "Master Gain", -60f, 12f, 0f, "dB"));
        return list;
    }

    public override void Prepare(int sampleRate, int blockSize)
    {
        base.Prepare(sampleRate, blockSize);
        for (int ch = 0; ch < ChannelCount; ch++)
        {
            _chGainSmoothers[ch].Prepare(sampleRate, 8f);
            _chPanSmoothers[ch].Prepare(sampleRate, 8f);
            _chAuxASmoothers[ch].Prepare(sampleRate, 8f);
            _chAuxBSmoothers[ch].Prepare(sampleRate, 8f);
        }
        _auxARetSmoother.Prepare(sampleRate, 8f);
        _auxBRetSmoother.Prepare(sampleRate, 8f);
        _masterSmoother.Prepare(sampleRate, 8f);
    }

    public override void Reset()
    {
        base.Reset();
        for (int ch = 0; ch < ChannelCount; ch++)
        {
            _chGainSmoothers[ch].Reset(AudioConstants.DbToLinear(GetParameter(ChGainParam(ch))));
            _chPanSmoothers[ch].Reset(GetParameter(ChPanParam(ch)));
            _chAuxASmoothers[ch].Reset(GetParameter(ChAuxAParam(ch)));
            _chAuxBSmoothers[ch].Reset(GetParameter(ChAuxBParam(ch)));
            Volatile.Write(ref _channelPeaks[ch], 0f);
        }
        _auxARetSmoother.Reset(AudioConstants.DbToLinear(GetParameter(ParamAuxAReturnDb)));
        _auxBRetSmoother.Reset(AudioConstants.DbToLinear(GetParameter(ParamAuxBReturnDb)));
        _masterSmoother.Reset(AudioConstants.DbToLinear(GetParameter(ParamMasterGainDb)));
        Volatile.Write(ref _auxAPeak, 0f);
        Volatile.Write(ref _auxBPeak, 0f);
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer outMaster = ctx.GetAudioOut(OutMaster);
        AudioBuffer outAuxA = ctx.GetAudioOut(OutAuxASend);
        AudioBuffer outAuxB = ctx.GetAudioOut(OutAuxBSend);

        outMaster.Clear();
        outAuxA.Clear();
        outAuxB.Clear();

        float[] mL = outMaster.Left;
        float[] mR = outMaster.Right;
        float[] aL = outAuxA.Left;
        float[] aR = outAuxA.Right;
        float[] bL = outAuxB.Left;
        float[] bR = outAuxB.Right;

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
            bool connected = ctx.IsInputConnected(ch);
            bool muted = GetParameter(ChMuteParam(ch)) >= 0.5f;
            bool soloed = GetParameter(ChSoloParam(ch)) >= 0.5f;
            bool active = connected && !muted && (!anySolo || soloed);

            float targetGain = active ? AudioConstants.DbToLinear(GetParameter(ChGainParam(ch))) : 0f;
            float targetPan = Math.Clamp(GetParameter(ChPanParam(ch)), -1f, 1f);
            float targetAuxA = active ? Math.Clamp(GetParameter(ChAuxAParam(ch)), 0f, 1f) : 0f;
            float targetAuxB = active ? Math.Clamp(GetParameter(ChAuxBParam(ch)), 0f, 1f) : 0f;

            AudioBuffer chIn = ctx.GetAudioIn(ch);
            float[] srcL = chIn.Left;
            float[] srcR = chIn.Right;
            float chPeak = 0f;

            for (int i = 0; i < ctx.BlockSize; i++)
            {
                float g = _chGainSmoothers[ch].Next(targetGain);
                float pan = _chPanSmoothers[ch].Next(targetPan);
                float sendA = _chAuxASmoothers[ch].Next(targetAuxA);
                float sendB = _chAuxBSmoothers[ch].Next(targetAuxB);

                if (g <= 1e-6f) continue;

                // Constant-power stereo balance/pan law
                float angle = (pan + 1f) * 0.25f * MathF.PI; // 0 .. pi/2
                float panL = MathF.Cos(angle) * 1.41421356f;
                float panR = MathF.Sin(angle) * 1.41421356f;

                float l = srcL[i] * g * panL;
                float r = srcR[i] * g * panR;

                mL[i] += l;
                mR[i] += r;

                if (sendA > 1e-5f)
                {
                    aL[i] += l * sendA;
                    aR[i] += r * sendA;
                }
                if (sendB > 1e-5f)
                {
                    bL[i] += l * sendB;
                    bR[i] += r * sendB;
                }

                float abs = MathF.Max(MathF.Abs(l), MathF.Abs(r));
                if (abs > chPeak) chPeak = abs;
            }

            float prevPeak = Volatile.Read(ref _channelPeaks[ch]);
            Volatile.Write(ref _channelPeaks[ch], MathF.Max(chPeak, prevPeak * 0.85f));
        }

        // Sum stereo Aux A & Aux B Returns into Master bus
        bool hasRetA = ctx.IsInputConnected(InAuxAReturn);
        bool hasRetB = ctx.IsInputConnected(InAuxBReturn);
        float targetRetA = hasRetA ? AudioConstants.DbToLinear(GetParameter(ParamAuxAReturnDb)) : 0f;
        float targetRetB = hasRetB ? AudioConstants.DbToLinear(GetParameter(ParamAuxBReturnDb)) : 0f;
        float targetMaster = AudioConstants.DbToLinear(GetParameter(ParamMasterGainDb));

        float[]? retAL = hasRetA ? ctx.GetAudioIn(InAuxAReturn).Left : null;
        float[]? retAR = hasRetA ? ctx.GetAudioIn(InAuxAReturn).Right : null;
        float[]? retBL = hasRetB ? ctx.GetAudioIn(InAuxBReturn).Left : null;
        float[]? retBR = hasRetB ? ctx.GetAudioIn(InAuxBReturn).Right : null;

        float peakAuxA = 0f;
        float peakAuxB = 0f;

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            float rA = _auxARetSmoother.Next(targetRetA);
            float rB = _auxBRetSmoother.Next(targetRetB);
            float mg = _masterSmoother.Next(targetMaster);

            if (retAL is not null && retAR is not null)
            {
                mL[i] += retAL[i] * rA;
                mR[i] += retAR[i] * rA;
            }
            if (retBL is not null && retBR is not null)
            {
                mL[i] += retBL[i] * rB;
                mR[i] += retBR[i] * rB;
            }

            mL[i] *= mg;
            mR[i] *= mg;

            peakAuxA = MathF.Max(peakAuxA, MathF.Max(MathF.Abs(aL[i]), MathF.Abs(aR[i])));
            peakAuxB = MathF.Max(peakAuxB, MathF.Max(MathF.Abs(bL[i]), MathF.Abs(bR[i])));
        }

        Volatile.Write(ref _auxAPeak, MathF.Max(peakAuxA, Volatile.Read(ref _auxAPeak) * 0.85f));
        Volatile.Write(ref _auxBPeak, MathF.Max(peakAuxB, Volatile.Read(ref _auxBPeak) * 0.85f));
        UpdateAudioMeters(outMaster);
    }
}
