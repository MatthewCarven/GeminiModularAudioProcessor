using System.Numerics;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Tests.Graph;

public sealed class GraphCompilerTests
{
    private sealed class ConstantSourceModule : ModuleBase
    {
        public float LeftValue { get; set; }
        public float RightValue { get; set; }
        public float CvValue { get; set; }

        public ConstantSourceModule(int id, float left, float right, float cv = 0f)
            : base(
                id,
                [],
                [
                    new PortDescriptor(0, "Audio Out", PortKind.Audio, PortDirection.Output),
                    new PortDescriptor(1, "CV Out", PortKind.Cv, PortDirection.Output),
                ],
                [])
        {
            LeftValue = left;
            RightValue = right;
            CvValue = cv;
        }

        public override string TypeId => "test_const";
        public override string DisplayName => "Const";
        public override ModuleCategory Category => ModuleCategory.Input;

        public override void Process(in ProcessContext ctx)
        {
            AudioBuffer a = ctx.GetAudioOut(0);
            CvBuffer c = ctx.GetCvOut(1);
            Array.Fill(a.Left, LeftValue);
            Array.Fill(a.Right, RightValue);
            Array.Fill(c.Values, CvValue);
        }
    }

    private sealed class GainModModule : ModuleBase
    {
        public float BaseGain { get; set; } = 1.0f;
        public override bool SupportsBypass => true;

        public GainModModule(int id)
            : base(
                id,
                [
                    new PortDescriptor(0, "Audio In", PortKind.Audio, PortDirection.Input),
                    new PortDescriptor(1, "Gain CV", PortKind.Cv, PortDirection.Input),
                ],
                [
                    new PortDescriptor(0, "Audio Out", PortKind.Audio, PortDirection.Output),
                ],
                [])
        { }

        public override string TypeId => "test_gain";
        public override string DisplayName => "Test Gain";
        public override ModuleCategory Category => ModuleCategory.Effect;

        public override void Process(in ProcessContext ctx)
        {
            AudioBuffer inp = ctx.GetAudioIn(0);
            CvBuffer cv = ctx.GetCvIn(1);
            AudioBuffer outp = ctx.GetAudioOut(0);
            bool hasCv = ctx.IsInputConnected(1);
            for (int i = 0; i < ctx.BlockSize; i++)
            {
                float g = hasCv ? BaseGain + cv.Values[i] : BaseGain;
                outp.Left[i] = inp.Left[i] * g;
                outp.Right[i] = inp.Right[i] * g;
            }
        }
    }

    private sealed class FeedbackSumModule : ModuleBase
    {
        public float FeedbackScale { get; set; } = 0.5f;
        public float LastSeenLeft { get; private set; }

        public FeedbackSumModule(int id)
            : base(
                id,
                [new PortDescriptor(0, "In", PortKind.Audio, PortDirection.Input)],
                [new PortDescriptor(0, "Out", PortKind.Audio, PortDirection.Output)],
                [])
        { }

        public override string TypeId => "test_fb";
        public override string DisplayName => "FeedbackSum";
        public override ModuleCategory Category => ModuleCategory.Effect;

        public override void Process(in ProcessContext ctx)
        {
            AudioBuffer inp = ctx.GetAudioIn(0);
            AudioBuffer outp = ctx.GetAudioOut(0);
            for (int i = 0; i < ctx.BlockSize; i++)
            {
                outp.Left[i] = inp.Left[i] * FeedbackScale;
                outp.Right[i] = inp.Right[i] * FeedbackScale;
            }
            LastSeenLeft = outp.Left[0];
        }
    }

    private sealed class NanEmitterModule : ModuleBase
    {
        public NanEmitterModule(int id)
            : base(id, [], [new PortDescriptor(0, "Out", PortKind.Audio, PortDirection.Output)], [])
        { }

        public override string TypeId => "test_nan";
        public override string DisplayName => "NaN";
        public override ModuleCategory Category => ModuleCategory.Input;

