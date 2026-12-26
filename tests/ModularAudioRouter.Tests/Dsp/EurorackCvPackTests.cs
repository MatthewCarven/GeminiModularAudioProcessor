using System.Numerics;
using ModularAudioRouter.Core.Engine;
using ModularAudioRouter.Core.Modules;
using ModularAudioRouter.Core.Serialization;

namespace ModularAudioRouter.Tests.Dsp;

public sealed class EurorackCvPackTests
{
    private sealed class MultiCvSink : ModuleBase
    {
        public float[][] LastBlocks { get; }

        public MultiCvSink(int id, int portCount, int blockSize)
            : base(id, BuildIn(portCount), [], [])
        {
            LastBlocks = new float[portCount][];
            for (int i = 0; i < portCount; i++) LastBlocks[i] = new float[blockSize];
        }

        private static PortDescriptor[] BuildIn(int count)
        {
            var p = new PortDescriptor[count];
            for (int i = 0; i < count; i++) p[i] = new PortDescriptor(i, $"In {i}", PortKind.Cv, PortDirection.Input);
            return p;
        }

        public override string TypeId => "__test_cv_sink";
        public override string DisplayName => "Test CV Sink";
        public override ModuleCategory Category => ModuleCategory.Monitor;

        public override void Process(in ProcessContext ctx)
        {
            for (int i = 0; i < LastBlocks.Length; i++)
            {
                Array.Copy(ctx.GetCvIn(i).Values, LastBlocks[i], ctx.BlockSize);
            }
        }
    }

    private sealed class ScriptedCvSource : ModuleBase
    {
        public Action<float[], int>? FillBlock { get; set; }

        public ScriptedCvSource(int id)
            : base(id, [], [new PortDescriptor(0, "Out", PortKind.Cv, PortDirection.Output)], [])
        { }

        public override string TypeId => "__test_cv_src";
        public override string DisplayName => "Test CV Src";
        public override ModuleCategory Category => ModuleCategory.Cv;

        public override void Process(in ProcessContext ctx)
        {
            float[] dst = ctx.GetCvOut(0).Values;
            Array.Clear(dst, 0, ctx.BlockSize);
            FillBlock?.Invoke(dst, ctx.BlockSize);
        }
    }

    private sealed class ScriptedAudioSource : ModuleBase
    {
        public Action<float[], float[], int>? FillBlock { get; set; }

        public ScriptedAudioSource(int id)
            : base(id, [], [new PortDescriptor(0, "Out", PortKind.Audio, PortDirection.Output)], [])
        { }

        public override string TypeId => "__test_aud_src";
        public override string DisplayName => "Test Audio Src";
        public override ModuleCategory Category => ModuleCategory.Input;

        public override void Process(in ProcessContext ctx)
        {
            AudioBuffer o = ctx.GetAudioOut(0);
            o.Clear();
            FillBlock?.Invoke(o.Left, o.Right, ctx.BlockSize);
        }
    }

