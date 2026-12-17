using System.Numerics;
using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;
using ModularAudioRouter.Core.Modules;

namespace ModularAudioRouter.Tests.Dsp;

public sealed class Milestone10Tests
{
    private sealed class ConstantCvModule : ModuleBase
    {
        public float Value { get; set; }

        public ConstantCvModule(int id, float value)
            : base(id, [], [new PortDescriptor(0, "CV Out", PortKind.Cv, PortDirection.Output)], [])
        {
            Value = value;
        }

        public override string TypeId => "const_cv_m10";
        public override string DisplayName => "Const CV";
        public override ModuleCategory Category => ModuleCategory.Cv;

        public override void Process(in ProcessContext ctx)
        {
            Array.Fill(ctx.GetCvOut(0).Values, Value);
        }
    }

    private sealed class ImpulseTestSource : ModuleBase
    {
        private bool _fired;

        public ImpulseTestSource(int id)
            : base(id, [], [new PortDescriptor(0, "Out", PortKind.Audio, PortDirection.Output)], [])
        { }

        public override string TypeId => "impulse_m10";
        public override string DisplayName => "Impulse";
        public override ModuleCategory Category => ModuleCategory.Input;

        public override void Process(in ProcessContext ctx)
        {
            AudioBuffer outp = ctx.GetAudioOut(0);
            if (!_fired)
            {
                outp.Left[0] = 0.9f;
                outp.Right[0] = 0.9f;
                _fired = true;
            }
        }
    }

