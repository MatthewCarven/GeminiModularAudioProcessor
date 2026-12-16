using System.Runtime.CompilerServices;

namespace ModularAudioRouter.Core.Engine;

public static class SignalSanitizer
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Sanitize(float value)
    {
        if (!float.IsFinite(value) || MathF.Abs(value) < AudioConstants.SubnormalThreshold)
        {
            return 0f;
        }

        return Math.Clamp(value, -AudioConstants.MaxSafeSignal, AudioConstants.MaxSafeSignal);
    }

    public static void Sanitize(Span<float> buffer)
    {
        for (int i = 0; i < buffer.Length; i++)
        {
            buffer[i] = Sanitize(buffer[i]);
        }
    }
}

public sealed class AudioBuffer
{
    public float[] Left { get; }
    public float[] Right { get; }
    public int Length => Left.Length;

    public AudioBuffer(int blockSize)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(blockSize);
        Left = new float[blockSize];
        Right = new float[blockSize];
    }

    public void Clear()
    {
        Array.Clear(Left);
        Array.Clear(Right);
    }

    public void CopyFrom(AudioBuffer source)
    {
        int n = Math.Min(Length, source.Length);
        Array.Copy(source.Left, Left, n);
        Array.Copy(source.Right, Right, n);
    }

    public void AddFrom(AudioBuffer source)
    {
        int n = Math.Min(Length, source.Length);
        float[] dstL = Left;
        float[] dstR = Right;
        float[] srcL = source.Left;
        float[] srcR = source.Right;
        for (int i = 0; i < n; i++)
        {
            dstL[i] += srcL[i];
            dstR[i] += srcR[i];
        }
    }

    public void AddFromCv(CvBuffer source)
    {
        int n = Math.Min(Length, source.Length);
        float[] dstL = Left;
        float[] dstR = Right;
        float[] src = source.Values;
        for (int i = 0; i < n; i++)
        {
            float v = src[i];
            dstL[i] += v;
            dstR[i] += v;
        }
    }

    public void Sanitize()
    {
        SignalSanitizer.Sanitize(Left);
        SignalSanitizer.Sanitize(Right);
    }
}

public sealed class CvBuffer
{
    public float[] Values { get; }
    public int Length => Values.Length;

    public CvBuffer(int blockSize)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(blockSize);
        Values = new float[blockSize];
    }

    public void Clear() => Array.Clear(Values);

    public void CopyFrom(CvBuffer source)
    {
        int n = Math.Min(Length, source.Length);
        Array.Copy(source.Values, Values, n);
    }

    public void AddFrom(CvBuffer source)
    {
        int n = Math.Min(Length, source.Length);
        float[] dst = Values;
        float[] src = source.Values;
        for (int i = 0; i < n; i++)
        {
            dst[i] += src[i];
        }
    }

    public void AddFromAudio(AudioBuffer source)
    {
        int n = Math.Min(Length, source.Length);
        float[] dst = Values;
        float[] srcL = source.Left;
        float[] srcR = source.Right;
        for (int i = 0; i < n; i++)
        {
            dst[i] += 0.5f * (srcL[i] + srcR[i]);
        }
    }

    public void Sanitize() => SignalSanitizer.Sanitize(Values);
}