    [Fact]
    public void DualFunctionGen_CycleTriggerSlewAndLogicMixerWorkCleanly()
    {
        const int sr = 48000;
        const int bs = 256;
        using var graph = new PatchGraph();

        var fg = new DualFunctionGenModule(1);
        var sink = new MultiCvSink(2, fg.Outputs.Count, bs);
        graph.AddNode(fg, Vector2.Zero);
        graph.AddNode(sink, new Vector2(200f, 0f));
        for (int p = 0; p < fg.Outputs.Count; p++)
        {
            graph.AddCable(1, p, 2, p);
        }

        // Ch A cycling fast (10 ms rise, 10 ms fall), Ch B one-shot triggered manually
        fg.SetParameter(DualFunctionGenModule.ParamARiseMs, 10f);
        fg.SetParameter(DualFunctionGenModule.ParamAFallMs, 10f);
        fg.SetParameter(DualFunctionGenModule.ParamAShape, 0f);
        fg.SetParameter(DualFunctionGenModule.ParamACycle, 1f);
        fg.SetParameter(DualFunctionGenModule.ParamAAtten, 1f);

        fg.SetParameter(DualFunctionGenModule.ParamBRiseMs, 8f);
        fg.SetParameter(DualFunctionGenModule.ParamBFallMs, 12f);
        fg.SetParameter(DualFunctionGenModule.ParamBCycle, 0f);
        fg.SetParameter(DualFunctionGenModule.ParamBAtten, 0.5f);
        fg.TriggerManualB();

        CompiledGraph compiled = GraphCompiler.Compile(graph, sr, bs, new FeedbackBufferPool(bs));
        float[] ml = new float[bs], mr = new float[bs];

        float maxA = 0f, maxB = 0f, maxOr = 0f, maxSum = 0f;
        int eorHighSamples = 0, eocHighSamples = 0;

        for (int b = 0; b < 12; b++) // ~64 ms
        {
            compiled.ProcessBlock(ml, mr);
            for (int i = 0; i < bs; i++)
            {
                float a = sink.LastBlocks[DualFunctionGenModule.OutA][i];
                float vb = sink.LastBlocks[DualFunctionGenModule.OutB][i];
                float sum = sink.LastBlocks[DualFunctionGenModule.OutSum][i];
                float orv = sink.LastBlocks[DualFunctionGenModule.OutOr][i];
                maxA = MathF.Max(maxA, a);
                maxB = MathF.Max(maxB, vb);
                maxSum = MathF.Max(maxSum, sum);
                maxOr = MathF.Max(maxOr, orv);
                Assert.True(orv >= MathF.Max(a, vb) - 1e-4f);
                if (sink.LastBlocks[DualFunctionGenModule.OutEorA][i] >= 0.5f) eorHighSamples++;
                if (sink.LastBlocks[DualFunctionGenModule.OutEocB][i] >= 0.5f) eocHighSamples++;
            }
        }

        Assert.True(maxA > 0.95f, $"Expected Ch A cycle to hit peak, got {maxA}");
        Assert.True(maxB > 0.45f && maxB <= 0.52f, $"Expected Ch B peak ~0.5 with 0.5 atten, got {maxB}");
        Assert.True(maxSum > maxA, "Expected Sum > Ch A alone when Ch B overlaps");
        Assert.True(eorHighSamples > 0, "Expected EOR A trigger pulse");
        Assert.True(eocHighSamples > 0, "Expected EOC B trigger pulse after Ch B fall");

        // Test Slew Limiter mode on Ch A: step input from 0 -> 1 should rise smoothly, not instantaneously
        var stepSrc = new ScriptedCvSource(3) { FillBlock = (dst, n) => Array.Fill(dst, 1.0f, 0, n) };
        graph.AddNode(stepSrc, new Vector2(-200f, 0f));
        graph.AddCable(3, 0, 1, DualFunctionGenModule.InSignalA);

        fg.Reset();
        fg.SetParameter(DualFunctionGenModule.ParamARiseMs, 25f);
        fg.SetParameter(DualFunctionGenModule.ParamAShape, 0f);
        compiled = GraphCompiler.Compile(graph, sr, bs, new FeedbackBufferPool(bs));
        compiled.ProcessBlock(ml, mr);

        float early = sink.LastBlocks[DualFunctionGenModule.OutA][10];
        float later = sink.LastBlocks[DualFunctionGenModule.OutA][bs - 1];
        Assert.True(early > 0f && early < 0.1f, $"Expected smooth slew start, got {early}");
        Assert.True(later > early && later < 0.5f, $"Expected gradual slew ramp, got {later}");
    }

