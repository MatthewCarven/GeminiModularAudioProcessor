using System.Numerics;
using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;
using ModularAudioRouter.Core.Modules;

namespace ModularAudioRouter.Tests.Dsp;

public sealed class Milestone8Tests
{
    private sealed class ConstantCvModule : ModuleBase
    {
        public float Value { get; set; }

        public ConstantCvModule(int id, float value)
            : base(id, [], [new PortDescriptor(0, "CV Out", PortKind.Cv, PortDirection.Output)], [])
        {
            Value = value;
        }

        public override string TypeId => "const_cv_m8";
        public override string DisplayName => "Const CV";
        public override ModuleCategory Category => ModuleCategory.Cv;

        public override void Process(in ProcessContext ctx)
        {
            Array.Fill(ctx.GetCvOut(0).Values, Value);
        }
    }

    [Fact]
    public void PluckedStringTunesAccuratelyAt440HzAndDecaysNaturally()
    {
        const int sr = 48000;
        const int blockSize = 256;
        using var engine = new AudioEngine(sr, blockSize);

        var harp = new PluckedStringModule(1);
        harp.SetParameter(PluckedStringModule.ParamTuneHz, 440f);
        harp.SetParameter(PluckedStringModule.ParamDecaySec, 1.8f);
        harp.SetParameter(PluckedStringModule.ParamDamping, 0.45f);
        harp.SetParameter(PluckedStringModule.ParamPluckPos, 0.45f); // Near center emphasizes strong 440 Hz fundamental
        harp.SetParameter(PluckedStringModule.ParamHardness, 0.35f);
        harp.SetParameter(PluckedStringModule.ParamBodyRes, 0.0f);
        harp.SetParameter(PluckedStringModule.ParamStereoWidth, 0.0f);
        harp.SetParameter(PluckedStringModule.ParamLevel, 0.85f);

        var spec = new SpectrumAnalyzerModule(2);
        var spk = new SpeakerOutModule(3);
        spk.SetParameter(SpeakerOutModule.ParamSoftLimit, 0f);

        engine.Graph.AddNode(harp, Vector2.Zero);
        engine.Graph.AddNode(spec, Vector2.Zero);
        engine.Graph.AddNode(spk, Vector2.Zero);
        engine.Graph.AddCable(1, PluckedStringModule.OutAudio, 2, SpectrumAnalyzerModule.InAudio);
        engine.Graph.AddCable(2, SpectrumAnalyzerModule.OutAudioThru, 3, SpeakerOutModule.InAudio);
        engine.RebuildGraph();

        harp.TriggerManualPluck();

        float[] buf = new float[blockSize * 2];
        double earlySq = 0;
        double lateSq = 0;

        for (int b = 0; b < 140; b++) // ~0.75s
        {
            engine.ProcessBlockInterleaved(buf);
            foreach (float s in buf)
            {
                Assert.True(float.IsFinite(s));
            }

            if (b is >= 4 and < 20)
            {
                for (int i = 0; i < buf.Length; i++) earlySq += buf[i] * buf[i];
            }
            else if (b is >= 115 and < 135)
            {
                for (int i = 0; i < buf.Length; i++) lateSq += buf[i] * buf[i];
            }

            if (b == 30)
            {
                // Snapshot steady vibrating string for FFT pitch accuracy check
                float[] time = new float[SpectrumAnalyzerModule.FftSize];
                float[] hann = new float[SpectrumAnalyzerModule.FftSize];
                float[] re = new float[SpectrumAnalyzerModule.FftSize];
                float[] im = new float[SpectrumAnalyzerModule.FftSize];
                float[] magDb = new float[SpectrumAnalyzerModule.FftSize / 2];

                spec.CopyTimeDomainSnapshot(time);
                Radix2Fft.ComputeHannWindow(hann);
                float peakHz = Radix2Fft.ComputeMagnitudeDb(time, hann, re, im, magDb, sr, out float peakDb);

                Assert.True(peakDb > -30f, $"Expected clear plucked resonance, got {peakDb:F1} dBFS");
                // Fundamental (440 Hz) or 2nd harmonic (880 Hz) should be tightly tuned
                bool nearFund = MathF.Abs(peakHz - 440f) <= 20f;
                bool near2nd = MathF.Abs(peakHz - 880f) <= 30f;
                Assert.True(nearFund || near2nd, $"Expected 440 Hz (or 880 Hz) harmonic peak, got {peakHz:F1} Hz");
            }
        }

        double earlyRms = Math.Sqrt(earlySq / (16 * buf.Length));
        double lateRms = Math.Sqrt(lateSq / (20 * buf.Length));
        Assert.True(earlyRms > 0.05, $"Expected strong pluck onset, got RMS={earlyRms:F4}");
        Assert.True(lateRms > 0.002 && lateRms < earlyRms, $"Expected smooth exponential string decay (early={earlyRms:F4}, late={lateRms:F4})");
    }

