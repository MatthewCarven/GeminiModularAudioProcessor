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
    public void DeviceEnumeratorDoesNotThrow()
    {
        IReadOnlyList<AudioDeviceInfo> render = WasapiDeviceEnumerator.GetRenderDevices();
        IReadOnlyList<AudioDeviceInfo> capture = WasapiDeviceEnumerator.GetCaptureDevices();
        Assert.NotNull(render);
        Assert.NotNull(capture);
    }
}
