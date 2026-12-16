using System.Runtime.CompilerServices;

namespace ModularAudioRouter.Core.Dsp;

public enum SvfFilterMode
{
    LowPass = 0,
    BandPass = 1,
    HighPass = 2,
    Notch = 3,
}

/// <summary>
/// Cytomic / Andy Simper Trapezoidal Zero-Delay Feedback State-Variable Filter (TPT SVF).
/// Unconditionally stable under rapid audio-rate Cutoff/Resonance CV modulation and computes
/// LP, BP, HP, and Notch outputs simultaneously in one pass.
/// </summary>
public struct TptSvfFilter
{
    private double _g;
    private double _k;
    private double _a1;
    private double _a2;
    private double _a3;

    private double _ic1eq;
    private double _ic2eq;

    public void Reset()
    {
        _ic1eq = 0.0;
        _ic2eq = 0.0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Configure(double sampleRate, double cutoffHz, double resonance)
    {
        double sr = Math.Max(8000.0, sampleRate);
        double fc = Math.Clamp(cutoffHz, 16.0, sr * 0.45);
        double res = Math.Clamp(resonance, 0.0, 0.992);

        _g = Math.Tan(Math.PI * fc / sr);
        _k = 2.0 - 2.0 * res;
        _a1 = 1.0 / (1.0 + _g * (_g + _k));
        _a2 = _g * _a1;
        _a3 = _g * _a2;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ProcessSample(float input, out float lp, out float bp, out float hp, out float notch)
    {
        double v0 = input;
        double v3 = v0 - _ic2eq;
        double v1 = _a1 * _ic1eq + _a2 * v3;
        double v2 = _ic2eq + _a2 * _ic1eq + _a3 * v3;

        // Soft-saturate internal resonance integrator slightly so high-res self-oscillation stays warm and bounded
        double nextIc1 = 2.0 * v1 - _ic1eq;
        double nextIc2 = 2.0 * v2 - _ic2eq;
        if (Math.Abs(nextIc1) > 2.5) nextIc1 = 2.5 * Math.Tanh(nextIc1 / 2.5);
        if (Math.Abs(nextIc2) > 2.5) nextIc2 = 2.5 * Math.Tanh(nextIc2 / 2.5);

        if (Math.Abs(nextIc1) < 1e-24) nextIc1 = 0.0;
        if (Math.Abs(nextIc2) < 1e-24) nextIc2 = 0.0;

        _ic1eq = nextIc1;
        _ic2eq = nextIc2;

        double hpVal = v0 - _k * v1 - v2;
        lp = (float)v2;
        bp = (float)v1;
        hp = (float)hpVal;
        notch = (float)(hpVal + v2);
    }

    /// <summary>
    /// Evaluates the exact analog-matched TPT SVF magnitude response in dB at <paramref name="freqHz"/>.
    /// </summary>
    public static double EvaluateMagnitudeDb(SvfFilterMode mode, double freqHz, double cutoffHz, double resonance, double sampleRate)
    {
        double sr = Math.Max(8000.0, sampleRate);
        double fc = Math.Clamp(cutoffHz, 16.0, sr * 0.45);
        double res = Math.Clamp(resonance, 0.0, 0.992);
        double k = 2.0 - 2.0 * res;

        // Pre-warped analog frequency ratio s = j * tan(pi*f/sr) / tan(pi*fc/sr)
        double omega = Math.Tan(Math.PI * Math.Clamp(freqHz, 5.0, sr * 0.48) / sr) / Math.Tan(Math.PI * fc / sr);
        double w2 = omega * omega;

        // Denominator: (1 - w^2) + j*(k*w)
        double denRe = 1.0 - w2;
        double denIm = k * omega;
        double denMagSq = Math.Max(1e-16, denRe * denRe + denIm * denIm);

        double numMagSq = mode switch
        {
            SvfFilterMode.LowPass => 1.0,
            SvfFilterMode.BandPass => w2,
            SvfFilterMode.HighPass => w2 * w2,
            SvfFilterMode.Notch => (1.0 - w2) * (1.0 - w2),
            _ => 1.0,
        };

        return 10.0 * Math.Log10(Math.Max(1e-12, numMagSq / denMagSq));
    }
}
