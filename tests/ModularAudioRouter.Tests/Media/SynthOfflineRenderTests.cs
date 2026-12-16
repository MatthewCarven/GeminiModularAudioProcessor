using System.Numerics;
using ModularAudioRouter.Core.Engine;
using ModularAudioRouter.Core.Media;
using ModularAudioRouter.Core.Modules;
using ModularAudioRouter.Core.Serialization;

namespace ModularAudioRouter.Tests.Media;

public sealed class SynthOfflineRenderTests : IDisposable
{
    private readonly string _tempDir;

    public SynthOfflineRenderTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ModularAudioRouterSynth_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch { }
    }

    [Fact]
    public void FullSynthChainLfoOscEqEchoReverbRendersOfflineToValidWav()
    {
        ModuleRegistry registry = DefaultModuleRegistry.Create();
        using var graph = new PatchGraph();

        var lfo = (LfoModule)registry.Create("lfo", 1);
        lfo.SetParameter(LfoModule.ParamRateHz, 3.0f);
        lfo.SetParameter(LfoModule.ParamDepth, 0.5f);

        var osc = (OscillatorModule)registry.Create("oscillator", 2);
        osc.SetParameter(OscillatorModule.ParamWaveform, (float)OscillatorWaveform.Saw);
        osc.SetParameter(OscillatorModule.ParamFreqHz, 220f);
        osc.SetParameter(OscillatorModule.ParamPitchCvDepth, 0.5f);
        osc.SetParameter(OscillatorModule.ParamLevel, 0.4f);

        var eq = (EqualizerModule)registry.Create("equalizer", 3);
        eq.SetParameter(EqualizerModule.BandGainParam(2), 6f);

        var echo = (EchoModule)registry.Create("echo", 4);
        var reverb = (ReverbModule)registry.Create("reverb", 5);
        var writer = (DiskWriterModule)registry.Create("disk_writer", 6);

        graph.AddNode(lfo, new Vector2(0, 0));
        graph.AddNode(osc, new Vector2(220, 0));
        graph.AddNode(eq, new Vector2(440, 0));
        graph.AddNode(echo, new Vector2(660, 0));
        graph.AddNode(reverb, new Vector2(880, 0));
        graph.AddNode(writer, new Vector2(1100, 0));

        // LFO drives BOTH Oscillator Pitch CV AND EQ Spread CV!
        graph.AddCable(1, LfoModule.OutCv, 2, OscillatorModule.InPitchCv);
        graph.AddCable(1, LfoModule.OutCv, 3, EqualizerModule.InSpreadCv);
        graph.AddCable(2, OscillatorModule.OutAudio, 3, EqualizerModule.InAudio);
        graph.AddCable(3, EqualizerModule.OutAudio, 4, EchoModule.InAudio);
        graph.AddCable(4, EchoModule.OutAudio, 5, ReverbModule.InAudio);
        graph.AddCable(5, ReverbModule.OutAudio, 6, DiskWriterModule.InAudio);

        string outWav = Path.Combine(_tempDir, "synth_chain.wav");
        string json = PatchSerializer.Serialize(graph);

        var request = new OfflineRenderRequest(
            PatchJson: json,
            TargetDiskWriterNodeId: 6,
            OutputPath: outWav,
            Format: OutputAudioFormat.Wav24,
            SampleRate: 48000,
            BlockSize: 256,
            DurationMode: OfflineDurationMode.FixedDuration,
            FixedDurationSeconds: 1.5);

        OfflineRenderResult result = OfflineRenderer.Render(request, registry);

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.True(File.Exists(outWav));

        MediaProbeResult probe = FfmpegMediaProbe.Probe(outWav);
        Assert.Single(probe.AudioStreams);
        Assert.InRange(probe.DurationSeconds, 1.45, 1.55);
    }
}
