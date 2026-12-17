using System.Numerics;
using System.Runtime.InteropServices;
using ModularAudioRouter.Audio.Windows;
using ModularAudioRouter.Core.Engine;
using ModularAudioRouter.Core.Modules;
using NAudio.Wave;

namespace ModularAudioRouter.Tests.Audio;

public sealed class WasapiBridgeTests
{
    private sealed class RampModule : ModuleBase
    {
        private int _counter;

        public RampModule(int id)
            : base(id, [], [new PortDescriptor(0, "Out", PortKind.Audio, PortDirection.Output)], [])
        { }

        public override string TypeId => "ramp";
        public override string DisplayName => "Ramp";
        public override ModuleCategory Category => ModuleCategory.Input;

        public override void Process(in ProcessContext ctx)
        {
            ModularAudioRouter.Core.Engine.AudioBuffer outp = ctx.GetAudioOut(0);
            for (int i = 0; i < ctx.BlockSize; i++)
            {
                float v = (_counter++ % 10000) * 0.0001f;
                outp.Left[i] = v;
                outp.Right[i] = -v;
            }
        }
    }

    [Fact]
    public void EngineBlockSampleProviderPreservesExactSampleSequenceAcrossOddChunkSizes()
    {
        using var engine = new AudioEngine(48000, 256);
        var ramp = new RampModule(1);
        var spk = new SpeakerOutModule(2);
        spk.SetParameter(SpeakerOutModule.ParamSoftLimit, 0f);
        engine.Graph.AddNode(ramp, Vector2.Zero);
        engine.Graph.AddNode(spk, Vector2.Zero);
        engine.Graph.AddCable(1, 0, 2, SpeakerOutModule.InAudio);
        engine.RebuildGraph();

        var provider = new EngineBlockSampleProvider(engine);

        int[] chunkSizes = [138, 442, 480, 960, 14, 1024]; // Stereo float counts (even)
        var allFloats = new List<float>();
        float[] temp = new float[2048];

        foreach (int count in chunkSizes)
        {
            int read = provider.Read(temp, 0, count);
            Assert.Equal(count, read);
            for (int i = 0; i < read; i++)
            {
                allFloats.Add(temp[i]);
            }
        }

        int totalFrames = allFloats.Count / 2;
        for (int f = 0; f < totalFrames; f++)
        {
            float expected = (f % 10000) * 0.0001f;
            Assert.Equal(expected, allFloats[f * 2], precision: 5);
            Assert.Equal(-expected, allFloats[f * 2 + 1], precision: 5);
        }
    }

    [Fact]
    public void CaptureFormatConverterUpmixesMono16BitAndResamples44100To48000()
    {
        var converter = new CaptureFormatConverter();
        var srcFormat = new WaveFormat(44100, 16, 1);

        // 0.1 seconds of 440 Hz mono 16-bit sine
        int inFrames = 4410;
        short[] pcm = new short[inFrames];
        for (int i = 0; i < inFrames; i++)
        {
            pcm[i] = (short)(Math.Sin(2.0 * Math.PI * 440.0 * i / 44100.0) * 16000);
        }

        byte[] rawBytes = MemoryMarshal.AsBytes(pcm.AsSpan()).ToArray();
        ReadOnlySpan<float> stereoOut = converter.ConvertToStereoFloat(rawBytes, srcFormat, 48000);

        int outFrames = stereoOut.Length / 2;
        Assert.InRange(outFrames, 4750, 4850); // ~4800 frames at 48 kHz

        // Verify stereo dual-mono equality and ~440 Hz frequency
        int crossings = 0;
        for (int f = 100; f < outFrames - 1; f++)
        {
            Assert.Equal(stereoOut[f * 2], stereoOut[f * 2 + 1], precision: 5);
            if (stereoOut[f * 2] <= 0f && stereoOut[(f + 1) * 2] > 0f)
            {
                crossings++;
            }
        }

        double hz = crossings / ((outFrames - 101) / 48000.0);
        Assert.InRange(hz, 425.0, 455.0);
    }

    [Fact]
    public void CaptureFormatConverterStreamsChunkBoundariesSmoothly48kTo44100()
    {
        var converter = new CaptureFormatConverter();
        var srcFormat = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);

        const int chunkFrames = 480; // 10 ms @ 48 kHz
        float[] chunk = new float[chunkFrames * 2];
        long sampleIdx = 0;

        float prevL = 0f;
        bool hasPrev = false;
        float maxDelta = 0f;

        // 50 chunks = 0.5 s of 1000 Hz sine (max analytical step at 44.1 kHz, amp 0.7 is 2*pi*1000/44100 * 0.7 = 0.0997)
        for (int c = 0; c < 50; c++)
        {
            for (int f = 0; f < chunkFrames; f++)
            {
                float s = (float)Math.Sin(2.0 * Math.PI * 1000.0 * sampleIdx++ / 48000.0) * 0.7f;
                chunk[f * 2] = s;
                chunk[f * 2 + 1] = s;
            }

            ReadOnlySpan<byte> raw = MemoryMarshal.AsBytes(chunk.AsSpan());
            ReadOnlySpan<float> outStereo = converter.ConvertToStereoFloat(raw, srcFormat, 44100);
            int outFrames = outStereo.Length / 2;

            // Skip first 4 startup frames while initial history fills
            int startFrame = c == 0 ? 4 : 0;
            for (int f = startFrame; f < outFrames; f++)
            {
                float l = outStereo[f * 2];
                Assert.True(float.IsFinite(l));
                if (hasPrev)
                {
                    float d = MathF.Abs(l - prevL);
                    if (d > maxDelta) maxDelta = d;
                }
                prevL = l;
                hasPrev = true;
            }
        }

