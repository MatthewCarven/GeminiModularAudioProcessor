using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

/// <summary>
/// Club DJ 3-Band Kill-EQ Isolator (phase-coherent LR4 Low/Mid/High with instant -inf dB Kill buttons)
/// paired with a classic Pioneer/Allen&amp;Heath Bipolar One-Knob Resonant DJ Filter (-1 LPF .. 0 Off .. +1 HPF).
/// </summary>
public sealed class DjIsolatorModule : ModuleBase
{
    public const int InAudio = 0;
    public const int InFilterCv = 1;
    public const int OutAudio = 0;

    public const int ParamLowDb = 0;
    public const int ParamMidDb = 1;
    public const int ParamHighDb = 2;
    public const int ParamKillLow = 3;
    public const int ParamKillMid = 4;
    public const int ParamKillHigh = 5;
    public const int ParamBipolarFilter = 6;
    public const int ParamFilterRes = 7;

    private const double ButterworthRes = 1.0 - 0.7071067811865475;
    private const double TwoTimesK = 2.0 * 1.4142135623730951;
    private const double LowMidXoverHz = 280.0;
    private const double MidHighXoverHz = 2400.0;

    // Phase-coherent LR4 3-band isolator filters
    private TptSvfFilter _lLp1L, _lLp2L, _lHp1L, _lHp2L, _hLp1L, _hLp2L, _hHp1L, _hHp2L, _apL;
    private TptSvfFilter _lLp1R, _lLp2R, _lHp1R, _lHp2R, _hLp1R, _hLp2R, _hHp1R, _hHp2R, _apR;

    // Bipolar club DJ SVF filter
    private TptSvfFilter _djFilterL;
    private TptSvfFilter _djFilterR;

    private ParameterSmoother _lowGain;
    private ParameterSmoother _midGain;
    private ParameterSmoother _highGain;
    private ParameterSmoother _filterKnob;

    private float _liveFilterPos;

    public override string TypeId => "dj_isolator";
    public override string DisplayName => "DJ Kill-EQ & Filter";
    public override ModuleCategory Category => ModuleCategory.Effect;
    public override bool SupportsBypass => true;

    public float LiveFilterPos => Volatile.Read(ref _liveFilterPos);

