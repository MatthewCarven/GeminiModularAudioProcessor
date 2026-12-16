namespace ModularAudioRouter.Core.Engine;

public static class AudioConstants
{
    public const int DefaultSampleRate = 48000;
    public const int DefaultBlockSize = 256;
    public const float MaxSafeSignal = 16.0f;
    public const float SubnormalThreshold = 1e-20f;
    public const float SilenceDb = -60.0f;

    public static float DbToLinear(float db)
    {
        if (db <= SilenceDb)
        {
            return 0f;
        }
        return MathF.Pow(10f, db * 0.05f);
    }

    public static float LinearToDb(float linear)
    {
        float abs = MathF.Abs(linear);
        if (abs <= 1e-5f)
        {
            return -100f;
        }
        return 20f * MathF.Log10(abs);
    }

    public static float SoftLimit(float sample, float kneeStart = 0.85f)
    {
        float abs = MathF.Abs(sample);
        if (abs <= kneeStart)
        {
            return sample;
        }

        float sign = sample < 0f ? -1f : 1f;
        float excess = abs - kneeStart;
        float range = 1.0f - kneeStart;
        float compressed = kneeStart + range * MathF.Tanh(excess / range);
        return sign * compressed;
    }
}
