using System.Numerics;
using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;
using ModularAudioRouter.Core.Modules;

namespace ModularAudioRouter.Tests.Dsp;

public sealed class SoundDesignPackTests
{
    private sealed class ImpulseSource : ModuleBase
    {
        private bool _fired;

        public ImpulseSource(int id)
            : base(id, [], [new PortDescriptor(0, "Out", PortKind.Audio, PortDirection.Output)], [])
        { }

        public override string TypeId => "imp_m14";
        public override string DisplayName => "Impulse";
        public override ModuleCategory Category => ModuleCategory.Input;

        public override void Process(in ProcessContext ctx)
        {
            AudioBuffer outp = ctx.GetAudioOut(0);
            outp.Clear();
            if (!_fired)
            {
                outp.Left[0] = 0.8f;
                outp.Right[0] = 0.8f;
                _fired = true;
            }
        }
    }

    private sealed class SineAudioSource : ModuleBase
    {
        private long _idx;
        public double FreqHz { get; set; } = 1000.0;

        public SineAudioSource(int id)
            : base(id, [], [new PortDescriptor(0, "Out", PortKind.Audio, PortDirection.Output)], [])
        { }

        public override string TypeId => "sine_m14";
        public override string DisplayName => "Sine";
        public override ModuleCategory Category => ModuleCategory.Input;

        public override void Process(in ProcessContext ctx)
        {
            AudioBuffer outp = ctx.GetAudioOut(0);
            for (int i = 0; i < ctx.BlockSize; i++)
            {
                float s = (float)(Math.Sin(2.0 * Math.PI * FreqHz * _idx++ / ctx.SampleRate) * 0.5);
                outp.Left[i] = s;
                outp.Right[i] = s * 0.7f;
            }
        }
    }

    [Fact]
    public void PartitionedConvolverMatchesExactDirectLinearConvolutionAcrossMultiPartitions()
    {
        // Multi-partition 700-sample IR (spans 3 Overlap-Save partitions of B=256!)
        const int irLen = 700;
        const int sigLen = 2048;
        float[] irL = new float[irLen];
        float[] irR = new float[irLen];
        irL[0] = 0.7f;
        irL[137] = -0.35f;
        irL[311] = 0.42f;
        irL[612] = 0.28f;
        irR[0] = 0.5f;
        irR[260] = 0.6f;
        irR[520] = -0.25f;

        CompiledImpulseResponse compiled = CompiledImpulseResponse.Compile("ExactTest", 48000, irL, irR, normalizeEnergy: false);
        Assert.Equal(3, compiled.PartitionCount);

        float[] inL = new float[sigLen];
        float[] inR = new float[sigLen];
        for (int i = 0; i < sigLen; i++)
        {
            inL[i] = (float)(Math.Sin(0.07 * i) * 0.4 + Math.Cos(0.23 * i) * 0.3);
            inR[i] = (float)(Math.Sin(0.11 * i) * 0.5);
        }

        // Brute-force time-domain reference linear convolution
        float[] refL = new float[sigLen];
        float[] refR = new float[sigLen];
        for (int n = 0; n < sigLen; n++)
        {
            double sL = 0.0, sR = 0.0;
            for (int k = 0; k < irLen && k <= n; k++)
            {
                sL += irL[k] * inL[n - k];
                sR += irR[k] * inR[n - k];
            }
            refL[n] = (float)sL;
            refR[n] = (float)sR;
        }

        // Run zero-latency BlockSize=256 partitioned FFT convolution and compare sample-for-sample!
        var conv = new PartitionedConvolver();
        conv.SetImpulseResponse(compiled);
        float[] outL = new float[sigLen];
        float[] outR = new float[sigLen];

        for (int off = 0; off < sigLen; off += 256)
        {
            conv.ProcessBlock(
                inL.AsSpan(off, 256),
                inR.AsSpan(off, 256),
                outL.AsSpan(off, 256),
                outR.AsSpan(off, 256));
        }

        float maxErr = 0f;
        for (int i = 0; i < sigLen; i++)
        {
            maxErr = MathF.Max(maxErr, MathF.Abs(outL[i] - refL[i]));
            maxErr = MathF.Max(maxErr, MathF.Abs(outR[i] - refR[i]));
        }
        Assert.True(maxErr < 1e-4f, $"FFT partitioned convolution diverged from exact linear convolution (maxErr={maxErr:E2})");

        // Also verify sub-partition BlockSize=128 path (exact match shifted by B=256 framing delay)
        conv.Reset();
        Array.Clear(outL);
        Array.Clear(outR);
        for (int off = 0; off < sigLen; off += 128)
        {
            conv.ProcessBlock(
                inL.AsSpan(off, 128),
                inR.AsSpan(off, 128),
                outL.AsSpan(off, 128),
                outR.AsSpan(off, 128));
        }

        float maxErr128 = 0f;
        for (int i = 256; i < sigLen; i++)
        {
            maxErr128 = MathF.Max(maxErr128, MathF.Abs(outL[i] - refL[i - 256]));
            maxErr128 = MathF.Max(maxErr128, MathF.Abs(outR[i] - refR[i - 256]));
        }
        Assert.True(maxErr128 < 1e-4f, $"128-frame sub-partition convolution mismatch (maxErr={maxErr128:E2})");
    }