    [Fact]
    public void TapeMachineTapeStopCvWindsDownWithMomentumToDeadStopAndSpinsBackUp()
    {
        const int sr = 48000;
        const int bs = 256;
        using var engine = new AudioEngine(sr, bs);

        var osc = new OscillatorModule(1);
        osc.SetParameter(OscillatorModule.ParamWaveform, (float)OscillatorWaveform.Sine);
        osc.SetParameter(OscillatorModule.ParamFreqHz, 880f);
        osc.SetParameter(OscillatorModule.ParamLevel, 0.6f);

        var stopCv = new ConstantCvModule(2, 0f);
        var tape = new TapeMachineModule(3);
        tape.SetParameter(TapeMachineModule.ParamDrive, 0.2f);
        tape.SetParameter(TapeMachineModule.ParamWow, 0f);
        tape.SetParameter(TapeMachineModule.ParamFlutter, 0f);
        tape.SetParameter(TapeMachineModule.ParamHiss, 0f);
        tape.SetParameter(TapeMachineModule.ParamStopTimeMs, 300f);
        tape.SetParameter(TapeMachineModule.ParamStartTimeMs, 200f);

        var spec = new SpectrumAnalyzerModule(4);
        var spk = new SpeakerOutModule(5);
        spk.SetParameter(SpeakerOutModule.ParamSoftLimit, 0f);

        engine.Graph.AddNode(osc, Vector2.Zero);
        engine.Graph.AddNode(stopCv, Vector2.Zero);
        engine.Graph.AddNode(tape, Vector2.Zero);
        engine.Graph.AddNode(spec, Vector2.Zero);
        engine.Graph.AddNode(spk, Vector2.Zero);

        engine.Graph.AddCable(1, OscillatorModule.OutAudio, 3, TapeMachineModule.InAudio);
        engine.Graph.AddCable(2, 0, 3, TapeMachineModule.InTapeStopCv);
        engine.Graph.AddCable(3, TapeMachineModule.OutAudio, 4, SpectrumAnalyzerModule.InAudio);
        engine.Graph.AddCable(4, SpectrumAnalyzerModule.OutAudioThru, 5, SpeakerOutModule.InAudio);
        engine.RebuildGraph();

        float[] buf = new float[bs * 2];

        // 1. Running at nominal 15 ips -> motor speed ~1.0, reels advancing, strong 880 Hz audio
        for (int b = 0; b < 20; b++) engine.ProcessBlockInterleaved(buf);
        Assert.True(tape.LiveMotorSpeed > 0.99f);
        Assert.False(tape.LivePowerCut);
        float angleBefore = tape.LiveReelAngle;
        engine.ProcessBlockInterleaved(buf);
        Assert.NotEqual(angleBefore, tape.LiveReelAngle);

        // 2. Cut power via Tape Stop CV = 1.0 V -> verify gradual momentum wind-down (NOT instant!)
        stopCv.Value = 1.0f;
        for (int b = 0; b < 22; b++) engine.ProcessBlockInterleaved(buf); // ~117 ms into 300 ms brake
        float midBrakeSpeed = tape.LiveMotorSpeed;
        Assert.True(tape.LivePowerCut);
        Assert.InRange(midBrakeSpeed, 0.10f, 0.85f);

        // Verify slowed tape actually pitches the 880 Hz tone downward while coasting!
        float[] time = new float[SpectrumAnalyzerModule.FftSize];
        float[] hann = new float[SpectrumAnalyzerModule.FftSize];
        float[] re = new float[SpectrumAnalyzerModule.FftSize];
        float[] im = new float[SpectrumAnalyzerModule.FftSize];
        float[] magDb = new float[SpectrumAnalyzerModule.FftSize / 2];
        spec.CopyTimeDomainSnapshot(time);
        Radix2Fft.ComputeHannWindow(hann);
        float coastHz = Radix2Fft.ComputeMagnitudeDb(time, hann, re, im, magDb, sr, out _);
        Assert.True(coastHz > 60f && coastHz < 800f, $"Expected tape coasting down below 880 Hz, got {coastHz:F1} Hz");

        // Continue coasting until full dead halt -> motor speed 0.0 and dead silence!
        for (int b = 0; b < 80; b++) engine.ProcessBlockInterleaved(buf);
        Assert.True(tape.LiveMotorSpeed <= 0.005f, $"Expected dead halt, got speed={tape.LiveMotorSpeed:F4}");
        float haltedPeak = 0f;
        for (int i = 0; i < buf.Length; i++) haltedPeak = MathF.Max(haltedPeak, MathF.Abs(buf[i]));
        Assert.True(haltedPeak < 0.005f, $"Expected silence at full tape stop, got peak={haltedPeak:F4}");

        // 3. Restore power (Tape Stop CV = 0.0 V) -> spins smoothly back up to 1.0 and resumes audio!
        stopCv.Value = 0.0f;
        for (int b = 0; b < 100; b++) engine.ProcessBlockInterleaved(buf);
        Assert.True(tape.LiveMotorSpeed > 0.99f, $"Expected full spin-up recovery, got speed={tape.LiveMotorSpeed:F4}");
        float resumedPeak = 0f;
        for (int i = 0; i < buf.Length; i++) resumedPeak = MathF.Max(resumedPeak, MathF.Abs(buf[i]));
        Assert.True(resumedPeak > 0.25f, $"Expected strong audio after spin-up, got peak={resumedPeak:F4}");
    }

