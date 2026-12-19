using System.Numerics;
using ModularAudioRouter.Core.Engine;
using ModularAudioRouter.Core.Modules;
using ModularAudioRouter.Core.Serialization;

namespace ModularAudioRouter.Tests.Dsp;

public sealed class ConsoleAndPlaylistPackTests
{
    private sealed class ToneSource : ModuleBase
    {
        private long _idx;
        public double FreqHz { get; set; } = 440.0;
        public float Amp { get; set; } = 0.4f;

        public ToneSource(int id)
            : base(id, [], [new PortDescriptor(0, "Out", PortKind.Audio, PortDirection.Output)], [])
        { }

        public override string TypeId => "tone_m12";
        public override string DisplayName => "Tone";
        public override ModuleCategory Category => ModuleCategory.Input;

        public override void Process(in ProcessContext ctx)
        {
            AudioBuffer outp = ctx.GetAudioOut(0);
            for (int i = 0; i < ctx.BlockSize; i++)
            {
                float s = (float)Math.Sin(2.0 * Math.PI * FreqHz * _idx++ / ctx.SampleRate) * Amp;
                outp.Left[i] = s;
                outp.Right[i] = s;
            }
        }
    }

    private sealed class TriggerSource : ModuleBase
    {
        public bool FireNextBlock { get; set; }

        public TriggerSource(int id)
            : base(id, [], [new PortDescriptor(0, "Trig", PortKind.Cv, PortDirection.Output)], [])
        { }

        public override string TypeId => "trig_m12";
        public override string DisplayName => "Trig";
        public override ModuleCategory Category => ModuleCategory.Cv;

        public override void Process(in ProcessContext ctx)
        {
            float[] v = ctx.GetCvOut(0).Values;
            Array.Clear(v);
            if (FireNextBlock)
            {
                v[0] = 1.0f;
                v[1] = 1.0f;
                FireNextBlock = false;
            }
        }
    }

    [Fact]
    public void StudioMixer8ChRoutesChannelsSoloMuteAndSharedAuxSendReturnLoop()
    {
        const int sr = 48000;
        const int bs = 256;
        using var engine = new AudioEngine(sr, bs);

        var ch1Src = new ToneSource(1) { FreqHz = 440.0, Amp = 0.4f };
        var ch2Src = new ToneSource(2) { FreqHz = 880.0, Amp = 0.4f };
        var mixer = new StudioMixer8ChModule(3);
        var auxFx = new GainPanModule(4);
        auxFx.SetParameter(GainPanModule.ParamGainDb, 0f);
        var spk = new SpeakerOutModule(5);
        spk.SetParameter(SpeakerOutModule.ParamSoftLimit, 0f);

        // Ch1 feeds Master + Aux A Send (0.5); Ch2 feeds Master only
        mixer.SetParameter(StudioMixer8ChModule.ChAuxAParam(0), 0.5f);
        mixer.SetParameter(StudioMixer8ChModule.ChAuxAParam(1), 0.0f);
        mixer.SetParameter(StudioMixer8ChModule.ParamAuxAReturnDb, 0.0f);

        engine.Graph.AddNode(ch1Src, Vector2.Zero);
        engine.Graph.AddNode(ch2Src, Vector2.Zero);
        engine.Graph.AddNode(mixer, Vector2.Zero);
        engine.Graph.AddNode(auxFx, Vector2.Zero);
        engine.Graph.AddNode(spk, Vector2.Zero);

        engine.Graph.AddCable(1, 0, 3, 0); // Ch1 In
        engine.Graph.AddCable(2, 0, 3, 1); // Ch2 In
        // Shared Aux A Send -> FX -> Aux A Return (deterministic 1-block feedback bus!)
        engine.Graph.AddCable(3, StudioMixer8ChModule.OutAuxASend, 4, GainPanModule.InAudio);
        engine.Graph.AddCable(4, GainPanModule.OutAudio, 3, StudioMixer8ChModule.InAuxAReturn);
        engine.Graph.AddCable(3, StudioMixer8ChModule.OutMaster, 5, SpeakerOutModule.InAudio);
        engine.RebuildGraph();

        float[] buf = new float[bs * 2];
        for (int b = 0; b < 20; b++) engine.ProcessBlockInterleaved(buf);

        Assert.True(mixer.GetChannelPeak(0) > 0.25f);
        Assert.True(mixer.GetChannelPeak(1) > 0.25f);
        Assert.True(mixer.LiveAuxAPeak > 0.12f);
        Assert.True(spk.MeterPeakLeft > 0.35f);

        // Solo Ch2 -> Ch1 drops out of both Master and Aux A Send!
        mixer.SetParameter(StudioMixer8ChModule.ChSoloParam(1), 1f);
        for (int b = 0; b < 40; b++) engine.ProcessBlockInterleaved(buf);
        Assert.True(mixer.GetChannelPeak(1) > 0.25f);
        Assert.True(mixer.GetChannelPeak(0) < 0.02f);
        Assert.True(mixer.LiveAuxAPeak < 0.02f);

        // Mute Ch2 while soloed -> full silence
        mixer.SetParameter(StudioMixer8ChModule.ChMuteParam(1), 1f);
        for (int b = 0; b < 40; b++) engine.ProcessBlockInterleaved(buf);
        Assert.True(spk.MeterPeakLeft < 0.01f);
    }

