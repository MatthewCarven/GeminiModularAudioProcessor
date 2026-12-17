using ModularAudioRouter.Core.Dsp;

namespace ModularAudioRouter.Tests.Dsp;

public sealed class AdaptiveDriftBufferTests
{
    [Theory]
    [InlineData(200.0)]   // Mic running +200 ppm faster than speaker DAC (near 9:31 packet/block beat)
    [InlineData(-200.0)]  // Mic running -200 ppm slower than speaker DAC
    [InlineData(252.0)]   // Exact 9*441 vs 31*128 WASAPI packet-to-block alias lock
    [InlineData(500.0)]   // Severe +500 ppm USB/Bluetooth drift
    public void LocksOntoCrystalDriftOver60SecondsWithZeroUnderrunsZeroResyncsAndZeroClicks(double driftPpm)
    {
        const int sr = 44100;
        const int bs = 128;
        const int packetFrames = 441; // 10 ms Windows WASAPI capture packet
        const double totalSeconds = 60.0;

        var buf = new AdaptiveDriftBuffer(sr * 2);
        buf.Configure(sr, bs, targetLatencyMs: 25);

        double producerFramesPerSecond = sr * (1.0 + driftPpm * 1e-6);
        double packetIntervalSec = packetFrames / producerFramesPerSecond;
        double blockIntervalSec = bs / (double)sr;

        float[] packet = new float[packetFrames * 2];
        float[] outBlock = new float[bs * 2];

        double nextPacketTime = 0.0;
        long prodSample = 0;
        int totalBlocks = (int)(totalSeconds / blockIntervalSec);

        // Analytical max sample-to-sample delta for a 440 Hz, 0.6-amp sine at 44.1 kHz is ~0.0376
        float maxObservedDelta = 0f;
        float prevOutL = 0f;
        bool trackingDelta = false;

        for (int b = 0; b < totalBlocks; b++)
        {
            double now = b * blockIntervalSec;
            while (nextPacketTime <= now)
            {
                for (int f = 0; f < packetFrames; f++)
                {
                    float s = (float)Math.Sin(2.0 * Math.PI * 440.0 * prodSample++ / producerFramesPerSecond) * 0.6f;
                    packet[f * 2] = s;
                    packet[f * 2 + 1] = s;
                }
                buf.WriteInterleavedStereo(packet);
                nextPacketTime += packetIntervalSec;
            }

            buf.ReadInterleavedStereo(outBlock);

            // Start checking waveform continuity after the initial ~25 ms priming completes
            if (b >= 20)
            {
                for (int f = 0; f < bs; f++)
                {
                    float l = outBlock[f * 2];
                    Assert.True(float.IsFinite(l));
                    if (trackingDelta)
                    {
                        float d = MathF.Abs(l - prevOutL);
                        if (d > maxObservedDelta) maxObservedDelta = d;
                    }
                    prevOutL = l;
                    trackingDelta = true;
                }
            }
        }

        Assert.Equal(0, buf.UnderrunCount);
        Assert.Equal(0, buf.ResyncCount);
        Assert.InRange(buf.LiveFillMs, 20f, 30f);
        Assert.InRange(buf.LiveDriftPpm, (float)(driftPpm - 30.0), (float)(driftPpm + 30.0));
        // Prove zero discontinuity clicks across all 2.64 million samples!
        Assert.True(maxObservedDelta < 0.055f, $"Detected waveform click/discontinuity (max delta={maxObservedDelta:F4})");
    }
}
