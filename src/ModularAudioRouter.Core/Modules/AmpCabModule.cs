using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

public enum AmpChannelMode
{
    CleanTweed = 0,
    BritishCrunch = 1,
    HighGainLead = 2,
    VintageFuzz = 3,
}

public enum SpeakerCabModel
{
    Combo1x12 = 0,
    Stack4x12 = 1,
    Vintage2x10 = 2,
    DirectDi = 3,
}

/// <summary>
/// Multi-Stage Asymmetric Tube Guitar/Synth Preamp, 3-Band Passive Tone Stack, Presence,
/// and Resonant Speaker Cabinet Simulator (1x12 Open, 4x12 Stack, 2x10 Tweed, Direct DI).
/// </summary>
public sealed class AmpCabModule : ModuleBase
{
    public const int InAudio = 0;
    public const int InGainCv = 1;
    public const int OutAudio = 0;

    public const int ParamChannel = 0;
    public const int ParamGain = 1;
    public const int ParamBassDb = 2;
    public const int ParamMidDb = 3;
    public const int ParamTrebleDb = 4;
    public const int ParamPresenceDb = 5;
    public const int ParamCabModel = 6;
    public const int ParamMasterDb = 7;

    private static readonly string[] ChannelLabels = ["Clean Tweed", "British Crunch", "High-Gain Lead", "Vintage Fuzz"];
    private static readonly string[] CabLabels = ["1x12 Open Combo", "4x12 Rock Stack", "2x10 Vintage", "Direct DI (No Cab)"];

    // Pre-clipping bass-tightening HPF + inter-stage DC blocker
    private BiquadFilter _preHpL, _preHpR;
    private float _dcInL, _dcOutL, _dcInR, _dcOutR;

    // 3-band Tone Stack + Presence
    private BiquadFilter _bassL, _midL, _trebleL, _presL;
    private BiquadFilter _bassR, _midR, _trebleR, _presR;

    // Speaker Cabinet resonator (sub roll-off + body resonance + speaker cone HF roll-off)
    private BiquadFilter _cabHpL, _cabPeakL, _cabLp1L, _cabLp2L;
    private BiquadFilter _cabHpR, _cabPeakR, _cabLp1R, _cabLp2R;

    private ParameterSmoother _masterSmoother;
    private int _cachedChannel = -1;
    private int _cachedCab = -1;
    private float _cachedBass = float.NaN;
    private float _cachedMid = float.NaN;
    private float _cachedTreble = float.NaN;
    private float _cachedPres = float.NaN;

    public override string TypeId => "amp_cab";
    public override string DisplayName => "Tube Amp & Cab Sim";
    public override ModuleCategory Category => ModuleCategory.Effect;
    public override bool SupportsBypass => true;

