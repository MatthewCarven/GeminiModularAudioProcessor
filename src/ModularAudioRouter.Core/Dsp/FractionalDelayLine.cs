using System.Runtime.CompilerServices;

namespace ModularAudioRouter.Core.Dsp;

/// <summary>
/// Power-of-two circular delay line with 4-point Cubic Hermite interpolation
/// for click-free CV-modulated delay times.
/// </summary>
public sealed class FractionalDelayLine
{
    private float[] _buffer;
    private int _mask;
    private int _writeIndex;

    public int MaxDelaySamples => _buffer.Length - 4;

    public FractionalDelayLine(int maxDelaySamples)
    {
        _buffer = [];
        Resize(maxDelaySamples);
    }

    public void Resize(int maxDelaySamples)
    {
        int needed = Math.Max(16, maxDelaySamples + 8);
        int size = 1;
        while (size < needed)
        {
            size <<= 1;
        }

        if (_buffer.Length == size)
        {
            return;
        }

        _buffer = new float[size];
        _mask = size - 1;
        _writeIndex = 0;
    }

    public void Clear()
    {
        Array.Clear(_buffer);
        _writeIndex = 0;
    }

    /// <summary>
    /// Reads the delayed signal <paramref name="delaySamples"/> samples behind the next write slot.
    /// Call <see cref="Read"/> before <see cref="Write"/> so delay=1 returns the previous sample.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float Read(float delaySamples)
    {
        float clamped = Math.Clamp(delaySamples, 1f, MaxDelaySamples);
        int intDelay = (int)clamped;
        float frac = clamped - intDelay;

        // Moving further into the past as index increases: y_m1 (intDelay-1), y0 (intDelay), y1 (intDelay+1), y2 (intDelay+2)
        int i0 = (_writeIndex - intDelay) & _mask;
        float ym1 = _buffer[(i0 + 1) & _mask];
        float y0 = _buffer[i0];
        float y1 = _buffer[(i0 - 1) & _mask];
        float y2 = _buffer[(i0 - 2) & _mask];

        float c0 = y0;
        float c1 = 0.5f * (y1 - ym1);
        float c2 = ym1 - 2.5f * y0 + 2.0f * y1 - 0.5f * y2;
        float c3 = 0.5f * (y2 - ym1) + 1.5f * (y0 - y1);

        return ((c3 * frac + c2) * frac + c1) * frac + c0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Write(float sample)
    {
        _buffer[_writeIndex] = sample;
        _writeIndex = (_writeIndex + 1) & _mask;
    }
}