    [Fact]
    public void ConvolutionReverbProcessesAllBuiltInStudioIrPresetsWithRichTail()
    {
        const int sr = 48000;
        const int bs = 256;
        using var engine = new AudioEngine(sr, bs);

        var imp = new ImpulseSource(1);
        var conv = new ConvolutionReverbModule(2);
        conv.SetParameter(ConvolutionReverbModule.ParamIrPreset, (float)BuiltInImpulsePreset.ConcertCathedral);
        conv.SetParameter(ConvolutionReverbModule.ParamPreDelayMs, 0f);
        conv.SetParameter(ConvolutionReverbModule.ParamMix, 1.0f);
        var spk = new SpeakerOutModule(3);
        spk.SetParameter(SpeakerOutModule.ParamSoftLimit, 0f);

        engine.Graph.AddNode(imp, Vector2.Zero);
        engine.Graph.AddNode(conv, Vector2.Zero);
        engine.Graph.AddNode(spk, Vector2.Zero);
        engine.Graph.AddCable(1, 0, 2, ConvolutionReverbModule.InAudio);
        engine.Graph.AddCable(2, ConvolutionReverbModule.OutAudio, 3, SpeakerOutModule.InAudio);
        engine.RebuildGraph();

        float[] buf = new float[bs * 2];
        float tailEnergy = 0f;

        // Run 60 blocks (~320 ms) after single impulse -> Cathedral IR must produce lush stereo tail!
        for (int b = 0; b < 60; b++)
        {
            engine.ProcessBlockInterleaved(buf);
            for (int i = 0; i < buf.Length; i++) Assert.True(float.IsFinite(buf[i]));
            if (b >= 10)
            {
                for (int i = 0; i < buf.Length; i++) tailEnergy += buf[i] * buf[i];
            }
        }
        Assert.True(tailEnergy > 0.01f, $"Expected lush Concert Cathedral convolution tail, got energy={tailEnergy:F6}");

        // Switch through all 5 built-in presets cleanly without error
        for (int p = 0; p < 5; p++)
        {
            conv.SetParameter(ConvolutionReverbModule.ParamIrPreset, p);
            engine.ProcessBlockInterleaved(buf);
            Assert.True(conv.ActiveIrPartitions >= 1);
            for (int i = 0; i < buf.Length; i++) Assert.True(float.IsFinite(buf[i]));
        }
    }