    [Fact]
    public void SceneMorphGlidesLogarithmicallyCrossfadesViaCvAndRoundTripsJson()
    {
        const int sr = 48000;
        const int bs = 256;
        using var engine = new AudioEngine(sr, bs);

        var svf = new SvfFilterModule(1);
        var echo = new EchoModule(2);
        var morph = new SceneMorphModule(3);
        var trig = new TriggerSource(4);

        engine.Graph.AddNode(svf, Vector2.Zero);
        engine.Graph.AddNode(echo, Vector2.Zero);
        engine.Graph.AddNode(morph, Vector2.Zero);
        engine.Graph.AddNode(trig, Vector2.Zero);
        engine.Graph.AddCable(4, 0, 3, SceneMorphModule.InNextSceneTrig);
        engine.RebuildGraph();

        // Store Scene A: 200 Hz filter, 0.10 echo mix
        svf.SetParameter(SvfFilterModule.ParamCutoffHz, 200f);
        echo.SetParameter(EchoModule.ParamMix, 0.10f);
        svf.Bypassed = false;
        Assert.True(morph.StoreScene(0, "Clean"));

        // Store Scene B: 3200 Hz filter, 0.90 echo mix
        svf.SetParameter(SvfFilterModule.ParamCutoffHz, 3200f);
        echo.SetParameter(EchoModule.ParamMix, 0.90f);
        svf.Bypassed = true;
        Assert.True(morph.StoreScene(1, "Dub"));

        // Linear A <-> B crossfade at 0.5 -> geometric midpoint sqrt(200 * 3200) = 800 Hz!
        morph.SetParameter(SceneMorphModule.ParamMorphCurve, (float)SceneMorphCurve.Linear);
        morph.SetParameter(SceneMorphModule.ParamSceneA, 0f);
        morph.SetParameter(SceneMorphModule.ParamSceneB, 1f);
        morph.SetParameter(SceneMorphModule.ParamMorphAb, 0.5f);

        float[] buf = new float[bs * 2];
        engine.ProcessBlockInterleaved(buf);

        Assert.InRange(svf.GetParameter(SvfFilterModule.ParamCutoffHz), 795f, 805f);
        Assert.InRange(echo.GetParameter(EchoModule.ParamMix), 0.49f, 0.51f);

        // Manual knob freedom check: while Morph A <-> B is stationary, manual user tweak sticks!
        echo.SetParameter(EchoModule.ParamMix, 0.33f);
        engine.ProcessBlockInterleaved(buf);
        Assert.InRange(echo.GetParameter(EchoModule.ParamMix), 0.32f, 0.34f);

        // Timed glide recall back to Scene A over ~60 ms
        morph.SetParameter(SceneMorphModule.ParamMorphTimeMs, 60f);
        Assert.True(morph.RecallScene(0));
        for (int b = 0; b < 20; b++) engine.ProcessBlockInterleaved(buf); // ~106 ms
        Assert.False(morph.IsRecallMorphing);
        Assert.InRange(svf.GetParameter(SvfFilterModule.ParamCutoffHz), 198f, 202f);
        Assert.False(svf.Bypassed);

        // Audio-thread lock-free Next Scene Trigger advances from Scene A (0) -> Scene B (1)!
        morph.SetParameter(SceneMorphModule.ParamMorphTimeMs, 0f);
        trig.FireNextBlock = true;
        engine.ProcessBlockInterleaved(buf);
        Assert.Equal(1, morph.ActiveSceneIndex);
        Assert.InRange(svf.GetParameter(SvfFilterModule.ParamCutoffHz), 3190f, 3210f);
        Assert.True(svf.Bypassed);

        // JSON serialization round-trip preserves stored scenes!
        string json = PatchSerializer.Serialize(engine.Graph, sr, bs);
        ModuleRegistry reg = DefaultModuleRegistry.Create();
        using PatchGraph reloaded = PatchSerializer.Deserialize(json, reg, out _, out _);
        SceneMorphModule? reloadedMorph = reloaded.Nodes.Select(n => n.Module).OfType<SceneMorphModule>().FirstOrDefault();
        Assert.NotNull(reloadedMorph);
        Assert.Equal(2, reloadedMorph.StoredSceneCount);
        Assert.Equal("Clean", reloadedMorph.GetSceneName(0));
        Assert.Equal("Dub", reloadedMorph.GetSceneName(1));
    }

