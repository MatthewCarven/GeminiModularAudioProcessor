using System.Runtime.InteropServices;

namespace ModularAudioRouter.Core.Dsp;

public enum LufsTargetPreset
{
    Off = 0,
    StreamingMinus14 = 1,
    PodcastMinus16 = 2,
    BroadcastMinus23 = 3,
    ClubLoudMinus9 = 4,
    Custom = 5,
}

public sealed record LufsNormalizationOptions(
    bool Enabled = false,
    float TargetLufs = -14.0f,
    float TruePeakCeilingDb = -1.0f)
{
    public static LufsNormalizationOptions Disabled { get; } = new(false, -14.0f, -1.0f);

    public static LufsNormalizationOptions FromPreset(LufsTargetPreset preset, float customTarget = -14f, float customCeiling = -1f) => preset switch
    {
        LufsTargetPreset.StreamingMinus14 => new(true, -14.0f, -1.0f),
        LufsTargetPreset.PodcastMinus16 => new(true, -16.0f, -1.0f),
        LufsTargetPreset.BroadcastMinus23 => new(true, -23.0f, -1.0f),
        LufsTargetPreset.ClubLoudMinus9 => new(true, -9.0f, -0.3f),
        LufsTargetPreset.Custom => new(true, Math.Clamp(customTarget, -30f, -5f), Math.Clamp(customCeiling, -6f, -0.1f)),
        _ => Disabled,
    };

    public static string GetPresetLabel(LufsTargetPreset preset) => preset switch
    {
        LufsTargetPreset.Off => "Off (Raw Patch Output)",
        LufsTargetPreset.StreamingMinus14 => "-14 LUFS / -1.0 dBTP (YouTube / Spotify)",
        LufsTargetPreset.PodcastMinus16 => "-16 LUFS / -1.0 dBTP (Podcast / Broadcast)",
        LufsTargetPreset.BroadcastMinus23 => "-23 LUFS / -1.0 dBTP (EBU R128 TV / Film)",
        LufsTargetPreset.ClubLoudMinus9 => "-9 LUFS / -0.3 dBTP (Club / Loud Master)",
        LufsTargetPreset.Custom => "Custom LUFS Target...",
        _ => preset.ToString(),
    };
}

public sealed record LoudnessMeasurement(
    double MeasuredLufs,
    double MeasuredTruePeakDb,
    double AppliedGainDb,
    double FinalLufs,
    double FinalTruePeakDb);

/// <summary>
/// Full ITU-R BS.1770-4 stereo Integrated Loudness meter (K-weighting + 400 ms blocks with 75% overlap +
/// absolute -70 LKFS and relative -10 LU gating) and 4x Catmull-Rom inter-sample True-Peak detector.
/// </summary>
public sealed class Itu1770LoudnessMeter
{
    private const double AbsoluteGateLufs = -70.0;
    private const double RelativeGateOffsetLu = -10.0;

    private readonly int _sampleRate;
    private readonly int _hopSamples; // 100 ms chunk
    private readonly double[] _hopEnergies = new double[4]; // sliding 4 x 100ms = 400ms block
    private readonly List<double> _blockEnergies = [];

    private BiquadFilter _kShelfL, _kShelfR;
    private BiquadFilter _kHpL, _kHpR;
    private double _currentHopSum;
    private int _samplesInHop;
    private int _hopsCompleted;
    private double _totalSumSq;
    private long _totalFrames;

    // 4-point Catmull-Rom true-peak history
    private float _tpL0, _tpL1, _tpL2;
    private float _tpR0, _tpR1, _tpR2;
    private float _maxTruePeakLin;

    public double TruePeakDb => _maxTruePeakLin > 1e-6f
        ? 20.0 * Math.Log10(_maxTruePeakLin)
        : -120.0;

    public Itu1770LoudnessMeter(int sampleRate)
    {
        _sampleRate = Math.Max(8000, sampleRate);
        _hopSamples = Math.Max(1, _sampleRate / 10); // 100 ms

        _kShelfL.Configure(BiquadFilterType.HighShelf, _sampleRate, 1681.97, 0.70710678, 4.0);
        _kShelfR.Configure(BiquadFilterType.HighShelf, _sampleRate, 1681.97, 0.70710678, 4.0);
        _kHpL.Configure(BiquadFilterType.HighPass, _sampleRate, 38.135, 0.500327);
        _kHpR.Configure(BiquadFilterType.HighPass, _sampleRate, 38.135, 0.500327);
    }