    [Fact]
    public void AudioLooperRecordsPlaysOverdubsAndUndoesCleanly()
    {
        const int sr = 48000;
        const int bs = 256;
        using var engine = new AudioEngine(sr, bs);

        var osc = new OscillatorModule(1);
        osc.SetParameter(OscillatorModule.ParamFreqHz, 440f);
        osc.SetParameter(OscillatorModule.ParamLevel, 0.5f);

        var gate = new GainPanModule(2);
        var looper = new AudioLooperModule(3);
        looper.SetParameter(AudioLooperModule.ParamMix, 1.0f);
        var spk = new SpeakerOutModule(4);
        spk.SetParameter(SpeakerOutModule.ParamSoftLimit, 0f);

        engine.Graph.AddNode(osc, Vector2.Zero);
        engine.Graph.AddNode(gate, Vector2.Zero);
        engine.Graph.AddNode(looper, Vector2.Zero);
        engine.Graph.AddNode(spk, Vector2.Zero);

        engine.Graph.AddCable(1, 0, 2, GainPanModule.InAudio);
        engine.Graph.AddCable(2, 0, 3, AudioLooperModule.InAudio);
        engine.Graph.AddCable(3, AudioLooperModule.OutAudio, 4, SpeakerOutModule.InAudio);
        engine.RebuildGraph();

        float[] buf = new float[bs * 2];

        // 1. Start recording 24 blocks (~128 ms) of 440 Hz sine
        looper.TriggerRecOverdub();
        for (int b = 0; b < 24; b++) engine.ProcessBlockInterleaved(buf);
        Assert.Equal(LooperTransportState.Recording, looper.LiveState);

        // 2. Finish recording -> Playing, then mute input -> loop keeps emitting audio!
        looper.TriggerRecOverdub();
        gate.SetParameter(GainPanModule.ParamMute, 1f);
        float loopEnergy = 0f;
        for (int b = 0; b < 30; b++)
        {
            engine.ProcessBlockInterleaved(buf);
            if (b >= 6)
            {
                for (int i = 0; i < buf.Length; i++) loopEnergy += MathF.Abs(buf[i]);
            }
        }
        Assert.Equal(LooperTransportState.Playing, looper.LiveState);
        Assert.True(looper.LiveLoopSeconds > 0.1f);
        Assert.True(loopEnergy > 10f, $"Expected sustained loop playback with muted input, got energy={loopEnergy:F2}");

        // 3. Overdub + Undo restores prior snapshot cleanly
        looper.TriggerRecOverdub();
        engine.ProcessBlockInterleaved(buf);
        Assert.Equal(LooperTransportState.Overdubbing, looper.LiveState);
        Assert.True(looper.LiveCanUndo);

        looper.TriggerUndo();
        engine.ProcessBlockInterleaved(buf);
        Assert.Equal(LooperTransportState.Playing, looper.LiveState);
        Assert.False(looper.LiveCanUndo);
    }

    [Fact]
    public void NoiseGateClosesOnQuietSignalAndOpensOnLoudSignal()
    {
        const int sr = 48000;
        const int bs = 256;
        using var engine = new AudioEngine(sr, bs);

        var osc = new OscillatorModule(1);
        osc.SetParameter(OscillatorModule.ParamFreqHz, 440f);
        osc.SetParameter(OscillatorModule.ParamLevel, 0.003f); // ~ -50 dBFS (below -30 dB threshold)
        osc.Reset();

        var gate = new NoiseGateModule(2);
        gate.SetParameter(NoiseGateModule.ParamThresholdDb, -30f);
        gate.SetParameter(NoiseGateModule.ParamRangeDb, -80f);
        gate.SetParameter(NoiseGateModule.ParamHoldMs, 0f);
        gate.SetParameter(NoiseGateModule.ParamReleaseMs, 20f);

        var spk = new SpeakerOutModule(3);
        spk.SetParameter(SpeakerOutModule.ParamSoftLimit, 0f);

        engine.Graph.AddNode(osc, Vector2.Zero);
        engine.Graph.AddNode(gate, Vector2.Zero);
        engine.Graph.AddNode(spk, Vector2.Zero);
        engine.Graph.AddCable(1, 0, 2, NoiseGateModule.InAudio);
        engine.Graph.AddCable(2, NoiseGateModule.OutAudio, 3, SpeakerOutModule.InAudio);
        engine.RebuildGraph();

        float[] buf = new float[bs * 2];

        // Quiet signal -> Gate closes cleanly
        for (int b = 0; b < 30; b++) engine.ProcessBlockInterleaved(buf);
        Assert.Equal(GateState.Closed, gate.LiveGateState);
        Assert.All(buf, s => Assert.True(MathF.Abs(s) < 1e-4f));

        // Loud signal -> Gate opens immediately
        osc.SetParameter(OscillatorModule.ParamLevel, 0.5f);
        for (int b = 0; b < 25; b++) engine.ProcessBlockInterleaved(buf);
        Assert.Equal(GateState.Open, gate.LiveGateState);
        float pk = 0f;
        for (int i = 0; i < buf.Length; i++) pk = MathF.Max(pk, MathF.Abs(buf[i]));
        Assert.True(pk > 0.35f);
    }

