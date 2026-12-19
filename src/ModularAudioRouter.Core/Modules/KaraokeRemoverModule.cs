using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

public enum KaraokeRemoverMode
{
    KaraokeRemove = 0,
    VocalIsolate = 1,
    FullCenterKill = 2,
}

/// <summary>
/// Phase-Coherent Mid/Side 3-Band Linkwitz-Riley (LR4) Karaoke Vocal Remover &amp; Center Vocal Isolator.
/// Splits BOTH Mid (center) and Side (stereo) through matched 24 dB/oct LR4 crossovers with exact Butterworth
/// all-pass phase alignment so cancelling centered lead vocals (e.g. 180 Hz - 5.8 kHz) leaves punchy bass,
/// drums, cymbals, and stereo instruments completely intact with zero crossover phase swirl.
/// Also provides a simultaneous Extracted Vocal Audio Out!
/// </summary>
public sealed class KaraokeRemoverModule : ModuleBase
{
    public const int InAudio = 0;
    public const int InCancelCv = 1;

    public const int OutBacking = 0;
    public const int OutVocalMonitor = 1;

    public const int ParamMode = 0;
    public const int ParamCancelDepth = 1;
    public const int ParamLowCutHz = 2;
    public const int ParamHighCutHz = 3;
    public const int ParamBassKeep = 4;
    public const int ParamBackingWidth = 5;
    public const int ParamOutputGainDb = 6;

    public static readonly string[] ModeLabels =
    [
        "Karaoke (Remove Vocal)",
        "Vocal Isolate (Acapella)",
        "Full Center Kill (L-R)",
    ];

    // Butterworth 2nd-order Q = 1/sqrt(2) => k = sqrt(2) => res = 1 - sqrt(2)/2
    private const double ButterworthRes = 1.0 - 0.7071067811865475;
    private const double TwoTimesK = 2.0 * 1.4142135623730951;

    // Matched 3-band LR4 + All-Pass crossover on BOTH Mid (M) and Side (S) for 100% phase coherence!
    private TptSvfFilter _lowLp1M, _lowLp2M, _lowHp1M, _lowHp2M;
    private TptSvfFilter _highLp1M, _highLp2M, _highHp1M, _highHp2M, _lowApM;

    private TptSvfFilter _lowLp1S, _lowLp2S, _lowHp1S, _lowHp2S;
    private TptSvfFilter _highLp1S, _highLp2S, _highHp1S, _highHp2S, _lowApS;

    private ParameterSmoother _cancelSmoother;
    private ParameterSmoother _bassKeepSmoother;
    private ParameterSmoother _widthSmoother;
    private ParameterSmoother _outGainSmoother;

    private float _cachedLowHz = -1f;
    private float _cachedHighHz = -1f;

    private float _liveMidEnergy;
    private float _liveSideEnergy;
    private float _liveCancelDepth;

    public override string TypeId => "karaoke_remover";
    public override string DisplayName => "Karaoke Vocal Remover";
    public override ModuleCategory Category => ModuleCategory.Effect;
    public override bool SupportsBypass => true;

    public float LiveMidEnergy => Volatile.Read(ref _liveMidEnergy);
    public float LiveSideEnergy => Volatile.Read(ref _liveSideEnergy);
    public float LiveCancelDepth => Volatile.Read(ref _liveCancelDepth);

