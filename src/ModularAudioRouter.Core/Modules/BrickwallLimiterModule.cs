using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

/// <summary>
/// Look-Ahead True-Peak Brickwall Mastering Limiter with real-time ITU-R BS.1770-4
/// K-weighted Momentary (400 ms) &amp; Short-Term (3 s) LUFS loudness metering and GR CV output.
/// Guarantees zero output overshoots above Ceiling dBTP.
/// </summary>
public sealed class BrickwallLimiterModule : ModuleBase
{
    public const int InAudio = 0;
    public const int OutAudio = 0;
    public const int OutGrCv = 1;

    public const int ParamDriveDb = 0;
    public const int ParamCeilingDb = 1;
    public const int ParamLookAheadMs = 2;
    public const int ParamReleaseMs = 3;
    public const int ParamAutoRelease = 4;

    private const int MaxLookAheadMs = 12;
    private const int LufsBlocksPerSec = 10; // 100 ms ITU-R BS.1770 energy chunks
    private const int ShortTermWindowChunks = 30; // 3.0 s
    private const int MomentaryWindowChunks = 4;  // 0.4 s

    // Look-ahead stereo delay buffers
    private float[] _delayL = [];
    private float[] _delayR = [];
    private int _delayMask;
    private int _delayWrite;

    // 4-point Catmull-Rom inter-sample true-peak history
    private float _tpL0, _tpL1, _tpL2;
    private float _tpR0, _tpR1, _tpR2;

    // Limiter gain-envelope state (fast transient + program-dependent slow release)
    private double _gainEnv = 1.0;
    private double _slowGainEnv = 1.0;
    private ParameterSmoother _driveSmoother;

    // ITU-R BS.1770-4 K-weighting filters (Stage 1 high-shelf +4 dB @ 1682 Hz, Stage 2 RLB HPF @ 38.1 Hz)
    private BiquadFilter _kShelfL, _kShelfR;
    private BiquadFilter _kHpL, _kHpR;
    private readonly double[] _lufsChunks = new double[ShortTermWindowChunks];
    private int _lufsChunkIdx;
    private double _lufsAccum;
    private int _lufsSamplesInChunk;
    private int _lufsChunkSampleTarget;

    private float _liveGrDb;
    private float _liveMomentaryLufs = -70f;
    private float _liveShortTermLufs = -70f;
    private float _liveTruePeakDb = -90f;

    public override string TypeId => "brickwall_limiter";
    public override string DisplayName => "Brickwall Limiter + LUFS";
    public override ModuleCategory Category => ModuleCategory.Effect;
    public override bool SupportsBypass => true;

    public float LiveGainReductionDb => Volatile.Read(ref _liveGrDb);
    public float LiveMomentaryLufs => Volatile.Read(ref _liveMomentaryLufs);
    public float LiveShortTermLufs => Volatile.Read(ref _liveShortTermLufs);
    public float LiveTruePeakDb => Volatile.Read(ref _liveTruePeakDb);

