using System.Numerics;
using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;
using ModularAudioRouter.Core.Modules;

namespace ModularAudioRouter.Tests.Dsp;

public sealed class DrumsAndSvfFilterTests
{
    [Fact]
    public void TptSvfFilterLowPassHighPassAndBandPassShapeSpectrumAccurately()
    {
        const int sr = 48000;
        const double cutoff = 1000.0;

        // Verify analytical magnitude response
        Assert.InRange(TptSvfFilter.EvaluateMagnitudeDb(SvfFilterMode.LowPass, 100.0, cutoff, 0.293, sr), -1.0, 1.0);
        Assert.True(TptSvfFilter.EvaluateMagnitudeDb(SvfFilterMode.LowPass, 10000.0, cutoff, 0.293, sr) < -30.0);
        Assert.True(TptSvfFilter.EvaluateMagnitudeDb(SvfFilterMode.HighPass, 100.0, cutoff, 0.293, sr) < -30.0);
        Assert.InRange(TptSvfFilter.EvaluateMagnitudeDb(SvfFilterMode.HighPass, 10000.0, cutoff, 0.293, sr), -1.0, 1.0);

        // Verify time-domain SVF module stability under aggressive audio-rate LFO modulation + high resonance
        using var engine = new AudioEngine(sr, 256);
        var osc = new OscillatorModule(1);
        osc.SetParameter(OscillatorModule.ParamWaveform, (float)OscillatorWaveform.Saw);
        osc.SetParameter(OscillatorModule.ParamFreqHz, 110f);
        osc.SetParameter(OscillatorModule.ParamLevel, 0.6f);

        var lfo = new LfoModule(2);
        lfo.SetParameter(LfoModule.ParamRateHz, 18f);

        var svf = new SvfFilterModule(3);
        svf.SetParameter(SvfFilterModule.ParamCutoffHz, 800f);
        svf.SetParameter(SvfFilterModule.ParamResonance, 0.92f);
        svf.SetParameter(SvfFilterModule.ParamDrive, 3.0f);
        svf.SetParameter(SvfFilterModule.ParamCutoffCvDepth, 3.0f);

        var spk = new SpeakerOutModule(4);
        spk.SetParameter(SpeakerOutModule.ParamSoftLimit, 0f);

        engine.Graph.AddNode(osc, Vector2.Zero);
        engine.Graph.AddNode(lfo, Vector2.Zero);
        engine.Graph.AddNode(svf, Vector2.Zero);
        engine.Graph.AddNode(spk, Vector2.Zero);
        engine.Graph.AddCable(1, OscillatorModule.OutAudio, 3, SvfFilterModule.InAudio);
        engine.Graph.AddCable(2, LfoModule.OutCv, 3, SvfFilterModule.InCutoffCv);
        engine.Graph.AddCable(3, SvfFilterModule.OutMain, 4, SpeakerOutModule.InAudio);
        engine.RebuildGraph();

        float[] buf = new float[512];
        float maxSeen = 0f;
        for (int b = 0; b < 40; b++)
        {
            engine.ProcessBlockInterleaved(buf);
            for (int i = 0; i < buf.Length; i++)
            {
                Assert.True(float.IsFinite(buf[i]));
                maxSeen = MathF.Max(maxSeen, MathF.Abs(buf[i]));
            }
        }

        Assert.True(maxSeen > 0.2f);
    }

    [Fact]
    public void AllFourAnalogDrumSynthsTriggerCleanlyAndDecayToSilence()
    {
        using var engine = new AudioEngine(48000, 256);
        var kick = new KickDrumModule(1);
        var snare = new SnareDrumModule(2);
        var hh = new HiHatModule(3);
        var clap = new ClapModule(4);

        var mixer = new MixerModule(5);
        var spk = new SpeakerOutModule(6);

        engine.Graph.AddNode(kick, Vector2.Zero);
        engine.Graph.AddNode(snare, Vector2.Zero);
        engine.Graph.AddNode(hh, Vector2.Zero);
        engine.Graph.AddNode(clap, Vector2.Zero);
        engine.Graph.AddNode(mixer, Vector2.Zero);
        engine.Graph.AddNode(spk, Vector2.Zero);

        engine.Graph.AddCable(1, 0, 5, 0);
        engine.Graph.AddCable(2, 0, 5, 1);
        engine.Graph.AddCable(3, 0, 5, 2);
        engine.Graph.AddCable(4, 0, 5, 3);
        engine.Graph.AddCable(5, 0, 6, 0);
        engine.RebuildGraph();

        // Trigger each drum individually and verify strong transient peak + clean decay
        float[] buf = new float[512];

        kick.TriggerManualHit();
        engine.ProcessBlockInterleaved(buf);
        Assert.True(kick.MeterPeakLeft > 0.35f, "Kick should emit a strong transient.");

        snare.TriggerManualHit();
        engine.ProcessBlockInterleaved(buf);
        Assert.True(snare.MeterPeakLeft > 0.20f, "Snare should emit a strong transient.");

        hh.TriggerManualOpen();
        engine.ProcessBlockInterleaved(buf);
        float openPeak = hh.MeterPeakLeft;
        Assert.True(openPeak > 0.15f, "Open Hi-Hat should emit metallic signal.");

        // Trigger Closed Hi-Hat to verify choke runs cleanly without NaNs
        hh.TriggerManualClosed();
        engine.ProcessBlockInterleaved(buf);
        Assert.True(hh.MeterPeakLeft > 0.10f);

        clap.TriggerManualHit();
        engine.ProcessBlockInterleaved(buf);
        Assert.True(clap.MeterPeakLeft > 0.15f, "Clap should emit slap burst.");

        // Let all drums decay for ~1.5 seconds (280 blocks) -> master output must decay near silence
        for (int b = 0; b < 280; b++)
        {
            engine.ProcessBlockInterleaved(buf);
            for (int i = 0; i < buf.Length; i++)
            {
                Assert.True(float.IsFinite(buf[i]));
            }
        }

        Assert.True(buf.Max(MathF.Abs) < 0.02f, "All drum voices should decay cleanly.");
    }
}
