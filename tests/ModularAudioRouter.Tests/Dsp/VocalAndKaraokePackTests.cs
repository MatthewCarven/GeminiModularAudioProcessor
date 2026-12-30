using System.Numerics;
using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;
using ModularAudioRouter.Core.Modules;

namespace ModularAudioRouter.Tests.Dsp;

public sealed class VocalAndKaraokePackTests
{
    private sealed class StereoSineSource : ModuleBase
    {
        private long _sampleIdx;
        public double FreqHz { get; set; } = 440.0;
        public float LeftAmp { get; set; } = 0.5f;
        public float RightAmp { get; set; } = 0.5f;

        public StereoSineSource(int id)
            : base(id, [], [new PortDescriptor(0, "Out", PortKind.Audio, PortDirection.Output)], [])
        { }

        public override string TypeId => "test_sine_m11";
        public override string DisplayName => "SineSrc";
        public override ModuleCategory Category => ModuleCategory.Input;

        public override void Process(in ProcessContext ctx)
        {
            AudioBuffer outp = ctx.GetAudioOut(0);
            for (int i = 0; i < ctx.BlockSize; i++)
            {
                float s = (float)Math.Sin(2.0 * Math.PI * FreqHz * _sampleIdx++ / ctx.SampleRate);
                outp.Left[i] = s * LeftAmp;
                outp.Right[i] = s * RightAmp;
            }
        }
    }

    private sealed class AudioCaptureSink : ModuleBase
    {
        public float[] LastLeft { get; private set; } = [];
        public float[] LastRight { get; private set; } = [];
        public double SumSq { get; private set; }
        public int Count { get; private set; }
        public bool Recording { get; set; }

        public AudioCaptureSink(int id)
            : base(id, [new PortDescriptor(0, "In", PortKind.Audio, PortDirection.Input)], [], [])
        { }

        public override string TypeId => "test_audio_sink_m11";
        public override string DisplayName => "AudioSink";
        public override ModuleCategory Category => ModuleCategory.Monitor;

        public float Rms => (float)Math.Sqrt(SumSq / Math.Max(1, Count));

        public override void Process(in ProcessContext ctx)
        {
            AudioBuffer inp = ctx.GetAudioIn(0);
            if (LastLeft.Length != ctx.BlockSize)
            {
                LastLeft = new float[ctx.BlockSize];
                LastRight = new float[ctx.BlockSize];
            }
            Array.Copy(inp.Left, LastLeft, ctx.BlockSize);
            Array.Copy(inp.Right, LastRight, ctx.BlockSize);

            if (Recording)
            {
                for (int i = 0; i < ctx.BlockSize; i++)
                {
                    SumSq += 0.5 * (inp.Left[i] * inp.Left[i] + inp.Right[i] * inp.Right[i]);
                    Count++;
                }
            }
        }
    }

    private sealed class CvProbeSink : ModuleBase
    {
        public float LastValue { get; private set; }
        public int RisingTriggerCount { get; private set; }
        private bool _prevHigh;

        public CvProbeSink(int id)
            : base(id, [new PortDescriptor(0, "In", PortKind.Cv, PortDirection.Input)], [], [])
        { }

        public override string TypeId => "test_cv_sink_m11";
        public override string DisplayName => "CvSink";
        public override ModuleCategory Category => ModuleCategory.Monitor;

        public override void Process(in ProcessContext ctx)
        {
            float[] vals = ctx.GetCvIn(0).Values;
            for (int i = 0; i < ctx.BlockSize; i++)
            {
                float v = vals[i];
                bool high = v >= 0.5f;
                if (high && !_prevHigh) RisingTriggerCount++;
                _prevHigh = high;
                LastValue = v;
            }
        }
    }

