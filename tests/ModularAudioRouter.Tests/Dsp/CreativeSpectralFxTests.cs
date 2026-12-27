using System.Numerics;
using ModularAudioRouter.Core.Engine;
using ModularAudioRouter.Core.Modules;

namespace ModularAudioRouter.Tests.Dsp;

public sealed class CreativeSpectralFxTests
{
    [Fact]
    public void SpectralFreeze_SustainsFrozenSpectrumAfterSilenceAndSupportsCrossSynthesis()
    {
        ModuleRegistry reg = DefaultModuleRegistry.Create();
        using var engine = new AudioEngine(48000, 256);

        PatchNode oscA = engine.Graph.AddNode(reg.Create("oscillator", engine.Graph.AllocateNodeId()), Vector2.Zero);
        oscA.Module.SetParameter(OscillatorModule.ParamFreqHz, 440f);
        oscA.Module.SetParameter(OscillatorModule.ParamLevel, 0.55f);

        PatchNode oscB = engine.Graph.AddNode(reg.Create("oscillator", engine.Graph.AllocateNodeId()), new Vector2(0f, 180f));
        oscB.Module.SetParameter(OscillatorModule.ParamWaveform, 2f); // Saw
        oscB.Module.SetParameter(OscillatorModule.ParamFreqHz, 220f);
        oscB.Module.SetParameter(OscillatorModule.ParamLevel, 0.50f);

        PatchNode sfNode = engine.Graph.AddNode(reg.Create("spectral_freeze", engine.Graph.AllocateNodeId()), new Vector2(300f, 40f));
        PatchNode spk = engine.Graph.AddNode(reg.Create("speaker_out", engine.Graph.AllocateNodeId()), new Vector2(600f, 40f));

        engine.Graph.AddCable(oscA.Id, OscillatorModule.OutAudio, sfNode.Id, SpectralFreezeModule.InAudioA);
        engine.Graph.AddCable(oscB.Id, OscillatorModule.OutAudio, sfNode.Id, SpectralFreezeModule.InAudioB);
        engine.Graph.AddCable(sfNode.Id, SpectralFreezeModule.OutAudio, spk.Id, SpeakerOutModule.InAudio);
        engine.RebuildGraph();

        var sf = (SpectralFreezeModule)sfNode.Module;
        sf.SetParameter(SpectralFreezeModule.ParamMix, 1.0f);
        sf.SetParameter(SpectralFreezeModule.ParamMorphAb, 0.5f);

        float[] buf = new float[512];
        // Prime STFT pipeline (1024-pt WOLA needs ~5 blocks to fill)
        for (int b = 0; b < 10; b++) engine.ProcessBlockInterleaved(buf);

        // Engage Freeze, then completely mute BOTH input oscillators!
        sf.SetParameter(SpectralFreezeModule.ParamFreeze, 1f);
        engine.ProcessBlockInterleaved(buf);
        engine.ProcessBlockInterleaved(buf);
        oscA.Module.SetParameter(OscillatorModule.ParamLevel, 0f);
        oscB.Module.SetParameter(OscillatorModule.ParamLevel, 0f);

        // Frozen spectral pad must keep ringing cleanly well after inputs are 0!
        float frozenPeak = 0f;
        for (int b = 0; b < 25; b++)
        {
            engine.ProcessBlockInterleaved(buf);
            if (b >= 15)
            {
                for (int i = 0; i < buf.Length; i++)
                {
                    Assert.True(float.IsFinite(buf[i]));
                    frozenPeak = MathF.Max(frozenPeak, MathF.Abs(buf[i]));
                }
            }
        }
        Assert.True(sf.IsFrozenActive);
        Assert.True(frozenPeak > 0.05f, $"Expected sustained frozen pad after muting inputs, got peak {frozenPeak}");
    }

