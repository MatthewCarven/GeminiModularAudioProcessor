using System.Numerics;
using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;
using ModularAudioRouter.Core.Modules;

namespace ModularAudioRouter.Tests.Dsp;

public sealed class Milestone9Tests
{
    private sealed class StereoSineTestSource : ModuleBase
    {
        public double FreqHz { get; set; } = 1000.0;
        public float AmpL { get; set; } = 0.5f;
        public float AmpR { get; set; } = 0.5f;
        private double _phase;

        public StereoSineTestSource(int id)
            : base(id, [], [new PortDescriptor(0, "Audio Out", PortKind.Audio, PortDirection.Output)], [])
        { }

        public override string TypeId => "stereo_sine_m9";
        public override string DisplayName => "Stereo Sine";
        public override ModuleCategory Category => ModuleCategory.Input;

        public override void Process(in ProcessContext ctx)
        {
            AudioBuffer outp = ctx.GetAudioOut(0);
            double inc = FreqHz / ctx.SampleRate;
            for (int i = 0; i < ctx.BlockSize; i++)
            {
                float s = (float)Math.Sin(_phase * 2.0 * Math.PI);
                outp.Left[i] = s * AmpL;
                outp.Right[i] = s * AmpR;
                _phase += inc;
                if (_phase >= 1.0) _phase -= Math.Floor(_phase);
            }
        }
    }

    [Fact]
    public void MultibandSplitterSeparatesBandsAndReconstructsFlatAtCrossovers()
    {
        const int sr = 48000;
        const int bs = 256;
        using var engine = new AudioEngine(sr, bs);

        var src = new StereoSineTestSource(1) { FreqHz = 60.0, AmpL = 0.5f, AmpR = 0.5f };
        var mb = new MultibandSplitterModule(2);
        mb.SetParameter(MultibandSplitterModule.ParamLowMidHz, 220f);
        mb.SetParameter(MultibandSplitterModule.ParamMidHighHz, 2600f);

        var spk = new SpeakerOutModule(3);
        spk.SetParameter(SpeakerOutModule.ParamSoftLimit, 0f);

        engine.Graph.AddNode(src, Vector2.Zero);
        engine.Graph.AddNode(mb, Vector2.Zero);
        engine.Graph.AddNode(spk, Vector2.Zero);
        engine.Graph.AddCable(1, 0, 2, MultibandSplitterModule.InAudio);
        engine.Graph.AddCable(2, MultibandSplitterModule.OutSum, 3, SpeakerOutModule.InAudio);
        engine.RebuildGraph();

        float[] buf = new float[bs * 2];

        // 1. 60 Hz should live cleanly in Low band (Mid/High heavily attenuated)
        for (int b = 0; b < 35; b++) engine.ProcessBlockInterleaved(buf);
        Assert.True(mb.LiveLowPeak > 0.42f);
        Assert.True(mb.LiveMidPeak < 0.06f);
        Assert.True(mb.LiveHighPeak < 0.01f);

        // 2. Test exact flat LR4 phase-aligned sum right ON both crossovers (220 Hz & 2600 Hz)!
        double expectedRms = 0.5 / Math.Sqrt(2.0);
        foreach (double xoverFreq in new[] { 220.0, 900.0, 2600.0 })
        {
            src.FreqHz = xoverFreq;
            for (int b = 0; b < 25; b++) engine.ProcessBlockInterleaved(buf);

            double sumSq = 0;
            int count = 0;
            for (int b = 0; b < 15; b++)
            {
                engine.ProcessBlockInterleaved(buf);
                for (int i = 0; i < buf.Length; i++)
                {
                    sumSq += buf[i] * buf[i];
                    count++;
                }
            }
            double sumRms = Math.Sqrt(sumSq / count);
            double errDb = Math.Abs(20.0 * Math.Log10(sumRms / expectedRms));
            Assert.True(errDb < 0.35, $"Expected flat LR4 sum at {xoverFreq} Hz (< 0.35 dB error), got {errDb:F2} dB");
        }
    }