    [Fact]
    public void ChordSynthEmitsAllFourChordTonesAndRespondsToChordCvAndVca()
    {
        const int sr = 48000;
        const int blockSize = 256;
        using var engine = new AudioEngine(sr, blockSize);

        var chord = new ChordSynthModule(1);
        chord.SetParameter(ChordSynthModule.ParamWaveform, (float)ChordSynthWaveform.OrganSine);
        chord.SetParameter(ChordSynthModule.ParamRootHz, 220f); // A3
        chord.SetParameter(ChordSynthModule.ParamChordType, 0f); // Major: 0, 4, 7, 12 -> 220, 277.2, 329.6, 440 Hz
        chord.SetParameter(ChordSynthModule.ParamInversion, 0f);
        chord.SetParameter(ChordSynthModule.ParamDetuneCents, 0f);
        chord.SetParameter(ChordSynthModule.ParamSubLevel, 0f);
        chord.SetParameter(ChordSynthModule.ParamStereoSpread, 0f);
        chord.SetParameter(ChordSynthModule.ParamLevel, 0.85f);
        chord.SetParameter(ChordSynthModule.ParamAmpCvMode, 1f);

        var chordCv = new ConstantCvModule(2, 0f);
        var ampCv = new ConstantCvModule(3, 1.0f);
        var spec = new SpectrumAnalyzerModule(4);
        var spk = new SpeakerOutModule(5);
        spk.SetParameter(SpeakerOutModule.ParamSoftLimit, 0f);

        engine.Graph.AddNode(chord, Vector2.Zero);
        engine.Graph.AddNode(chordCv, Vector2.Zero);
        engine.Graph.AddNode(ampCv, Vector2.Zero);
        engine.Graph.AddNode(spec, Vector2.Zero);
        engine.Graph.AddNode(spk, Vector2.Zero);

        engine.Graph.AddCable(2, 0, 1, ChordSynthModule.InChordCv);
        engine.Graph.AddCable(3, 0, 1, ChordSynthModule.InAmpCv);
        engine.Graph.AddCable(1, ChordSynthModule.OutAudio, 4, SpectrumAnalyzerModule.InAudio);
        engine.Graph.AddCable(4, SpectrumAnalyzerModule.OutAudioThru, 5, SpeakerOutModule.InAudio);
        engine.RebuildGraph();

        float[] buf = new float[blockSize * 2];
        for (int b = 0; b < 24; b++)
        {
            engine.ProcessBlockInterleaved(buf);
        }

        float[] time = new float[SpectrumAnalyzerModule.FftSize];
        float[] hann = new float[SpectrumAnalyzerModule.FftSize];
        float[] re = new float[SpectrumAnalyzerModule.FftSize];
        float[] im = new float[SpectrumAnalyzerModule.FftSize];
        float[] magDb = new float[SpectrumAnalyzerModule.FftSize / 2];

        spec.CopyTimeDomainSnapshot(time);
        Radix2Fft.ComputeHannWindow(hann);
        Radix2Fft.ComputeMagnitudeDb(time, hann, re, im, magDb, sr, out _);

        // Check peak energy around all 4 A-Major chord frequencies: 220, 277.2, 329.6, 440 Hz
        float[] expectedFreqs = [220.0f, 277.18f, 329.63f, 440.0f];
        foreach (float hz in expectedFreqs)
        {
            float binEnergy = MaxBinDbNear(magDb, sr, SpectrumAnalyzerModule.FftSize, hz, 2);
            Assert.True(binEnergy > -26f, $"Expected strong chord harmonic near {hz:F1} Hz, got {binEnergy:F1} dBFS");
        }

        // Verify Chord Type CV morphs chord quality cleanly
        chordCv.Value = 0.5f;
        engine.ProcessBlockInterleaved(buf);
        Assert.True(chord.LiveChordType > 0, "Expected Chord Type CV to shift active chord quality");

        // Verify VCA Amp CV = 0 silences output
        ampCv.Value = 0f;
        engine.ProcessBlockInterleaved(buf);
        engine.ProcessBlockInterleaved(buf);
        Assert.All(buf, s => Assert.True(MathF.Abs(s) < 1e-4f));
    }