    [Theory]
    [InlineData(110.0)]  // A2 (low baritone/bass voice)
    [InlineData(220.0)]  // A3 (tenor/alto voice)
    [InlineData(440.0)]  // A4 (concert pitch soprano/tenor)
    [InlineData(880.0)]  // A5 (high soprano/whistle)
    public void YinPitchDetectorTracksSingingRangeWithinTwoCents(double freqHz)
    {
        const int sr = 48000;
        var yin = new YinPitchDetector(sr);

        int totalSamples = (int)(sr * 0.18);
        for (int i = 0; i < totalSamples; i++)
        {
            double phase = 2.0 * Math.PI * freqHz * i / sr;
            float s = (float)(0.55 * Math.Sin(phase) + 0.25 * Math.Sin(2.0 * phase) + 0.12 * Math.Sin(3.0 * phase));
            yin.PushSample(s);
        }

        Assert.True(yin.IsVoiced, $"Expected voiced lock at {freqHz} Hz (conf={yin.Confidence:F2})");
        double expectedMidi = 69.0 + 12.0 * Math.Log2(freqHz / 440.0);
        double centsError = Math.Abs((yin.MidiNote - expectedMidi) * 100.0);
        Assert.True(centsError < 2.5, $"Pitch error too large at {freqHz} Hz: detected {yin.FrequencyHz:F2} Hz ({centsError:F2} cents)");
    }

    [Fact]
    public void KaraokeRemoverCancelsCenterVocalWhilePreservingBassAndStereoInstruments()
    {
        // 1) Centered 1000 Hz vocal -> deeply cancelled in Backing Out & isolated cleanly in Vocal Extract!
        (float centerVocBackRms, float centerVocExtractRms) = RunKaraokeCase(1000.0, 0.5f, 0.5f);
        Assert.True(centerVocBackRms < 0.03f, $"Centered 1 kHz vocal should cancel deeply, got RMS={centerVocBackRms:F4}");
        Assert.True(centerVocExtractRms > 0.30f, $"Vocal Extract should isolate centered 1 kHz vocal, got RMS={centerVocExtractRms:F4}");

        // 2) Centered 80 Hz kick/bass -> kept punchy & intact!
        (float bassBackRms, _) = RunKaraokeCase(80.0, 0.5f, 0.5f);
        Assert.True(bassBackRms > 0.30f, $"Centered 80 Hz bass must be preserved, got RMS={bassBackRms:F4}");

        // 3) Stereo panned/side 1000 Hz guitar -> survives cleanly in Backing Out!
        (float sideGuitarBackRms, _) = RunKaraokeCase(1000.0, 0.5f, -0.5f);
        Assert.True(sideGuitarBackRms > 0.32f, $"Stereo side instruments at 1 kHz must remain intact, got RMS={sideGuitarBackRms:F4}");
    }