        public override void Process(in ProcessContext ctx)
        {
            AudioBuffer outp = ctx.GetAudioOut(0);
            outp.Left[0] = float.NaN;
            outp.Left[1] = float.PositiveInfinity;
            outp.Left[2] = 1e-30f; // subnormal
            outp.Left[3] = 500f;   // runaway
        }
    }

    private sealed class TestSpeakerSink : ModuleBase, ISpeakerSinkModule
    {
        private float[] _lastL = [];
        private float[] _lastR = [];

        public TestSpeakerSink(int id)
            : base(id, [new PortDescriptor(0, "In", PortKind.Audio, PortDirection.Input)], [], [])
        { }

        public override string TypeId => "test_sink";
        public override string DisplayName => "Sink";
        public override ModuleCategory Category => ModuleCategory.Output;

        public override void Prepare(int sampleRate, int blockSize)
        {
            base.Prepare(sampleRate, blockSize);
            _lastL = new float[blockSize];
            _lastR = new float[blockSize];
        }

        public override void Process(in ProcessContext ctx)
        {
            AudioBuffer inp = ctx.GetAudioIn(0);
            Array.Copy(inp.Left, _lastL, ctx.BlockSize);
            Array.Copy(inp.Right, _lastR, ctx.BlockSize);
        }

        public void ConsumeRenderedOutput(Span<float> mixLeft, Span<float> mixRight)
        {
            for (int i = 0; i < _lastL.Length; i++)
            {
                mixLeft[i] += _lastL[i];
                mixRight[i] += _lastR[i];
            }
        }
    }

    [Fact]
    public void FanOutSummingAndCrossKindCvTransferWork()
    {
        using var engine = new AudioEngine(48000, 16);
        var srcA = new ConstantSourceModule(1, 0.25f, 0.50f, cv: 0.5f);
        var srcB = new ConstantSourceModule(2, 0.15f, 0.10f, cv: 0.25f);
        var gain = new GainModModule(3) { BaseGain = 1.0f };
        var sink = new TestSpeakerSink(4);

        engine.Graph.AddNode(srcA, Vector2.Zero);
        engine.Graph.AddNode(srcB, Vector2.Zero);
        engine.Graph.AddNode(gain, Vector2.Zero);
        engine.Graph.AddNode(sink, Vector2.Zero);

        // Sum srcA + srcB audio into gain Audio In (0.40 L, 0.60 R)
        engine.Graph.AddCable(1, 0, 3, 0);
        engine.Graph.AddCable(2, 0, 3, 0);
        // Sum srcA CV (0.5) + srcB Audio-to-CV mono downmix (0.125) into gain CV In => total CV = 0.625 => gain = 1.625
        engine.Graph.AddCable(1, 1, 3, 1);
        engine.Graph.AddCable(2, 0, 3, 1);
        engine.Graph.AddCable(3, 0, 4, 0);
        engine.RebuildGraph();

        float[] interleaved = new float[32];
        engine.ProcessBlockInterleaved(interleaved);

        Assert.Equal(0.40f * 1.625f, interleaved[0], precision: 4);
        Assert.Equal(0.60f * 1.625f, interleaved[1], precision: 4);
    }

    [Fact]
    public void BypassPassesPrimaryAudioThrough()
    {
        using var engine = new AudioEngine(48000, 16);
        var src = new ConstantSourceModule(1, 0.8f, -0.4f);
        var gain = new GainModModule(2) { BaseGain = 0.0f, Bypassed = true };
        var sink = new TestSpeakerSink(3);

        engine.Graph.AddNode(src, Vector2.Zero);
        engine.Graph.AddNode(gain, Vector2.Zero);
        engine.Graph.AddNode(sink, Vector2.Zero);
        engine.Graph.AddCable(1, 0, 2, 0);
        engine.Graph.AddCable(2, 0, 3, 0);
        engine.RebuildGraph();

        float[] interleaved = new float[32];
        engine.ProcessBlockInterleaved(interleaved);

        Assert.Equal(0.8f, interleaved[0], precision: 5);
        Assert.Equal(-0.4f, interleaved[1], precision: 5);
    }

