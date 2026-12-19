namespace ModularAudioRouter.Core.Dsp;

/// <summary>
/// Immutable pre-FFT'd stereo impulse response partitioned into B=256 / N=512 uniform Overlap-Save segments.
/// Built off-thread and swapped atomically onto the real-time audio thread via Volatile.Write.
/// </summary>
public sealed class CompiledImpulseResponse
{
    public const int PartitionSize = 256;
    public const int FftSize = 512;
    public const int HalfBins = FftSize / 2 + 1; // 257 Hermitian half-spectrum bins (2x faster complex MAC!)
    public const int MaxPartitions = 576;         // ~3.07 seconds @ 48 kHz (3.34 s @ 44.1 kHz)
    public const int PreviewBins = 96;

    public string Name { get; }
    public int SampleRate { get; }
    public int PartitionCount { get; }
    public double DurationSeconds { get; }
    public float[] PreviewEnvelope { get; }

    // Flattened [PartitionCount * HalfBins] arrays for cache-friendly inner MAC loops
    public float[] IrReL { get; }
    public float[] IrImL { get; }
    public float[] IrReR { get; }
    public float[] IrImR { get; }

    private CompiledImpulseResponse(
        string name,
        int sampleRate,
        int partitionCount,
        double durationSeconds,
        float[] previewEnvelope,
        float[] irReL,
        float[] irImL,
        float[] irReR,
        float[] irImR)
    {
        Name = name;
        SampleRate = sampleRate;
        PartitionCount = partitionCount;
        DurationSeconds = durationSeconds;
        PreviewEnvelope = previewEnvelope;
        IrReL = irReL;
        IrImL = irImL;
        IrReR = irReR;
        IrImR = irImR;
    }

    public static CompiledImpulseResponse Compile(
        string name,
        int sampleRate,
        ReadOnlySpan<float> irLeft,
        ReadOnlySpan<float> irRight,
        bool normalizeEnergy = true)
    {
        int totalFrames = Math.Min(Math.Min(irLeft.Length, irRight.Length), MaxPartitions * PartitionSize);
        if (totalFrames <= 0)
        {
            // Unity Dirac delta fallback
            ReadOnlySpan<float> delta = [1f];
            return Compile(name, sampleRate, delta, delta, normalizeEnergy: false);
        }

        // Compute RMS energy normalization so built-in and user .wav IRs maintain consistent musical loudness
        float scale = 1.0f;
        if (normalizeEnergy)
        {
            double energyL = 0.0;
            double energyR = 0.0;
            for (int i = 0; i < totalFrames; i++)
            {
                energyL += irLeft[i] * irLeft[i];
                energyR += irRight[i] * irRight[i];
            }
            double meanEnergy = 0.5 * (energyL + energyR);
            if (meanEnergy > 1e-9)
            {
                scale = (float)Math.Clamp(1.0 / Math.Sqrt(meanEnergy), 0.02, 8.0);
            }
        }

        int partCount = Math.Clamp((totalFrames + PartitionSize - 1) / PartitionSize, 1, MaxPartitions);
        float[] irReL = new float[partCount * HalfBins];
        float[] irImL = new float[partCount * HalfBins];
        float[] irReR = new float[partCount * HalfBins];
        float[] irImR = new float[partCount * HalfBins];

        float[] workRe = new float[FftSize];
        float[] workIm = new float[FftSize];

        for (int p = 0; p < partCount; p++)
        {
            int srcStart = p * PartitionSize;
            int copyLen = Math.Min(PartitionSize, totalFrames - srcStart);
            int dstOffset = p * HalfBins;

            // Left channel partition FFT
            Array.Clear(workRe);
            Array.Clear(workIm);
            for (int i = 0; i < copyLen; i++) workRe[i] = irLeft[srcStart + i] * scale;
            Radix2Fft.Forward(workRe, workIm);
            Array.Copy(workRe, 0, irReL, dstOffset, HalfBins);
            Array.Copy(workIm, 0, irImL, dstOffset, HalfBins);

            // Right channel partition FFT
            Array.Clear(workRe);
            Array.Clear(workIm);
            for (int i = 0; i < copyLen; i++) workRe[i] = irRight[srcStart + i] * scale;
            Radix2Fft.Forward(workRe, workIm);
            Array.Copy(workRe, 0, irReR, dstOffset, HalfBins);
            Array.Copy(workIm, 0, irImR, dstOffset, HalfBins);
        }

        // Compute 96-bin peak preview envelope for UI display
        float[] preview = new float[PreviewBins];
        float maxEnv = 1e-4f;
        double framesPerBin = (double)totalFrames / PreviewBins;
        for (int b = 0; b < PreviewBins; b++)
        {
            int s0 = (int)(b * framesPerBin);
            int s1 = Math.Min(totalFrames, Math.Max(s0 + 1, (int)((b + 1) * framesPerBin)));
            float pk = 0f;
            for (int s = s0; s < s1; s++)
            {
                float a = MathF.Max(MathF.Abs(irLeft[s]), MathF.Abs(irRight[s]));
                if (a > pk) pk = a;
            }
            preview[b] = pk;
            if (pk > maxEnv) maxEnv = pk;
        }
        float invMax = 1f / maxEnv;
        for (int b = 0; b < PreviewBins; b++) preview[b] = Math.Clamp(preview[b] * invMax, 0f, 1f);

        return new CompiledImpulseResponse(
            name,
            sampleRate,
            partCount,
            (double)totalFrames / Math.Max(8000, sampleRate),
            preview,
            irReL,
            irImL,
            irReR,
            irImR);
    }
}