    public DjIsolatorModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InAudio, "Audio In", PortKind.Audio, PortDirection.Input, "Stereo track or bus input"),
                new PortDescriptor(InFilterCv, "DJ Filter CV", PortKind.Cv, PortDirection.Input, "Sweeps bipolar DJ filter (-1 LPF .. 0 Off .. +1 HPF)"),
            ],
            [
                new PortDescriptor(OutAudio, "Audio Out", PortKind.Audio, PortDirection.Output, "Isolated & DJ-filtered stereo output"),
            ],
            [
                new ParameterDescriptor(ParamLowDb, "low_db", "Low EQ", -24.0f, 12.0f, 0.0f, "dB"),
                new ParameterDescriptor(ParamMidDb, "mid_db", "Mid EQ", -24.0f, 12.0f, 0.0f, "dB"),
                new ParameterDescriptor(ParamHighDb, "high_db", "High EQ", -24.0f, 12.0f, 0.0f, "dB"),
                new ParameterDescriptor(ParamKillLow, "kill_low", "Kill Low", 0.0f, 1.0f, 0.0f, "", ParameterScale.Bool),
                new ParameterDescriptor(ParamKillMid, "kill_mid", "Kill Mid", 0.0f, 1.0f, 0.0f, "", ParameterScale.Bool),
                new ParameterDescriptor(ParamKillHigh, "kill_high", "Kill High", 0.0f, 1.0f, 0.0f, "", ParameterScale.Bool),
                new ParameterDescriptor(ParamBipolarFilter, "dj_filter", "DJ Filter (LP<0>HP)", -1.0f, 1.0f, 0.0f),
                new ParameterDescriptor(ParamFilterRes, "filter_res", "Filter Res", 0.0f, 0.85f, 0.35f),
            ])
    {
        Prepare(SampleRate, BlockSize);
        Reset();
    }

    public override void Prepare(int sampleRate, int blockSize)
    {
        base.Prepare(sampleRate, blockSize);
        _lowGain.Prepare(sampleRate, 6f);
        _midGain.Prepare(sampleRate, 6f);
        _highGain.Prepare(sampleRate, 6f);
        _filterKnob.Prepare(sampleRate, 10f);

        _lLp1L.Configure(sampleRate, LowMidXoverHz, ButterworthRes);
        _lLp2L.Configure(sampleRate, LowMidXoverHz, ButterworthRes);
        _lHp1L.Configure(sampleRate, LowMidXoverHz, ButterworthRes);
        _lHp2L.Configure(sampleRate, LowMidXoverHz, ButterworthRes);
        _hLp1L.Configure(sampleRate, MidHighXoverHz, ButterworthRes);
        _hLp2L.Configure(sampleRate, MidHighXoverHz, ButterworthRes);
        _hHp1L.Configure(sampleRate, MidHighXoverHz, ButterworthRes);
        _hHp2L.Configure(sampleRate, MidHighXoverHz, ButterworthRes);
        _apL.Configure(sampleRate, MidHighXoverHz, ButterworthRes);

        _lLp1R.Configure(sampleRate, LowMidXoverHz, ButterworthRes);
        _lLp2R.Configure(sampleRate, LowMidXoverHz, ButterworthRes);
        _lHp1R.Configure(sampleRate, LowMidXoverHz, ButterworthRes);
        _lHp2R.Configure(sampleRate, LowMidXoverHz, ButterworthRes);
        _hLp1R.Configure(sampleRate, MidHighXoverHz, ButterworthRes);
        _hLp2R.Configure(sampleRate, MidHighXoverHz, ButterworthRes);
        _hHp1R.Configure(sampleRate, MidHighXoverHz, ButterworthRes);
        _hHp2R.Configure(sampleRate, MidHighXoverHz, ButterworthRes);
        _apR.Configure(sampleRate, MidHighXoverHz, ButterworthRes);
    }

    public override void Reset()
    {
        base.Reset();
        _lLp1L.Reset(); _lLp2L.Reset(); _lHp1L.Reset(); _lHp2L.Reset();
        _hLp1L.Reset(); _hLp2L.Reset(); _hHp1L.Reset(); _hHp2L.Reset(); _apL.Reset();
        _lLp1R.Reset(); _lLp2R.Reset(); _lHp1R.Reset(); _lHp2R.Reset();
        _hLp1R.Reset(); _hHp2R.Reset(); _hHp1R.Reset(); _hHp2R.Reset(); _apR.Reset();
        _djFilterL.Reset(); _djFilterR.Reset();

        _lowGain.Reset(GetParameter(ParamKillLow) >= 0.5f ? 0f : AudioConstants.DbToLinear(GetParameter(ParamLowDb)));
        _midGain.Reset(GetParameter(ParamKillMid) >= 0.5f ? 0f : AudioConstants.DbToLinear(GetParameter(ParamMidDb)));
        _highGain.Reset(GetParameter(ParamKillHigh) >= 0.5f ? 0f : AudioConstants.DbToLinear(GetParameter(ParamHighDb)));
        _filterKnob.Reset(GetParameter(ParamBipolarFilter));
        Volatile.Write(ref _liveFilterPos, GetParameter(ParamBipolarFilter));
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer input = ctx.GetAudioIn(InAudio);
        AudioBuffer output = ctx.GetAudioOut(OutAudio);

        float targetL = GetParameter(ParamKillLow) >= 0.5f ? 0f : AudioConstants.DbToLinear(GetParameter(ParamLowDb));
        float targetM = GetParameter(ParamKillMid) >= 0.5f ? 0f : AudioConstants.DbToLinear(GetParameter(ParamMidDb));
        float targetH = GetParameter(ParamKillHigh) >= 0.5f ? 0f : AudioConstants.DbToLinear(GetParameter(ParamHighDb));
        float baseFilter = Math.Clamp(GetParameter(ParamBipolarFilter), -1f, 1f);
        float res = Math.Clamp(GetParameter(ParamFilterRes), 0f, 0.85f);

        float[]? filterCv = ctx.IsInputConnected(InFilterCv) ? ctx.GetCvIn(InFilterCv).Values : null;
        float[] srcL = input.Left, srcR = input.Right;
        float[] dstL = output.Left, dstR = output.Right;

        float lastF = baseFilter;

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            float inL = srcL[i];
            float inR = srcR[i];

            // 1. Phase-coherent LR4 3-band isolator
            _lLp1L.ProcessSample(inL, out float lp1L, out _, out _, out _);
            _lLp2L.ProcessSample(lp1L, out float lowRawL, out _, out _, out _);
            _lHp1L.ProcessSample(inL, out _, out _, out float hp1L, out _);
            _lHp2L.ProcessSample(hp1L, out _, out _, out float mhL, out _);
            _apL.ProcessSample(lowRawL, out _, out float apBpL, out _, out _);
            float bLowL = (float)(lowRawL - TwoTimesK * apBpL);
            _hLp1L.ProcessSample(mhL, out float hLp1L, out _, out _, out _);
            _hLp2L.ProcessSample(hLp1L, out float bMidL, out _, out _, out _);
            _hHp1L.ProcessSample(mhL, out _, out _, out float hHp1L, out _);
            _hHp2L.ProcessSample(hHp1L, out _, out _, out float bHighL, out _);

            _lLp1R.ProcessSample(inR, out float lp1R, out _, out _, out _);
            _lLp2R.ProcessSample(lp1R, out float lowRawR, out _, out _, out _);
            _lHp1R.ProcessSample(inR, out _, out _, out float hp1R, out _);
            _lHp2R.ProcessSample(hp1R, out _, out _, out float mhR, out _);
            _apR.ProcessSample(lowRawR, out _, out float apBpR, out _, out _);
            float bLowR = (float)(lowRawR - TwoTimesK * apBpR);
            _hLp1R.ProcessSample(mhR, out float hLp1R, out _, out _, out _);
            _hLp2R.ProcessSample(hLp1R, out float bMidR, out _, out _, out _);
            _hHp1R.ProcessSample(mhR, out _, out _, out float hHp1R, out _);
            _hHp2R.ProcessSample(hHp1R, out _, out _, out float bHighR, out _);

            float gL = _lowGain.Next(targetL);
            float gM = _midGain.Next(targetM);
            float gH = _highGain.Next(targetH);

            float isoL = bLowL * gL + bMidL * gM + bHighL * gH;
            float isoR = bLowR * gL + bMidR * gM + bHighR * gH;

            // 2. Classic Bipolar One-Knob DJ Filter (-1 = 80 Hz LP .. 0 = Neutral .. +1 = 11 kHz HP)
            float fTarget = Math.Clamp(baseFilter + (filterCv is not null ? filterCv[i] : 0f), -1f, 1f);
            float fPos = _filterKnob.Next(fTarget);
            lastF = fPos;

            float outL = isoL;
            float outR = isoR;

            float absF = MathF.Abs(fPos);
            if (absF > 0.004f)
            {
                // Crossfade in gently over the first 4% of knob travel so center detent (0.0) is 100% transparent
                float wet = Math.Clamp(absF / 0.04f, 0f, 1f);
                if (fPos < 0f)
                {
                    // Low-Pass sweep: 18000 Hz (center) -> 75 Hz (full left)
                    double lpHz = 18000.0 * Math.Pow(75.0 / 18000.0, absF);
                    _djFilterL.Configure(ctx.SampleRate, lpHz, res * wet);
                    _djFilterR.Configure(ctx.SampleRate, lpHz, res * wet);
                    _djFilterL.ProcessSample(isoL, out float fL, out _, out _, out _);
                    _djFilterR.ProcessSample(isoR, out float fR, out _, out _, out _);
                    outL = isoL * (1f - wet) + fL * wet;
                    outR = isoR * (1f - wet) + fR * wet;
                }
                else
                {
                    // High-Pass sweep: 22 Hz (center) -> 10500 Hz (full right)
                    double hpHz = 22.0 * Math.Pow(10500.0 / 22.0, absF);
                    _djFilterL.Configure(ctx.SampleRate, hpHz, res * wet);
                    _djFilterR.Configure(ctx.SampleRate, hpHz, res * wet);
                    _djFilterL.ProcessSample(isoL, out _, out _, out float fL, out _);
                    _djFilterR.ProcessSample(isoR, out _, out _, out float fR, out _);
                    outL = isoL * (1f - wet) + fL * wet;
                    outR = isoR * (1f - wet) + fR * wet;
                }
            }

            // Preserve clean 32-bit float headroom through EQ/Filter so Mixer/SpeakerOut handle final limiting
            dstL[i] = outL;
            dstR[i] = outR;
        }

        Volatile.Write(ref _liveFilterPos, lastF);
        UpdateAudioMeters(output);
    }
}