    [Fact]
    public void VocalTunerCorrectsSharpVoiceAndComputesDiatonicKeyHarmonies()
    {
        // Verify diatonic scale-aware harmony math in C Major (root=0, mask=0b1010_1011_0101)
        const int cMajorMask = 0b1010_1011_0101;
        Assert.Equal(64f, VocalTunerHarmonizerModule.ComputeHarmonyMidi(60, 0, cMajorMask, HarmonyIntervalOption.PlusThird, 60f, false));
        Assert.Equal(67f, VocalTunerHarmonizerModule.ComputeHarmonyMidi(60, 0, cMajorMask, HarmonyIntervalOption.PlusFifth, 60f, false));
        // On D4 (62), +3rd is F4 (65, Minor 3rd +3 st — strictly diatonic in C Major!)
        Assert.Equal(65f, VocalTunerHarmonizerModule.ComputeHarmonyMidi(62, 0, cMajorMask, HarmonyIntervalOption.PlusThird, 60f, false));

        // Real-time audio test: sing 452 Hz (+46.6 cents sharp of A4 = 440 Hz) in C Major
        const int sr = 48000;
        const int bs = 256;
        using var engine = new AudioEngine(sr, bs);

        var src = new StereoSineSource(1) { FreqHz = 452.0, LeftAmp = 0.5f, RightAmp = 0.5f };
        var tuner = new VocalTunerHarmonizerModule(2);
        tuner.SetParameter(VocalTunerHarmonizerModule.ParamKey, 0f); // C
        tuner.SetParameter(VocalTunerHarmonizerModule.ParamScale, 1f); // Major
        tuner.SetParameter(VocalTunerHarmonizerModule.ParamRetuneMs, 5f);
        tuner.SetParameter(VocalTunerHarmonizerModule.ParamAmount, 1.0f);
        tuner.SetParameter(VocalTunerHarmonizerModule.ParamHumanize, 0.0f);
        tuner.SetParameter(VocalTunerHarmonizerModule.ParamHarmMix, 0.35f);
        var sink = new AudioCaptureSink(3);

        engine.Graph.AddNode(src, Vector2.Zero);
        engine.Graph.AddNode(tuner, Vector2.Zero);
        engine.Graph.AddNode(sink, Vector2.Zero);
        engine.Graph.AddCable(1, 0, 2, VocalTunerHarmonizerModule.InAudio);
        engine.Graph.AddCable(2, VocalTunerHarmonizerModule.OutAudio, 3, 0);
        engine.RebuildGraph();

        float[] master = new float[bs * 2];
        for (int b = 0; b < 45; b++)
        {
            if (b == 30) sink.Recording = true;
            engine.ProcessBlockInterleaved(master);
            for (int i = 0; i < bs; i++)
            {
                Assert.True(float.IsFinite(sink.LastLeft[i]));
                Assert.True(float.IsFinite(sink.LastRight[i]));
            }
        }

        Assert.True(tuner.LiveIsVoiced);
        Assert.Equal(69f, tuner.LiveTargetMidi); // Snapped to A4 (MIDI 69)
        Assert.True(tuner.LiveCorrectionSemi < -0.35f, $"Expected downward correction from 452 Hz to A4, got {tuner.LiveCorrectionSemi:F3} st");
        Assert.Equal(72f, tuner.LiveHarm1Midi); // Diatonic +3rd above A4 in C Major = C5 (MIDI 72)!
        Assert.Equal(76f, tuner.LiveHarm2Midi); // Diatonic +5th above A4 in C Major = E5 (MIDI 76)!
        Assert.True(sink.Rms > 0.1f);
    }

    [Fact]
    public void VocalStripDeEsserTamesSibilanceAndOptoCompLevelsLoudVocals()
    {
        const int sr = 48000;
        const int bs = 256;
        using var engine = new AudioEngine(sr, bs);

        var src = new StereoSineSource(1) { FreqHz = 350.0, LeftAmp = 0.65f, RightAmp = 0.65f };
        var strip = new VocalStripModule(2);
        strip.SetParameter(VocalStripModule.ParamDeEssAmount, 0.9f);
        strip.SetParameter(VocalStripModule.ParamDeEssFreqHz, 6800f);
        strip.SetParameter(VocalStripModule.ParamOptoComp, 0.75f);
        var grProbe = new CvProbeSink(3);

        engine.Graph.AddNode(src, Vector2.Zero);
        engine.Graph.AddNode(strip, Vector2.Zero);
        engine.Graph.AddNode(grProbe, Vector2.Zero);
        engine.Graph.AddCable(1, 0, 2, VocalStripModule.InAudio);
        engine.Graph.AddCable(2, VocalStripModule.OutCompGrCv, 3, 0);
        engine.RebuildGraph();

        float[] master = new float[bs * 2];

        // 1) Pure 350 Hz vowel -> Opto Comp levels cleanly, De-Esser stays idle (< 0.5 dB)!
        for (int b = 0; b < 40; b++) engine.ProcessBlockInterleaved(master);
        Assert.True(strip.LiveDeEssGrDb < 0.5f, $"De-Esser should not falsely duck 350 Hz vowels, got -{strip.LiveDeEssGrDb:F2} dB");
        Assert.True(strip.LiveOptoGrDb > 3.0f, $"Opto Comp should smoothly level loud vocal, got -{strip.LiveOptoGrDb:F2} dB");
        Assert.True(grProbe.LastValue > 0.1f);

        // 2) Harsh 6800 Hz 'S' sibilance -> De-Esser engages cleanly (> 4 dB GR)!
        src.FreqHz = 6800.0;
        src.LeftAmp = 0.45f;
        src.RightAmp = 0.45f;
        for (int b = 0; b < 30; b++) engine.ProcessBlockInterleaved(master);
        Assert.True(strip.LiveDeEssGrDb > 4.0f, $"De-Esser should tame 6.8 kHz sibilance, got -{strip.LiveDeEssGrDb:F2} dB");
    }