    [Fact]
    public void FeedbackLoopUsesOneBlockDelayAndPersistsAcrossRecompile()
    {
        using var engine = new AudioEngine(48000, 8);
        var src = new ConstantSourceModule(1, 1.0f, 1.0f);
        var fb = new FeedbackSumModule(2) { FeedbackScale = 0.5f };
        var sink = new TestSpeakerSink(3);

        engine.Graph.AddNode(src, Vector2.Zero);
        engine.Graph.AddNode(fb, Vector2.Zero);
        engine.Graph.AddNode(sink, Vector2.Zero);

        engine.Graph.AddCable(1, 0, 2, 0);
        PatchCable? loopCable = engine.Graph.AddCable(2, 0, 2, 0); // Self-loop
        engine.Graph.AddCable(2, 0, 3, 0);
        engine.RebuildGraph();

        Assert.NotNull(loopCable);
        Assert.True(loopCable!.IsFeedback);

        float[] buf = new float[16];
        // Block 1: input = 1.0 + 0.0 (prev=0) => out = 0.5
        engine.ProcessBlockInterleaved(buf);
        Assert.Equal(0.5f, buf[0], precision: 5);

        // Block 2: input = 1.0 + 0.5 => out = 0.75
        engine.ProcessBlockInterleaved(buf);
        Assert.Equal(0.75f, buf[0], precision: 5);

        // Rebuild graph (e.g. unrelated edit) — feedback buffer must persist without resetting to 0!
        engine.RebuildGraph();

        // Block 3: input = 1.0 + 0.75 => out = 0.875
        engine.ProcessBlockInterleaved(buf);
        Assert.Equal(0.875f, buf[0], precision: 5);
    }

    [Fact]
    public void MultiNodeCycleBreaksDeterministically()
    {
        using var engine = new AudioEngine(48000, 8);
        var src = new ConstantSourceModule(1, 1.0f, 1.0f);
        var a = new FeedbackSumModule(2) { FeedbackScale = 1.0f };
        var b = new FeedbackSumModule(3) { FeedbackScale = 0.5f };
        var sink = new TestSpeakerSink(4);

        engine.Graph.AddNode(src, Vector2.Zero);
        engine.Graph.AddNode(a, Vector2.Zero);
        engine.Graph.AddNode(b, Vector2.Zero);
        engine.Graph.AddNode(sink, Vector2.Zero);

        engine.Graph.AddCable(1, 0, 2, 0);
        PatchCable? aToB = engine.Graph.AddCable(2, 0, 3, 0);
        PatchCable? bToA = engine.Graph.AddCable(3, 0, 2, 0);
        engine.Graph.AddCable(3, 0, 4, 0);
        engine.RebuildGraph();

        Assert.False(aToB!.IsFeedback);
        Assert.True(bToA!.IsFeedback);

        float[] buf = new float[16];
        // Block 1: A = 1.0 + 0 => B = 0.5
        engine.ProcessBlockInterleaved(buf);
        Assert.Equal(0.5f, buf[0], precision: 5);

        // Block 2: A = 1.0 + 0.5 = 1.5 => B = 0.75
        engine.ProcessBlockInterleaved(buf);
        Assert.Equal(0.75f, buf[0], precision: 5);
    }

    [Fact]
    public void SanitizerClearsNansInfsSubnormalsAndClampsRunaway()
    {
        using var engine = new AudioEngine(48000, 8);
        var nan = new NanEmitterModule(1);
        var sink = new TestSpeakerSink(2);
        engine.Graph.AddNode(nan, Vector2.Zero);
        engine.Graph.AddNode(sink, Vector2.Zero);
        engine.Graph.AddCable(1, 0, 2, 0);
        engine.RebuildGraph();

        float[] buf = new float[16];
        engine.ProcessBlockInterleaved(buf);

        Assert.Equal(0f, buf[0]); // NaN -> 0
        Assert.Equal(0f, buf[2]); // Inf -> 0
        Assert.Equal(0f, buf[4]); // subnormal -> 0
        Assert.Equal(AudioConstants.MaxSafeSignal, buf[6]); // 500 -> clamped
    }
}