    [Fact]
    public void DjIsolatorKillsLowBandAndSweepsBipolarFilterAndAmpSpringProcessCleanly()
    {
        const int sr = 48000;
        const int bs = 256;
        using var engine = new AudioEngine(sr, bs);

        var osc = new OscillatorModule(1);
        osc.SetParameter(OscillatorModule.ParamFreqHz, 90f);
        osc.SetParameter(OscillatorModule.ParamLevel, 0.6f);

        var dj = new DjIsolatorModule(2);
        var spk = new SpeakerOutModule(3);
        spk.SetParameter(SpeakerOutModule.ParamSoftLimit, 0f);

        engine.Graph.AddNode(osc, Vector2.Zero);
        engine.Graph.AddNode(dj, Vector2.Zero);
        engine.Graph.AddNode(spk, Vector2.Zero);
        engine.Graph.AddCable(1, 0, 2, DjIsolatorModule.InAudio);
        engine.Graph.AddCable(2, DjIsolatorModule.OutAudio, 3, SpeakerOutModule.InAudio);
        engine.RebuildGraph();

        float[] buf = new float[bs * 2];

        // Neutral DJ isolator passes 90 Hz at full level
        for (int b = 0; b < 20; b++) engine.ProcessBlockInterleaved(buf);
        float neutralPeak = MaxAbs(buf);
        Assert.True(neutralPeak > 0.45f);

        // Engage Low Kill -> heavily suppresses 90 Hz bass!
        dj.SetParameter(DjIsolatorModule.ParamKillLow, 1f);
        for (int b = 0; b < 25; b++) engine.ProcessBlockInterleaved(buf);
        float killedPeak = MaxAbs(buf);
        Assert.True(killedPeak < neutralPeak * 0.15f, $"Expected Low Kill to silence 90 Hz (neutral={neutralPeak:F3}, killed={killedPeak:F3})");

        // Unkill Low & sweep Bipolar DJ Filter right (+0.85 HPF) -> also removes 90 Hz bass!
        dj.SetParameter(DjIsolatorModule.ParamKillLow, 0f);
        dj.SetParameter(DjIsolatorModule.ParamBipolarFilter, 0.85f);
        for (int b = 0; b < 25; b++) engine.ProcessBlockInterleaved(buf);
        float hpfPeak = MaxAbs(buf);
        Assert.True(hpfPeak < neutralPeak * 0.12f, $"Expected DJ HPF to strip 90 Hz (peak={hpfPeak:F3})");

        // Also test Tube Amp/Cab + Dub Spring Reverb impulse response cleanly
        using var engine2 = new AudioEngine(sr, bs);
        var imp = new ImpulseTestSource(1);
        var amp = new AmpCabModule(2);
        var spring = new SpringReverbModule(3);
        spring.SetParameter(SpringReverbModule.ParamDwell, 0.78f);
        spring.SetParameter(SpringReverbModule.ParamMix, 1.0f);
        var spk2 = new SpeakerOutModule(4);

        engine2.Graph.AddNode(imp, Vector2.Zero);
        engine2.Graph.AddNode(amp, Vector2.Zero);
        engine2.Graph.AddNode(spring, Vector2.Zero);
        engine2.Graph.AddNode(spk2, Vector2.Zero);
        engine2.Graph.AddCable(1, 0, 2, AmpCabModule.InAudio);
        engine2.Graph.AddCable(2, 0, 3, SpringReverbModule.InAudio);
        engine2.Graph.AddCable(3, 0, 4, SpeakerOutModule.InAudio);
        engine2.RebuildGraph();

        float earlyE = 0f, lateE = 0f;
        for (int b = 0; b < 180; b++)
        {
            engine2.ProcessBlockInterleaved(buf);
            foreach (float s in buf) Assert.True(float.IsFinite(s));
            if (b is >= 6 and < 20) earlyE += SumAbs(buf);
            else if (b is >= 140 and < 170) lateE += SumAbs(buf);
        }
        Assert.True(earlyE > 0.5f);
        Assert.True(lateE < earlyE);
    }

    private static float MaxAbs(float[] arr)
    {
        float m = 0f;
        for (int i = 0; i < arr.Length; i++) m = MathF.Max(m, MathF.Abs(arr[i]));
        return m;
    }

    private static float SumAbs(float[] arr)
    {
        float s = 0f;
        for (int i = 0; i < arr.Length; i++) s += MathF.Abs(arr[i]);
        return s;
    }
}
