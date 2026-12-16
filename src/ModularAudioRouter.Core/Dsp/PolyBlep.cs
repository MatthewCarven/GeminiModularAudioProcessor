using System.Runtime.CompilerServices;

namespace ModularAudioRouter.Core.Dsp;

public static class PolyBlep
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double Residual(double t, double dt)
    {
        if (dt <= 0.0)
        {
            return 0.0;
        }

        if (t < dt)
        {
            t /= dt;
            return t + t - t * t - 1.0;
        }

        if (t > 1.0 - dt)
        {
            t = (t - 1.0) / dt;
            return t * t + t + t + 1.0;
        }

        return 0.0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Saw(double phase, double phaseIncrement)
    {
        double naive = 2.0 * phase - 1.0;
        return (float)(naive - Residual(phase, phaseIncrement));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Square(double phase, double phaseIncrement)
    {
        double naive = phase < 0.5 ? 1.0 : -1.0;
        double shifted = phase + 0.5;
        if (shifted >= 1.0) shifted -= 1.0;
        return (float)(naive + Residual(phase, phaseIncrement) - Residual(shifted, phaseIncrement));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Triangle(double phase)
    {
        double v = 4.0 * Math.Abs(phase - 0.5) - 1.0;
        return (float)(-v);
    }
}

public struct FastXorShiftRandom
{
    private uint _state;

    public FastXorShiftRandom(uint seed = 0x12345678u)
    {
        _state = seed == 0 ? 0x9E3779B9u : seed;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float NextBipolar()
    {
        uint x = _state;
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        _state = x;
        return (x * (2.0f / uint.MaxValue)) - 1.0f;
    }
}

/// <summary>
/// Paul Kellet's refined 7-stage pink noise filter (-3 dB/octave).
/// </summary>
public struct PinkNoiseFilter
{
    private float _b0, _b1, _b2, _b3, _b4, _b5, _b6;

    public void Reset()
    {
        _b0 = _b1 = _b2 = _b3 = _b4 = _b5 = _b6 = 0f;
    }

    public float Process(float white)
    {
        _b0 = 0.99886f * _b0 + white * 0.0555179f;
        _b1 = 0.99332f * _b1 + white * 0.0750759f;
        _b2 = 0.96900f * _b2 + white * 0.1538520f;
        _b3 = 0.86650f * _b3 + white * 0.3104856f;
        _b4 = 0.55000f * _b4 + white * 0.5329522f;
        _b5 = -0.7616f * _b5 - white * 0.0168980f;
        float pink = _b0 + _b1 + _b2 + _b3 + _b4 + _b5 + _b6 + white * 0.5362f;
        _b6 = white * 0.115926f;
        return pink * 0.11f;
    }
}