    public void ProcessInterleaved(ReadOnlySpan<float> interleavedStereo)
    {
        int frames = interleavedStereo.Length / 2;
        for (int i = 0; i < frames; i++)
        {
            float l = interleavedStereo[i * 2];
            float r = interleavedStereo[i * 2 + 1];

            // 4x oversampled Catmull-Rom inter-sample True Peak
            float tpL = EstimateTruePeak4x(_tpL0, _tpL1, _tpL2, l);
            float tpR = EstimateTruePeak4x(_tpR0, _tpR1, _tpR2, r);
            _tpL0 = _tpL1; _tpL1 = _tpL2; _tpL2 = l;
            _tpR0 = _tpR1; _tpR1 = _tpR2; _tpR2 = r;
            float tp = MathF.Max(tpL, tpR);
            if (tp > _maxTruePeakLin) _maxTruePeakLin = tp;

            // K-weighted energy (L + R channel weights = 1.0 each per ITU-R BS.1770-4)
            float kl = _kHpL.ProcessSample(_kShelfL.ProcessSample(l));
            float kr = _kHpR.ProcessSample(_kShelfR.ProcessSample(r));
            double sq = (double)kl * kl + (double)kr * kr;

            _currentHopSum += sq;
            _totalSumSq += sq;
            _totalFrames++;
            _samplesInHop++;

            if (_samplesInHop >= _hopSamples)
            {
                double hopMean = _currentHopSum / _samplesInHop;
                _hopEnergies[_hopsCompleted & 3] = hopMean;
                _hopsCompleted++;
                _currentHopSum = 0.0;
                _samplesInHop = 0;

                if (_hopsCompleted >= 4)
                {
                    double blockMean = 0.25 * (_hopEnergies[0] + _hopEnergies[1] + _hopEnergies[2] + _hopEnergies[3]);
                    _blockEnergies.Add(blockMean);
                }
            }
        }
    }

    public double ComputeIntegratedLufs()
    {
        if (_totalFrames == 0)
        {
            return -120.0;
        }

        // If clip is shorter than 400 ms, fall back cleanly to ungated whole-clip K-weighted loudness
        if (_blockEnergies.Count == 0)
        {
            double mean = _totalSumSq / _totalFrames;
            return mean > 1e-12 ? -0.691 + 10.0 * Math.Log10(mean) : -120.0;
        }

        // Stage 1: Absolute gate (> -70.0 LKFS)
        double absSum = 0.0;
        int absCount = 0;
        for (int i = 0; i < _blockEnergies.Count; i++)
        {
            double z = _blockEnergies[i];
            if (z <= 1e-12) continue;
            double l = -0.691 + 10.0 * Math.Log10(z);
            if (l > AbsoluteGateLufs)
            {
                absSum += z;
                absCount++;
            }
        }

        if (absCount == 0)
        {
            return -120.0;
        }

        double ungatedLufs = -0.691 + 10.0 * Math.Log10(absSum / absCount);
        double relativeThreshold = ungatedLufs + RelativeGateOffsetLu;

        // Stage 2: Relative gate (> ungatedLufs - 10 LU)
        double relSum = 0.0;
        int relCount = 0;
        for (int i = 0; i < _blockEnergies.Count; i++)
        {
            double z = _blockEnergies[i];
            if (z <= 1e-12) continue;
            double l = -0.691 + 10.0 * Math.Log10(z);
            if (l > AbsoluteGateLufs && l > relativeThreshold)
            {
                relSum += z;
                relCount++;
            }
        }

        if (relCount == 0)
        {
            return ungatedLufs;
        }

        return -0.691 + 10.0 * Math.Log10(relSum / relCount);
    }