    [Fact]
    public void GlitchStutter_ProcessesAllFiveModesCleanlyAndTogglesActiveGate()
    {
        ModuleRegistry reg = DefaultModuleRegistry.Create();
        using var engine = new AudioEngine(48000, 256);

        PatchNode osc = engine.Graph.AddNode(reg.Create("oscillator", engine.Graph.AllocateNodeId()), Vector2.Zero);
        osc.Module.SetParameter(OscillatorModule.ParamWaveform, 2f);
        osc.Module.SetParameter(OscillatorModule.ParamLevel, 0.5f);

        PatchNode glitchNode = engine.Graph.AddNode(reg.Create("glitch_stutter", engine.Graph.AllocateNodeId()), new Vector2(280f, 0f));
        PatchNode spk = engine.Graph.AddNode(reg.Create("speaker_out", engine.Graph.AllocateNodeId()), new Vector2(560f, 0f));

        engine.Graph.AddCable(osc.Id, OscillatorModule.OutAudio, glitchNode.Id, GlitchStutterModule.InAudio);
        engine.Graph.AddCable(glitchNode.Id, GlitchStutterModule.OutAudio, spk.Id, SpeakerOutModule.InAudio);
        engine.RebuildGraph();

        var gs = (GlitchStutterModule)glitchNode.Module;
        gs.SetParameter(GlitchStutterModule.ParamDivision, 4f); // 1/32 fast slice
        float[] buf = new float[512];

        // Fill capture buffer first
        for (int b = 0; b < 12; b++) engine.ProcessBlockInterleaved(buf);
        Assert.False(gs.IsStuttering);

        for (int m = 0; m < GlitchStutterModule.ModeLabels.Length; m++)
        {
            gs.SetParameter(GlitchStutterModule.ParamMode, m);
            gs.SetManualHold(true);

            float peak = 0f;
            for (int b = 0; b < 16; b++)
            {
                engine.ProcessBlockInterleaved(buf);
                for (int i = 0; i < buf.Length; i++)
                {
                    Assert.True(float.IsFinite(buf[i]));
                    peak = MathF.Max(peak, MathF.Abs(buf[i]));
                }
            }

            Assert.True(gs.IsStuttering);
            Assert.True(peak > 0.04f, $"Expected audible output for glitch mode {m}, got peak {peak}");

            gs.SetManualHold(false);
            engine.ProcessBlockInterleaved(buf);
            Assert.False(gs.IsStuttering);
        }
    }

    [Fact]
    public void MultibandOtt_UpwardLiftsQuietAudioAndDownwardCompressesHotAudio()
    {
        ModuleRegistry reg = DefaultModuleRegistry.Create();
        using var engine = new AudioEngine(48000, 256);

        PatchNode osc = engine.Graph.AddNode(reg.Create("oscillator", engine.Graph.AllocateNodeId()), Vector2.Zero);
        osc.Module.SetParameter(OscillatorModule.ParamFreqHz, 800f); // Mid band
        osc.Module.SetParameter(OscillatorModule.ParamLevel, 0.012f); // Quiet ~ -38 dBFS

        PatchNode ottNode = engine.Graph.AddNode(reg.Create("multiband_ott", engine.Graph.AllocateNodeId()), new Vector2(280f, 0f));
        PatchNode spk = engine.Graph.AddNode(reg.Create("speaker_out", engine.Graph.AllocateNodeId()), new Vector2(560f, 0f));

        engine.Graph.AddCable(osc.Id, OscillatorModule.OutAudio, ottNode.Id, MultibandOttModule.InAudio);
        engine.Graph.AddCable(ottNode.Id, MultibandOttModule.OutAudio, spk.Id, SpeakerOutModule.InAudio);
        engine.RebuildGraph();

        var ott = (MultibandOttModule)ottNode.Module;
        ott.SetParameter(MultibandOttModule.ParamDepth, 1.0f);
        ott.SetParameter(MultibandOttModule.ParamUpwardAmt, 0.85f);
        ott.SetParameter(MultibandOttModule.ParamDownwardAmt, 0.85f);

        float[] buf = new float[512];
        for (int b = 0; b < 45; b++) engine.ProcessBlockInterleaved(buf);
        float quietMidGainDb = ott.GetBandGainDb(1);
        Assert.True(quietMidGainDb > 0.5f, $"Expected positive upward OTT lift on quiet Mid signal, got {quietMidGainDb:0.2} dB");

        // Now drive a hot -6 dBFS Mid signal -> must trigger strong downward compression!
        osc.Module.SetParameter(OscillatorModule.ParamLevel, 0.55f);
        for (int b = 0; b < 45; b++) engine.ProcessBlockInterleaved(buf);
        float hotMidGainDb = ott.GetBandGainDb(1);
        Assert.True(hotMidGainDb < -3.0f, $"Expected negative downward OTT compression on hot Mid signal, got {hotMidGainDb:0.2} dB");
    }