    [Fact]
    public void FmVoiceEmitsPureCarrierAtZeroIndexAndRichSidebandsAtHighIndex()
    {
        const int sr = 48000;
        const int blockSize = 256;
        using var engine = new AudioEngine(sr, blockSize);

        var fm = new FmVoiceModule(1);
        fm.SetParameter(FmVoiceModule.ParamFreqHz, 440f);
        fm.SetParameter(FmVoiceModule.ParamModRatio, 2.0f); // Modulator at 880 Hz -> sidebands at 1320 Hz, 2200 Hz
        fm.SetParameter(FmVoiceModule.ParamFmIndex, 0.0f);
        fm.SetParameter(FmVoiceModule.ParamIndexDecayMs, 3000f);
        fm.SetParameter(FmVoiceModule.ParamFeedback, 0.0f);
        fm.SetParameter(FmVoiceModule.ParamAmpDecayMs, 3000f);
        fm.SetParameter(FmVoiceModule.ParamSustain, 0.8f);
        fm.SetParameter(FmVoiceModule.ParamStereoShimmer, 0.0f);
        fm.SetParameter(FmVoiceModule.ParamLevel, 0.8f);

        var spec = new SpectrumAnalyzerModule(2);
        var spk = new SpeakerOutModule(3);
        spk.SetParameter(SpeakerOutModule.ParamSoftLimit, 0f);

        engine.Graph.AddNode(fm, Vector2.Zero);
        engine.Graph.AddNode(spec, Vector2.Zero);
        engine.Graph.AddNode(spk, Vector2.Zero);
        engine.Graph.AddCable(1, FmVoiceModule.OutAudio, 2, SpectrumAnalyzerModule.InAudio);
        engine.Graph.AddCable(2, SpectrumAnalyzerModule.OutAudioThru, 3, SpeakerOutModule.InAudio);
        engine.RebuildGraph();

        float[] buf = new float[blockSize * 2];
        float[] time = new float[SpectrumAnalyzerModule.FftSize];
        float[] hann = new float[SpectrumAnalyzerModule.FftSize];
        float[] re = new float[SpectrumAnalyzerModule.FftSize];
        float[] im = new float[SpectrumAnalyzerModule.FftSize];
        float[] magDb = new float[SpectrumAnalyzerModule.FftSize / 2];
        Radix2Fft.ComputeHannWindow(hann);

        // 1. FM Index = 0 -> pure 440 Hz sine carrier with negligible 1320 Hz sideband
        fm.TriggerManualHit();
        for (int b = 0; b < 14; b++) engine.ProcessBlockInterleaved(buf);

        spec.CopyTimeDomainSnapshot(time);
        float purePeakHz = Radix2Fft.ComputeMagnitudeDb(time, hann, re, im, magDb, sr, out _);
        float sidebandZeroIdxDb = MaxBinDbNear(magDb, sr, SpectrumAnalyzerModule.FftSize, 1320f, 2);
        Assert.InRange(purePeakHz, 420f, 460f);
        Assert.True(sidebandZeroIdxDb < -45f, $"Expected negligible 1320 Hz sideband at Index=0, got {sidebandZeroIdxDb:F1} dBFS");

        // 2. FM Index = 4.0 -> rich DX7 phase-modulation sideband energy at 1320 Hz (fc + fm)!
        fm.Reset();
        fm.SetParameter(FmVoiceModule.ParamFmIndex, 4.0f);
        fm.TriggerManualHit();
        for (int b = 0; b < 14; b++) engine.ProcessBlockInterleaved(buf);

        spec.CopyTimeDomainSnapshot(time);
        Radix2Fft.ComputeMagnitudeDb(time, hann, re, im, magDb, sr, out _);
        float sidebandHighIdxDb = MaxBinDbNear(magDb, sr, SpectrumAnalyzerModule.FftSize, 1320f, 2);
        Assert.True(sidebandHighIdxDb > -24f, $"Expected strong 1320 Hz FM sideband at Index=4, got {sidebandHighIdxDb:F1} dBFS");
    }

    private static float MaxBinDbNear(float[] magDb, int sampleRate, int fftSize, float freqHz, int radiusBins)
    {
        int center = (int)MathF.Round(freqHz * fftSize / sampleRate);
        float best = -120f;
        for (int b = Math.Max(1, center - radiusBins); b <= Math.Min(magDb.Length - 1, center + radiusBins); b++)
        {
            if (magDb[b] > best) best = magDb[b];
        }
        return best;
    }
}
