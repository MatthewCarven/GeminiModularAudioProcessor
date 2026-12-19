namespace ModularAudioRouter.Core.Dsp;

/// <summary>
/// Real-time zero-allocation YIN fundamental frequency (f0) pitch detector (de Cheveigné &amp; Kawahara 2002)
/// optimized for human singing voices (65 Hz - 1250 Hz) via anti-aliased decimation, CMND dip picking,
/// sub-sample parabolic refinement, and 3-frame median glitch rejection.
/// </summary>
public sealed class YinPitchDetector
{
    private const int AnalysisWindow = 320;
    private const int HopDecimated = 128; // ~5.3 ms update rate at 48 kHz (decim=2)
    private const int MaxLagCapacity = 420;
    private const int FrameCapacity = AnalysisWindow + MaxLagCapacity;

    private BiquadFilter _antiAliasLp;
    private int _sampleRate = 48000;
    private int _decimation = 2;
    private double _decimatedRate = 24000.0;
    private int _minLag = 19;
    private int _maxLag = 370;

    private readonly float[] _ring = new float[FrameCapacity];
    private readonly float[] _frame = new float[FrameCapacity];
    private readonly float[] _diff = new float[MaxLagCapacity + 1];
    private readonly float[] _cmnd = new float[MaxLagCapacity + 1];

    private int _ringWritePos;
    private int _decimCounter;
    private int _hopCounter;

    // 3-frame median history for octave/consonant glitch rejection
    private float _med0 = 60f;
    private float _med1 = 60f;
    private float _med2 = 60f;
    private int _voicedStreak;

    public float FrequencyHz { get; private set; }
    public float MidiNote { get; private set; } = 60f;
    public float Confidence { get; private set; }
    public float RmsLevel { get; private set; }
    public bool IsVoiced { get; private set; }

    public YinPitchDetector(int sampleRate = 48000)
    {
        Prepare(sampleRate);
    }

    public void Prepare(int sampleRate)
    {
        _sampleRate = Math.Max(8000, sampleRate);
        _decimation = Math.Clamp(_sampleRate / 22050, 1, 8);
        _decimatedRate = (double)_sampleRate / _decimation;

        // 2-pole Butterworth low-pass at 1600 Hz removes high vocal formants & prevents decimation aliasing
        _antiAliasLp.Configure(BiquadFilterType.LowPass, _sampleRate, Math.Min(1600.0, _decimatedRate * 0.35), 0.70710678);

        _minLag = Math.Clamp((int)Math.Floor(_decimatedRate / 1250.0), 6, MaxLagCapacity - 8);
        _maxLag = Math.Clamp((int)Math.Ceiling(_decimatedRate / 62.0), _minLag + 8, MaxLagCapacity - 1);
        Reset();
    }

    public void Reset()
    {
        _antiAliasLp.ResetState();
        Array.Clear(_ring);
        Array.Clear(_frame);
        Array.Clear(_diff);
        Array.Clear(_cmnd);
        _ringWritePos = 0;
        _decimCounter = 0;
        _hopCounter = 0;
        _med0 = _med1 = _med2 = 60f;
        _voicedStreak = 0;
        FrequencyHz = 0f;
        MidiNote = 60f;
        Confidence = 0f;
        RmsLevel = 0f;
        IsVoiced = false;
    }

    /// <summary>
    /// Feeds one mono sample at the engine sample rate. Returns true on hop frames where a new pitch estimate ran.
    /// </summary>
    public bool PushSample(float monoSample, float minRmsLinear = 0.003f, float yinThreshold = 0.18f)
    {
        float filtered = _antiAliasLp.ProcessSample(monoSample);
        _decimCounter++;
        if (_decimCounter < _decimation)
        {
            return false;
        }
        _decimCounter = 0;

        _ring[_ringWritePos] = filtered;
        _ringWritePos++;
        if (_ringWritePos >= FrameCapacity)
        {
            _ringWritePos = 0;
        }

        _hopCounter++;
        if (_hopCounter < HopDecimated)
        {
            return false;
        }
        _hopCounter = 0;

        AnalyzeFrame(minRmsLinear, yinThreshold);
        return true;
    }