    internal static float EstimateTruePeak4x(float y0, float y1, float y2, float y3)
    {
        float p = MathF.Max(MathF.Abs(y1), MathF.Abs(y2));
        // Quarter, half, and three-quarter Catmull-Rom cubic interpolation between y1 and y2
        float a = -0.5f * y0 + 1.5f * y1 - 1.5f * y2 + 0.5f * y3;
        float b = y0 - 2.5f * y1 + 2.0f * y2 - 0.5f * y3;
        float c = -0.5f * y0 + 0.5f * y2;
        float d = y1;

        float q1 = MathF.Abs(((a * 0.25f + b) * 0.25f + c) * 0.25f + d);
        float q2 = MathF.Abs(((a * 0.50f + b) * 0.50f + c) * 0.50f + d);
        float q3 = MathF.Abs(((a * 0.75f + b) * 0.75f + c) * 0.75f + d);

        return MathF.Max(p, MathF.Max(q1, MathF.Max(q2, q3)));
    }
}

/// <summary>
/// Streaming two-pass Auto-LUFS mastering normalizer + 4 ms look-ahead True-Peak brickwall limiter.
/// Reads raw stereo float32 PCM from disk (constant low RAM even for multi-hour recordings),
/// applies exact integrated loudness gain, enforces true-peak ceiling, and pipes directly to output.
/// </summary>
public static class LufsMasterProcessor
{
    public static LoudnessMeasurement MeasureRawPcmFile(string rawF32Path, int sampleRate, CancellationToken ct = default)
    {
        var meter = new Itu1770LoudnessMeter(sampleRate);
        float[] chunk = new float[8192];
        Span<byte> byteSpan = MemoryMarshal.AsBytes(chunk.AsSpan());

        using var fs = new FileStream(rawF32Path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int bytesRead = fs.Read(byteSpan);
            if (bytesRead <= 0) break;
            int floatCount = (bytesRead / (sizeof(float) * 2)) * 2;
            if (floatCount > 0)
            {
                meter.ProcessInterleaved(chunk.AsSpan(0, floatCount));
            }
        }

        double lufs = meter.ComputeIntegratedLufs();
        double tp = meter.TruePeakDb;
        return new LoudnessMeasurement(lufs, tp, 0.0, lufs, tp);
    }

