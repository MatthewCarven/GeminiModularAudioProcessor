using System.Runtime.CompilerServices;

namespace ModularAudioRouter.Core.Dsp;

public enum BiquadFilterType
{
    LowPass,
    HighPass,
    Peaking,
    LowShelf,
    HighShelf,
}

/// <summary>
/// Direct Form II Transposed biquad filter using Robert Bristow-Johnson (RBJ) Audio EQ Cookbook formulas.
/// DF2T offers superior numerical stability when coefficients are modulated dynamically via CV.
/// </summary>
public struct BiquadFilter
{
    private double _b0;
    private double _b1;
    private double _b2;
    private double _a1;
    private double _a2;
    private double _z1;
    private double _z2;

    public BiquadFilter()
    {
        _b0 = 1.0;
        _b1 = 0.0;
        _b2 = 0.0;
        _a1 = 0.0;
        _a2 = 0.0;
        _z1 = 0.0;
        _z2 = 0.0;
    }

    public void SetIdentity()
    {
        _b0 = 1.0;
        _b1 = 0.0;
        _b2 = 0.0;
        _a1 = 0.0;
        _a2 = 0.0;
    }

    public void ResetState()
    {
        _z1 = 0.0;
        _z2 = 0.0;
    }

    public void Configure(BiquadFilterType type, double sampleRate, double freqHz, double q, double gainDb = 0.0)
    {
        double sr = Math.Max(1000.0, sampleRate);
        double f = Math.Clamp(freqHz, 10.0, sr * 0.45);
        double clampedQ = Math.Clamp(q, 0.1, 20.0);

        double w0 = 2.0 * Math.PI * f / sr;
        double cosW0 = Math.Cos(w0);
        double sinW0 = Math.Sin(w0);
        double alpha = sinW0 / (2.0 * clampedQ);

        double b0, b1, b2, a0, a1, a2;

        switch (type)
        {
            case BiquadFilterType.LowPass:
                b0 = (1.0 - cosW0) * 0.5;
                b1 = 1.0 - cosW0;
                b2 = (1.0 - cosW0) * 0.5;
                a0 = 1.0 + alpha;
                a1 = -2.0 * cosW0;
                a2 = 1.0 - alpha;
                break;

            case BiquadFilterType.HighPass:
                b0 = (1.0 + cosW0) * 0.5;
                b1 = -(1.0 + cosW0);
                b2 = (1.0 + cosW0) * 0.5;
                a0 = 1.0 + alpha;
                a1 = -2.0 * cosW0;
                a2 = 1.0 - alpha;
                break;

            case BiquadFilterType.Peaking:
            {
                double a = Math.Pow(10.0, gainDb / 40.0);
                b0 = 1.0 + alpha * a;
                b1 = -2.0 * cosW0;
                b2 = 1.0 - alpha * a;
                a0 = 1.0 + alpha / a;
                a1 = -2.0 * cosW0;
                a2 = 1.0 - alpha / a;
                break;
            }

            case BiquadFilterType.LowShelf:
            {
                double a = Math.Pow(10.0, gainDb / 40.0);
                double sqrtA = Math.Sqrt(a);
                double shelfAlpha = sinW0 * 0.5 * Math.Sqrt((a + 1.0 / a) * (1.0 / Math.Clamp(clampedQ, 0.25, 4.0) - 1.0) + 2.0);
                if (!double.IsFinite(shelfAlpha))
                {
                    shelfAlpha = sinW0 / Math.Sqrt(2.0);
                }
                double twoSqrtAAlpha = 2.0 * sqrtA * shelfAlpha;

                b0 = a * ((a + 1.0) - (a - 1.0) * cosW0 + twoSqrtAAlpha);
                b1 = 2.0 * a * ((a - 1.0) - (a + 1.0) * cosW0);
                b2 = a * ((a + 1.0) - (a - 1.0) * cosW0 - twoSqrtAAlpha);
                a0 = (a + 1.0) + (a - 1.0) * cosW0 + twoSqrtAAlpha;
                a1 = -2.0 * ((a - 1.0) + (a + 1.0) * cosW0);
                a2 = (a + 1.0) + (a - 1.0) * cosW0 - twoSqrtAAlpha;
                break;
            }

            case BiquadFilterType.HighShelf:
            {
                double a = Math.Pow(10.0, gainDb / 40.0);
                double sqrtA = Math.Sqrt(a);
                double shelfAlpha = sinW0 * 0.5 * Math.Sqrt((a + 1.0 / a) * (1.0 / Math.Clamp(clampedQ, 0.25, 4.0) - 1.0) + 2.0);
                if (!double.IsFinite(shelfAlpha))
                {
                    shelfAlpha = sinW0 / Math.Sqrt(2.0);
                }
                double twoSqrtAAlpha = 2.0 * sqrtA * shelfAlpha;

                b0 = a * ((a + 1.0) + (a - 1.0) * cosW0 + twoSqrtAAlpha);
                b1 = -2.0 * a * ((a - 1.0) + (a + 1.0) * cosW0);
                b2 = a * ((a + 1.0) + (a - 1.0) * cosW0 - twoSqrtAAlpha);
                a0 = (a + 1.0) - (a - 1.0) * cosW0 + twoSqrtAAlpha;
                a1 = 2.0 * ((a - 1.0) - (a + 1.0) * cosW0);
                a2 = (a + 1.0) - (a - 1.0) * cosW0 - twoSqrtAAlpha;
                break;
            }

            default:
                SetIdentity();
                return;
        }

        double invA0 = 1.0 / a0;
        _b0 = b0 * invA0;
        _b1 = b1 * invA0;
        _b2 = b2 * invA0;
        _a1 = a1 * invA0;
        _a2 = a2 * invA0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float ProcessSample(float input)
    {
        double x = input;
        double y = _b0 * x + _z1;
        _z1 = _b1 * x - _a1 * y + _z2;
        _z2 = _b2 * x - _a2 * y;

        // Flush tiny denormals
        if (Math.Abs(_z1) < 1e-25) _z1 = 0.0;
        if (Math.Abs(_z2) < 1e-25) _z2 = 0.0;

        return (float)y;
    }

    public readonly double GetMagnitudeDb(double freqHz, double sampleRate)
    {
        double w = 2.0 * Math.PI * freqHz / sampleRate;
        double cosW = Math.Cos(w);
        double sinW = Math.Sin(w);
        double cos2W = Math.Cos(2.0 * w);
        double sin2W = Math.Sin(2.0 * w);

        double numRe = _b0 + _b1 * cosW + _b2 * cos2W;
        double numIm = -(_b1 * sinW + _b2 * sin2W);
        double denRe = 1.0 + _a1 * cosW + _a2 * cos2W;
        double denIm = -(_a1 * sinW + _a2 * sin2W);

        double magSq = (numRe * numRe + numIm * numIm) / Math.Max(1e-20, denRe * denRe + denIm * denIm);
        return 10.0 * Math.Log10(Math.Max(1e-12, magSq));
    }
}
