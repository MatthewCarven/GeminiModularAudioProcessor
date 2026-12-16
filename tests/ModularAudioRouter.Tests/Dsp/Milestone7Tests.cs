using System.Numerics;
using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;
using ModularAudioRouter.Core.Modules;

namespace ModularAudioRouter.Tests.Dsp;

public sealed class Milestone7Tests
{
    private sealed class ConstantCvModule : ModuleBase
    {
        public float Value { get; set; }

        public ConstantCvModule(int id, float value)
            : base(id, [], [new PortDescriptor(0, "CV Out", PortKind.Cv, PortDirection.Output)], [])
        {
            Value = value;
        }

        public override string TypeId => "const_cv_test";
        public override string DisplayName => "Const CV";
        public override ModuleCategory Category => ModuleCategory.Cv;

        public override void Process(in ProcessContext ctx)
        {
            Array.Fill(ctx.GetCvOut(0).Values, Value);
        }
    }

    [Fact]
    public void VocoderIsSilentWithoutModulatorTracksFormantsAndHoldsOnFreeze()
    {
        const int sr = 48000;
        const int blockSize = 256;
        using var engine = new AudioEngine(sr, blockSize);

        var carrier = new OscillatorModule(1);
        carrier.SetParameter(OscillatorModule.ParamWaveform, (float)OscillatorWaveform.Saw);
        carrier.SetParameter(OscillatorModule.ParamFreqHz, 150f);
        carrier.SetParameter(OscillatorModule.ParamLevel, 0.7f);

        var modOsc = new OscillatorModule(2);
        modOsc.SetParameter(OscillatorModule.ParamWaveform, (float)OscillatorWaveform.Sine);
        modOsc.SetParameter(OscillatorModule.ParamFreqHz, 1000f);
        modOsc.SetParameter(OscillatorModule.ParamLevel, 0.6f);

        var modGate = new GainPanModule(3);
        modGate.SetParameter(GainPanModule.ParamMute, 1f); // Start silent!

        var voc = new VocoderModule(4);
        voc.SetParameter(VocoderModule.ParamMix, 1.0f);
        voc.SetParameter(VocoderModule.ParamSibilance, 0.0f);
        voc.SetParameter(VocoderModule.ParamBandQ, 6.0f);
        voc.SetParameter(VocoderModule.ParamAttackMs, 4.0f);
        voc.SetParameter(VocoderModule.ParamReleaseMs, 30.0f);

        var spk = new SpeakerOutModule(5);
        spk.SetParameter(SpeakerOutModule.ParamSoftLimit, 0f);

        engine.Graph.AddNode(carrier, Vector2.Zero);
        engine.Graph.AddNode(modOsc, Vector2.Zero);
        engine.Graph.AddNode(modGate, Vector2.Zero);
        engine.Graph.AddNode(voc, Vector2.Zero);
        engine.Graph.AddNode(spk, Vector2.Zero);

        engine.Graph.AddCable(1, OscillatorModule.OutAudio, 4, VocoderModule.InCarrier);
        engine.Graph.AddCable(2, OscillatorModule.OutAudio, 3, GainPanModule.InAudio);
        engine.Graph.AddCable(3, GainPanModule.OutAudio, 4, VocoderModule.InModulator);
        engine.Graph.AddCable(4, VocoderModule.OutAudio, 5, SpeakerOutModule.InAudio);
        engine.RebuildGraph();

        float[] buf = new float[blockSize * 2];

        // 1. Modulator is silent -> Vocoder output MUST stay silent even though Saw carrier is loud
        float silentPeak = 0f;
        for (int b = 0; b < 20; b++)
        {
            engine.ProcessBlockInterleaved(buf);
            foreach (float s in buf)
            {
                Assert.True(float.IsFinite(s));
                silentPeak = MathF.Max(silentPeak, MathF.Abs(s));
            }
        }
        Assert.True(silentPeak < 1e-4f, $"Expected silence without modulator, got peak={silentPeak}");

        // 2. Unmute 1 kHz modulator -> Vocoder speaks strongly and concentrates energy in the ~1 kHz band
        modGate.SetParameter(GainPanModule.ParamMute, 0f);
        float activeEnergy = 0f;
        for (int b = 0; b < 45; b++)
        {
            engine.ProcessBlockInterleaved(buf);
            if (b >= 20)
            {
                foreach (float s in buf)
                {
                    Assert.True(float.IsFinite(s));
                    activeEnergy += s * s;
                }
            }
        }
        float activeRms = MathF.Sqrt(activeEnergy / (25 * buf.Length));
        Assert.True(activeRms > 0.04f, $"Expected audible vocoded output, got RMS={activeRms}");

        float[] bands = new float[VocoderModule.BandCount];
        voc.CopyBandLevels(bands);
        // Band 8 is ~1084 Hz (closest to 1000 Hz); Band 0 is 80 Hz
        Assert.True(bands[7] + bands[8] > bands[0] * 4.0f, $"Expected 1 kHz bands ({bands[7]:F3},{bands[8]:F3}) >> 80 Hz band ({bands[0]:F3})");

        // 3. Engage Freeze Formants + mute modulator + shift formants +1 oct -> output stays sustained & finite!
        voc.SetParameter(VocoderModule.ParamHold, 1f);
        voc.SetParameter(VocoderModule.ParamFormantShift, 1.0f);
        modGate.SetParameter(GainPanModule.ParamMute, 1f);
        float frozenEnergy = 0f;
        for (int b = 0; b < 35; b++)
        {
            engine.ProcessBlockInterleaved(buf);
            if (b >= 10)
            {
                foreach (float s in buf)
                {
                    Assert.True(float.IsFinite(s));
                    frozenEnergy += s * s;
                }
            }
        }
        float frozenRms = MathF.Sqrt(frozenEnergy / (25 * buf.Length));
        Assert.True(voc.LiveFrozen);
        Assert.True(frozenRms > 0.02f, $"Expected sustained frozen vocoder audio, got RMS={frozenRms}");
    }