    [Fact]
    public void TuringMachine_LockedLoopRepeatsExactly_MirrorSlipInverts_AndSampleHoldCapturesInput()
    {
        const int sr = 48000;
        const int bs = 64;
        using var graph = new PatchGraph();

        float currentShTarget = 0f;
        var clkSrc = new ScriptedCvSource(1) { FillBlock = (dst, _) => { dst[0] = 1f; dst[1] = 1f; } };
        var shSrc = new ScriptedCvSource(2) { FillBlock = (dst, n) => Array.Fill(dst, currentShTarget, 0, n) };
        var tm = new TuringMachineModule(3);
        var sink = new MultiCvSink(4, tm.Outputs.Count, bs);

        tm.SetParameter(TuringMachineModule.ParamLockProb, 0.0f); // Locked loop!
        tm.SetParameter(TuringMachineModule.ParamLength, 8f);
        tm.SetParameter(TuringMachineModule.ParamRangeOct, 2.0f);
        tm.SetParameter(TuringMachineModule.ParamSlewMs, 0f);

        graph.AddNode(clkSrc, Vector2.Zero);
        graph.AddNode(shSrc, new Vector2(0f, 100f));
        graph.AddNode(tm, new Vector2(200f, 0f));
        graph.AddNode(sink, new Vector2(400f, 0f));

        graph.AddCable(1, 0, 3, TuringMachineModule.InClock);
        graph.AddCable(2, 0, 3, TuringMachineModule.InSampleHoldSig);
        for (int p = 0; p < tm.Outputs.Count; p++) graph.AddCable(3, p, 4, p);

        CompiledGraph compiled = GraphCompiler.Compile(graph, sr, bs, new FeedbackBufferPool(bs));
        float[] ml = new float[bs], mr = new float[bs];

        float[] seq = new float[16];
        for (int step = 0; step < 16; step++)
        {
            currentShTarget = step * 0.05f;
            compiled.ProcessBlock(ml, mr);
            seq[step] = sink.LastBlocks[TuringMachineModule.OutPitchCv][bs - 1];
            Assert.Equal(currentShTarget, sink.LastBlocks[TuringMachineModule.OutSampleHold][bs - 1], 4);
        }

        // At Lock = 0.0 and Length = 8, step k+8 MUST equal step k identically!
        for (int k = 0; k < 8; k++)
        {
            Assert.Equal(seq[k], seq[k + 8], 5);
        }

        // At Lock = 1.0 (2x Mirror Slip) and Length = 8, step k+16 repeats identically!
        tm.SetParameter(TuringMachineModule.ParamLockProb, 1.0f);
        float[] mirror = new float[24];
        for (int step = 0; step < 24; step++)
        {
            compiled.ProcessBlock(ml, mr);
            mirror[step] = sink.LastBlocks[TuringMachineModule.OutPitchCv][bs - 1];
        }
        for (int k = 0; k < 8; k++)
        {
            Assert.Equal(mirror[k], mirror[k + 16], 5);
        }

        // Verify bit toggle & JSON state round-trip
        uint beforeBit = tm.LiveRegister;
        tm.ToggleBit(0);
        Assert.Equal(beforeBit ^ 1u, tm.LiveRegister);

        ModuleRegistry reg = DefaultModuleRegistry.Create();
        using var serGraph = new PatchGraph();
        var serTm = new TuringMachineModule(1);
        serTm.ToggleBit(3);
        serGraph.AddNode(serTm, Vector2.Zero);
        string json = PatchSerializer.Serialize(serGraph, sr, bs);
        using PatchGraph reloaded = PatchSerializer.Deserialize(json, reg, out _, out _);
        var reloadedTm = (TuringMachineModule)reloaded.Nodes[0].Module;
        Assert.Equal(serTm.LiveRegister, reloadedTm.LiveRegister);
    }

    [Fact]
    public void AudioToClock_Detects120BpmKickTrackAndIsolatesBandTriggers()
    {
        const int sr = 48000;
        const int bs = 256;
        using var graph = new PatchGraph();

        int sampleIdx = 0;
        var audioSrc = new ScriptedAudioSource(1)
        {
            FillBlock = (l, r, n) =>
            {
                for (int i = 0; i < n; i++, sampleIdx++)
                {
                    int beatPos = sampleIdx % 24000; // 0.5s period = 120 BPM
                    float kick = beatPos < 1800
                        ? MathF.Sin(2f * MathF.PI * 72f * beatPos / sr) * MathF.Exp(-beatPos / 500f) * 0.9f
                        : 0f;

                    int offBeatPos = (sampleIdx + 12000) % 24000;
                    float hat = offBeatPos < 600
                        ? MathF.Sin(2f * MathF.PI * 8200f * offBeatPos / sr) * MathF.Exp(-offBeatPos / 180f) * 0.6f
                        : 0f;

                    l[i] = kick + hat;
                    r[i] = kick + hat;
                }
            },
        };

        var a2c = new AudioToClockModule(2);
        a2c.SetParameter(AudioToClockModule.ParamSensitivity, 0.65f);
        a2c.SetParameter(AudioToClockModule.ParamKickThresh, 0.25f);
        a2c.SetParameter(AudioToClockModule.ParamHatThresh, 0.25f);
        var sink = new MultiCvSink(3, a2c.Outputs.Count, bs);

        graph.AddNode(audioSrc, Vector2.Zero);
        graph.AddNode(a2c, new Vector2(200f, 0f));
        graph.AddNode(sink, new Vector2(400f, 0f));

        graph.AddCable(1, 0, 2, AudioToClockModule.InAudio);
        for (int p = 0; p < a2c.Outputs.Count; p++) graph.AddCable(2, p, 3, p);

        CompiledGraph compiled = GraphCompiler.Compile(graph, sr, bs, new FeedbackBufferPool(bs));
        float[] ml = new float[bs], mr = new float[bs];

        int kickTriggers = 0;
        int hatTriggers = 0;
        float prevK = 0f, prevH = 0f;
        int totalBlocks = (sr * 4) / bs;

        for (int b = 0; b < totalBlocks; b++)
        {
            compiled.ProcessBlock(ml, mr);
            for (int i = 0; i < bs; i++)
            {
                float k = sink.LastBlocks[AudioToClockModule.OutKickTrig][i];
                float h = sink.LastBlocks[AudioToClockModule.OutHatTrig][i];
                if (k >= 0.5f && prevK < 0.5f) kickTriggers++;
                if (h >= 0.5f && prevH < 0.5f) hatTriggers++;
                prevK = k;
                prevH = h;
            }
        }

        Assert.InRange(kickTriggers, 6, 10);
        Assert.InRange(hatTriggers, 6, 10);
        Assert.True(a2c.IsTempoLocked, "Expected Audio-to-Clock PLL to lock onto 120 BPM");
        Assert.InRange(a2c.LiveTrackedBpm, 114f, 126f);
    }

