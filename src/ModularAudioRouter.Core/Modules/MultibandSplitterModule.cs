using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

/// <summary>
/// Phase-Coherent 3-Band Linkwitz-Riley 4th-Order (24 dB/oct, LR4) Crossover Splitter.
/// Includes an exact 2nd-order Butterworth all-pass phase compensator on the Low band at the Mid/High
/// crossover frequency so Low + Mid + High reconstructs with a mathematically flat 0.0 dB magnitude response.
/// </summary>
public sealed class MultibandSplitterModule : ModuleBase
{
    public const int InAudio = 0;

    public const int OutLow = 0;
    public const int OutMid = 1;
    public const int OutHigh = 2;
    public const int OutSum = 3;

    public const int ParamLowMidHz = 0;
    public const int ParamMidHighHz = 1;
    public const int ParamLowGainDb = 2;
    public const int ParamMidGainDb = 3;
    public const int ParamHighGainDb = 4;
    public const int ParamLowMute = 5;
    public const int ParamMidMute = 6;
    public const int ParamHighMute = 7;
    public const int ParamLowSolo = 8;
    public const int ParamMidSolo = 9;
    public const int ParamHighSolo = 10;

    // Butterworth 2nd-order Q = 1/sqrt(2) => k = sqrt(2) => res = 1 - sqrt(2)/2
    private const double ButterworthRes = 1.0 - 0.7071067811865475;
    private const double TwoTimesK = 2.0 * 1.4142135623730951;

    // Split 1 (Low/Mid crossover): cascaded Butterworth 2nd-order LP & HP per channel
    private TptSvfFilter _lowLp1L, _lowLp2L, _lowHp1L, _lowHp2L;
    private TptSvfFilter _lowLp1R, _lowLp2R, _lowHp1R, _lowHp2R;

    // Split 2 (Mid/High crossover) + exact Butterworth 2nd-order All-Pass phase aligner on Low band
    private TptSvfFilter _highLp1L, _highLp2L, _highHp1L, _highHp2L, _lowApL;
    private TptSvfFilter _highLp1R, _highLp2R, _highHp1R, _highHp2R, _lowApR;

    private ParameterSmoother _lowGainSmoother;
    private ParameterSmoother _midGainSmoother;
    private ParameterSmoother _highGainSmoother;

    private float _cachedLowHz = -1f;
    private float _cachedHighHz = -1f;

    private float _lowPeak;
    private float _midPeak;
    private float _highPeak;

    public override string TypeId => "multiband_splitter";
    public override string DisplayName => "3-Band LR4 Splitter";
    public override ModuleCategory Category => ModuleCategory.Utility;

    public float LiveLowPeak => Volatile.Read(ref _lowPeak);
    public float LiveMidPeak => Volatile.Read(ref _midPeak);
    public float LiveHighPeak => Volatile.Read(ref _highPeak);