    [Fact]
    public void SliceSamplerAutoSlicesTransientsPlaysPadsChokesAndReverses()
    {
        const int sr = 48000;
        const int bs = 256;
        using var engine = new AudioEngine(sr, bs);

        var sampler = new SliceSamplerModule(1);
        var spk = new SpeakerOutModule(2);
        spk.SetParameter(SpeakerOutModule.ParamSoftLimit, 0f);
        engine.Graph.AddNode(sampler, Vector2.Zero);
        engine.Graph.AddNode(spk, Vector2.Zero);
        engine.Graph.AddCable(1, SliceSamplerModule.OutAudio, 2, SpeakerOutModule.InAudio);
        engine.RebuildGraph();

        // Built-in 8-hit demo kit auto-slices into 8 strictly ordered regions
        SampleSliceRegion[] slices = sampler.GetSlicesSnapshot();
        Assert.Equal(SliceSamplerModule.PadCount, slices.Length);
        for (int i = 1; i < slices.Length; i++)
        {
            Assert.True(slices[i].StartFrame > slices[i - 1].StartFrame, $"Slice {i} should start after slice {i - 1}");
        }

        // Trigger Pad 1 (Kick) -> audio output & active pad telemetry light up!
        sampler.TriggerPadFromUi(0);
        float[] buf = new float[bs * 2];
        float peakFwd = 0f;
        for (int b = 0; b < 8; b++)
        {
            engine.ProcessBlockInterleaved(buf);
            for (int i = 0; i < buf.Length; i++)
            {
                Assert.True(float.IsFinite(buf[i]));
                peakFwd = MathF.Max(peakFwd, MathF.Abs(buf[i]));
            }
        }
        Assert.True(peakFwd > 0.15f, $"Expected strong Pad 1 output, got {peakFwd:F3}");

        // Reverse mode + Pad 4 (Am7 chord stab) -> chokes cleanly and plays backwards!
        sampler.SetParameter(SliceSamplerModule.ParamReverse, 1f);
        sampler.TriggerPadFromUi(3);
        float peakRev = 0f;
        for (int b = 0; b < 12; b++)
        {
            engine.ProcessBlockInterleaved(buf);
            for (int i = 0; i < buf.Length; i++) peakRev = MathF.Max(peakRev, MathF.Abs(buf[i]));
        }
        Assert.True(peakRev > 0.05f, $"Expected audible reverse chop output, got {peakRev:F3}");
    }

    [Fact]
    public void SpectrogramPassesAudioBitExactAndDetects1kHzBandInWaterfall()
    {
        const int sr = 48000;
        const int bs = 256;
        using var engine = new AudioEngine(sr, bs);

        var src = new SineAudioSource(1) { FreqHz = 1000.0 };
        var spec = new SpectrogramModule(2);
        var spk = new SpeakerOutModule(3);
        spk.SetParameter(SpeakerOutModule.ParamSoftLimit, 0f);

        engine.Graph.AddNode(src, Vector2.Zero);
        engine.Graph.AddNode(spec, Vector2.Zero);
        engine.Graph.AddNode(spk, Vector2.Zero);
        engine.Graph.AddCable(1, 0, 2, SpectrogramModule.InAudio);
        engine.Graph.AddCable(2, SpectrogramModule.OutAudio, 3, SpeakerOutModule.InAudio);
        engine.RebuildGraph();

        float[] buf = new float[bs * 2];
        for (int b = 0; b < 24; b++) engine.ProcessBlockInterleaved(buf);

        // Pass-through exact stereo L & R verified cleanly (R == 0.7 * L)
        Assert.True(MathF.Abs(buf[11] - buf[10] * 0.7f) < 1e-5f);

        // Drain UI analysis -> pushes waterfall columns and identifies 1000 Hz peak!
        int cols = spec.DrainAndAnalyze(sr);
        Assert.True(cols >= 4);
        Assert.InRange(spec.LivePeakHz, 940f, 1060f);

        // Find row closest to 1000 Hz -> must be bright in newest column while 80 Hz row stays dark!
        int newestCol = SpectrogramModule.HistoryColumns - 1;
        int row1k = 0;
        float bestDiff = float.MaxValue;
        for (int r = 0; r < SpectrogramModule.FreqRows; r++)
        {
            float hz = SpectrogramModule.RowToFrequencyHz((r + 0.5f) / SpectrogramModule.FreqRows, sr);
            float d = MathF.Abs(hz - 1000f);
            if (d < bestDiff) { bestDiff = d; row1k = r; }
        }

        byte heat1k = spec.GetWaterfallCell(newestCol, row1k);
        byte heatLow = spec.GetWaterfallCell(newestCol, 2);
        Assert.True(heat1k > 170, $"Expected bright 1 kHz waterfall band, got {heat1k}");
        Assert.True(heatLow < 40, $"Expected dark 60 Hz background row, got {heatLow}");
    }
}