    [Fact]
    public void StereoImagerMonosLowEndAndComputesAccuratePhaseCorrelation()
    {
        const int sr = 48000;
        const int bs = 256;
        using var engine = new AudioEngine(sr, bs);

        var src = new StereoSineTestSource(1) { FreqHz = 1000.0, AmpL = 0.5f, AmpR = 0.5f };
        var img = new StereoImagerModule(2);
        img.SetParameter(StereoImagerModule.ParamWidth, 1.0f);
        img.SetParameter(StereoImagerModule.ParamBassMonoHz, 160f);

        var spk = new SpeakerOutModule(3);
        spk.SetParameter(SpeakerOutModule.ParamSoftLimit, 0f);

        engine.Graph.AddNode(src, Vector2.Zero);
        engine.Graph.AddNode(img, Vector2.Zero);
        engine.Graph.AddNode(spk, Vector2.Zero);
        engine.Graph.AddCable(1, 0, 2, StereoImagerModule.InAudio);
        engine.Graph.AddCable(2, StereoImagerModule.OutAudio, 3, SpeakerOutModule.InAudio);
        engine.RebuildGraph();

        float[] buf = new float[bs * 2];

        // 1. Pure mono -> Correlation ~ +1.0
        for (int b = 0; b < 45; b++) engine.ProcessBlockInterleaved(buf);
        Assert.True(img.LiveCorrelation > 0.96f, $"Expected +1.0 correlation for mono, got {img.LiveCorrelation:F3}");

        // 2. Out-of-phase 1000 Hz (above Bass Mono cutoff) -> Correlation ~ -1.0 after 150ms meter settles
        src.AmpR = -0.5f;
        for (int b = 0; b < 130; b++) engine.ProcessBlockInterleaved(buf);
        Assert.True(img.LiveCorrelation < -0.95f, $"Expected -1.0 correlation for inverted stereo, got {img.LiveCorrelation:F3}");

        // 3. Out-of-phase 50 Hz (pure Side below 160 Hz Bass Mono!) -> Side stripped cleanly
        src.FreqHz = 50.0;
        src.AmpL = 0.5f;
        src.AmpR = -0.5f;
        for (int b = 0; b < 60; b++) engine.ProcessBlockInterleaved(buf);
        float maxSub = 0f;
        for (int i = 0; i < buf.Length; i++) maxSub = MathF.Max(maxSub, MathF.Abs(buf[i]));
        Assert.True(maxSub < 0.12f, $"Expected Bass Mono HPF to strip out-of-phase 50 Hz Side, got peak={maxSub:F3}");
    }

    [Fact]
    public void BrickwallLimiterNeverExceedsCeilingAndMeasuresLufs()
    {
        const int sr = 48000;
        const int bs = 256;
        using var engine = new AudioEngine(sr, bs);

        var src = new StereoSineTestSource(1) { FreqHz = 1000.0, AmpL = 0.6f, AmpR = 0.6f };
        var lim = new BrickwallLimiterModule(2);
        lim.SetParameter(BrickwallLimiterModule.ParamDriveDb, 18.0f);
        lim.SetParameter(BrickwallLimiterModule.ParamCeilingDb, -1.0f);
        lim.SetParameter(BrickwallLimiterModule.ParamLookAheadMs, 4.0f);
        lim.SetParameter(BrickwallLimiterModule.ParamReleaseMs, 100.0f);

        var spk = new SpeakerOutModule(3);
        spk.SetParameter(SpeakerOutModule.ParamSoftLimit, 0f);

        engine.Graph.AddNode(src, Vector2.Zero);
        engine.Graph.AddNode(lim, Vector2.Zero);
        engine.Graph.AddNode(spk, Vector2.Zero);
        engine.Graph.AddCable(1, 0, 2, BrickwallLimiterModule.InAudio);
        engine.Graph.AddCable(2, BrickwallLimiterModule.OutAudio, 3, SpeakerOutModule.InAudio);
        engine.RebuildGraph();

        float ceilingLin = AudioConstants.DbToLinear(-1.0f);
        float[] buf = new float[bs * 2];

        // Run ~0.65 seconds so 400 ms Momentary LUFS window fills completely
        for (int b = 0; b < 125; b++)
        {
            engine.ProcessBlockInterleaved(buf);
            for (int i = 0; i < buf.Length; i++)
            {
                Assert.True(float.IsFinite(buf[i]));
                Assert.True(MathF.Abs(buf[i]) <= ceilingLin + 1e-4f, $"Brickwall overshoot: {MathF.Abs(buf[i]):F5} > {ceilingLin:F5}");
            }
        }

        Assert.True(lim.LiveGainReductionDb > 10.0f, $"Expected heavy GR on +18 dB driven signal, got {lim.LiveGainReductionDb:F1} dB");
        Assert.InRange(lim.LiveMomentaryLufs, -10.0f, 3.0f);
    }