    public static LoudnessMeasurement NormalizeAndLimitRawPcmFile(
        string rawF32Path,
        int sampleRate,
        LufsNormalizationOptions options,
        Action<ReadOnlySpan<float>> writeOutputInterleaved,
        Action<float>? progressFraction = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(writeOutputInterleaved);

        LoudnessMeasurement initial = MeasureRawPcmFile(rawF32Path, sampleRate, ct);
        double targetLufs = Math.Clamp(options.TargetLufs, -30.0, -5.0);
        double ceilingDb = Math.Clamp(options.TruePeakCeilingDb, -6.0, -0.05);
        double ceilingLin = Math.Pow(10.0, ceilingDb / 20.0);

        // If audio is essentially digital silence, apply 0 dB gain so noise isn't amplified
        double gainDb = initial.MeasuredLufs <= -69.0
            ? 0.0
            : Math.Clamp(targetLufs - initial.MeasuredLufs, -24.0, 24.0);
        float gainLin = (float)Math.Pow(10.0, gainDb / 20.0);

        // Look-ahead brickwall True-Peak limiter (4 ms look-ahead)
        int lookAheadSamples = Math.Clamp((int)Math.Round(0.004 * sampleRate), 8, 512);
        int delaySize = 1;
        while (delaySize < lookAheadSamples + 16) delaySize <<= 1;
        int delayMask = delaySize - 1;
        float[] delayL = new float[delaySize];
        float[] delayR = new float[delaySize];
        int delayWrite = 0;

        double attackCoeff = 1.0 - Math.Exp(-4.5 / Math.Max(1.0, lookAheadSamples));
        double fastRelCoeff = 1.0 - Math.Exp(-1.0 / (0.085 * sampleRate));
        double slowRelCoeff = 1.0 - Math.Exp(-1.0 / (0.400 * sampleRate));
        double gainEnv = 1.0;
        double slowGainEnv = 1.0;

        float tpL0 = 0f, tpL1 = 0f, tpL2 = 0f;
        float tpR0 = 0f, tpR1 = 0f, tpR2 = 0f;

        var finalMeter = new Itu1770LoudnessMeter(sampleRate);

        float[] inBuf = new float[4096];
        float[] outBuf = new float[4096];
        Span<byte> inBytes = MemoryMarshal.AsBytes(inBuf.AsSpan());

        using var fs = new FileStream(rawF32Path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
        long totalBytes = Math.Max(1L, fs.Length);
        long readTotalBytes = 0;
        long totalInputFrames = 0;
        long emittedFrames = 0;
        long primingRemaining = lookAheadSamples;

        void ProcessFrame(float inL, float inR, ref int outCursor)
        {
            float tpL = Itu1770LoudnessMeter.EstimateTruePeak4x(tpL0, tpL1, tpL2, inL);
            float tpR = Itu1770LoudnessMeter.EstimateTruePeak4x(tpR0, tpR1, tpR2, inR);
            tpL0 = tpL1; tpL1 = tpL2; tpL2 = inL;
            tpR0 = tpR1; tpR1 = tpR2; tpR2 = inR;

            float peak = MathF.Max(MathF.Max(MathF.Abs(inL), MathF.Abs(inR)), MathF.Max(tpL, tpR));
            double desiredGain = peak > ceilingLin ? (ceilingLin / Math.Max(1e-9, peak)) : 1.0;

            if (desiredGain < gainEnv)
            {
                gainEnv += attackCoeff * (desiredGain - gainEnv);
            }
            else
            {
                double fast = gainEnv + fastRelCoeff * (desiredGain - gainEnv);
                double slow = slowGainEnv + slowRelCoeff * (desiredGain - slowGainEnv);
                gainEnv = Math.Min(fast, slow);
            }
            slowGainEnv += (desiredGain < slowGainEnv ? attackCoeff * 0.25 : slowRelCoeff) * (desiredGain - slowGainEnv);

            delayL[delayWrite] = inL;
            delayR[delayWrite] = inR;
            int readIdx = (delayWrite - lookAheadSamples) & delayMask;
            float dl = delayL[readIdx];
            float dr = delayR[readIdx];
            delayWrite = (delayWrite + 1) & delayMask;

            if (primingRemaining > 0)
            {
                primingRemaining--;
                return;
            }

            float g = (float)gainEnv;
            float ol = Math.Clamp(dl * g, -(float)ceilingLin, (float)ceilingLin);
            float or = Math.Clamp(dr * g, -(float)ceilingLin, (float)ceilingLin);

            outBuf[outCursor++] = ol;
            outBuf[outCursor++] = or;
            emittedFrames++;

            if (outCursor >= outBuf.Length)
            {
                ReadOnlySpan<float> span = outBuf.AsSpan(0, outCursor);
                finalMeter.ProcessInterleaved(span);
                writeOutputInterleaved(span);
                outCursor = 0;
            }
        }

        int outPos = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int bytesRead = fs.Read(inBytes);
            if (bytesRead <= 0) break;
            readTotalBytes += bytesRead;

            int frames = bytesRead / (sizeof(float) * 2);
            totalInputFrames += frames;
            for (int i = 0; i < frames; i++)
            {
                float l = inBuf[i * 2] * gainLin;
                float r = inBuf[i * 2 + 1] * gainLin;
                ProcessFrame(l, r, ref outPos);
            }

            progressFraction?.Invoke(Math.Clamp((float)((double)readTotalBytes / totalBytes), 0f, 0.99f));
        }

        // Flush exact look-ahead latency frames so output frame count matches input frame count 1:1
        long remainingToFlush = totalInputFrames - emittedFrames;
        for (long i = 0; i < remainingToFlush; i++)
        {
            ProcessFrame(0f, 0f, ref outPos);
        }

        if (outPos > 0)
        {
            ReadOnlySpan<float> tail = outBuf.AsSpan(0, outPos);
            finalMeter.ProcessInterleaved(tail);
            writeOutputInterleaved(tail);
        }

        progressFraction?.Invoke(1f);

        return new LoudnessMeasurement(
            MeasuredLufs: initial.MeasuredLufs,
            MeasuredTruePeakDb: initial.MeasuredTruePeakDb,
            AppliedGainDb: gainDb,
            FinalLufs: finalMeter.ComputeIntegratedLufs(),
            FinalTruePeakDb: finalMeter.TruePeakDb);
    }
}
