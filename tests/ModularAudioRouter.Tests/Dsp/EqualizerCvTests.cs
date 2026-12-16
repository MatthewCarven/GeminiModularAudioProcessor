using System.Numerics;
using ModularAudioRouter.Core.Engine;
using ModularAudioRouter.Core.Modules;

namespace ModularAudioRouter.Tests.Dsp;

public sealed class EqualizerCvTests
{
    private sealed class FixedCvModule : ModuleBase
    {
        public float Value { get; set; }

        public FixedCvModule(int id, float value)
            : base(id, [], [new PortDescriptor(0, "CV Out", PortKind.Cv, PortDirection.Output)], [])
        {
            Value = value;
        }

        public override string TypeId => "fixed_cv";
        public override string DisplayName => "Fixed CV";
        public override ModuleCategory Category => ModuleCategory.Cv;

        public override void Process(in ProcessContext ctx)
        {
            Array.Fill(ctx.GetCvOut(0).Values, Value);
        }
    }

    [Fact]
    public void SpreadCvExpandsAndContractsBandPitchSeparationAroundPivot()
    {
        using var engine = new AudioEngine(48000, 256);
        var spreadCv = new FixedCvModule(1, 0.0f);
        var eq = new EqualizerModule(2);
        eq.SetParameter(EqualizerModule.ParamSpreadCvDepth, 1.0f);

        engine.Graph.AddNode(spreadCv, Vector2.Zero);
        engine.Graph.AddNode(eq, Vector2.Zero);
        engine.Graph.AddCable(1, 0, 2, EqualizerModule.InSpreadCv);
        engine.RebuildGraph();

        float[] dummy = new float[512];
        Span<EqBandVisualState> neutral = stackalloc EqBandVisualState[EqualizerModule.BandCount];
        engine.ProcessBlockInterleaved(dummy);
        eq.GetLiveBandVisuals(neutral);

        // Positive Spread CV (+0.5 => spread = 1.5): low bands move LOWER, high bands move HIGHER (wider separation)
        spreadCv.Value = 0.5f;
        engine.ProcessBlockInterleaved(dummy);
        Span<EqBandVisualState> widened = stackalloc EqBandVisualState[EqualizerModule.BandCount];
        eq.GetLiveBandVisuals(widened);

        Assert.True(widened[1].EffectiveFreqHz < neutral[1].EffectiveFreqHz); // 250 Hz moves down
        Assert.Equal(neutral[2].EffectiveFreqHz, widened[2].EffectiveFreqHz, precision: 2); // 1000 Hz pivot stays fixed!
        Assert.True(widened[3].EffectiveFreqHz > neutral[3].EffectiveFreqHz); // 3500 Hz moves up

        // Negative Spread CV (-0.5 => spread = 0.5): bands pull closer toward 1000 Hz pivot
        spreadCv.Value = -0.5f;
        engine.ProcessBlockInterleaved(dummy);
        Span<EqBandVisualState> narrowed = stackalloc EqBandVisualState[EqualizerModule.BandCount];
        eq.GetLiveBandVisuals(narrowed);

        Assert.True(narrowed[1].EffectiveFreqHz > neutral[1].EffectiveFreqHz);
        Assert.True(narrowed[3].EffectiveFreqHz < neutral[3].EffectiveFreqHz);
    }

    [Fact]
    public void BandGainCvModulatesBandLoudnessInRealTime()
    {
        using var engine = new AudioEngine(48000, 256);
        var osc = new OscillatorModule(1);
        osc.SetParameter(OscillatorModule.ParamFreqHz, 1000f);
        osc.SetParameter(OscillatorModule.ParamLevel, 0.25f);

        var band3Cv = new FixedCvModule(2, 0.0f);
        var eq = new EqualizerModule(3);
        eq.SetParameter(EqualizerModule.ParamBandGainCvDepth, 1.0f); // +0.5 CV => +9 dB on Band 3 (1000 Hz)
        var spk = new SpeakerOutModule(4);
        spk.SetParameter(SpeakerOutModule.ParamSoftLimit, 0f);

        engine.Graph.AddNode(osc, Vector2.Zero);
        engine.Graph.AddNode(band3Cv, Vector2.Zero);
        engine.Graph.AddNode(eq, Vector2.Zero);
        engine.Graph.AddNode(spk, Vector2.Zero);
        engine.Graph.AddCable(1, OscillatorModule.OutAudio, 3, EqualizerModule.InAudio);
        engine.Graph.AddCable(2, 0, 3, EqualizerModule.InBand3GainCv);
        engine.Graph.AddCable(3, EqualizerModule.OutAudio, 4, SpeakerOutModule.InAudio);
        engine.RebuildGraph();

        float flatPeak = RunBlocksAndMeasurePeak(engine, 12);

        band3Cv.Value = 0.5f; // +9 dB (~2.818x)
        float boostedPeak = RunBlocksAndMeasurePeak(engine, 12);

        double ratioDb = 20.0 * Math.Log10(boostedPeak / Math.Max(1e-6f, flatPeak));
        Assert.InRange(ratioDb, 8.0, 10.0);
    }

    private static float RunBlocksAndMeasurePeak(AudioEngine engine, int blocks)
    {
        float[] buf = new float[engine.BlockSize * 2];
        float peak = 0f;
        for (int b = 0; b < blocks; b++)
        {
            engine.ProcessBlockInterleaved(buf);
            if (b >= blocks / 2)
            {
                for (int i = 0; i < buf.Length; i += 2)
                {
                    peak = MathF.Max(peak, MathF.Abs(buf[i]));
                }
            }
        }
        return peak;
    }
}
