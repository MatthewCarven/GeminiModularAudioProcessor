using ModularAudioRouter.Core.Dsp;

namespace ModularAudioRouter.Tests.Dsp;

public sealed class BiquadFilterTests
{
    [Fact]
    public void PeakingFilterBoostsAndCutsAccuratelyAtCenterFrequency()
    {
        const double sampleRate = 48000.0;
        var boost = new BiquadFilter();
        boost.Configure(BiquadFilterType.Peaking, sampleRate, freqHz: 1000.0, q: 1.4, gainDb: 6.0);

        Assert.InRange(boost.GetMagnitudeDb(1000.0, sampleRate), 5.9, 6.1);
        Assert.InRange(boost.GetMagnitudeDb(50.0, sampleRate), -0.2, 0.2);
        Assert.InRange(boost.GetMagnitudeDb(15000.0, sampleRate), -0.2, 0.2);

        // Verify actual time-domain sine gain matches +6 dB (~2.0x amplitude)
        double peak = MeasureSteadyStateSineAmplitude(ref boost, 1000.0, sampleRate);
        double expectedLinear = Math.Pow(10.0, 6.0 / 20.0);
        Assert.InRange(peak, expectedLinear * 0.97, expectedLinear * 1.03);
    }

    [Fact]
    public void LowShelfAndHighShelfMatchExpectedGainRegions()
    {
        const double sr = 48000.0;
        var lowShelf = new BiquadFilter();
        lowShelf.Configure(BiquadFilterType.LowShelf, sr, 100.0, 0.707, -12.0);
        Assert.InRange(lowShelf.GetMagnitudeDb(25.0, sr), -12.5, -11.0);
        Assert.InRange(lowShelf.GetMagnitudeDb(5000.0, sr), -0.2, 0.2);

        var highShelf = new BiquadFilter();
        highShelf.Configure(BiquadFilterType.HighShelf, sr, 8000.0, 0.707, +9.0);
        Assert.InRange(highShelf.GetMagnitudeDb(18000.0, sr), 7.5, 9.5);
        Assert.InRange(highShelf.GetMagnitudeDb(100.0, sr), -0.2, 0.2);
    }

    [Fact]
    public void FractionalDelayLineDelaysImpulseAccurately()
    {
        var delay = new FractionalDelayLine(1024);
        const int targetDelay = 10;
        float[] output = new float[25];

        for (int i = 0; i < output.Length; i++)
        {
            output[i] = delay.Read(targetDelay);
            delay.Write(i == 0 ? 1.0f : 0.0f);
        }

        Assert.Equal(1.0f, output[targetDelay], precision: 4);
        Assert.Equal(0.0f, output[targetDelay - 1], precision: 4);
        Assert.Equal(0.0f, output[targetDelay + 1], precision: 4);
    }

    private static double MeasureSteadyStateSineAmplitude(ref BiquadFilter filter, double freqHz, double sampleRate)
    {
        double peak = 0.0;
        for (int i = 0; i < 4800; i++)
        {
            float sample = (float)Math.Sin(2.0 * Math.PI * freqHz * i / sampleRate);
            float y = filter.ProcessSample(sample);
            if (i >= 2400)
            {
                peak = Math.Max(peak, Math.Abs(y));
            }
        }
        return peak;
    }
}
