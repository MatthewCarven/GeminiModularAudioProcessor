using System.Numerics;
using ModularAudioRouter.Core.Engine;
using ModularAudioRouter.Core.Modules;
using ModularAudioRouter.Core.Serialization;

namespace ModularAudioRouter.Tests.Dsp;

public sealed class PossibilityModulesTests
{
    private sealed class PulseTrainSource : ModuleBase
    {
        private readonly int _periodSamples;
        private readonly int _highSamples;
        private int _sample;

        public PulseTrainSource(int id, int periodSamples, int highSamples)
            : base(id, [], [new PortDescriptor(0, "Out", PortKind.Cv, PortDirection.Output)], [])
        {
            _periodSamples = periodSamples;
            _highSamples = highSamples;
        }

        public override string TypeId => "pulse_train";
        public override string DisplayName => "Pulse";
        public override ModuleCategory Category => ModuleCategory.Cv;

        public override void Process(in ProcessContext ctx)
        {
            float[] dst = ctx.GetCvOut(0).Values;
            for (int i = 0; i < ctx.BlockSize; i++)
            {
                int pos = _sample % _periodSamples;
                dst[i] = pos < _highSamples ? 1f : 0f;
                _sample++;
            }
        }
    }

    private sealed class Capture4Cv : ModuleBase
    {
        public List<float>[] Channels { get; } = [[], [], [], []];

        public Capture4Cv(int id)
            : base(
                id,
                [
                    new PortDescriptor(0, "C1", PortKind.Cv, PortDirection.Input),
                    new PortDescriptor(1, "C2", PortKind.Cv, PortDirection.Input),
                    new PortDescriptor(2, "C3", PortKind.Cv, PortDirection.Input),
                    new PortDescriptor(3, "C4", PortKind.Cv, PortDirection.Input),
                ],
                [],
                [])
        { }

        public override string TypeId => "cap4cv";
        public override string DisplayName => "Cap4Cv";
        public override ModuleCategory Category => ModuleCategory.Monitor;

        public override void Process(in ProcessContext ctx)
        {
            for (int c = 0; c < 4; c++)
            {
                Channels[c].AddRange(ctx.GetCvIn(c).Values);
            }
        }
    }

    private sealed class Capture4Audio : ModuleBase
    {
        public float[] PeakPerOut { get; } = new float[4];

        public Capture4Audio(int id)
            : base(
                id,
                [
                    new PortDescriptor(0, "A1", PortKind.Audio, PortDirection.Input),
                    new PortDescriptor(1, "A2", PortKind.Audio, PortDirection.Input),
                    new PortDescriptor(2, "A3", PortKind.Audio, PortDirection.Input),
                    new PortDescriptor(3, "A4", PortKind.Audio, PortDirection.Input),
                ],
                [],
                [])
        { }

        public override string TypeId => "cap4aud";
        public override string DisplayName => "Cap4Aud";
        public override ModuleCategory Category => ModuleCategory.Monitor;

        public override void Process(in ProcessContext ctx)
        {
            for (int c = 0; c < 4; c++)
            {
                float[] l = ctx.GetAudioIn(c).Left;
                for (int i = 0; i < ctx.BlockSize; i++)
                {
                    PeakPerOut[c] = MathF.Max(PeakPerOut[c], MathF.Abs(l[i]));
                }
            }
        }
    }

    [Fact]
    public void PossibilityMathHelpersMatchPySynthRackExactSemantics()
    {
        // Bit click cycle: 0 -> 1 -> ? -> 0, junk -> 0
        Assert.Equal("1", PossibilityMath.NextBitState("0"));
        Assert.Equal("?", PossibilityMath.NextBitState("1"));
        Assert.Equal("0", PossibilityMath.NextBitState("?"));
        Assert.Equal("0", PossibilityMath.NextBitState("banana"));

        // Possibility counts & English readouts (ignoring parked steps past activeSteps)
        string[] allOpen = Enumerable.Repeat("?", 16).ToArray();
        Assert.Equal(65536L, PossibilityMath.BitPossibilityCount(allOpen, 16));
        Assert.Equal("16 ? -> 65,536 possible bars", PossibilityMath.FormatBitPossibilities(allOpen, 16));
        Assert.Equal("4 ? -> 16 possible bars", PossibilityMath.FormatBitPossibilities(allOpen, 4));
        Assert.Equal("no ? -> 1 bar, decided", PossibilityMath.FormatBitPossibilities(["1", "0", "1", "0"], 4));

        // Route masks & canonical formatting
        Assert.Equal(0b0101, PossibilityMath.ParseRouteMask("31"));
        Assert.Equal("13", PossibilityMath.FormatRouteMask(0b0101));
        Assert.Equal("?", PossibilityMath.FormatRouteMask(0b1111));
        Assert.Equal("0", PossibilityMath.FormatRouteMask(0));

        // Route click cycle: 0 -> 1 -> 2 -> 3 -> 4 -> ? -> 0 (subset -> 0)
        Assert.Equal("1", PossibilityMath.NextRouteState("0"));
        Assert.Equal("2", PossibilityMath.NextRouteState("1"));
        Assert.Equal("3", PossibilityMath.NextRouteState("2"));
        Assert.Equal("4", PossibilityMath.NextRouteState("3"));
        Assert.Equal("?", PossibilityMath.NextRouteState("4"));
        Assert.Equal("0", PossibilityMath.NextRouteState("?"));
        Assert.Equal("0", PossibilityMath.NextRouteState("13"));

        // 16 open route steps = 4^16 = 4,294,967,296 (must not overflow int32!)
        int[] allRouteOpen = Enumerable.Repeat(PossibilityMath.FullRouteMask, 16).ToArray();
        Assert.Equal(4_294_967_296UL, PossibilityMath.RoutePossibilityCount(allRouteOpen, 16));
        Assert.Equal("16 ? -> 4,294,967,296 possible bars", PossibilityMath.FormatRoutePossibilities(allRouteOpen, 16));
    }