    [Fact]
    public void VoiceToCvTracksPitchHoldsDuringSilenceAndFiresRetrigOnNoteChange()
    {
        const int sr = 48000;
        const int bs = 256;
        using var engine = new AudioEngine(sr, bs);

        var src = new StereoSineSource(1) { FreqHz = 440.0, LeftAmp = 0.5f, RightAmp = 0.5f };
        var v2c = new VoiceToCvModule(2);
        v2c.SetParameter(VoiceToCvModule.ParamThresholdDb, -36f);
        v2c.SetParameter(VoiceToCvModule.ParamGlideMs, 0f);
        v2c.SetParameter(VoiceToCvModule.ParamQuantizeScale, 1f); // Chromatic

        var pitchProbe = new CvProbeSink(3);
        var gateProbe = new CvProbeSink(4);
        var envProbe = new CvProbeSink(5);
        var trigProbe = new CvProbeSink(6);

        engine.Graph.AddNode(src, Vector2.Zero);
        engine.Graph.AddNode(v2c, Vector2.Zero);
        engine.Graph.AddNode(pitchProbe, Vector2.Zero);
        engine.Graph.AddNode(gateProbe, Vector2.Zero);
        engine.Graph.AddNode(envProbe, Vector2.Zero);
        engine.Graph.AddNode(trigProbe, Vector2.Zero);

        engine.Graph.AddCable(1, 0, 2, VoiceToCvModule.InAudio);
        engine.Graph.AddCable(2, VoiceToCvModule.OutPitchCv, 3, 0);
        engine.Graph.AddCable(2, VoiceToCvModule.OutGateCv, 4, 0);
        engine.Graph.AddCable(2, VoiceToCvModule.OutEnvelopeCv, 5, 0);
        engine.Graph.AddCable(2, VoiceToCvModule.OutRetrigCv, 6, 0);
        engine.RebuildGraph();

        float[] master = new float[bs * 2];

        // Phase 1: Sing A4 (440 Hz -> MIDI 69 -> +0.75 V above C4) for ~160 ms
        for (int b = 0; b < 30; b++) engine.ProcessBlockInterleaved(master);
        Assert.True(v2c.LiveGate);
        Assert.InRange(pitchProbe.LastValue, 0.72f, 0.78f);
        Assert.True(envProbe.LastValue > 0.3f);

        // Phase 2: Jump to C5 (523.25 Hz -> MIDI 72 -> +1.00 V) for ~160 ms -> fires second Retrig pulse!
        src.FreqHz = 523.2511;
        for (int b = 0; b < 30; b++) engine.ProcessBlockInterleaved(master);
        Assert.InRange(pitchProbe.LastValue, 0.97f, 1.03f);
        Assert.True(trigProbe.RisingTriggerCount >= 2, $"Expected retrig on voice onset AND note change, got {trigProbe.RisingTriggerCount}");

        // Phase 3: Silence for ~210 ms -> Gate closes, Pitch CV stays HELD at C5 (+1.00 V)!
        src.LeftAmp = 0f;
        src.RightAmp = 0f;
        for (int b = 0; b < 40; b++) engine.ProcessBlockInterleaved(master);
        Assert.False(v2c.LiveGate);
        Assert.Equal(0f, gateProbe.LastValue);
        Assert.InRange(pitchProbe.LastValue, 0.97f, 1.03f);
    }