    [Fact]
    public void Arpeggiator_StepsMajorTriadUpAndEmitsChordStrumBurst()
    {
        const int sr = 48000;
        const int bs = 64;
        using var graph = new PatchGraph();

        var clkSrc = new ScriptedCvSource(1) { FillBlock = (dst, _) => dst[0] = 1f };
        var rootSrc = new ScriptedCvSource(2) { FillBlock = (dst, n) => Array.Fill(dst, 0f, 0, n) };
        var arp = new ArpeggiatorModule(3);
        var sink = new MultiCvSink(4, arp.Outputs.Count, bs);

        arp.SetParameter(ArpeggiatorModule.ParamMode, (float)ArpeggiatorMode.Up);
        arp.SetParameter(ArpeggiatorModule.ParamChordType, 0f); // Major [0, 4, 7]
        arp.SetParameter(ArpeggiatorModule.ParamOctaves, 1f);
        arp.SetParameter(ArpeggiatorModule.ParamTranspose, 0f);

        graph.AddNode(clkSrc, Vector2.Zero);
        graph.AddNode(rootSrc, new Vector2(0f, 100f));
        graph.AddNode(arp, new Vector2(200f, 0f));
        graph.AddNode(sink, new Vector2(400f, 0f));

        graph.AddCable(1, 0, 3, ArpeggiatorModule.InClock);
        graph.AddCable(2, 0, 3, ArpeggiatorModule.InRootPitchCv);
        for (int p = 0; p < arp.Outputs.Count; p++) graph.AddCable(3, p, 4, p);

        CompiledGraph compiled = GraphCompiler.Compile(graph, sr, bs, new FeedbackBufferPool(bs));
        float[] ml = new float[bs], mr = new float[bs];

        float[] pitches = new float[4];
        bool sawEoc = false;
        for (int step = 0; step < 4; step++)
        {
            compiled.ProcessBlock(ml, mr);
            pitches[step] = sink.LastBlocks[ArpeggiatorModule.OutPitchCv][bs - 1];
            if (sink.LastBlocks[ArpeggiatorModule.OutEocTrig][0] >= 0.5f) sawEoc = true;
        }

        // Major triad: 0/12, 4/12, 7/12, wraps back to 0/12
        Assert.Equal(0f, pitches[0], 4);
        Assert.Equal(4f / 12f, pitches[1], 4);
        Assert.Equal(7f / 12f, pitches[2], 4);
        Assert.Equal(0f, pitches[3], 4);
        Assert.True(sawEoc, "Expected EOC trigger when arpeggio wraps");

        // Chord Strum mode: single rising Gate produces all 3 staggered notes!
        bool gateHigh = false;
        var strumGateSrc = new ScriptedCvSource(5) { FillBlock = (dst, n) => Array.Fill(dst, gateHigh ? 1f : 0f, 0, n) };
        graph.AddNode(strumGateSrc, new Vector2(0f, 200f));
        graph.AddCable(5, 0, 3, ArpeggiatorModule.InGateStrum);

        arp.Reset();
        arp.SetParameter(ArpeggiatorModule.ParamMode, (float)ArpeggiatorMode.ChordStrum);
        arp.SetParameter(ArpeggiatorModule.ParamStrumMs, 10f);
        compiled = GraphCompiler.Compile(graph, sr, bs, new FeedbackBufferPool(bs));

        var distinctPitches = new HashSet<int>();
        for (int b = 0; b < 30; b++)
        {
            gateHigh = b == 0;
            compiled.ProcessBlock(ml, mr);
            distinctPitches.Add((int)MathF.Round(sink.LastBlocks[ArpeggiatorModule.OutPitchCv][bs - 1] * 12f));
        }
        Assert.Contains(0, distinctPitches);
        Assert.Contains(4, distinctPitches);
        Assert.Contains(7, distinctPitches);
    }