    [Fact]
    public void BalancedShuffleBagGuaranteesExactHalfSplitAndWidthOneSpread()
    {
        var rng = new DeterministicPossibilityRng(42);
        string[] states = Enumerable.Repeat("?", 16).ToArray();
        float[] odds = Enumerable.Repeat(0.5f, 16).ToArray();

        bool[] take = PossibilityMath.CollapseBitPattern(states, odds, balanced: true, rng.NextUnitDouble);
        int hits = take.Count(b => b);
        Assert.Equal(8, hits); // 16 fair ? steps under width-1 bag MUST deal exactly 8 hits and 8 rests!

        // Check width-1 invariant at every prefix
        int h = 0, r = 0;
        foreach (bool fired in take)
        {
            if (fired) h++; else r++;
            Assert.True(Math.Abs(h - r) <= 1, "Balanced bag spread must never exceed 1.");
        }

        // Balanced 4-way route bag: 16 fair "?" steps must deal each of 1..4 exactly 4 times!
        int[] routeMasks = Enumerable.Repeat(PossibilityMath.FullRouteMask, 16).ToArray();
        float[] equalWeights = [1f, 1f, 1f, 1f];
        int[] routeTake = PossibilityMath.CollapseRoutePattern(routeMasks, equalWeights, balanced: true, rng.NextUnitDouble);
        for (int k = 1; k <= 4; k++)
        {
            Assert.Equal(4, routeTake.Count(v => v == k));
        }
    }

    [Fact]
    public void PossibilitySeqIsDeterministicBlockSizeIndependentAndHonorsLatchMode()
    {
        // Render identical 16-step sequence at blockSize=64 vs blockSize=256 -> outputs MUST be bit-identical!
        List<float> run64 = RunPossibilitySeq(blockSize: 64, mode: PossibilityMode.Loop, seed: 1337, balanced: true);
        List<float> run256 = RunPossibilitySeq(blockSize: 256, mode: PossibilityMode.Loop, seed: 1337, balanced: true);

        Assert.Equal(run64.Count, run256.Count);
        for (int i = 0; i < run64.Count; i++)
        {
            Assert.Equal(run64[i], run256[i]);
        }

        // Latch mode holds exact same bar across passes until reroll!
        List<float> latched = RunPossibilitySeq(blockSize: 128, mode: PossibilityMode.Latch, seed: 77, balanced: false);
        int samplesPerBar = 16 * 32; // 16 steps * 32 samples/step
        for (int i = 0; i < samplesPerBar; i++)
        {
            Assert.Equal(latched[i], latched[samplesPerBar + i]);
        }
    }

    [Fact]
    public void PossibilitySelectorHonorsSubsetConstraintsDistributorModeAndRoundTripsJson()
    {
        using var engine = new AudioEngine(48000, 128);
        // Distributor mode (Clock unpatched -> Gate In's own edges step the register!)
        var pulses = new PulseTrainSource(1, periodSamples: 32, highSamples: 16);
        var sel = new PossibilitySelectorModule(2);
        sel.SetParameter(PossibilitySelectorModule.ParamSteps, 4f);
        sel.SetParameter(PossibilitySelectorModule.ParamBalanced, 1f);
        sel.SetParameter(PossibilitySelectorModule.ParamSeed, 9f);
        // Step 0 & 2 constrained to subset "13" (ONLY Out 1 or Out 3!), Step 1 & 3 rest ("0")
        sel.RouteEngine.SetStepState(0, "13");
        sel.RouteEngine.SetStepState(1, "0");
        sel.RouteEngine.SetStepState(2, "13");
        sel.RouteEngine.SetStepState(3, "0");

        var cap = new Capture4Cv(3);
        engine.Graph.AddNode(pulses, Vector2.Zero);
        engine.Graph.AddNode(sel, Vector2.Zero);
        engine.Graph.AddNode(cap, Vector2.Zero);
        engine.Graph.AddCable(1, 0, 2, PossibilitySelectorModule.InGate); // Only Gate In wired!
        engine.Graph.AddCable(2, PossibilitySelectorModule.Out1, 3, 0);
        engine.Graph.AddCable(2, PossibilitySelectorModule.Out2, 3, 1);
        engine.Graph.AddCable(2, PossibilitySelectorModule.Out3, 3, 2);
        engine.Graph.AddCable(2, PossibilitySelectorModule.Out4, 3, 3);
        engine.RebuildGraph();

        float[] dummy = new float[256];
        for (int b = 0; b < 8; b++) engine.ProcessBlockInterleaved(dummy);

        // Out 1 and Out 3 must BOTH fire (width-1 balanced bag over two "13" steps!), Out 2 & Out 4 MUST stay 0!
        Assert.Contains(cap.Channels[0], v => v >= 0.5f);
        Assert.Contains(cap.Channels[2], v => v >= 0.5f);
        Assert.DoesNotContain(cap.Channels[1], v => v >= 0.5f);
        Assert.DoesNotContain(cap.Channels[3], v => v >= 0.5f);

        // JSON round-trip preserves subset strings ("13")
        ModuleRegistry reg = DefaultModuleRegistry.Create();
        string json = PatchSerializer.Serialize(engine.Graph);
        using PatchGraph restored = PatchSerializer.Deserialize(json, reg, out _, out _);
        var rSel = (PossibilitySelectorModule)restored.FindNode(2)!.Module;
        Assert.Equal("13", rSel.RouteEngine.GetStepState(0));
        Assert.Equal("0", rSel.RouteEngine.GetStepState(1));
    }

