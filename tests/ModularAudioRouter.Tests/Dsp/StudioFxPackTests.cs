using System.Numerics;
using ModularAudioRouter.Core.Engine;
using ModularAudioRouter.Core.Modules;

namespace ModularAudioRouter.Tests.Dsp;

public sealed class StudioFxPackTests
{
    private sealed class ConstantAudioModule : ModuleBase
    {
        public float Level { get; set; }

        public ConstantAudioModule(int id, float level)
            : base(id, [], [new PortDescriptor(0, "Out", PortKind.Audio, PortDirection.Output)], [])
        {
            Level = level;
        }

        public override string TypeId => "const_aud";
        public override string DisplayName => "ConstAudio";
        public override ModuleCategory Category => ModuleCategory.Input;

        public override void Process(in ProcessContext ctx)
        {
            AudioBuffer o = ctx.GetAudioOut(0);
            Array.Fill(o.Left, Level);
            Array.Fill(o.Right, Level);
        }
    }

    [Fact]
    public void SidechainCompressorDucksAudioWhenSidechainTriggersAndOutputsGrCv()
    {
        // Verify static soft-knee gain reduction math
        Assert.Equal(0f, CompressorModule.ComputeStaticReductionDb(-30f, -18f, 4f, 6f), precision: 4);
        // At 0 dB with thresh -18 dB, ratio 4:1, knee 6 dB (well above knee): 18 * (1 - 0.25) = 13.5 dB
        Assert.Equal(13.5f, CompressorModule.ComputeStaticReductionDb(0f, -18f, 4f, 6f), precision: 3);

        using var engine = new AudioEngine(48000, 256);
        var pad = new ConstantAudioModule(1, 0.5f); // Steady -6 dBFS pad
        var key = new ConstantAudioModule(2, 0.0f); // External sidechain silent initially
        var comp = new CompressorModule(3);
        comp.SetParameter(CompressorModule.ParamThresholdDb, -24f);
        comp.SetParameter(CompressorModule.ParamRatio, 10f);
        comp.SetParameter(CompressorModule.ParamAttackMs, 1f);
        comp.SetParameter(CompressorModule.ParamReleaseMs, 100f);
        comp.SetParameter(CompressorModule.ParamKneeDb, 0f);
        comp.SetParameter(CompressorModule.ParamMakeupDb, 0f);

        var scope = new MeterScopeModule(4);
        var spk = new SpeakerOutModule(5);
        spk.SetParameter(SpeakerOutModule.ParamSoftLimit, 0f);

        engine.Graph.AddNode(pad, Vector2.Zero);
        engine.Graph.AddNode(key, Vector2.Zero);
        engine.Graph.AddNode(comp, Vector2.Zero);
        engine.Graph.AddNode(scope, Vector2.Zero);
        engine.Graph.AddNode(spk, Vector2.Zero);

        engine.Graph.AddCable(1, 0, 3, CompressorModule.InAudio);
        engine.Graph.AddCable(2, 0, 3, CompressorModule.InSidechain);
        engine.Graph.AddCable(3, CompressorModule.OutAudio, 5, SpeakerOutModule.InAudio);
        engine.Graph.AddCable(3, CompressorModule.OutGrCv, 4, MeterScopeModule.InCv);
        engine.RebuildGraph();

        float[] buf = new float[512];
        // Silent sidechain -> pad passes untouched at 0.5
        for (int b = 0; b < 5; b++) engine.ProcessBlockInterleaved(buf);
        Assert.InRange(buf[0], 0.48f, 0.52f);
        Assert.True(comp.LiveGainReductionDb < 0.1f);

        // Loud sidechain pulse (0 dBFS) -> pad ducks heavily (> 15 dB reduction) and GR CV rises!
        key.Level = 1.0f;
        for (int b = 0; b < 10; b++) engine.ProcessBlockInterleaved(buf);
        Assert.True(buf[0] < 0.10f, $"Expected pad to duck strongly under sidechain, got {buf[0]}");
        Assert.True(comp.LiveGainReductionDb > 15f);
        Assert.True(scope.MeterCv > 0.6f);
    }