        Assert.True(maxDelta < 0.115f, $"Chunk-boundary discontinuity detected during 48k->44.1k resampling (max delta={maxDelta:F4})");
    }

    [Fact]
    public void DeviceEnumeratorDoesNotThrow()
    {
        IReadOnlyList<AudioDeviceInfo> render = WasapiDeviceEnumerator.GetRenderDevices();
        IReadOnlyList<AudioDeviceInfo> capture = WasapiDeviceEnumerator.GetCaptureDevices();
        Assert.NotNull(render);
        Assert.NotNull(capture);
    }

    [Fact]
    public void AudioInputJitterBufferAbsorbs10msWasapiBurstsAt128FrameBlocksWithZeroDropouts()
    {
        const int sr = 44100;
        const int bs = 128;
        using var engine = new AudioEngine(sr, bs);

        var mic = new AudioInputModule(1) { IsCapturing = true };
        var spk = new SpeakerOutModule(2);
        spk.SetParameter(SpeakerOutModule.ParamSoftLimit, 0f);

        engine.Graph.AddNode(mic, Vector2.Zero);
        engine.Graph.AddNode(spk, Vector2.Zero);
        engine.Graph.AddCable(1, AudioInputModule.OutAudio, 2, SpeakerOutModule.InAudio);
        engine.RebuildGraph();

        // Simulate realistic 10 ms WASAPI capture packets (441 frames) pushed while 128-frame render blocks pull
        const int packetFrames = 441;
        float[] packet = new float[packetFrames * 2];
        float[] renderBuf = new float[bs * 2];
        long sampleIdx = 0;
        int framesUntilNextPacket = 0;
        int activeBlocksMeasured = 0;
        int zeroRunDropouts = 0;

        for (int b = 0; b < 180; b++) // ~522 ms at 44100/128
        {
            framesUntilNextPacket -= bs;
            while (framesUntilNextPacket <= 0)
            {
                for (int f = 0; f < packetFrames; f++)
                {
                    float s = (float)Math.Sin(2.0 * Math.PI * 440.0 * sampleIdx++ / sr) * 0.6f;
                    packet[f * 2] = s;
                    packet[f * 2 + 1] = s;
                }
                mic.PushCapturedInterleavedStereo(packet);
                framesUntilNextPacket += packetFrames;
            }

            engine.ProcessBlockInterleaved(renderBuf);

            // After initial ~22 ms priming (first ~12 blocks), every block must be completely dropout-free!
            if (b >= 15)
            {
                activeBlocksMeasured++;
                int consecutiveZeros = 0;
                for (int i = 0; i < bs; i++)
                {
                    if (MathF.Abs(renderBuf[i * 2]) < 1e-6f)
                    {
                        consecutiveZeros++;
                        if (consecutiveZeros >= 4)
                        {
                            zeroRunDropouts++;
                            break;
                        }
                    }
                    else
                    {
                        consecutiveZeros = 0;
                    }
                }
            }
        }

        Assert.True(activeBlocksMeasured > 150);
        Assert.Equal(0, zeroRunDropouts);
    }

    [Fact]
    public void DjIsolatorPreservesCleanFloatHeadroomWithoutPrematureClipping()
    {
        const int sr = 44100;
        const int bs = 128;
        using var engine = new AudioEngine(sr, bs);

        var osc = new OscillatorModule(1);
        osc.SetParameter(OscillatorModule.ParamWaveform, (float)OscillatorWaveform.Sine);
        osc.SetParameter(OscillatorModule.ParamFreqHz, 55f);
        osc.SetParameter(OscillatorModule.ParamLevel, 0.9f);

        // Boost +6.5 dB before DJ Kill-EQ (exact user scenario!) then attenuate -8 dB in Mixer
        var eq = new EqualizerModule(2);
        eq.SetParameter(EqualizerModule.BandGainParam(0), 6.5f);

        var dj = new DjIsolatorModule(3);
        var mixer = new MixerModule(4);
        mixer.SetParameter(MixerModule.ChGainParam(0), -8.0f);
        mixer.Reset();

        var spk = new SpeakerOutModule(5);
        spk.SetParameter(SpeakerOutModule.ParamSoftLimit, 0f);

        engine.Graph.AddNode(osc, Vector2.Zero);
        engine.Graph.AddNode(eq, Vector2.Zero);
        engine.Graph.AddNode(dj, Vector2.Zero);
        engine.Graph.AddNode(mixer, Vector2.Zero);
        engine.Graph.AddNode(spk, Vector2.Zero);

        engine.Graph.AddCable(1, 0, 2, EqualizerModule.InAudio);
        engine.Graph.AddCable(2, 0, 3, DjIsolatorModule.InAudio);
        engine.Graph.AddCable(3, 0, 4, 0);
        engine.Graph.AddCable(4, 0, 5, SpeakerOutModule.InAudio);
        engine.RebuildGraph();

        float[] buf = new float[bs * 2];
        for (int b = 0; b < 35; b++) engine.ProcessBlockInterleaved(buf);

        // DJ Isolator output must have passed the >1.0 float headroom unclipped so Mixer attenuates cleanly!
        Assert.True(dj.MeterPeakLeft > 1.2f, $"Expected DJ Isolator to preserve >1.0 float headroom, got {dj.MeterPeakLeft:F2}");
        Assert.False(spk.Clipped, "Downstream attenuated SpeakerOut should not clip!");
    }
}