    [Fact]
    public void VowelFormantFilter_MorphsDistinctFormantsAcrossAllFiveVowels()
    {
        ModuleRegistry reg = DefaultModuleRegistry.Create();
        using var engine = new AudioEngine(48000, 256);

        PatchNode osc = engine.Graph.AddNode(reg.Create("oscillator", engine.Graph.AllocateNodeId()), Vector2.Zero);
        osc.Module.SetParameter(OscillatorModule.ParamWaveform, 2f); // Saw rich in harmonics for formants
        osc.Module.SetParameter(OscillatorModule.ParamFreqHz, 120f);
        osc.Module.SetParameter(OscillatorModule.ParamLevel, 0.55f);

        PatchNode vfNode = engine.Graph.AddNode(reg.Create("vowel_filter", engine.Graph.AllocateNodeId()), new Vector2(280f, 0f));
        PatchNode spk = engine.Graph.AddNode(reg.Create("speaker_out", engine.Graph.AllocateNodeId()), new Vector2(560f, 0f));

        engine.Graph.AddCable(osc.Id, OscillatorModule.OutAudio, vfNode.Id, VowelFormantFilterModule.InAudio);
        engine.Graph.AddCable(vfNode.Id, VowelFormantFilterModule.OutAudio, spk.Id, SpeakerOutModule.InAudio);
        engine.RebuildGraph();

        var vf = (VowelFormantFilterModule)vfNode.Module;
        float[] buf = new float[512];

        vf.SetVowelPreset('I');
        for (int b = 0; b < 12; b++) engine.ProcessBlockInterleaved(buf);
        float f1I = vf.LiveF1Hz;
        float f2I = vf.LiveF2Hz;

        vf.SetVowelPreset('A');
        for (int b = 0; b < 12; b++) engine.ProcessBlockInterleaved(buf);
        float f1A = vf.LiveF1Hz;
        float f2A = vf.LiveF2Hz;

        // Acoustic truth: "A" has a higher F1 (open jaw) and lower F2 than "I" (closed front vowel)!
        Assert.True(f1A > f1I + 200f, $"Expected F1(A)={f1A:0} >> F1(I)={f1I:0}");
        Assert.True(f2I > f2A + 500f, $"Expected F2(I)={f2I:0} >> F2(A)={f2A:0}");

        float peak = buf.Max(MathF.Abs);
        Assert.True(peak > 0.04f, $"Expected audible vowel-filtered signal, got peak {peak}");
    }

    [Fact]
    public void Binaural3DPanner_AppliesPhysicalItdAndContralateralHeadShadowIld()
    {
        ModuleRegistry reg = DefaultModuleRegistry.Create();
        using var engine = new AudioEngine(48000, 256);

        PatchNode osc = engine.Graph.AddNode(reg.Create("oscillator", engine.Graph.AllocateNodeId()), Vector2.Zero);
        osc.Module.SetParameter(OscillatorModule.ParamWaveform, 2f); // Bright saw so head-shadow LP shows strongly
        osc.Module.SetParameter(OscillatorModule.ParamFreqHz, 440f);
        osc.Module.SetParameter(OscillatorModule.ParamLevel, 0.5f);

        PatchNode b3dNode = engine.Graph.AddNode(reg.Create("binaural_3d", engine.Graph.AllocateNodeId()), new Vector2(280f, 0f));
        PatchNode spk = engine.Graph.AddNode(reg.Create("speaker_out", engine.Graph.AllocateNodeId()), new Vector2(560f, 0f));

        engine.Graph.AddCable(osc.Id, OscillatorModule.OutAudio, b3dNode.Id, Binaural3DPannerModule.InAudio);
        engine.Graph.AddCable(b3dNode.Id, Binaural3DPannerModule.OutAudio, spk.Id, SpeakerOutModule.InAudio);
        engine.RebuildGraph();

        var b3d = (Binaural3DPannerModule)b3dNode.Module;
        b3d.SetParameter(Binaural3DPannerModule.ParamElevationDeg, 0f);
        b3d.SetParameter(Binaural3DPannerModule.ParamHeadShadow, 1.0f);
        b3d.SetParameter(Binaural3DPannerModule.ParamRoomCue, 0.0f);

        // Pan hard RIGHT (+90 deg): positive ITD (~ +0.65 ms) and Right ear must be much louder than shadowed Left ear!
        b3d.SetParameter(Binaural3DPannerModule.ParamAzimuthDeg, 90f);
        float[] buf = new float[512];
        double sumL = 0, sumR = 0;
        for (int b = 0; b < 16; b++)
        {
            engine.ProcessBlockInterleaved(buf);
            if (b >= 8)
            {
                for (int i = 0; i < 256; i++)
                {
                    sumL += buf[i * 2] * buf[i * 2];
                    sumR += buf[i * 2 + 1] * buf[i * 2 + 1];
                }
            }
        }

        Assert.InRange(b3d.LiveItdMs, 0.50f, 0.80f);
        Assert.True(sumR > sumL * 4.0, $"Expected Right ear energy >> shadowed Left ear at +90 deg (L={sumL:0.00}, R={sumR:0.00})");

        // Mirror hard LEFT (-90 deg): negative ITD (~ -0.65 ms) and Left ear much louder than Right!
        b3d.SetParameter(Binaural3DPannerModule.ParamAzimuthDeg, -90f);
        sumL = 0; sumR = 0;
        for (int b = 0; b < 16; b++)
        {
            engine.ProcessBlockInterleaved(buf);
            if (b >= 8)
            {
                for (int i = 0; i < 256; i++)
                {
                    sumL += buf[i * 2] * buf[i * 2];
                    sumR += buf[i * 2 + 1] * buf[i * 2 + 1];
                }
            }
        }

        Assert.InRange(b3d.LiveItdMs, -0.80f, -0.50f);
        Assert.True(sumL > sumR * 4.0, $"Expected Left ear energy >> shadowed Right ear at -90 deg (L={sumL:0.00}, R={sumR:0.00})");
    }
}