    private void AnalyzeFrame(float minRmsLinear, float yinThreshold)
    {
        int totalLen = AnalysisWindow + _maxLag;
        int start = _ringWritePos - totalLen;
        if (start < 0) start += FrameCapacity;

        // Unwrap circular buffer into linear scratch window (zero allocations)
        int firstPart = Math.Min(totalLen, FrameCapacity - start);
        Array.Copy(_ring, start, _frame, 0, firstPart);
        if (firstPart < totalLen)
        {
            Array.Copy(_ring, 0, _frame, firstPart, totalLen - firstPart);
        }

        // Compute RMS over the latest AnalysisWindow samples
        float energy = 0f;
        int recentOffset = totalLen - AnalysisWindow;
        for (int j = 0; j < AnalysisWindow; j++)
        {
            float s = _frame[recentOffset + j];
            energy += s * s;
        }

        float rms = MathF.Sqrt(energy / AnalysisWindow);
        RmsLevel = rms;

        if (rms < minRmsLinear)
        {
            IsVoiced = false;
            Confidence = 0f;
            _voicedStreak = 0;
            return;
        }

        // Step 1 & 2: YIN squared difference function & Cumulative Mean Normalized Difference (CMND)
        _cmnd[0] = 1.0f;
        float runningSum = 0f;

        for (int tau = 1; tau <= _maxLag; tau++)
        {
            float sum = 0f;
            int offset = totalLen - AnalysisWindow - tau;
            for (int j = 0; j < AnalysisWindow; j++)
            {
                float d = _frame[recentOffset + j] - _frame[offset + j];
                sum += d * d;
            }
            _diff[tau] = sum;
            runningSum += sum;
            _cmnd[tau] = runningSum > 1e-12f ? (sum * tau / runningSum) : 1.0f;
        }

        // Step 3: Absolute threshold — pick the FIRST dip below yinThreshold (prevents sub-octave errors!)
        int bestTau = -1;
        for (int tau = _minLag; tau < _maxLag - 1; tau++)
        {
            if (_cmnd[tau] < yinThreshold)
            {
                while (tau + 1 < _maxLag - 1 && _cmnd[tau + 1] < _cmnd[tau])
                {
                    tau++;
                }
                bestTau = tau;
                break;
            }
        }

        // Fallback to global minimum if mildly breathy/vibrato voice stayed just above yinThreshold
        if (bestTau < 0)
        {
            float bestVal = float.MaxValue;
            for (int tau = _minLag; tau < _maxLag - 1; tau++)
            {
                if (_cmnd[tau] < bestVal)
                {
                    bestVal = _cmnd[tau];
                    bestTau = tau;
                }
            }

            if (bestVal > 0.36f)
            {
                IsVoiced = false;
                Confidence = Math.Clamp(1.0f - bestVal, 0f, 1f);
                _voicedStreak = 0;
                return;
            }
        }

        // Step 4: Parabolic interpolation around bestTau for sub-cent precision
        float s0 = _cmnd[bestTau - 1];
        float s1 = _cmnd[bestTau];
        float s2 = _cmnd[bestTau + 1];
        float denom = 2.0f * (s0 - 2.0f * s1 + s2);
        float delta = MathF.Abs(denom) > 1e-9f ? Math.Clamp((s0 - s2) / denom, -0.5f, 0.5f) : 0f;
        double refinedTau = bestTau + delta;

        float rawHz = (float)(_decimatedRate / Math.Max(1.0, refinedTau));
        if (!float.IsFinite(rawHz) || rawHz < 55f || rawHz > 1400f)
        {
            IsVoiced = false;
            Confidence = 0f;
            _voicedStreak = 0;
            return;
        }

        float rawMidi = 69.0f + 12.0f * MathF.Log2(rawHz / 440.0f);
        float conf = Math.Clamp(1.0f - s1, 0f, 1f);

        if (_voicedStreak == 0)
        {
            _med0 = _med1 = _med2 = rawMidi;
        }
        else
        {
            _med0 = _med1;
            _med1 = _med2;
            _med2 = rawMidi;
        }
        _voicedStreak++;

        float stableMidi = Median3(_med0, _med1, _med2);
        MidiNote = stableMidi;
        FrequencyHz = 440.0f * MathF.Pow(2.0f, (stableMidi - 69.0f) / 12.0f);
        Confidence = conf;
        IsVoiced = conf >= 0.62f;
    }

    private static float Median3(float a, float b, float c)
    {
        if (a > b) (a, b) = (b, a);
        if (b > c) (b, c) = (c, b);
        if (a > b) (a, b) = (b, a);
        return b;
    }
}
