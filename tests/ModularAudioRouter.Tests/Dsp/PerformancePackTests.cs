using System.Numerics;
using ModularAudioRouter.Core.Engine;
using ModularAudioRouter.Core.Modules;
using ModularAudioRouter.Core.Serialization;

namespace ModularAudioRouter.Tests.Dsp;

public sealed class PerformancePackTests
{
    private sealed class PulseClockSource : ModuleBase
    {
        public bool FireClock { get; set; }
        public bool FireReset { get; set; }

        public PulseClockSource(int id)
            : base(id, [],
                [
                    new PortDescriptor(0, "Clk", PortKind.Cv, PortDirection.Output),
                    new PortDescriptor(1, "Rst", PortKind.Cv, PortDirection.Output),
                ], [])
        { }

        public override string TypeId => "pulse_clk_m13";
        public override string DisplayName => "PulseClk";
        public override ModuleCategory Category => ModuleCategory.Cv;

        public override void Process(in ProcessContext ctx)
        {
            float[] c = ctx.GetCvOut(0).Values;
            float[] r = ctx.GetCvOut(1).Values;
            Array.Clear(c);
            Array.Clear(r);
            if (FireClock)
            {
                c[0] = 1f; c[1] = 1f;
                FireClock = false;
            }
            if (FireReset)
            {
                r[0] = 1f; r[1] = 1f;
                FireReset = false;
            }
        }
    }

    private sealed class TriggerCounterSink : ModuleBase
    {
        public int Count { get; private set; }
        public float LastValue { get; private set; }
        private bool _prevHigh;

        public TriggerCounterSink(int id)
            : base(id, [new PortDescriptor(0, "In", PortKind.Cv, PortDirection.Input)], [], [])
        { }

        public override string TypeId => "trig_cnt_m13";
        public override string DisplayName => "TrigCnt";
        public override ModuleCategory Category => ModuleCategory.Monitor;

        public override void Process(in ProcessContext ctx)
        {
            float[] v = ctx.GetCvIn(0).Values;
            for (int i = 0; i < ctx.BlockSize; i++)
            {
                bool high = v[i] >= 0.5f;
                if (high && !_prevHigh) Count++;
                _prevHigh = high;
                LastValue = v[i];
            }
        }
    }

    [Fact]
    public void EuclideanAlgorithmMatchesClassicMusicalPatternsAndRotation()
    {
        // E(3, 8) Cuban Tresillo: 1 0 0 1 0 0 1 0
        bool[] tresillo = Enumerable.Range(0, 8).Select(s => EuclideanRhythmModule.IsEuclideanHit(s, 8, 3, 0)).ToArray();
        Assert.Equal([true, false, false, true, false, false, true, false], tresillo);

        // E(4, 16) Four-on-the-floor: hits on 0, 4, 8, 12
        int[] houseHits = Enumerable.Range(0, 16).Where(s => EuclideanRhythmModule.IsEuclideanHit(s, 16, 4, 0)).ToArray();
        Assert.Equal([0, 4, 8, 12], houseHits);

        // E(2, 8) rotated +2 -> backbeats 2 and 6!
        int[] backbeats = Enumerable.Range(0, 8).Where(s => EuclideanRhythmModule.IsEuclideanHit(s, 8, 2, 2)).ToArray();
        Assert.Equal([2, 6], backbeats);

        // E(5, 16) has exactly 5 hits
        Assert.Equal(5, Enumerable.Range(0, 16).Count(s => EuclideanRhythmModule.IsEuclideanHit(s, 16, 5, 0)));
    }