    [Theory]
    [InlineData(12f, 0f, 880f, 40f)]   // +12 st -> 440 Hz becomes ~880 Hz
    [InlineData(-12f, 0f, 220f, 25f)]  // -12 st -> 440 Hz becomes ~220 Hz
    [InlineData(0f, 1.0f, 880f, 40f)]  // 0 st + 1.0V Pitch CV (1V/Oct) -> ~880 Hz
    public void PitchShifterAccuratelyShifts440HzSineAcrossOctavesAndCv(
        float semitones,
        float pitchCvVolts,
        float expectedHz,
        float toleranceHz)
    {
        const int sr = 48000;
        const int blockSize = 256;
        using var engine = new AudioEngine(sr, blockSize);

        var osc = new OscillatorModule(1);
        osc.SetParameter(OscillatorModule.ParamWaveform, (float)OscillatorWaveform.Sine);
        osc.SetParameter(OscillatorModule.ParamFreqHz, 440f);
        osc.SetParameter(OscillatorModule.ParamLevel, 0.7f);

        var ps = new PitchShifterModule(2);
        ps.SetParameter(PitchShifterModule.ParamSemitones, semitones);
        ps.SetParameter(PitchShifterModule.ParamFineCents, 0f);
        ps.SetParameter(PitchShifterModule.ParamWindowMs, 50f);
        ps.SetParameter(PitchShifterModule.ParamFeedback, 0f);
        ps.SetParameter(PitchShifterModule.ParamStereoDetune, 0f);
        ps.SetParameter(PitchShifterModule.ParamMix, 1.0f);
        ps.SetParameter(PitchShifterModule.ParamPitchCvDepth, 1.0f);
        ps.Reset();

        var spec = new SpectrumAnalyzerModule(3);
        var spk = new SpeakerOutModule(4);
        spk.SetParameter(SpeakerOutModule.ParamSoftLimit, 0f);

        engine.Graph.AddNode(osc, Vector2.Zero);
        engine.Graph.AddNode(ps, Vector2.Zero);
        engine.Graph.AddNode(spec, Vector2.Zero);
        engine.Graph.AddNode(spk, Vector2.Zero);

        engine.Graph.AddCable(1, OscillatorModule.OutAudio, 2, PitchShifterModule.InAudio);
        engine.Graph.AddCable(2, PitchShifterModule.OutAudio, 3, SpectrumAnalyzerModule.InAudio);
        engine.Graph.AddCable(3, SpectrumAnalyzerModule.OutAudioThru, 4, SpeakerOutModule.InAudio);

        if (MathF.Abs(pitchCvVolts) > 1e-4f)
        {
            var cv = new ConstantCvModule(5, pitchCvVolts);
            engine.Graph.AddNode(cv, Vector2.Zero);
            engine.Graph.AddCable(5, 0, 2, PitchShifterModule.InPitchCv);
        }

        engine.RebuildGraph();

        float[] buf = new float[blockSize * 2];
        for (int b = 0; b < 60; b++)
        {
            engine.ProcessBlockInterleaved(buf);
            foreach (float s in buf)
            {
                Assert.True(float.IsFinite(s));
            }
        }

        float[] time = new float[SpectrumAnalyzerModule.FftSize];
        float[] hann = new float[SpectrumAnalyzerModule.FftSize];
        float[] re = new float[SpectrumAnalyzerModule.FftSize];
        float[] im = new float[SpectrumAnalyzerModule.FftSize];
        float[] magDb = new float[SpectrumAnalyzerModule.FftSize / 2];

        spec.CopyTimeDomainSnapshot(time);
        Radix2Fft.ComputeHannWindow(hann);
        float peakHz = Radix2Fft.ComputeMagnitudeDb(time, hann, re, im, magDb, sr, out float peakDb);

        Assert.True(peakDb > -20f, $"Expected strong pitched signal, got peakDb={peakDb:F1} dBFS");
        Assert.InRange(peakHz, expectedHz - toleranceHz, expectedHz + toleranceHz);
    }