/// <summary>
/// Real-time zero-allocation Stereo Uniformly Partitioned Overlap-Save FFT Convolver (B=256, N=512).
/// Achieves exact linear convolution with zero extra latency at BlockSize >= 256 (multiples of 256),
/// and seamless 256-sample framing at smaller block sizes (64 / 128).
/// </summary>
public sealed class PartitionedConvolver
{
    private const int B = CompiledImpulseResponse.PartitionSize;
    private const int N = CompiledImpulseResponse.FftSize;
    private const int HalfBins = CompiledImpulseResponse.HalfBins;
    private const int MaxP = CompiledImpulseResponse.MaxPartitions;

    private CompiledImpulseResponse? _activeIr;

    // Overlap-Save previous input history (B samples per channel)
    private readonly float[] _prevInL = new float[B];
    private readonly float[] _prevInR = new float[B];

    // Circular Frequency Delay Line (FDL): flattened [MaxP * HalfBins]
    private readonly float[] _fdlReL = new float[MaxP * HalfBins];
    private readonly float[] _fdlImL = new float[MaxP * HalfBins];
    private readonly float[] _fdlReR = new float[MaxP * HalfBins];
    private readonly float[] _fdlImR = new float[MaxP * HalfBins];
    private int _fdlHead;

    // FFT scratch buffers
    private readonly float[] _fftRe = new float[N];
    private readonly float[] _fftIm = new float[N];
    private readonly float[] _accRe = new float[N];
    private readonly float[] _accIm = new float[N];

    // Sub-block staging buffers (used when engine BlockSize < 256, e.g. 128f or 64f)
    private readonly float[] _stageInL = new float[B];
    private readonly float[] _stageInR = new float[B];
    private readonly float[] _stageOutL = new float[B];
    private readonly float[] _stageOutR = new float[B];
    private int _stagePos;

    public CompiledImpulseResponse? ActiveIr => Volatile.Read(ref _activeIr);

    public void SetImpulseResponse(CompiledImpulseResponse ir)
    {
        Volatile.Write(ref _activeIr, ir);
    }

    public void Reset()
    {
        Array.Clear(_prevInL);
        Array.Clear(_prevInR);
        Array.Clear(_fdlReL);
        Array.Clear(_fdlImL);
        Array.Clear(_fdlReR);
        Array.Clear(_fdlImR);
        Array.Clear(_stageInL);
        Array.Clear(_stageInR);
        Array.Clear(_stageOutL);
        Array.Clear(_stageOutR);
        _fdlHead = 0;
        _stagePos = 0;
    }