    [Fact]
    public void EuclideanRhythmModuleTriggersAllFourLanesAndComputesCollisionAccents()
    {
        const int sr = 48000;
        const int bs = 256;
        using var engine = new AudioEngine(sr, bs);

        var clk = new PulseClockSource(1);
        var euc = new EuclideanRhythmModule(2);
        // Set exact deterministic lanes with Prob=1.0
        euc.SetParameter(EuclideanRhythmModule.LaneStepsParam(0), 16f);
        euc.SetParameter(EuclideanRhythmModule.LaneHitsParam(0), 4f);
        euc.SetParameter(EuclideanRhythmModule.LaneRotateParam(0), 0f);
        euc.SetParameter(EuclideanRhythmModule.LaneProbParam(0), 1f);

        euc.SetParameter(EuclideanRhythmModule.LaneStepsParam(1), 8f);
        euc.SetParameter(EuclideanRhythmModule.LaneHitsParam(1), 3f);
        euc.SetParameter(EuclideanRhythmModule.LaneRotateParam(1), 0f);
        euc.SetParameter(EuclideanRhythmModule.LaneProbParam(1), 1f);

        euc.SetParameter(EuclideanRhythmModule.LaneStepsParam(2), 16f);
        euc.SetParameter(EuclideanRhythmModule.LaneHitsParam(2), 8f);
        euc.SetParameter(EuclideanRhythmModule.LaneRotateParam(2), 0f);
        euc.SetParameter(EuclideanRhythmModule.LaneProbParam(2), 1f);

        euc.SetParameter(EuclideanRhythmModule.LaneStepsParam(3), 12f);
        euc.SetParameter(EuclideanRhythmModule.LaneHitsParam(3), 5f);
        euc.SetParameter(EuclideanRhythmModule.LaneRotateParam(3), 0f);
        euc.SetParameter(EuclideanRhythmModule.LaneProbParam(3), 1f);

        var c0 = new TriggerCounterSink(3);
        var c1 = new TriggerCounterSink(4);
        var c2 = new TriggerCounterSink(5);
        var c3 = new TriggerCounterSink(6);
        var acc = new TriggerCounterSink(7);

        engine.Graph.AddNode(clk, Vector2.Zero);
        engine.Graph.AddNode(euc, Vector2.Zero);
        engine.Graph.AddNode(c0, Vector2.Zero);
        engine.Graph.AddNode(c1, Vector2.Zero);
        engine.Graph.AddNode(c2, Vector2.Zero);
        engine.Graph.AddNode(c3, Vector2.Zero);
        engine.Graph.AddNode(acc, Vector2.Zero);

        engine.Graph.AddCable(1, 0, 2, EuclideanRhythmModule.InClock);
        engine.Graph.AddCable(1, 1, 2, EuclideanRhythmModule.InReset);
        engine.Graph.AddCable(2, EuclideanRhythmModule.OutTrig1, 3, 0);
        engine.Graph.AddCable(2, EuclideanRhythmModule.OutTrig2, 4, 0);
        engine.Graph.AddCable(2, EuclideanRhythmModule.OutTrig3, 5, 0);
        engine.Graph.AddCable(2, EuclideanRhythmModule.OutTrig4, 6, 0);
        engine.Graph.AddCable(2, EuclideanRhythmModule.OutAccentCv, 7, 0);
        engine.RebuildGraph();

        float[] buf = new float[bs * 2];

        // Step 0: all 4 lanes hit simultaneously -> Accent CV == 1.0!
        clk.FireClock = true;
        engine.ProcessBlockInterleaved(buf);
        Assert.Equal(1.0f, acc.LastValue);
        for (int pad = 0; pad < 3; pad++) engine.ProcessBlockInterleaved(buf); // let 6 ms trigger fall low

        // Run remaining 15 clock pulses (total 16 steps)
        for (int step = 1; step < 16; step++)
        {
            clk.FireClock = true;
            engine.ProcessBlockInterleaved(buf);
            for (int pad = 0; pad < 3; pad++) engine.ProcessBlockInterleaved(buf);
        }

        Assert.Equal(4, c0.Count);  // E(4, 16) over 16 steps = 4 hits
        Assert.Equal(6, c1.Count);  // E(3, 8) over 16 steps (2 cycles) = 6 hits
        Assert.Equal(8, c2.Count);  // E(8, 16) over 16 steps = 8 hits
        Assert.True(c3.Count >= 6); // E(5, 12) over 16 steps = 5 + 2 = 7 hits

        // Reset pulse snaps live step cleanly back to 0 on next clock
        clk.FireReset = true;
        engine.ProcessBlockInterleaved(buf);
        clk.FireClock = true;
        engine.ProcessBlockInterleaved(buf);
        Assert.Equal(0, euc.GetLiveStep(0));
        Assert.Equal(0, euc.GetLiveStep(3));
    }