    public MultibandSplitterModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InAudio, "Audio In", PortKind.Audio, PortDirection.Input, "Stereo audio to split into phase-coherent Low, Mid, and High bands"),
            ],
            [
                new PortDescriptor(OutLow, "Low Band Out", PortKind.Audio, PortDirection.Output, "24 dB/oct LR4 Low band output (route to bass FX/mono comp)"),
                new PortDescriptor(OutMid, "Mid Band Out", PortKind.Audio, PortDirection.Output, "24 dB/oct LR4 Mid band output (route to drive/EQ/vocals)"),
                new PortDescriptor(OutHigh, "High Band Out", PortKind.Audio, PortDirection.Output, "24 dB/oct LR4 High band output (route to shimmer/chorus/air)"),
                new PortDescriptor(OutSum, "Recombined Sum", PortKind.Audio, PortDirection.Output, "Phase-aligned internal sum of Low + Mid + High (after band gains/mutes)"),
            ],
            [
                new ParameterDescriptor(ParamLowMidHz, "low_mid_hz", "Low / Mid Xover", 40f, 1200f, 220f, "Hz", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamMidHighHz, "mid_high_hz", "Mid / High Xover", 800f, 12000f, 2600f, "Hz", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamLowGainDb, "low_gain_db", "Low Gain", -24f, 12f, 0f, "dB"),
                new ParameterDescriptor(ParamMidGainDb, "mid_gain_db", "Mid Gain", -24f, 12f, 0f, "dB"),
                new ParameterDescriptor(ParamHighGainDb, "high_gain_db", "High Gain", -24f, 12f, 0f, "dB"),
                new ParameterDescriptor(ParamLowMute, "low_mute", "Low Mute", 0f, 1f, 0f, "", ParameterScale.Bool),
                new ParameterDescriptor(ParamMidMute, "mid_mute", "Mid Mute", 0f, 1f, 0f, "", ParameterScale.Bool),
                new ParameterDescriptor(ParamHighMute, "high_mute", "High Mute", 0f, 1f, 0f, "", ParameterScale.Bool),
                new ParameterDescriptor(ParamLowSolo, "low_solo", "Low Solo", 0f, 1f, 0f, "", ParameterScale.Bool),
                new ParameterDescriptor(ParamMidSolo, "mid_solo", "Mid Solo", 0f, 1f, 0f, "", ParameterScale.Bool),
                new ParameterDescriptor(ParamHighSolo, "high_solo", "High Solo", 0f, 1f, 0f, "", ParameterScale.Bool),
            ])
    {
        Prepare(SampleRate, BlockSize);
        Reset();
    }

    public override void Prepare(int sampleRate, int blockSize)
    {
        base.Prepare(sampleRate, blockSize);
        _lowGainSmoother.Prepare(sampleRate, 8f);
        _midGainSmoother.Prepare(sampleRate, 8f);
        _highGainSmoother.Prepare(sampleRate, 8f);
        _cachedLowHz = -1f;
        _cachedHighHz = -1f;
    }

    public override void Reset()
    {
        base.Reset();
        _lowLp1L.Reset(); _lowLp2L.Reset(); _lowHp1L.Reset(); _lowHp2L.Reset();
        _lowLp1R.Reset(); _lowLp2R.Reset(); _lowHp1R.Reset(); _lowHp2R.Reset();
        _highLp1L.Reset(); _highLp2L.Reset(); _highHp1L.Reset(); _highHp2L.Reset(); _lowApL.Reset();
        _highLp1R.Reset(); _highLp2R.Reset(); _highHp1R.Reset(); _highHp2R.Reset(); _lowApR.Reset();
        _cachedLowHz = -1f;
        _cachedHighHz = -1f;

        ComputeTargetBandGains(out float gL, out float gM, out float gH);
        _lowGainSmoother.Reset(gL);
        _midGainSmoother.Reset(gM);
        _highGainSmoother.Reset(gH);
        Volatile.Write(ref _lowPeak, 0f);
        Volatile.Write(ref _midPeak, 0f);
        Volatile.Write(ref _highPeak, 0f);
    }

    private void ComputeTargetBandGains(out float gLow, out float gMid, out float gHigh)
    {
        bool soloL = GetParameter(ParamLowSolo) >= 0.5f;
        bool soloM = GetParameter(ParamMidSolo) >= 0.5f;
        bool soloH = GetParameter(ParamHighSolo) >= 0.5f;
        bool anySolo = soloL || soloM || soloH;

        bool muteL = GetParameter(ParamLowMute) >= 0.5f;
        bool muteM = GetParameter(ParamMidMute) >= 0.5f;
        bool muteH = GetParameter(ParamHighMute) >= 0.5f;

        gLow = (muteL || (anySolo && !soloL)) ? 0f : AudioConstants.DbToLinear(GetParameter(ParamLowGainDb));
        gMid = (muteM || (anySolo && !soloM)) ? 0f : AudioConstants.DbToLinear(GetParameter(ParamMidGainDb));
        gHigh = (muteH || (anySolo && !soloH)) ? 0f : AudioConstants.DbToLinear(GetParameter(ParamHighGainDb));
    }

    private void EnsureCoefficients(int sampleRate, float lowHz, float highHz)
    {
        if (MathF.Abs(lowHz - _cachedLowHz) > 0.1f)
        {
            _lowLp1L.Configure(sampleRate, lowHz, ButterworthRes);
            _lowLp2L.Configure(sampleRate, lowHz, ButterworthRes);
            _lowHp1L.Configure(sampleRate, lowHz, ButterworthRes);
            _lowHp2L.Configure(sampleRate, lowHz, ButterworthRes);
            _lowLp1R.Configure(sampleRate, lowHz, ButterworthRes);
            _lowLp2R.Configure(sampleRate, lowHz, ButterworthRes);
            _lowHp1R.Configure(sampleRate, lowHz, ButterworthRes);
            _lowHp2R.Configure(sampleRate, lowHz, ButterworthRes);
            _cachedLowHz = lowHz;
        }

        if (MathF.Abs(highHz - _cachedHighHz) > 0.1f)
        {
            _highLp1L.Configure(sampleRate, highHz, ButterworthRes);
            _highLp2L.Configure(sampleRate, highHz, ButterworthRes);
            _highHp1L.Configure(sampleRate, highHz, ButterworthRes);
            _highHp2L.Configure(sampleRate, highHz, ButterworthRes);
            _lowApL.Configure(sampleRate, highHz, ButterworthRes);
            _highLp1R.Configure(sampleRate, highHz, ButterworthRes);
            _highLp2R.Configure(sampleRate, highHz, ButterworthRes);
            _highHp1R.Configure(sampleRate, highHz, ButterworthRes);
            _highHp2R.Configure(sampleRate, highHz, ButterworthRes);
            _lowApR.Configure(sampleRate, highHz, ButterworthRes);
            _cachedHighHz = highHz;
        }
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer input = ctx.GetAudioIn(InAudio);
        AudioBuffer outLow = ctx.GetAudioOut(OutLow);
        AudioBuffer outMid = ctx.GetAudioOut(OutMid);
        AudioBuffer outHigh = ctx.GetAudioOut(OutHigh);
        AudioBuffer outSum = ctx.GetAudioOut(OutSum);

        float lowHz = Math.Clamp(GetParameter(ParamLowMidHz), 40f, 1200f);
        float highHz = Math.Clamp(GetParameter(ParamMidHighHz), Math.Max(lowHz * 1.4f, 800f), Math.Min(12000f, ctx.SampleRate * 0.42f));
        EnsureCoefficients(ctx.SampleRate, lowHz, highHz);
        ComputeTargetBandGains(out float targetGL, out float targetGM, out float targetGH);

        float[] srcL = input.Left;
        float[] srcR = input.Right;
        float[] lowL = outLow.Left, lowR = outLow.Right;
        float[] midL = outMid.Left, midR = outMid.Right;
        float[] highL = outHigh.Left, highR = outHigh.Right;
        float[] sumL = outSum.Left, sumR = outSum.Right;

        float pkLow = 0f, pkMid = 0f, pkHigh = 0f;

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            float inL = srcL[i];
            float inR = srcR[i];

            // Split 1: Low vs Mid+High (LR4 = 2x cascaded Butterworth 2-pole)
            _lowLp1L.ProcessSample(inL, out float lp1L, out _, out _, out _);
            _lowLp2L.ProcessSample(lp1L, out float lowRawL, out _, out _, out _);
            _lowHp1L.ProcessSample(inL, out _, out _, out float hp1L, out _);
            _lowHp2L.ProcessSample(hp1L, out _, out _, out float mhL, out _);

            _lowLp1R.ProcessSample(inR, out float lp1R, out _, out _, out _);
            _lowLp2R.ProcessSample(lp1R, out float lowRawR, out _, out _, out _);
            _lowHp1R.ProcessSample(inR, out _, out _, out float hp1R, out _);
            _lowHp2R.ProcessSample(hp1R, out _, out _, out float mhR, out _);

            // Split 2: Mid vs High + exact 2nd-order Butterworth All-Pass phase alignment on Low band
            // AP(s) = (s^2 - sqrt(2)s + 1)/(s^2 + sqrt(2)s + 1) = x - 2*sqrt(2)*bp
            _lowApL.ProcessSample(lowRawL, out _, out float apBpL, out _, out _);
            float bLowL = (float)(lowRawL - TwoTimesK * apBpL);
            _lowApR.ProcessSample(lowRawR, out _, out float apBpR, out _, out _);
            float bLowR = (float)(lowRawR - TwoTimesK * apBpR);

            _highLp1L.ProcessSample(mhL, out float hLp1L, out _, out _, out _);
            _highLp2L.ProcessSample(hLp1L, out float bMidL, out _, out _, out _);
            _highHp1L.ProcessSample(mhL, out _, out _, out float hHp1L, out _);
            _highHp2L.ProcessSample(hHp1L, out _, out _, out float bHighL, out _);

            _highLp1R.ProcessSample(mhR, out float hLp1R, out _, out _, out _);
            _highLp2R.ProcessSample(hLp1R, out float bMidR, out _, out _, out _);
            _highHp1R.ProcessSample(mhR, out _, out _, out float hHp1R, out _);
            _highHp2R.ProcessSample(hHp1R, out _, out _, out float bHighR, out _);

            float gL = _lowGainSmoother.Next(targetGL);
            float gM = _midGainSmoother.Next(targetGM);
            float gH = _highGainSmoother.Next(targetGH);

            float oLowL = bLowL * gL;
            float oLowR = bLowR * gL;
            float oMidL = bMidL * gM;
            float oMidR = bMidR * gM;
            float oHighL = bHighL * gH;
            float oHighR = bHighR * gH;

            lowL[i] = oLowL; lowR[i] = oLowR;
            midL[i] = oMidL; midR[i] = oMidR;
            highL[i] = oHighL; highR[i] = oHighR;
            sumL[i] = oLowL + oMidL + oHighL;
            sumR[i] = oLowR + oMidR + oHighR;

            pkLow = MathF.Max(pkLow, MathF.Max(MathF.Abs(oLowL), MathF.Abs(oLowR)));
            pkMid = MathF.Max(pkMid, MathF.Max(MathF.Abs(oMidL), MathF.Abs(oMidR)));
            pkHigh = MathF.Max(pkHigh, MathF.Max(MathF.Abs(oHighL), MathF.Abs(oHighR)));
        }

        Volatile.Write(ref _lowPeak, MathF.Max(pkLow, Volatile.Read(ref _lowPeak) * 0.88f));
        Volatile.Write(ref _midPeak, MathF.Max(pkMid, Volatile.Read(ref _midPeak) * 0.88f));
        Volatile.Write(ref _highPeak, MathF.Max(pkHigh, Volatile.Read(ref _highPeak) * 0.88f));
        UpdateAudioMeters(outSum);
    }

    /// <summary>
    /// Evaluates the exact LR4 (24 dB/oct) magnitude response in dB for each band at <paramref name="freqHz"/>.
    /// </summary>
    public static void EvaluateBandResponsesDb(
        double freqHz,
        double lowMidHz,
        double midHighHz,
        double sampleRate,
        out double lowDb,
        out double midDb,
        out double highDb)
    {
        // LR4 = Butterworth 2-pole squared => 2x the dB response of a single Butterworth TptSvfFilter
        double lp1 = 2.0 * TptSvfFilter.EvaluateMagnitudeDb(SvfFilterMode.LowPass, freqHz, lowMidHz, ButterworthRes, sampleRate);
        double hp1 = 2.0 * TptSvfFilter.EvaluateMagnitudeDb(SvfFilterMode.HighPass, freqHz, lowMidHz, ButterworthRes, sampleRate);
        double lp2 = 2.0 * TptSvfFilter.EvaluateMagnitudeDb(SvfFilterMode.LowPass, freqHz, midHighHz, ButterworthRes, sampleRate);
        double hp2 = 2.0 * TptSvfFilter.EvaluateMagnitudeDb(SvfFilterMode.HighPass, freqHz, midHighHz, ButterworthRes, sampleRate);

        lowDb = lp1;
        midDb = hp1 + lp2;
        highDb = hp1 + hp2;
    }
}