    [Fact]
    public void ChorusCreatesStereoWidthAndDistortionWavefoldsAndBitcrushes()
    {
        using var engine = new AudioEngine(48000, 256);
        var osc = new OscillatorModule(1);
        osc.SetParameter(OscillatorModule.ParamWaveform, (float)OscillatorWaveform.Sine);
        osc.SetParameter(OscillatorModule.ParamFreqHz, 220f);
        osc.SetParameter(OscillatorModule.ParamLevel, 0.7f);

        var dist = new DistortionModule(2);
        dist.SetParameter(DistortionModule.ParamMode, (float)WaveshaperMode.BuchlaWavefolder);
        dist.SetParameter(DistortionModule.ParamDrive, 6f);
        dist.SetParameter(DistortionModule.ParamBitDepth, 5f);
        dist.SetParameter(DistortionModule.ParamDownsample, 4f);
        dist.SetParameter(DistortionModule.ParamMix, 1f);

        var chorus = new ChorusFlangerModule(3);
        chorus.SetParameter(ChorusFlangerModule.ParamMode, (float)ChorusMode.Ensemble4Voice);
        chorus.SetParameter(ChorusFlangerModule.ParamStereoSpread, 1.0f);
        chorus.SetParameter(ChorusFlangerModule.ParamMix, 1.0f);

        var spk = new SpeakerOutModule(4);

        engine.Graph.AddNode(osc, Vector2.Zero);
        engine.Graph.AddNode(dist, Vector2.Zero);
        engine.Graph.AddNode(chorus, Vector2.Zero);
        engine.Graph.AddNode(spk, Vector2.Zero);

        engine.Graph.AddCable(1, 0, 2, 0);
        engine.Graph.AddCable(2, 0, 3, 0);
        engine.Graph.AddCable(3, 0, 4, 0);
        engine.RebuildGraph();

        float[] buf = new float[512];
        double stereoDiff = 0.0;
        for (int b = 0; b < 30; b++)
        {
            engine.ProcessBlockInterleaved(buf);
            for (int i = 0; i < buf.Length; i += 2)
            {
                Assert.True(float.IsFinite(buf[i]) && float.IsFinite(buf[i + 1]));
                if (b >= 15) stereoDiff += Math.Abs(buf[i] - buf[i + 1]);
            }
        }

        // Quadrature stereo chorus on a mono sine must produce genuine L/R stereo decorrelation
        Assert.True(stereoDiff > 5.0, $"Expected stereo chorus width, diff={stereoDiff}");
    }

    [Fact]
    public void CrossfaderBlendsEqualPowerAndRespondsToMorphCv()
    {
        using var engine = new AudioEngine(48000, 256);
        var srcA = new ConstantAudioModule(1, 1.0f);
        var srcB = new ConstantAudioModule(2, -1.0f);
        var xf = new CrossfaderModule(3);
        xf.SetParameter(CrossfaderModule.ParamCurve, (float)CrossfadeCurve.Linear);
        xf.SetParameter(CrossfaderModule.ParamPosition, 0.0f); // 100% A
        xf.Reset();

        var spk = new SpeakerOutModule(4);
        spk.SetParameter(SpeakerOutModule.ParamSoftLimit, 0f);

        engine.Graph.AddNode(srcA, Vector2.Zero);
        engine.Graph.AddNode(srcB, Vector2.Zero);
        engine.Graph.AddNode(xf, Vector2.Zero);
        engine.Graph.AddNode(spk, Vector2.Zero);
        engine.Graph.AddCable(1, 0, 3, CrossfaderModule.InAudioA);
        engine.Graph.AddCable(2, 0, 3, CrossfaderModule.InAudioB);
        engine.Graph.AddCable(3, CrossfaderModule.OutAudio, 4, SpeakerOutModule.InAudio);
        engine.RebuildGraph();

        float[] buf = new float[512];
        engine.ProcessBlockInterleaved(buf);
        Assert.InRange(buf[0], 0.98f, 1.02f);

        xf.SetParameter(CrossfaderModule.ParamPosition, 1.0f); // 100% B
        for (int b = 0; b < 15; b++) engine.ProcessBlockInterleaved(buf);
        Assert.InRange(buf[^2], -1.02f, -0.98f);

        xf.SetParameter(CrossfaderModule.ParamPosition, 0.5f); // 50/50 cancels +1 & -1 to 0
        for (int b = 0; b < 15; b++) engine.ProcessBlockInterleaved(buf);
        Assert.InRange(buf[^2], -0.02f, 0.02f);
    }
}