    [Fact]
    public void PlaylistDeckQueuesFolderPlaysWithVarispeedAndKeyLockAndSerializesJson()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"gmar_pl_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string wav1 = Path.Combine(tempDir, "01_song_a.wav");
            string wav2 = Path.Combine(tempDir, "02_song_b.wav");
            WriteTestStereoWav(wav1, 440.0, durationSec: 0.45);
            WriteTestStereoWav(wav2, 660.0, durationSec: 0.45);

            const int sr = 48000;
            const int bs = 256;
            using var engine = new AudioEngine(sr, bs);
            var deck = new PlaylistDeckModule(1);
            var spk = new SpeakerOutModule(2);
            engine.Graph.AddNode(deck, Vector2.Zero);
            engine.Graph.AddNode(spk, Vector2.Zero);
            engine.Graph.AddCable(1, PlaylistDeckModule.OutAudio, 2, SpeakerOutModule.InAudio);
            engine.RebuildGraph();

            int added = deck.AddFolder(tempDir, includeSubdirectories: false, autoPlayIfEmpty: true);
            Assert.Equal(2, added);
            Assert.Equal(2, deck.TrackCount);
            Assert.Equal(0, deck.CurrentIndex);
            Assert.True(deck.IsPlaying);

            // Allow FFmpeg reader thread a short moment to push initial decoded frames, then pull at 1.25x with Key Lock!
            deck.SetParameter(PlaylistDeckModule.ParamSpeed, 1.25f);
            deck.SetParameter(PlaylistDeckModule.ParamKeyLock, 1f);
            float[] buf = new float[bs * 2];
            float peak = 0f;
            for (int attempt = 0; attempt < 25; attempt++)
            {
                engine.ProcessBlockInterleaved(buf);
                for (int i = 0; i < buf.Length; i++)
                {
                    Assert.True(float.IsFinite(buf[i]));
                    peak = MathF.Max(peak, MathF.Abs(buf[i]));
                }
                if (peak > 0.05f) break;
                Thread.Sleep(25);
            }

            Assert.True(peak > 0.05f, $"Expected decoded audio output from PlaylistDeck, got peak={peak:F4}");

            // Track navigation
            deck.NextTrack();
            Assert.Equal(1, deck.CurrentIndex);
            deck.PreviousTrack();
            Assert.Equal(0, deck.CurrentIndex);

            // JSON round-trip preserves track queue & selected index
            string json = PatchSerializer.Serialize(engine.Graph, sr, bs);
            ModuleRegistry reg = DefaultModuleRegistry.Create();
            using PatchGraph reloaded = PatchSerializer.Deserialize(json, reg, out _, out _);
            PlaylistDeckModule? reloadedDeck = reloaded.Nodes.Select(n => n.Module).OfType<PlaylistDeckModule>().FirstOrDefault();
            Assert.NotNull(reloadedDeck);
            Assert.Equal(2, reloadedDeck.TrackCount);
            Assert.Equal(0, reloadedDeck.CurrentIndex);

            deck.Stop();
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void WriteTestStereoWav(string path, double freqHz, double durationSec)
    {
        const int sr = 44100;
        const short channels = 2;
        const short bitsPerSample = 16;
        int frames = (int)(sr * durationSec);
        int dataBytes = frames * channels * (bitsPerSample / 8);

        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs);
        bw.Write("RIFF"u8);
        bw.Write(36 + dataBytes);
        bw.Write("WAVE"u8);
        bw.Write("fmt "u8);
        bw.Write(16);
        bw.Write((short)1); // PCM
        bw.Write(channels);
        bw.Write(sr);
        bw.Write(sr * channels * (bitsPerSample / 8));
        bw.Write((short)(channels * (bitsPerSample / 8)));
        bw.Write(bitsPerSample);
        bw.Write("data"u8);
        bw.Write(dataBytes);

        for (int i = 0; i < frames; i++)
        {
            short s = (short)(Math.Sin(2.0 * Math.PI * freqHz * i / sr) * 14000);
            bw.Write(s);
            bw.Write(s);
        }
    }
}