    [Fact]
    public void GranularCloudFreezesAudioAndContinuesEmittingStereoGrainsWhenInputSilenced()
    {
        const int sr = 48000;
        const int blockSize = 256;
        using var engine = new AudioEngine(sr, blockSize);

        var osc = new OscillatorModule(1);
        osc.SetParameter(OscillatorModule.ParamWaveform, (float)OscillatorWaveform.Sine);
        osc.SetParameter(OscillatorModule.ParamFreqHz, 330f);
        osc.SetParameter(OscillatorModule.ParamLevel, 0.7f);

        var inputGate = new GainPanModule(2);
        inputGate.SetParameter(GainPanModule.ParamMute, 0f);

        var cloud = new GranularCloudModule(3);
        cloud.SetParameter(GranularCloudModule.ParamPosition, 0.05f);
        cloud.SetParameter(GranularCloudModule.ParamGrainSizeMs, 110f);
        cloud.SetParameter(GranularCloudModule.ParamDensityHz, 26f);
        cloud.SetParameter(GranularCloudModule.ParamSpray, 0.08f);
        cloud.SetParameter(GranularCloudModule.ParamReverseProb, 0.25f);
        cloud.SetParameter(GranularCloudModule.ParamStereoSpread, 0.85f);
        cloud.SetParameter(GranularCloudModule.ParamMix, 1.0f);

        var spk = new SpeakerOutModule(4);
        spk.SetParameter(SpeakerOutModule.ParamSoftLimit, 0f);

        engine.Graph.AddNode(osc, Vector2.Zero);
        engine.Graph.AddNode(inputGate, Vector2.Zero);
        engine.Graph.AddNode(cloud, Vector2.Zero);
        engine.Graph.AddNode(spk, Vector2.Zero);

        engine.Graph.AddCable(1, OscillatorModule.OutAudio, 2, GainPanModule.InAudio);
        engine.Graph.AddCable(2, GainPanModule.OutAudio, 3, GranularCloudModule.InAudio);
        engine.Graph.AddCable(3, GranularCloudModule.OutAudio, 4, SpeakerOutModule.InAudio);
        engine.RebuildGraph();

        float[] buf = new float[blockSize * 2];

        // 1. Feed ~0.45 seconds of audio into the 4s rolling capture buffer
        for (int b = 0; b < 85; b++)
        {
            engine.ProcessBlockInterleaved(buf);
        }

        // 2. Freeze buffer AND completely silence input!
        cloud.SetParameter(GranularCloudModule.ParamFreeze, 1f);
        inputGate.SetParameter(GainPanModule.ParamMute, 1f);

        double sumSqL = 0;
        double sumSqR = 0;
        int measuredSamples = 0;
        for (int b = 0; b < 60; b++)
        {
            engine.ProcessBlockInterleaved(buf);
            for (int i = 0; i < blockSize; i++)
            {
                float l = buf[i * 2];
                float r = buf[i * 2 + 1];
                Assert.True(float.IsFinite(l));
                Assert.True(float.IsFinite(r));
                if (b >= 10)
                {
                    sumSqL += l * l;
                    sumSqR += r * r;
                    measuredSamples++;
                }
            }
        }

        double rmsL = Math.Sqrt(sumSqL / measuredSamples);
        double rmsR = Math.Sqrt(sumSqR / measuredSamples);
        Assert.True(cloud.LiveFrozen);
        Assert.True(cloud.LiveActiveGrains > 0, "Expected active overlapping grains in frozen cloud");
        Assert.True(rmsL > 0.05, $"Expected sustained frozen stereo Left output, got RMS={rmsL:F4}");
        Assert.True(rmsR > 0.05, $"Expected sustained frozen stereo Right output, got RMS={rmsR:F4}");

        float[] wf = new float[GranularCloudModule.WaveformBins];
        float[] gPos = new float[GranularCloudModule.MaxGrains];
        float[] gEnv = new float[GranularCloudModule.MaxGrains];
        cloud.CopyTelemetry(wf, gPos, gEnv);
        Assert.Contains(wf, peak => peak > 0.2f);
        Assert.Contains(gEnv, env => env > 0.05f);
    }
}