    public AmpCabModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InAudio, "Audio In", PortKind.Audio, PortDirection.Input, "Instrument, synth, drum, or mic audio input"),
                new PortDescriptor(InGainCv, "Drive CV", PortKind.Cv, PortDirection.Input, "Modulates tube preamp saturation drive"),
            ],
            [
                new PortDescriptor(OutAudio, "Audio Out", PortKind.Audio, PortDirection.Output, "Tube-amplified & speaker-cabinet-shaped stereo output"),
            ],
            [
                new ParameterDescriptor(ParamChannel, "channel", "Amp Channel", 0f, 3f, 1f, "", ParameterScale.Enum, ChannelLabels),
                new ParameterDescriptor(ParamGain, "gain", "Preamp Drive", 0.0f, 1.0f, 0.55f),
                new ParameterDescriptor(ParamBassDb, "bass_db", "Bass", -12.0f, 12.0f, 1.5f, "dB"),
                new ParameterDescriptor(ParamMidDb, "mid_db", "Mid", -12.0f, 12.0f, 0.0f, "dB"),
                new ParameterDescriptor(ParamTrebleDb, "treble_db", "Treble", -12.0f, 12.0f, 1.0f, "dB"),
                new ParameterDescriptor(ParamPresenceDb, "presence_db", "Presence", -8.0f, 8.0f, 1.0f, "dB"),
                new ParameterDescriptor(ParamCabModel, "cab_model", "Cabinet", 0f, 3f, 1f, "", ParameterScale.Enum, CabLabels),
                new ParameterDescriptor(ParamMasterDb, "master_db", "Master Out", -24.0f, 12.0f, -2.0f, "dB"),
            ])
    {
        Prepare(SampleRate, BlockSize);
        Reset();
    }

    public override void Prepare(int sampleRate, int blockSize)
    {
        base.Prepare(sampleRate, blockSize);
        _masterSmoother.Prepare(sampleRate, 8f);
        _cachedChannel = -1;
        _cachedCab = -1;
        _cachedBass = _cachedMid = _cachedTreble = _cachedPres = float.NaN;
    }

    public override void Reset()
    {
        base.Reset();
        _preHpL.ResetState(); _preHpR.ResetState();
        _dcInL = _dcOutL = _dcInR = _dcOutR = 0f;
        _bassL.ResetState(); _midL.ResetState(); _trebleL.ResetState(); _presL.ResetState();
        _bassR.ResetState(); _midR.ResetState(); _trebleR.ResetState(); _presR.ResetState();
        _cabHpL.ResetState(); _cabPeakL.ResetState(); _cabLp1L.ResetState(); _cabLp2L.ResetState();
        _cabHpR.ResetState(); _cabPeakR.ResetState(); _cabLp1R.ResetState(); _cabLp2R.ResetState();
        _masterSmoother.Reset(AudioConstants.DbToLinear(GetParameter(ParamMasterDb)));
        _cachedChannel = -1;
        _cachedCab = -1;
    }

    private void UpdateFilters(int sr, AmpChannelMode ch, SpeakerCabModel cab, float bass, float mid, float treble, float pres)
    {
        if ((int)ch != _cachedChannel)
        {
            double preHpHz = ch switch
            {
                AmpChannelMode.CleanTweed => 45.0,
                AmpChannelMode.BritishCrunch => 95.0,
                AmpChannelMode.HighGainLead => 135.0,
                AmpChannelMode.VintageFuzz => 65.0,
                _ => 80.0,
            };
            _preHpL.Configure(BiquadFilterType.HighPass, sr, preHpHz, 0.707);
            _preHpR.Configure(BiquadFilterType.HighPass, sr, preHpHz, 0.707);
            _cachedChannel = (int)ch;
        }

        if (float.IsNaN(_cachedBass) || MathF.Abs(bass - _cachedBass) > 0.05f)
        {
            _bassL.Configure(BiquadFilterType.LowShelf, sr, 115.0, 0.75, bass);
            _bassR.Configure(BiquadFilterType.LowShelf, sr, 115.0, 0.75, bass);
            _cachedBass = bass;
        }
        if (float.IsNaN(_cachedMid) || MathF.Abs(mid - _cachedMid) > 0.05f)
        {
            _midL.Configure(BiquadFilterType.Peaking, sr, 680.0, 0.9, mid);
            _midR.Configure(BiquadFilterType.Peaking, sr, 680.0, 0.9, mid);
            _cachedMid = mid;
        }
        if (float.IsNaN(_cachedTreble) || MathF.Abs(treble - _cachedTreble) > 0.05f)
        {
            _trebleL.Configure(BiquadFilterType.HighShelf, sr, 2400.0, 0.75, treble);
            _trebleR.Configure(BiquadFilterType.HighShelf, sr, 2400.0, 0.75, treble);
            _cachedTreble = treble;
        }
        if (float.IsNaN(_cachedPres) || MathF.Abs(pres - _cachedPres) > 0.05f)
        {
            _presL.Configure(BiquadFilterType.Peaking, sr, 4300.0, 1.1, pres);
            _presR.Configure(BiquadFilterType.Peaking, sr, 4300.0, 1.1, pres);
            _cachedPres = pres;
        }

        if ((int)cab != _cachedCab)
        {
            switch (cab)
            {
                case SpeakerCabModel.Combo1x12:
                    _cabHpL.Configure(BiquadFilterType.HighPass, sr, 85.0, 0.85);
                    _cabHpR.Configure(BiquadFilterType.HighPass, sr, 85.0, 0.85);
                    _cabPeakL.Configure(BiquadFilterType.Peaking, sr, 140.0, 1.5, 3.5);
                    _cabPeakR.Configure(BiquadFilterType.Peaking, sr, 140.0, 1.5, 3.5);
                    _cabLp1L.Configure(BiquadFilterType.LowPass, sr, 4700.0, 0.95);
                    _cabLp1R.Configure(BiquadFilterType.LowPass, sr, 4700.0, 0.95);
                    _cabLp2L.Configure(BiquadFilterType.LowPass, sr, 6200.0, 0.707);
                    _cabLp2R.Configure(BiquadFilterType.LowPass, sr, 6200.0, 0.707);
                    break;

                case SpeakerCabModel.Stack4x12:
                    _cabHpL.Configure(BiquadFilterType.HighPass, sr, 72.0, 0.95);
                    _cabHpR.Configure(BiquadFilterType.HighPass, sr, 72.0, 0.95);
                    _cabPeakL.Configure(BiquadFilterType.Peaking, sr, 2100.0, 1.3, 4.0);
                    _cabPeakR.Configure(BiquadFilterType.Peaking, sr, 2100.0, 1.3, 4.0);
                    _cabLp1L.Configure(BiquadFilterType.LowPass, sr, 4100.0, 1.1);
                    _cabLp1R.Configure(BiquadFilterType.LowPass, sr, 4100.0, 1.1);
                    _cabLp2L.Configure(BiquadFilterType.LowPass, sr, 5200.0, 0.707);
                    _cabLp2R.Configure(BiquadFilterType.LowPass, sr, 5200.0, 0.707);
                    break;

                case SpeakerCabModel.Vintage2x10:
                    _cabHpL.Configure(BiquadFilterType.HighPass, sr, 105.0, 0.8);
                    _cabHpR.Configure(BiquadFilterType.HighPass, sr, 105.0, 0.8);
                    _cabPeakL.Configure(BiquadFilterType.Peaking, sr, 185.0, 1.4, 2.5);
                    _cabPeakR.Configure(BiquadFilterType.Peaking, sr, 185.0, 1.4, 2.5);
                    _cabLp1L.Configure(BiquadFilterType.LowPass, sr, 5600.0, 0.9);
                    _cabLp1R.Configure(BiquadFilterType.LowPass, sr, 5600.0, 0.9);
                    _cabLp2L.Configure(BiquadFilterType.LowPass, sr, 7200.0, 0.707);
                    _cabLp2R.Configure(BiquadFilterType.LowPass, sr, 7200.0, 0.707);
                    break;
            }
            _cachedCab = (int)cab;
        }
    }

    private static float TubeStage(float x, float bias, float gain)
    {
        float driven = x * gain + bias;
        // Asymmetric 12AX7 triode curve: softer negative compression, warmer 2nd-harmonic positive knee
        return MathF.Tanh(driven) - MathF.Tanh(bias);
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer input = ctx.GetAudioIn(InAudio);
        AudioBuffer output = ctx.GetAudioOut(OutAudio);

        var ch = (AmpChannelMode)Math.Clamp((int)MathF.Round(GetParameter(ParamChannel)), 0, 3);
        float baseGain = Math.Clamp(GetParameter(ParamGain), 0f, 1f);
        float bass = GetParameter(ParamBassDb);
        float mid = GetParameter(ParamMidDb);
        float treble = GetParameter(ParamTrebleDb);
        float pres = GetParameter(ParamPresenceDb);
        var cab = (SpeakerCabModel)Math.Clamp((int)MathF.Round(GetParameter(ParamCabModel)), 0, 3);
        float masterTarget = AudioConstants.DbToLinear(GetParameter(ParamMasterDb));

        UpdateFilters(ctx.SampleRate, ch, cab, bass, mid, treble, pres);

        float[]? gainCv = ctx.IsInputConnected(InGainCv) ? ctx.GetCvIn(InGainCv).Values : null;
        float[] srcL = input.Left, srcR = input.Right;
        float[] dstL = output.Left, dstR = output.Right;

        float dcR = 1.0f - (2.0f * MathF.PI * 16.0f / ctx.SampleRate);

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            float driveNorm = Math.Clamp(baseGain + (gainCv is not null ? gainCv[i] * 0.5f : 0f), 0f, 1f);
            float stage1Gain, stage2Gain, bias, outComp;

            switch (ch)
            {
                case AmpChannelMode.CleanTweed:
                    stage1Gain = 1.1f + driveNorm * 2.6f;
                    stage2Gain = 1.05f + driveNorm * 1.1f;
                    bias = 0.08f;
                    outComp = 0.85f;
                    break;
                case AmpChannelMode.BritishCrunch:
                    stage1Gain = 2.0f + driveNorm * 8.0f;
                    stage2Gain = 1.6f + driveNorm * 3.0f;
                    bias = 0.16f;
                    outComp = 0.65f;
                    break;
                case AmpChannelMode.HighGainLead:
                    stage1Gain = 4.0f + driveNorm * 18.0f;
                    stage2Gain = 2.6f + driveNorm * 6.5f;
                    bias = 0.22f;
                    outComp = 0.55f;
                    break;
                case AmpChannelMode.VintageFuzz:
                default:
                    stage1Gain = 6.0f + driveNorm * 26.0f;
                    stage2Gain = 3.2f + driveNorm * 9.0f;
                    bias = 0.35f;
                    outComp = 0.52f;
                    break;
            }

            // 1. Pre-EQ bass tightening + Dual Asymmetric Tube Preamp + DC Blocker
            float sL = TubeStage(_preHpL.ProcessSample(srcL[i]), bias, stage1Gain);
            float sR = TubeStage(_preHpR.ProcessSample(srcR[i]), bias, stage1Gain);

            float dcL = sL - _dcInL + dcR * _dcOutL; _dcInL = sL; _dcOutL = dcL;
            float dcRVal = sR - _dcInR + dcR * _dcOutR; _dcInR = sR; _dcOutR = dcRVal;

            sL = TubeStage(dcL, -bias * 0.6f, stage2Gain) * outComp;
            sR = TubeStage(dcRVal, -bias * 0.6f, stage2Gain) * outComp;

            // 2. 3-Band Tone Stack + Presence
            sL = _presL.ProcessSample(_trebleL.ProcessSample(_midL.ProcessSample(_bassL.ProcessSample(sL))));
            sR = _presR.ProcessSample(_trebleR.ProcessSample(_midR.ProcessSample(_bassR.ProcessSample(sR))));

            // 3. Speaker Cabinet Resonator (unless Direct DI)
            if (cab != SpeakerCabModel.DirectDi)
            {
                sL = _cabLp2L.ProcessSample(_cabLp1L.ProcessSample(_cabPeakL.ProcessSample(_cabHpL.ProcessSample(sL))));
                sR = _cabLp2R.ProcessSample(_cabLp1R.ProcessSample(_cabPeakR.ProcessSample(_cabHpR.ProcessSample(sR))));
            }

            float master = _masterSmoother.Next(masterTarget);
            dstL[i] = AudioConstants.SoftLimit(sL * master, 0.98f);
            dstR[i] = AudioConstants.SoftLimit(sR * master, 0.98f);
        }

        UpdateAudioMeters(output);
    }
}