    [Fact]
    public void CvLogicBernoulli_EvaluatesBooleanGatesWindowComparatorAndCoinSplit()
    {
        const int sr = 48000;
        const int bs = 64;
        using var graph = new PatchGraph();

        float valA = 1f, valB = 1f, valComp = 0.25f;
        bool pulseCoin = false;

        var srcA = new ScriptedCvSource(1) { FillBlock = (d, n) => Array.Fill(d, valA, 0, n) };
        var srcB = new ScriptedCvSource(2) { FillBlock = (d, n) => Array.Fill(d, valB, 0, n) };
        var srcComp = new ScriptedCvSource(3) { FillBlock = (d, n) => Array.Fill(d, valComp, 0, n) };
        var srcCoin = new ScriptedCvSource(4) { FillBlock = (d, _) => { if (pulseCoin) d[0] = 1f; } };

        var cvl = new CvLogicBernoulliModule(5);
        cvl.SetParameter(CvLogicBernoulliModule.ParamCompMode, (float)ComparatorMode.InsideWindow);
        cvl.SetParameter(CvLogicBernoulliModule.ParamCompCenter, 0.2f);
        cvl.SetParameter(CvLogicBernoulliModule.ParamCompWidth, 0.6f);
        cvl.SetParameter(CvLogicBernoulliModule.ParamLogic3Mode, (float)Logic3Mode.Nand);
        cvl.SetParameter(CvLogicBernoulliModule.ParamCoinProb, 0.5f);

        var sink = new MultiCvSink(6, cvl.Outputs.Count, bs);

        graph.AddNode(srcA, Vector2.Zero);
        graph.AddNode(srcB, new Vector2(0f, 80f));
        graph.AddNode(srcComp, new Vector2(0f, 160f));
        graph.AddNode(srcCoin, new Vector2(0f, 240f));
        graph.AddNode(cvl, new Vector2(200f, 80f));
        graph.AddNode(sink, new Vector2(400f, 80f));

        graph.AddCable(1, 0, 5, CvLogicBernoulliModule.InGateA);
        graph.AddCable(2, 0, 5, CvLogicBernoulliModule.InGateB);
        graph.AddCable(3, 0, 5, CvLogicBernoulliModule.InCompareCv);
        graph.AddCable(4, 0, 5, CvLogicBernoulliModule.InCoinTrig);
        for (int p = 0; p < cvl.Outputs.Count; p++) graph.AddCable(5, p, 6, p);

        CompiledGraph compiled = GraphCompiler.Compile(graph, sr, bs, new FeedbackBufferPool(bs));
        float[] ml = new float[bs], mr = new float[bs];

        // Case 1: A=1, B=1, Compare=0.25 (inside window [-0.1..+0.5]) -> AND=1, XOR=0, NAND=0, COMP=1
        compiled.ProcessBlock(ml, mr);
        Assert.Equal(1f, sink.LastBlocks[CvLogicBernoulliModule.OutAnd][0]);
        Assert.Equal(0f, sink.LastBlocks[CvLogicBernoulliModule.OutXor][0]);
        Assert.Equal(0f, sink.LastBlocks[CvLogicBernoulliModule.OutLogic3][0]);
        Assert.Equal(1f, sink.LastBlocks[CvLogicBernoulliModule.OutCompare][0]);

        // Case 2: A=1, B=0, Compare=0.9 (outside window) -> AND=0, XOR=1, NAND=1, COMP=0
        valB = 0f;
        valComp = 0.9f;
        compiled.ProcessBlock(ml, mr);
        Assert.Equal(0f, sink.LastBlocks[CvLogicBernoulliModule.OutAnd][0]);
        Assert.Equal(1f, sink.LastBlocks[CvLogicBernoulliModule.OutXor][0]);
        Assert.Equal(1f, sink.LastBlocks[CvLogicBernoulliModule.OutLogic3][0]);
        Assert.Equal(0f, sink.LastBlocks[CvLogicBernoulliModule.OutCompare][0]);

        // Case 3: Bernoulli 50/50 split over 100 triggers -> mutually exclusive, both A and B fire substantially
        pulseCoin = true;
        int hitsA = 0, hitsB = 0;
        for (int t = 0; t < 100; t++)
        {
            compiled.ProcessBlock(ml, mr);
            bool a = sink.LastBlocks[CvLogicBernoulliModule.OutCoinA][0] >= 0.5f;
            bool b = sink.LastBlocks[CvLogicBernoulliModule.OutCoinB][0] >= 0.5f;
            Assert.True(a ^ b, "Bernoulli coin outputs must be mutually exclusive on each trigger");
            if (a) hitsA++;
            if (b) hitsB++;
        }
        Assert.InRange(hitsA, 25, 75);
        Assert.InRange(hitsB, 25, 75);
    }
}