    [Theory]
    [InlineData(250f, 1250f, 750f)]   // +250 Hz shift -> 1000 Hz becomes 1250 Hz (750 Hz image suppressed!)
    [InlineData(-250f, 750f, 1250f)]  // -250 Hz shift -> 1000 Hz becomes 750 Hz (1250 Hz image suppressed!)
    public void BodeFrequencyShifterLinearlyShiftsSineWithSingleSidebandImageRejection(
        float shiftHz,
        float expectedHz,
        float rejectedImageHz)
    {
        const int sr = 48000;
        const int bs = 256;
        using var engine = new AudioEngine(sr, bs);

        var src = new StereoSineTestSource(1) { FreqHz = 1000.0, AmpL = 0.6f, AmpR = 0.6f };
        var rm = new RingModFreqShifterModule(2);
        rm.SetParameter(RingModFreqShifterModule.ParamMode, (float)RingModMode.BodeFreqShift);
        rm.SetParameter(RingModFreqShifterModule.ParamFreqHz, shiftHz);
        rm.SetParameter(RingModFreqShifterModule.ParamFineHz, 0f);
        rm.SetParameter(RingModFreqShifterModule.ParamFeedback, 0f);
        rm.SetParameter(RingModFreqShifterModule.ParamMix, 1.0f);
        rm.Reset();

        var spec = new SpectrumAnalyzerModule(3);
        var spk = new SpeakerOutModule(4);
        spk.SetParameter(SpeakerOutModule.ParamSoftLimit, 0f);

        engine.Graph.AddNode(src, Vector2.Zero);
        engine.Graph.AddNode(rm, Vector2.Zero);
        engine.Graph.AddNode(spec, Vector2.Zero);
        engine.Graph.AddNode(spk, Vector2.Zero);

        engine.Graph.AddCable(1, 0, 2, RingModFreqShifterModule.InAudio);
        engine.Graph.AddCable(2, RingModFreqShifterModule.OutAudio, 3, SpectrumAnalyzerModule.InAudio);
        engine.Graph.AddCable(3, SpectrumAnalyzerModule.OutAudioThru, 4, SpeakerOutModule.InAudio);
        engine.RebuildGraph();

        float[] buf = new float[bs * 2];
        for (int b = 0; b < 30; b++) engine.ProcessBlockInterleaved(buf);

        float[] time = new float[SpectrumAnalyzerModule.FftSize];
        float[] hann = new float[SpectrumAnalyzerModule.FftSize];
        float[] re = new float[SpectrumAnalyzerModule.FftSize];
        float[] im = new float[SpectrumAnalyzerModule.FftSize];
        float[] magDb = new float[SpectrumAnalyzerModule.FftSize / 2];

        spec.CopyTimeDomainSnapshot(time);
        Radix2Fft.ComputeHannWindow(hann);
        float peakHz = Radix2Fft.ComputeMagnitudeDb(time, hann, re, im, magDb, sr, out float peakDb);

        Assert.InRange(peakHz, expectedHz - 30f, expectedHz + 30f);
        int imgBin = (int)MathF.Round(rejectedImageHz * SpectrumAnalyzerModule.FftSize / sr);
        float imgDb = magDb[Math.Clamp(imgBin, 1, magDb.Length - 1)];
        Assert.True(peakDb - imgDb > 25.0f, $"Expected >25 dB Hilbert SSB image rejection (peak={peakDb:F1}, img={imgDb:F1})");
    }

    [Fact]
    public void PhaserAndSpatialPannerProcessCleanStereoModulationAndHaasDelay()
    {
        const int sr = 48000;
        const int bs = 256;
        using var engine = new AudioEngine(sr, bs);

        var osc = new OscillatorModule(1);
        osc.SetParameter(OscillatorModule.ParamWaveform, (float)OscillatorWaveform.Saw);
        osc.SetParameter(OscillatorModule.ParamFreqHz, 220f);
        osc.SetParameter(OscillatorModule.ParamLevel, 0.5f);

        var phaser = new PhaserModule(2);
        phaser.SetParameter(PhaserModule.ParamStages, 3f); // 12-stage
        phaser.SetParameter(PhaserModule.ParamRateHz, 1.5f);
        phaser.SetParameter(PhaserModule.ParamFeedback, 0.72f);
        phaser.SetParameter(PhaserModule.ParamStereoPhaseDeg, 90f);
        phaser.SetParameter(PhaserModule.ParamMix, 0.55f);

        var panner = new SpatialPannerModule(3);
        panner.SetParameter(SpatialPannerModule.ParamRateHz, 3.0f);
        panner.SetParameter(SpatialPannerModule.ParamDepth, 0.9f);
        panner.SetParameter(SpatialPannerModule.ParamHaasMs, 10.0f);
        panner.SetParameter(SpatialPannerModule.ParamMix, 1.0f);

        var spk = new SpeakerOutModule(4);
        spk.SetParameter(SpeakerOutModule.ParamSoftLimit, 0f);

        engine.Graph.AddNode(osc, Vector2.Zero);
        engine.Graph.AddNode(phaser, Vector2.Zero);
        engine.Graph.AddNode(panner, Vector2.Zero);
        engine.Graph.AddNode(spk, Vector2.Zero);

        engine.Graph.AddCable(1, 0, 2, PhaserModule.InAudio);
        engine.Graph.AddCable(2, 0, 3, SpatialPannerModule.InAudio);
        engine.Graph.AddCable(3, 0, 4, SpeakerOutModule.InAudio);
        engine.RebuildGraph();

        float[] buf = new float[bs * 2];
        float minPan = 1f;
        float maxPan = -1f;
        for (int b = 0; b < 70; b++)
        {
            engine.ProcessBlockInterleaved(buf);
            foreach (float s in buf)
            {
                Assert.True(float.IsFinite(s));
                Assert.True(MathF.Abs(s) <= 1.05f);
            }
            minPan = MathF.Min(minPan, panner.LivePan);
            maxPan = MathF.Max(maxPan, panner.LivePan);
        }

        Assert.NotEqual(phaser.LiveFreqL, phaser.LiveFreqR);
        Assert.True(maxPan - minPan > 0.6f, $"Expected strong stereo auto-pan sweep, got [{minPan:F2}..{maxPan:F2}]");
    }
}