    public void ProcessBlock(ReadOnlySpan<float> inL, ReadOnlySpan<float> inR, Span<float> outL, Span<float> outR, int activePartitionLimit = int.MaxValue)
    {
        int count = inL.Length;
        CompiledImpulseResponse? ir = Volatile.Read(ref _activeIr);
        if (ir is null)
        {
            inL.CopyTo(outL);
            inR.CopyTo(outR);
            return;
        }

        int partCount = Math.Clamp(activePartitionLimit, 1, ir.PartitionCount);

        // Fast zero-latency path when BlockSize is a clean multiple of PartitionSize (256, 512, 1024)
        if (_stagePos == 0 && (count % B) == 0)
        {
            for (int off = 0; off < count; off += B)
            {
                ConvolvePartition(
                    inL.Slice(off, B),
                    inR.Slice(off, B),
                    outL.Slice(off, B),
                    outR.Slice(off, B),
                    ir,
                    partCount);
            }
            return;
        }

        // General path for sub-partition block sizes (e.g. 128f or 64f)
        int i = 0;
        while (i < count)
        {
            int step = Math.Min(count - i, B - _stagePos);
            inL.Slice(i, step).CopyTo(_stageInL.AsSpan(_stagePos, step));
            inR.Slice(i, step).CopyTo(_stageInR.AsSpan(_stagePos, step));
            _stageOutL.AsSpan(_stagePos, step).CopyTo(outL.Slice(i, step));
            _stageOutR.AsSpan(_stagePos, step).CopyTo(outR.Slice(i, step));

            _stagePos += step;
            i += step;

            if (_stagePos >= B)
            {
                ConvolvePartition(_stageInL, _stageInR, _stageOutL, _stageOutR, ir, partCount);
                _stagePos = 0;
            }
        }
    }

    private void ConvolvePartition(
        ReadOnlySpan<float> curL,
        ReadOnlySpan<float> curR,
        Span<float> dstL,
        Span<float> dstR,
        CompiledImpulseResponse ir,
        int partCount)
    {
        _fdlHead = (_fdlHead + 1) % MaxP;
        int headOffset = _fdlHead * HalfBins;

        // 1) Forward FFT of Overlap-Save [prevInL | curL] -> store Hermitian half in FDL
        _prevInL.AsSpan().CopyTo(_fftRe.AsSpan(0, B));
        curL.CopyTo(_fftRe.AsSpan(B, B));
        curL.CopyTo(_prevInL);
        Array.Clear(_fftIm);
        Radix2Fft.Forward(_fftRe, _fftIm);
        Array.Copy(_fftRe, 0, _fdlReL, headOffset, HalfBins);
        Array.Copy(_fftIm, 0, _fdlImL, headOffset, HalfBins);

        // 2) Forward FFT of Overlap-Save [prevInR | curR]
        _prevInR.AsSpan().CopyTo(_fftRe.AsSpan(0, B));
        curR.CopyTo(_fftRe.AsSpan(B, B));
        curR.CopyTo(_prevInR);
        Array.Clear(_fftIm);
        Radix2Fft.Forward(_fftRe, _fftIm);
        Array.Copy(_fftRe, 0, _fdlReR, headOffset, HalfBins);
        Array.Copy(_fftIm, 0, _fdlImR, headOffset, HalfBins);

        // 3) Complex MAC + Hermitian mirror + Inverse FFT for Left channel
        AccumulateAndInverse(_fdlReL, _fdlImL, ir.IrReL, ir.IrImL, partCount, dstL);

        // 4) Complex MAC + Hermitian mirror + Inverse FFT for Right channel
        AccumulateAndInverse(_fdlReR, _fdlImR, ir.IrReR, ir.IrImR, partCount, dstR);
    }

    private void AccumulateAndInverse(
        float[] fdlRe,
        float[] fdlIm,
        float[] irRe,
        float[] irIm,
        int partCount,
        Span<float> dst)
    {
        Array.Clear(_accRe, 0, HalfBins);
        Array.Clear(_accIm, 0, HalfBins);

        for (int p = 0; p < partCount; p++)
        {
            int fdlSlot = _fdlHead - p;
            if (fdlSlot < 0) fdlSlot += MaxP;
            int fOff = fdlSlot * HalfBins;
            int hOff = p * HalfBins;

            for (int k = 0; k < HalfBins; k++)
            {
                float xr = fdlRe[fOff + k];
                float xi = fdlIm[fOff + k];
                float hr = irRe[hOff + k];
                float hi = irIm[hOff + k];

                _accRe[k] += xr * hr - xi * hi;
                _accIm[k] += xr * hi + xi * hr;
            }
        }

        // Reconstruct conjugate-symmetric upper half (real-valued signal exact identity!)
        for (int k = 1; k < HalfBins - 1; k++)
        {
            _accRe[N - k] = _accRe[k];
            _accIm[N - k] = -_accIm[k];
        }

        Radix2Fft.Inverse(_accRe, _accIm);

        // Overlap-Save valid linear convolution lives cleanly in second half [B .. N-1]!
        _accRe.AsSpan(B, B).CopyTo(dst);
    }
}