    public KaraokeRemoverModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InAudio, "Stereo Song In", PortKind.Audio, PortDirection.Input, "Stereo song from File Reader or System Audio"),
                new PortDescriptor(InCancelCv, "Cancel Depth CV", PortKind.Cv, PortDirection.Input, "Automates vocal removal strength"),
            ],
            [
                new PortDescriptor(OutBacking, "Karaoke Out", PortKind.Audio, PortDirection.Output, "Processed backing track (or isolated vocal in Isolate mode)"),
                new PortDescriptor(OutVocalMonitor, "Vocal Extract", PortKind.Audio, PortDirection.Output, "Simultaneous extracted center vocal band (great for sampling or vocoding)"),
            ],
            [
                new ParameterDescriptor(ParamMode, "mode", "Mode", 0f, 2f, 0f, "", ParameterScale.Enum, ModeLabels),
                new ParameterDescriptor(ParamCancelDepth, "cancel_depth", "Vocal Cancel", 0f, 1f, 0.95f),
                new ParameterDescriptor(ParamLowCutHz, "low_cut_hz", "Bass Keep Below", 60f, 500f, 180f, "Hz", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamHighCutHz, "high_cut_hz", "Air Keep Above", 2000f, 12000f, 5800f, "Hz", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamBassKeep, "bass_keep", "Bass Preserve", 0f, 1f, 1.0f),
                new ParameterDescriptor(ParamBackingWidth, "backing_width", "Backing Width", 0f, 1.5f, 1.0f, "x"),
                new ParameterDescriptor(ParamOutputGainDb, "output_gain_db", "Makeup Gain", -12f, 12f, 1.5f, "dB"),
            ])
    {
        Prepare(SampleRate, BlockSize);
        Reset();
    }

    public override void Prepare(int sampleRate, int blockSize)
    {
        base.Prepare(sampleRate, blockSize);
        _cancelSmoother.Prepare(sampleRate, 12f);
        _bassKeepSmoother.Prepare(sampleRate, 12f);
        _widthSmoother.Prepare(sampleRate, 12f);
        _outGainSmoother.Prepare(sampleRate, 10f);
        _cachedLowHz = -1f;
        _cachedHighHz = -1f;
    }

    public override void Reset()
    {
        base.Reset();
        _lowLp1M.Reset(); _lowLp2M.Reset(); _lowHp1M.Reset(); _lowHp2M.Reset();
        _highLp1M.Reset(); _highLp2M.Reset(); _highHp1M.Reset(); _highHp2M.Reset(); _lowApM.Reset();
        _lowLp1S.Reset(); _lowLp2S.Reset(); _lowHp1S.Reset(); _lowHp2S.Reset();
        _highLp1S.Reset(); _highLp2S.Reset(); _highHp1S.Reset(); _highHp2S.Reset(); _lowApS.Reset();
        _cachedLowHz = -1f;
        _cachedHighHz = -1f;

        _cancelSmoother.Reset(GetParameter(ParamCancelDepth));
        _bassKeepSmoother.Reset(GetParameter(ParamBassKeep));
        _widthSmoother.Reset(GetParameter(ParamBackingWidth));
        _outGainSmoother.Reset(AudioConstants.DbToLinear(GetParameter(ParamOutputGainDb)));
        Volatile.Write(ref _liveMidEnergy, 0f);
        Volatile.Write(ref _liveSideEnergy, 0f);
        Volatile.Write(ref _liveCancelDepth, GetParameter(ParamCancelDepth));
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer input = ctx.GetAudioIn(InAudio);
        AudioBuffer outBacking = ctx.GetAudioOut(OutBacking);
        AudioBuffer outVocal = ctx.GetAudioOut(OutVocalMonitor);

        var mode = (KaraokeRemoverMode)Math.Clamp((int)MathF.Round(GetParameter(ParamMode)), 0, 2);
        float baseCancel = Math.Clamp(GetParameter(ParamCancelDepth), 0f, 1f);
        float lowHz = Math.Clamp(GetParameter(ParamLowCutHz), 60f, 500f);
        float highHz = Math.Clamp(GetParameter(ParamHighCutHz), MathF.Max(lowHz * 2f, 1200f), 12000f);
        float bassKeepTarget = Math.Clamp(GetParameter(ParamBassKeep), 0f, 1f);
        float widthTarget = Math.Clamp(GetParameter(ParamBackingWidth), 0f, 1.5f);
        float outGainTarget = AudioConstants.DbToLinear(Math.Clamp(GetParameter(ParamOutputGainDb), -12f, 12f));

        if (MathF.Abs(lowHz - _cachedLowHz) > 0.25f)
        {
            _lowLp1M.Configure(ctx.SampleRate, lowHz, ButterworthRes);
            _lowLp2M.Configure(ctx.SampleRate, lowHz, ButterworthRes);
            _lowHp1M.Configure(ctx.SampleRate, lowHz, ButterworthRes);
            _lowHp2M.Configure(ctx.SampleRate, lowHz, ButterworthRes);

            _lowLp1S.Configure(ctx.SampleRate, lowHz, ButterworthRes);
            _lowLp2S.Configure(ctx.SampleRate, lowHz, ButterworthRes);
            _lowHp1S.Configure(ctx.SampleRate, lowHz, ButterworthRes);
            _lowHp2S.Configure(ctx.SampleRate, lowHz, ButterworthRes);
            _cachedLowHz = lowHz;
        }

        if (MathF.Abs(highHz - _cachedHighHz) > 0.5f)
        {
            _highLp1M.Configure(ctx.SampleRate, highHz, ButterworthRes);
            _highLp2M.Configure(ctx.SampleRate, highHz, ButterworthRes);
            _highHp1M.Configure(ctx.SampleRate, highHz, ButterworthRes);
            _highHp2M.Configure(ctx.SampleRate, highHz, ButterworthRes);
            _lowApM.Configure(ctx.SampleRate, highHz, ButterworthRes);

            _highLp1S.Configure(ctx.SampleRate, highHz, ButterworthRes);
            _highLp2S.Configure(ctx.SampleRate, highHz, ButterworthRes);
            _highHp1S.Configure(ctx.SampleRate, highHz, ButterworthRes);
            _highHp2S.Configure(ctx.SampleRate, highHz, ButterworthRes);
            _lowApS.Configure(ctx.SampleRate, highHz, ButterworthRes);
            _cachedHighHz = highHz;
        }

        float[]? cancelCv = ctx.IsInputConnected(InCancelCv) ? ctx.GetCvIn(InCancelCv).Values : null;
        float[] srcL = input.Left;
        float[] srcR = input.Right;
        float[] dstL = outBacking.Left;
        float[] dstR = outBacking.Right;
        float[] vocL = outVocal.Left;
        float[] vocR = outVocal.Right;

        float midPeak = 0f;
        float sidePeak = 0f;
        float lastCancel = baseCancel;

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            float inL = srcL[i];
            float inR = srcR[i];

            // M/S encoding: Mid = centered vocals/kick/bass, Side = panned stereo instruments/reverb
            float mid = 0.5f * (inL + inR);
            float side = 0.5f * (inL - inR);

            // Matched phase-coherent LR4 3-band split on Mid
            _lowLp1M.ProcessSample(mid, out float lp1M, out _, out _, out _);
            _lowLp2M.ProcessSample(lp1M, out float lowRawM, out _, out _, out _);
            _lowApM.ProcessSample(lowRawM, out float apLpM, out float apBpM, out float apHpM, out _);
            float mLow = (float)(apLpM + apHpM - TwoTimesK * apBpM);

            _lowHp1M.ProcessSample(mid, out _, out _, out float hp1M, out _);
            _lowHp2M.ProcessSample(hp1M, out _, out _, out float highBranchM, out _);

            _highLp1M.ProcessSample(highBranchM, out float mLp1M, out _, out _, out _);
            _highLp2M.ProcessSample(mLp1M, out float mVoc, out _, out _, out _);

            _highHp1M.ProcessSample(highBranchM, out _, out _, out float hHp1M, out _);
            _highHp2M.ProcessSample(hHp1M, out _, out _, out float mAir, out _);

            // Matched phase-coherent LR4 3-band split on Side (keeps M + S and M - S 100% phase-locked!)
            _lowLp1S.ProcessSample(side, out float lp1S, out _, out _, out _);
            _lowLp2S.ProcessSample(lp1S, out float lowRawS, out _, out _, out _);
            _lowApS.ProcessSample(lowRawS, out float apLpS, out float apBpS, out float apHpS, out _);
            float sLow = (float)(apLpS + apHpS - TwoTimesK * apBpS);

            _lowHp1S.ProcessSample(side, out _, out _, out float hp1S, out _);
            _lowHp2S.ProcessSample(hp1S, out _, out _, out float highBranchS, out _);

            _highLp1S.ProcessSample(highBranchS, out float mLp1S, out _, out _, out _);
            _highLp2S.ProcessSample(mLp1S, out float sVoc, out _, out _, out _);

            _highHp1S.ProcessSample(highBranchS, out _, out _, out float hHp1S, out _);
            _highHp2S.ProcessSample(hHp1S, out _, out _, out float sAir, out _);

            float sTotal = sLow + sVoc + sAir;

            float targetCancel = Math.Clamp(baseCancel + (cancelCv is not null ? cancelCv[i] * 0.5f : 0f), 0f, 1f);
            float cancel = _cancelSmoother.Next(targetCancel);
            float bassKeep = _bassKeepSmoother.Next(bassKeepTarget);
            float width = _widthSmoother.Next(widthTarget);
            float outGain = _outGainSmoother.Next(outGainTarget);
            lastCancel = cancel;

            // Simultaneous extracted vocal band monitor (always available on OutVocalMonitor!)
            float extractedVocal = mVoc;
            vocL[i] = extractedVocal;
            vocR[i] = extractedVocal;

            float outMid;
            float outSide;
            switch (mode)
            {
                case KaraokeRemoverMode.VocalIsolate:
                    // Keep centered vocal band, duck Side and outer bands according to cancel/depth
                    outMid = mVoc + (mLow + mAir) * (1f - cancel * 0.92f);
                    outSide = sTotal * (1f - cancel) * width;
                    break;

                case KaraokeRemoverMode.FullCenterKill:
                    // Classic L-R center cancellation with optional bass punch rescue
                    outMid = mLow * bassKeep + (mVoc + mAir) * (1f - cancel);
                    outSide = sTotal * width;
                    break;

                default: // KaraokeRemove
                    // Surgically remove ONLY centered vocal band while preserving centered bass + air + full stereo Side
                    outMid = mLow * (1f - cancel * (1f - bassKeep)) + mVoc * (1f - cancel) + mAir * (1f - cancel * 0.25f);
                    outSide = sTotal * width;
                    break;
            }

            // Reconstruct stereo L/R cleanly with full 32-bit float headroom
            dstL[i] = (outMid + outSide) * outGain;
            dstR[i] = (outMid - outSide) * outGain;

            midPeak = MathF.Max(midPeak, MathF.Abs(mVoc));
            sidePeak = MathF.Max(sidePeak, MathF.Abs(sVoc));
        }

        Volatile.Write(ref _liveMidEnergy, midPeak);
        Volatile.Write(ref _liveSideEnergy, sidePeak);
        Volatile.Write(ref _liveCancelDepth, lastCancel);
        UpdateAudioMeters(outBacking);
    }
}