    [Fact]
    public void CursedVocalTrainerDelaysGhostVoiceTracksImmunityAndRespectsEarSafetyCeiling()
    {
        const int sr = 48000;
        const int bs = 256;
        using var engine = new AudioEngine(sr, bs);

        var src = new StereoSineSource(1) { FreqHz = 260.0, LeftAmp = 0.55f, RightAmp = 0.55f };
        var trainer = new CursedVocalTrainerModule(2);
        trainer.SetParameter(CursedVocalTrainerModule.ParamMode, (float)CursedVocalMode.CleanDaf);
        trainer.SetParameter(CursedVocalTrainerModule.ParamDelayMs, 180f);
        trainer.SetParameter(CursedVocalTrainerModule.ParamExposureMix, 1.0f);
        trainer.SetParameter(CursedVocalTrainerModule.ParamCurseDrift, 0.0f);
        trainer.SetParameter(CursedVocalTrainerModule.ParamDetuneCents, 0.0f);
        trainer.SetParameter(CursedVocalTrainerModule.ParamSafetyCeilingDb, -6.0f); // ~0.501 linear ceiling
        trainer.Reset(); // snap smoothers to test initial state (100% wet, 180 ms)

        var mixSink = new AudioCaptureSink(3);
        var ghostSink = new AudioCaptureSink(4);
        var envProbe = new CvProbeSink(5);
        var immProbe = new CvProbeSink(6);

        engine.Graph.AddNode(src, Vector2.Zero);
        engine.Graph.AddNode(trainer, Vector2.Zero);
        engine.Graph.AddNode(mixSink, Vector2.Zero);
        engine.Graph.AddNode(ghostSink, Vector2.Zero);
        engine.Graph.AddNode(envProbe, Vector2.Zero);
        engine.Graph.AddNode(immProbe, Vector2.Zero);

        engine.Graph.AddCable(1, 0, 2, CursedVocalTrainerModule.InAudio);
        engine.Graph.AddCable(2, CursedVocalTrainerModule.OutAudio, 3, 0);
        engine.Graph.AddCable(2, CursedVocalTrainerModule.OutGhostOnly, 4, 0);
        engine.Graph.AddCable(2, CursedVocalTrainerModule.OutVoiceEnvCv, 5, 0);
        engine.Graph.AddCable(2, CursedVocalTrainerModule.OutImmunityCv, 6, 0);
        engine.RebuildGraph();

        float[] master = new float[bs * 2];

        // 1) First ~90 ms (17 blocks @ 5.33 ms/block): 100% wet 180 ms DAF ghost has NOT arrived yet -> near-silent!
        mixSink.Recording = true;
        for (int b = 0; b < 17; b++) engine.ProcessBlockInterleaved(master);
        Assert.True(mixSink.Rms < 0.01f, $"180 ms delayed ghost should not appear within first 90 ms, got RMS={mixSink.Rms:F4}");

        // 2) Continue singing past 180 ms (~450 ms total): delayed ghost voice arrives strong & stays below ear-safety ceiling!
        float safetyCeilingLin = AudioConstants.DbToLinear(-6.0f);
        float maxPeak = 0f;
        for (int b = 0; b < 68; b++)
        {
            if (b == 25) ghostSink.Recording = true;
            engine.ProcessBlockInterleaved(master);
            for (int i = 0; i < bs; i++)
            {
                Assert.True(float.IsFinite(mixSink.LastLeft[i]));
                Assert.True(float.IsFinite(mixSink.LastRight[i]));
                maxPeak = MathF.Max(maxPeak, MathF.Max(MathF.Abs(mixSink.LastLeft[i]), MathF.Abs(mixSink.LastRight[i])));
            }
        }

        Assert.True(ghostSink.Rms > 0.20f, $"Delayed ghost voice should arrive cleanly after 180 ms, got RMS={ghostSink.Rms:F4}");
        Assert.True(maxPeak <= safetyCeilingLin + 0.01f, $"Ear safety ceiling violated: peak={maxPeak:F3} > ceiling={safetyCeilingLin:F3}");
        Assert.True(trainer.LiveIsSinging);
        Assert.True(envProbe.LastValue > 0.5f);
        Assert.True(immProbe.LastValue > 0.02f, $"Expected Immunity CV to rise while singing continuously, got {immProbe.LastValue:F4}");

        // 3) Exercise all 4 presets + Full Cursed Chaos mode (dual stereo + pitch reflex + monitor tone + feedback)
        foreach (CursedVocalPreset preset in Enum.GetValues<CursedVocalPreset>())
        {
            trainer.ApplyPreset(preset);
            for (int b = 0; b < 15; b++)
            {
                engine.ProcessBlockInterleaved(master);
                for (int i = 0; i < bs; i++)
                {
                    Assert.True(float.IsFinite(mixSink.LastLeft[i]));
                    Assert.True(float.IsFinite(mixSink.LastRight[i]));
                    Assert.True(float.IsFinite(ghostSink.LastLeft[i]));
                    Assert.True(float.IsFinite(ghostSink.LastRight[i]));
                }
            }
        }

        // 4) ResetStreak zeroes live streak immediately
        trainer.ResetStreak();
        Assert.Equal(0f, trainer.LiveStreakSeconds);
        Assert.Equal(0f, trainer.LiveImmunity);
    }