    [Fact]
    public void XyMacroControllerMapsMultipleTargetsLogarithmicallyLearnsMidiCcAndRoundTripsJson()
    {
        const int sr = 48000;
        const int bs = 256;
        using var engine = new AudioEngine(sr, bs);

        var svf = new SvfFilterModule(1);
        var rev = new ReverbModule(2);
        var xy = new XyMacroControllerModule(3);
        xy.SetParameter(XyMacroControllerModule.ParamSmoothMs, 1f);

        engine.Graph.AddNode(svf, Vector2.Zero);
        engine.Graph.AddNode(rev, Vector2.Zero);
        engine.Graph.AddNode(xy, Vector2.Zero);
        engine.RebuildGraph();

        // Map Pad X -> SVF Cutoff (200..3200 Hz, log!) AND inverted Reverb Mix (0.8 -> 0.2)!
        xy.AddOrUpdateMapping(MacroSourceSlot.PadX, 1, "cutoff_hz", 200f, 3200f);
        xy.AddOrUpdateMapping(MacroSourceSlot.PadX, 2, "mix", 0.8f, 0.2f);
        xy.SetParameter(XyMacroControllerModule.ParamPadX, 0.5f);

        float[] buf = new float[bs * 2];
        for (int b = 0; b < 12; b++) engine.ProcessBlockInterleaved(buf);

        // At Pad X = 0.5: log midpoint sqrt(200 * 3200) = 800 Hz, inverted mix = 0.5!
        Assert.InRange(svf.GetParameter(SvfFilterModule.ParamCutoffHz), 785f, 815f);
        Assert.InRange(rev.GetParameter(ReverbModule.ParamMix), 0.48f, 0.52f);

        // MIDI CC Learn on Macro 1 -> CC #74
        xy.ArmMidiLearn(MacroSourceSlot.Macro1);
        Assert.True(xy.HandleIncomingMidiCc(74, 127, out string? learnedSlot));
        Assert.Equal("Macro 1", learnedSlot);
        Assert.Equal(74, xy.GetLearnedCc(MacroSourceSlot.Macro1));
        Assert.InRange(xy.GetParameter(XyMacroControllerModule.ParamMacro1), 0.99f, 1.0f);

        // Kaoss Spring-Back pulls Pad X back toward 0.5 when released
        xy.SetParameter(XyMacroControllerModule.ParamPadX, 1.0f);
        xy.SetParameter(XyMacroControllerModule.ParamSpringReturn, 1.0f);
        xy.IsPadTouched = false;
        for (int b = 0; b < 80; b++) engine.ProcessBlockInterleaved(buf);
        Assert.InRange(xy.GetParameter(XyMacroControllerModule.ParamPadX), 0.48f, 0.55f);

        // JSON serialization round-trip preserves mappings and learned MIDI CCs
        string json = PatchSerializer.Serialize(engine.Graph, sr, bs);
        ModuleRegistry reg = DefaultModuleRegistry.Create();
        using PatchGraph reloaded = PatchSerializer.Deserialize(json, reg, out _, out _);
        XyMacroControllerModule? reloadedXy = reloaded.Nodes.Select(n => n.Module).OfType<XyMacroControllerModule>().FirstOrDefault();
        Assert.NotNull(reloadedXy);
        Assert.Equal(2, reloadedXy.GetMappingsSnapshot().Count);
        Assert.Equal(74, reloadedXy.GetLearnedCc(MacroSourceSlot.Macro1));
    }

    [Fact]
    public void MidiCcLearnMapArmsLearnsAndMapsLogAndLinearParameters()
    {
        using var graph = new PatchGraph();
        var svf = new SvfFilterModule(1);
        graph.AddNode(svf, Vector2.Zero);

        var learnMap = new MidiCcLearnMap();
        int learnedCc = -1;
        learnMap.ArmLearn(1, SvfFilterModule.ParamCutoffHz, "Cutoff", (cc, _) => learnedCc = cc);
        Assert.True(learnMap.IsLearnArmed);

        // Incoming CC #74 at midpoint (63.5 / 127 ≈ 0.5) learns & sets logarithmic midpoint of [20..20000] = ~632 Hz!
        Assert.True(learnMap.ProcessIncomingCc(74, 64, graph));
        Assert.False(learnMap.IsLearnArmed);
        Assert.Equal(74, learnedCc);
        Assert.Equal(74, learnMap.GetBoundCc(1, SvfFilterModule.ParamCutoffHz));
        Assert.InRange(svf.GetParameter(SvfFilterModule.ParamCutoffHz), 550f, 750f);

        // Subsequent CC #74 = 127 pushes straight to max cutoff!
        learnMap.ProcessIncomingCc(74, 127, graph);
        float maxCutoff = svf.Parameters[SvfFilterModule.ParamCutoffHz].Max;
        Assert.InRange(svf.GetParameter(SvfFilterModule.ParamCutoffHz), maxCutoff - 10f, maxCutoff + 1f);
    }
}