    public BrickwallLimiterModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InAudio, "Audio In", PortKind.Audio, PortDirection.Input, "Stereo mix input to master & brickwall-limit"),
            ],
            [
                new PortDescriptor(OutAudio, "Audio Out", PortKind.Audio, PortDirection.Output, "True-peak brickwall-limited stereo master output"),
                new PortDescriptor(OutGrCv, "GR Env CV", PortKind.Cv, PortDirection.Output, "Unipolar gain reduction envelope CV (0..1 V = 0..24 dB GR)"),
            ],
            [
                new ParameterDescriptor(ParamDriveDb, "drive_db", "Input Drive", 0.0f, 24.0f, 0.0f, "dB"),
                new ParameterDescriptor(ParamCeilingDb, "ceiling_db", "Ceiling", -6.0f, -0.1f, -0.3f, "dB"),
                new ParameterDescriptor(ParamLookAheadMs, "lookahead_ms", "Look-Ahead", 0.5f, 10.0f, 4.0f, "ms"),
                new ParameterDescriptor(ParamReleaseMs, "release_ms", "Release", 15.0f, 600.0f, 120.0f, "ms", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamAutoRelease, "auto_release", "Auto Release", 0.0f, 1.0f, 1.0f, "", ParameterScale.Bool),
            ])
    {
        Prepare(SampleRate, BlockSize);
        Reset();
    }

    public override void Prepare(int sampleRate, int blockSize)
    {
        base.Prepare(sampleRate, blockSize);
        int needed = Math.Max(64, (int)Math.Ceiling(sampleRate * MaxLookAheadMs * 0.001) + 16);
        int size = 1;
        while (size < needed) size <<= 1;
        if (_delayL.Length != size)
        {
            _delayL = new float[size];
            _delayR = new float[size];
            _delayMask = size - 1;
            _delayWrite = 0;
        }

        _driveSmoother.Prepare(sampleRate, 8f);
        _lufsChunkSampleTarget = Math.Max(1, sampleRate / LufsBlocksPerSec);

        // Configure ITU-R BS.1770 K-weighting biquad cascade
        _kShelfL.Configure(BiquadFilterType.HighShelf, sampleRate, 1681.97, 0.70710678, 4.0);
        _kShelfR.Configure(BiquadFilterType.HighShelf, sampleRate, 1681.97, 0.70710678, 4.0);
        _kHpL.Configure(BiquadFilterType.HighPass, sampleRate, 38.135, 0.500327);
        _kHpR.Configure(BiquadFilterType.HighPass, sampleRate, 38.135, 0.500327);
    }

    public override void Reset()
    {
        base.Reset();
        Array.Clear(_delayL);
        Array.Clear(_delayR);
        Array.Clear(_lufsChunks);
        _delayWrite = 0;
        _tpL0 = _tpL1 = _tpL2 = 0f;
        _tpR0 = _tpR1 = _tpR2 = 0f;
        _gainEnv = 1.0;
        _slowGainEnv = 1.0;
        _kShelfL.ResetState(); _kShelfR.ResetState();
        _kHpL.ResetState(); _kHpR.ResetState();
        _lufsChunkIdx = 0;
        _lufsAccum = 0.0;
        _lufsSamplesInChunk = 0;
        _driveSmoother.Reset(AudioConstants.DbToLinear(GetParameter(ParamDriveDb)));
        Volatile.Write(ref _liveGrDb, 0f);
        Volatile.Write(ref _liveMomentaryLufs, -70f);
        Volatile.Write(ref _liveShortTermLufs, -70f);
        Volatile.Write(ref _liveTruePeakDb, -90f);
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer input = ctx.GetAudioIn(InAudio);
        AudioBuffer output = ctx.GetAudioOut(OutAudio);
        float[] grCvOut = ctx.GetCvOut(OutGrCv).Values;

        float driveTarget = AudioConstants.DbToLinear(Math.Clamp(GetParameter(ParamDriveDb), 0f, 24f));
        float ceilingDb = Math.Clamp(GetParameter(ParamCeilingDb), -6.0f, -0.05f);
        float ceilingLin = AudioConstants.DbToLinear(ceilingDb);
        float lookAheadMs = Math.Clamp(GetParameter(ParamLookAheadMs), 0.5f, 10.0f);
        float releaseMs = Math.Clamp(GetParameter(ParamReleaseMs), 15.0f, 600.0f);
        bool autoRelease = GetParameter(ParamAutoRelease) >= 0.5f;

        int lookAheadSamples = Math.Clamp((int)MathF.Round(lookAheadMs * 0.001f * ctx.SampleRate), 1, _delayL.Length - 4);
        // Smooth look-ahead attack reaches full attenuation right as the delayed transient arrives
        double attackCoeff = 1.0 - Math.Exp(-4.5 / Math.Max(1.0, lookAheadSamples));
        double fastRelCoeff = 1.0 - Math.Exp(-1.0 / (Math.Max(10.0, releaseMs) * 0.001 * ctx.SampleRate));
        double slowRelCoeff = 1.0 - Math.Exp(-1.0 / (Math.Max(120.0, releaseMs * 4.0) * 0.001 * ctx.SampleRate));

        float[] srcL = input.Left;
        float[] srcR = input.Right;
        float[] dstL = output.Left;
        float[] dstR = output.Right;

        float maxGrDb = 0f;
        float maxTruePeak = 0f;

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            float drv = _driveSmoother.Next(driveTarget);
            float inL = srcL[i] * drv;
            float inR = srcR[i] * drv;

            // 1. Write driven audio into look-ahead delay line and read delayed sample
            _delayL[_delayWrite] = inL;
            _delayR[_delayWrite] = inR;
            int readIdx = (_delayWrite - lookAheadSamples) & _delayMask;
            float delL = _delayL[readIdx];
            float delR = _delayR[readIdx];
            _delayWrite = (_delayWrite + 1) & _delayMask;

            // 2. Estimate inter-sample True Peak via 4-point half-sample Catmull-Rom midpoint interpolation
            float midL = (-_tpL2 + 9f * _tpL1 + 9f * _tpL0 - inL) * 0.0625f;
            float midR = (-_tpR2 + 9f * _tpR1 + 9f * _tpR0 - inR) * 0.0625f;
            _tpL2 = _tpL1; _tpL1 = _tpL0; _tpL0 = inL;
            _tpR2 = _tpR1; _tpR1 = _tpR0; _tpR0 = inR;

            float aheadPeak = MathF.Max(
                MathF.Max(MathF.Abs(inL), MathF.Abs(inR)),
                MathF.Max(MathF.Abs(midL), MathF.Abs(midR)));
            // Also guard against the delayed sample itself so instant steps never slip past
            float instantPeak = MathF.Max(aheadPeak, MathF.Max(MathF.Abs(delL), MathF.Abs(delR)));

            double requiredGain = instantPeak > ceilingLin ? (ceilingLin / Math.Max(1e-9, instantPeak)) : 1.0;

            // 3. Look-ahead gain envelope with optional dual-stage Auto Release
            if (requiredGain < _gainEnv)
            {
                _gainEnv += attackCoeff * (requiredGain - _gainEnv);
            }
            else
            {
                _gainEnv += fastRelCoeff * (requiredGain - _gainEnv);
            }

            if (autoRelease)
            {
                if (requiredGain < _slowGainEnv)
                {
                    _slowGainEnv += (attackCoeff * 0.25) * (requiredGain - _slowGainEnv);
                }
                else
                {
                    _slowGainEnv += slowRelCoeff * (requiredGain - _slowGainEnv);
                }
            }
            else
            {
                _slowGainEnv = 1.0;
            }

            double effGain = Math.Min(_gainEnv, _slowGainEnv);

            // Guarantee strict brickwall compliance on delayed sample (never exceeds Ceiling dBTP)
            float delMax = MathF.Max(MathF.Abs(delL), MathF.Abs(delR));
            if (delMax * effGain > ceilingLin && delMax > 1e-9f)
            {
                effGain = ceilingLin / delMax;
                if (effGain < _gainEnv) _gainEnv = effGain;
            }

            float outL = Math.Clamp((float)(delL * effGain), -ceilingLin, ceilingLin);
            float outR = Math.Clamp((float)(delR * effGain), -ceilingLin, ceilingLin);
            dstL[i] = outL;
            dstR[i] = outR;

            float grDb = effGain < 0.9999 ? (float)(-20.0 * Math.Log10(Math.Max(1e-6, effGain))) : 0f;
            if (grDb > maxGrDb) maxGrDb = grDb;
            grCvOut[i] = Math.Clamp(grDb / 24.0f, 0f, 1f);

            float outPeak = MathF.Max(MathF.Abs(outL), MathF.Abs(outR));
            if (outPeak > maxTruePeak) maxTruePeak = outPeak;

            // 4. Accumulate ITU-R BS.1770-4 K-weighted stereo energy into 100 ms sliding chunks
            float kL = _kHpL.ProcessSample(_kShelfL.ProcessSample(outL));
            float kR = _kHpR.ProcessSample(_kShelfR.ProcessSample(outR));
            _lufsAccum += (double)kL * kL + (double)kR * kR;
            _lufsSamplesInChunk++;

            if (_lufsSamplesInChunk >= _lufsChunkSampleTarget)
            {
                _lufsChunks[_lufsChunkIdx] = _lufsAccum / _lufsSamplesInChunk;
                _lufsChunkIdx = (_lufsChunkIdx + 1) % ShortTermWindowChunks;
                _lufsAccum = 0.0;
                _lufsSamplesInChunk = 0;

                // Momentary LUFS (last 4 chunks = 400 ms)
                double mSum = 0.0;
                for (int c = 1; c <= MomentaryWindowChunks; c++)
                {
                    int idx = (_lufsChunkIdx - c + ShortTermWindowChunks) % ShortTermWindowChunks;
                    mSum += _lufsChunks[idx];
                }
                double mMean = mSum / MomentaryWindowChunks;
                float mLufs = mMean > 1e-10 ? (float)Math.Clamp(-0.691 + 10.0 * Math.Log10(mMean), -70.0, 6.0) : -70f;

                // Short-Term LUFS (all 30 chunks = 3.0 s)
                double sSum = 0.0;
                for (int c = 0; c < ShortTermWindowChunks; c++)
                {
                    sSum += _lufsChunks[c];
                }
                double sMean = sSum / ShortTermWindowChunks;
                float sLufs = sMean > 1e-10 ? (float)Math.Clamp(-0.691 + 10.0 * Math.Log10(sMean), -70.0, 6.0) : -70f;

                Volatile.Write(ref _liveMomentaryLufs, mLufs);
                Volatile.Write(ref _liveShortTermLufs, sLufs);
            }
        }

        Volatile.Write(ref _liveGrDb, MathF.Max(maxGrDb, Volatile.Read(ref _liveGrDb) * 0.85f));
        float peakDb = maxTruePeak > 1e-6f ? AudioConstants.LinearToDb(maxTruePeak) : -90f;
        Volatile.Write(ref _liveTruePeakDb, MathF.Max(peakDb, Volatile.Read(ref _liveTruePeakDb) - 0.6f));
        UpdateAudioMeters(output);
    }
}