    [Fact]
    public void PossibilityAudioRouterRoutesStereoAudioAcrossAllFourOutputsSmoothly()
    {
        using var engine = new AudioEngine(48000, 256);
        var osc = new OscillatorModule(1);
        osc.SetParameter(OscillatorModule.ParamLevel, 0.8f);
        var pulses = new PulseTrainSource(2, periodSamples: 512, highSamples: 128);
        var router = new PossibilityAudioRouterModule(3);
        router.SetParameter(PossibilityAudioRouterModule.ParamSteps, 4f);
        router.SetParameter(PossibilityAudioRouterModule.ParamBalanced, 1f);
        router.SetParameter(PossibilityAudioRouterModule.ParamCrossfadeMs, 2f);
        for (int i = 0; i < 4; i++) router.RouteEngine.SetStepState(i, "?");

        var cap = new Capture4Audio(4);
        engine.Graph.AddNode(osc, Vector2.Zero);
        engine.Graph.AddNode(pulses, Vector2.Zero);
        engine.Graph.AddNode(router, Vector2.Zero);
        engine.Graph.AddNode(cap, Vector2.Zero);

        engine.Graph.AddCable(1, OscillatorModule.OutAudio, 3, PossibilityAudioRouterModule.InAudio);
        engine.Graph.AddCable(2, 0, 3, PossibilityAudioRouterModule.InClock);
        engine.Graph.AddCable(3, PossibilityAudioRouterModule.OutAudio1, 4, 0);
        engine.Graph.AddCable(3, PossibilityAudioRouterModule.OutAudio2, 4, 1);
        engine.Graph.AddCable(3, PossibilityAudioRouterModule.OutAudio3, 4, 2);
        engine.Graph.AddCable(3, PossibilityAudioRouterModule.OutAudio4, 4, 3);
        engine.RebuildGraph();

        float[] dummy = new float[512];
        // Run 10 blocks (2560 samples = 5 clock steps => balanced 4-step "?" bar visits all 4 stereo outputs!)
        for (int b = 0; b < 10; b++) engine.ProcessBlockInterleaved(dummy);

        for (int k = 0; k < 4; k++)
        {
            Assert.True(cap.PeakPerOut[k] > 0.3f, $"Expected stereo audio routed to Out {k + 1}.");
        }
    }

    private static List<float> RunPossibilitySeq(int blockSize, PossibilityMode mode, int seed, bool balanced)
    {
        using var engine = new AudioEngine(48000, blockSize);
        var clk = new PulseTrainSource(1, periodSamples: 32, highSamples: 16);
        var seq = new PossibilitySeqModule(2);
        seq.SetParameter(PossibilitySeqModule.ParamSteps, 16f);
        seq.SetParameter(PossibilitySeqModule.ParamMode, (float)mode);
        seq.SetParameter(PossibilitySeqModule.ParamSeed, seed);
        seq.SetParameter(PossibilitySeqModule.ParamBalanced, balanced ? 1f : 0f);
        for (int i = 0; i < 16; i++) seq.SetStepState(i, "?");

        var cap = new Capture4Cv(3);
        engine.Graph.AddNode(clk, Vector2.Zero);
        engine.Graph.AddNode(seq, Vector2.Zero);
        engine.Graph.AddNode(cap, Vector2.Zero);
        engine.Graph.AddCable(1, 0, 2, PossibilitySeqModule.InClock);
        engine.Graph.AddCable(2, PossibilitySeqModule.OutGate, 3, 0);
        engine.RebuildGraph();

        const int totalSamples = 1024; // 2 full 16-step bars (32 samples * 32 steps)
        float[] dummy = new float[blockSize * 2];
        int blocks = totalSamples / blockSize;
        for (int b = 0; b < blocks; b++)
        {
            engine.ProcessBlockInterleaved(dummy);
        }

        return cap.Channels[0];
    }
}
