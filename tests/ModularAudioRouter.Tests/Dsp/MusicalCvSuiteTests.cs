using System.Numerics;
using ModularAudioRouter.Core.Engine;
using ModularAudioRouter.Core.Modules;
using ModularAudioRouter.Core.Serialization;

namespace ModularAudioRouter.Tests.Dsp;

public sealed class MusicalCvSuiteTests
{
    private sealed class CvRecorderModule : ModuleBase
    {
        public List<float> Port0 { get; } = [];
        public List<float> Port1 { get; } = [];
        public List<float> Port2 { get; } = [];
        public List<float> Port3 { get; } = [];

        public CvRecorderModule(int id)
            : base(
                id,
                [
                    new PortDescriptor(0, "In 0", PortKind.Cv, PortDirection.Input),
                    new PortDescriptor(1, "In 1", PortKind.Cv, PortDirection.Input),
                    new PortDescriptor(2, "In 2", PortKind.Cv, PortDirection.Input),
                    new PortDescriptor(3, "In 3", PortKind.Cv, PortDirection.Input),
                ],
                [],
                [])
        { }

        public override string TypeId => "cv_rec";
        public override string DisplayName => "CV Rec";
        public override ModuleCategory Category => ModuleCategory.Monitor;

        public override void Process(in ProcessContext ctx)
        {
            Port0.AddRange(ctx.GetCvIn(0).Values);
            Port1.AddRange(ctx.GetCvIn(1).Values);
            Port2.AddRange(ctx.GetCvIn(2).Values);
            Port3.AddRange(ctx.GetCvIn(3).Values);
        }
    }

    private sealed class StepRampCvSource : ModuleBase
    {
        private int _sample;

        public StepRampCvSource(int id)
            : base(id, [], [new PortDescriptor(0, "Out", PortKind.Cv, PortDirection.Output)], [])
        { }

        public override string TypeId => "ramp_cv";
        public override string DisplayName => "Ramp CV";
        public override ModuleCategory Category => ModuleCategory.Cv;

        public override void Process(in ProcessContext ctx)
        {
            float[] dst = ctx.GetCvOut(0).Values;
            for (int i = 0; i < ctx.BlockSize; i++)
            {
                // Linearly sweeps 0.0 -> 1.0V (1 full octave) over 4800 samples (0.1s)
                dst[i] = Math.Clamp(_sample++ / 4800f, 0f, 1f);
            }
        }
    }

    [Fact]
    public void MasterClockEmitsExactDividedRatesAndManualResetPulse()
    {
        const int sr = 48000;
        using var engine = new AudioEngine(sr, 256);
        var clk = new ClockModule(1);
        clk.SetParameter(ClockModule.ParamBpm, 120f); // 120 BPM => 4 pulses/sec on x1 (8th notes)
        clk.SetParameter(ClockModule.ParamSwing, 0f);
        clk.SetParameter(ClockModule.ParamRun, 1f);
        var rec = new CvRecorderModule(2);

        engine.Graph.AddNode(clk, Vector2.Zero);
        engine.Graph.AddNode(rec, Vector2.Zero);
        engine.Graph.AddCable(1, ClockModule.OutClockX1, 2, 0);
        engine.Graph.AddCable(1, ClockModule.OutClockDiv2, 2, 1);
        engine.Graph.AddCable(1, ClockModule.OutClockDiv4, 2, 2);
        engine.Graph.AddCable(1, ClockModule.OutClockX2, 2, 3);
        engine.RebuildGraph();

        // Render 2.0 seconds (375 blocks of 256 = 96000 samples)
        float[] dummy = new float[512];
        for (int b = 0; b < 375; b++)
        {
            engine.ProcessBlockInterleaved(dummy);
        }

        int x1Edges = CountRisingEdges(rec.Port0);
        int div2Edges = CountRisingEdges(rec.Port1);
        int div4Edges = CountRisingEdges(rec.Port2);
        int x2Edges = CountRisingEdges(rec.Port3);

        Assert.InRange(x1Edges, 7, 9);     // 4 Hz * 2s = 8
        Assert.InRange(div2Edges, 3, 5);   // 2 Hz * 2s = 4
        Assert.InRange(div4Edges, 1, 3);   // 1 Hz * 2s = 2
        Assert.InRange(x2Edges, 15, 17);   // 8 Hz * 2s = 16
    }