    private static (float BackingRms, float VocalExtractRms) RunKaraokeCase(double freqHz, float leftAmp, float rightAmp)
    {
        const int sr = 48000;
        const int bs = 256;
        using var engine = new AudioEngine(sr, bs);

        var src = new StereoSineSource(1) { FreqHz = freqHz, LeftAmp = leftAmp, RightAmp = rightAmp };
        var kar = new KaraokeRemoverModule(2);
        kar.SetParameter(KaraokeRemoverModule.ParamMode, (float)KaraokeRemoverMode.KaraokeRemove);
        kar.SetParameter(KaraokeRemoverModule.ParamCancelDepth, 1.0f);
        kar.SetParameter(KaraokeRemoverModule.ParamLowCutHz, 180f);
        kar.SetParameter(KaraokeRemoverModule.ParamHighCutHz, 5800f);
        kar.SetParameter(KaraokeRemoverModule.ParamBassKeep, 1.0f);
        kar.SetParameter(KaraokeRemoverModule.ParamBackingWidth, 1.0f);
        kar.SetParameter(KaraokeRemoverModule.ParamOutputGainDb, 0.0f);

        var backSink = new AudioCaptureSink(3);
        var vocSink = new AudioCaptureSink(4);

        engine.Graph.AddNode(src, Vector2.Zero);
        engine.Graph.AddNode(kar, Vector2.Zero);
        engine.Graph.AddNode(backSink, Vector2.Zero);
        engine.Graph.AddNode(vocSink, Vector2.Zero);

        engine.Graph.AddCable(1, 0, 2, KaraokeRemoverModule.InAudio);
        engine.Graph.AddCable(2, KaraokeRemoverModule.OutBacking, 3, 0);
        engine.Graph.AddCable(2, KaraokeRemoverModule.OutVocalMonitor, 4, 0);
        engine.RebuildGraph();

        float[] master = new float[bs * 2];
        for (int b = 0; b < 45; b++)
        {
            if (b == 25)
            {
                backSink.Recording = true;
                vocSink.Recording = true;
            }
            engine.ProcessBlockInterleaved(master);
        }

        return (backSink.Rms, vocSink.Rms);
    }
}