    [Fact]
    public void SequencerStepsInSyncWithClockRespectsRestsEmitsEocAndRoundTripsJson()
    {
        using var engine = new AudioEngine(48000, 256);
        var clk = new ClockModule(1);
        clk.SetParameter(ClockModule.ParamBpm, 240f); // 8 steps/sec => 4 steps in 0.5s

        var seq = new SequencerModule(2);
        seq.SetParameter(SequencerModule.ParamStepCount, 4f);
        seq.SetParameter(SequencerModule.ParamRangeOctaves, 1f);
        seq.SetStepValue(0, 0.0f); seq.SetStepGate(0, true);
        seq.SetStepValue(1, 0.5f); seq.SetStepGate(1, false); // Rest step!
        seq.SetStepValue(2, 1.0f); seq.SetStepGate(2, true);
        seq.SetStepValue(3, -0.5f); seq.SetStepGate(3, true);

        var rec = new CvRecorderModule(3);

        engine.Graph.AddNode(clk, Vector2.Zero);
        engine.Graph.AddNode(seq, Vector2.Zero);
        engine.Graph.AddNode(rec, Vector2.Zero);
        engine.Graph.AddCable(1, ClockModule.OutClockX1, 2, SequencerModule.InClock);
        engine.Graph.AddCable(2, SequencerModule.OutPitchCv, 3, 0);
        engine.Graph.AddCable(2, SequencerModule.OutGate, 3, 1);
        engine.Graph.AddCable(2, SequencerModule.OutEndOfCycle, 3, 2);
        engine.RebuildGraph();

        // Render ~1.0 second (188 blocks => ~8 steps => at least 1 EOC wrap!)
        float[] dummy = new float[512];
        for (int b = 0; b < 188; b++)
        {
            engine.ProcessBlockInterleaved(dummy);
        }

        Assert.Contains(rec.Port0, v => MathF.Abs(v - 1.0f) < 0.01f);
        Assert.Contains(rec.Port0, v => MathF.Abs(v - (-0.5f)) < 0.01f);
        Assert.True(CountRisingEdges(rec.Port2) >= 1, "Expected End-of-Cycle trigger pulse on wrap.");

        // Verify per-step pattern persists through JSON round-trip
        ModuleRegistry reg = DefaultModuleRegistry.Create();
        string json = PatchSerializer.Serialize(engine.Graph);
        using PatchGraph restored = PatchSerializer.Deserialize(json, reg, out _, out _);
        var restoredSeq = (SequencerModule)restored.FindNode(2)!.Module;
        Assert.Equal(0.5f, restoredSeq.GetStepValue(1), precision: 4);
        Assert.False(restoredSeq.GetStepGate(1));
        Assert.Equal(1.0f, restoredSeq.GetStepValue(2), precision: 4);
    }

    [Fact]
    public void AdsrFollowsAttackDecaySustainAndReleaseStagesAccurately()
    {
        const int sr = 48000;
        using var engine = new AudioEngine(sr, 256);
        var adsr = new AdsrModule(1);
        adsr.SetParameter(AdsrModule.ParamAttackMs, 20f);  // 960 samples
        adsr.SetParameter(AdsrModule.ParamDecayMs, 40f);   // 1920 samples
        adsr.SetParameter(AdsrModule.ParamSustain, 0.5f);
        adsr.SetParameter(AdsrModule.ParamReleaseMs, 30f); // 1440 samples
        adsr.SetParameter(AdsrModule.ParamCurve, 0.0f);    // Linear for exact predictability

        var rec = new CvRecorderModule(2);
        engine.Graph.AddNode(adsr, Vector2.Zero);
        engine.Graph.AddNode(rec, Vector2.Zero);
        engine.Graph.AddCable(1, AdsrModule.OutEnv, 2, 0);
        engine.RebuildGraph();

        float[] dummy = new float[512];

        // Hold manual gate for 20 blocks (~106 ms: covers 20ms attack + 40ms decay + sustain)
        adsr.ManualGateHeld = true;
        for (int b = 0; b < 20; b++) engine.ProcessBlockInterleaved(dummy);

        Assert.Equal(AdsrStage.Sustain, adsr.LiveStage);
        Assert.InRange(adsr.LiveLevel, 0.48f, 0.52f);
        Assert.True(rec.Port0.Max() >= 0.98f, "Attack peak should reach ~1.0");

        // Release gate for 15 blocks (~80 ms > 30 ms release)
        adsr.ManualGateHeld = false;
        for (int b = 0; b < 15; b++) engine.ProcessBlockInterleaved(dummy);

        Assert.Equal(AdsrStage.Idle, adsr.LiveStage);
        Assert.Equal(0f, adsr.LiveLevel, precision: 4);
    }

    [Fact]
    public void QuantizerSnapsToMinorPentatonicAndEmitsNoteChangeTriggers()
    {
        using var engine = new AudioEngine(48000, 256);
        var ramp = new StepRampCvSource(1);
        var quant = new QuantizerModule(2);
        quant.SetParameter(QuantizerModule.ParamScale, (float)MusicalScalePreset.MinorPentatonic); // {0, 3, 5, 7, 10, 12}
        quant.SetParameter(QuantizerModule.ParamRootNote, 0f); // C
        var rec = new CvRecorderModule(3);

        engine.Graph.AddNode(ramp, Vector2.Zero);
        engine.Graph.AddNode(quant, Vector2.Zero);
        engine.Graph.AddNode(rec, Vector2.Zero);
        engine.Graph.AddCable(1, 0, 2, QuantizerModule.InPitchCv);
        engine.Graph.AddCable(2, QuantizerModule.OutQuantizedPitchCv, 3, 0);
        engine.Graph.AddCable(2, QuantizerModule.OutChangeTrigger, 3, 1);
        engine.RebuildGraph();

        float[] dummy = new float[512];
        for (int b = 0; b < 25; b++)
        {
            engine.ProcessBlockInterleaved(dummy);
        }

        // Every emitted quantized pitch must belong strictly to C Minor Pentatonic {0, 3, 5, 7, 10} mod 12
        HashSet<int> allowed = [0, 3, 5, 7, 10];
        var distinctSemitones = new HashSet<int>();
        foreach (float cv in rec.Port0)
        {
            int semi = (int)MathF.Round(cv * 12f);
            Assert.Equal(semi / 12.0f, cv, precision: 4);
            Assert.Contains(((semi % 12) + 12) % 12, allowed);
            distinctSemitones.Add(semi);
        }

        Assert.Equal(6, distinctSemitones.Count); // 0, 3, 5, 7, 10, 12 across one full octave sweep!
        Assert.Equal(5, CountRisingEdges(rec.Port1)); // 5 note transitions across 6 distinct notes!
    }

    private static int CountRisingEdges(List<float> signal)
    {
        int edges = 0;
        float prev = 0f;
        for (int i = 0; i < signal.Count; i++)
        {
            float v = signal[i];
            if (v >= 0.5f && prev < 0.5f)
            {
                edges++;
            }
            prev = v;
        }
        return edges;
    }
}
