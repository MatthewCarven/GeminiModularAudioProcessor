using System.Numerics;
using ModularAudioRouter.Audio.Windows;
using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;
using ModularAudioRouter.Core.Media;
using ModularAudioRouter.Core.Modules;
using ModularAudioRouter.Core.Serialization;
using ModularAudioRouter.Tests.Media;

namespace ModularAudioRouter.Tests.Dsp;

public sealed class Milestone6Tests : IDisposable
{
    private readonly string _tempDir;

    public Milestone6Tests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ModularAudioRouterM6_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    [Fact]
    public void Radix2FftDetectsExact440HzA4PeakAndMagnitude()
    {
        const int n = SpectrumAnalyzerModule.FftSize;
        const int sr = 48000;

        float[] time = new float[n];
        float[] hann = new float[n];
        float[] re = new float[n];
        float[] im = new float[n];
        float[] magDb = new float[n / 2];

        Radix2Fft.ComputeHannWindow(hann);
        for (int i = 0; i < n; i++)
        {
            time[i] = MathF.Sin(2f * MathF.PI * 440f * i / sr); // 0 dBFS full-scale sine
        }

        float peakHz = Radix2Fft.ComputeMagnitudeDb(time, hann, re, im, magDb, sr, out float peakDb);
        Assert.InRange(peakHz, 438.0f, 442.0f);
        Assert.InRange(peakDb, -1.5f, 1.5f);
        Assert.Contains("A4", Radix2Fft.FormatFrequencyWithNote(peakHz));
    }

    [Fact]
    public void KeyboardCvSupportsLastNotePriorityPitchBendAndModWheel()
    {
        using var engine = new AudioEngine(48000, 128);
        var kbd = new KeyboardCvModule(1);
        var scope = new MeterScopeModule(2);

        engine.Graph.AddNode(kbd, Vector2.Zero);
        engine.Graph.AddNode(scope, Vector2.Zero);
        engine.Graph.AddCable(1, KeyboardCvModule.OutPitchCv, 2, MeterScopeModule.InCv);
        engine.RebuildGraph();

        float[] dummy = new float[256];

        // Press C4 (MIDI 60 -> 0.0V)
        kbd.NoteOn(60, 0.9f);
        engine.ProcessBlockInterleaved(dummy);
        Assert.True(kbd.IsGateHigh);
        Assert.Equal(0.0f, scope.MeterCv, precision: 4);

        // Press A4 (MIDI 69 -> +9/12 = +0.75V) while holding C4
        kbd.NoteOn(69, 0.8f);
        engine.ProcessBlockInterleaved(dummy);
        Assert.Equal(0.75f, scope.MeterCv, precision: 4);

        // Release A4 -> monophonic last-note priority returns to C4 with Gate still ON!
        kbd.NoteOff(69);
        engine.ProcessBlockInterleaved(dummy);
        Assert.True(kbd.IsGateHigh);
        Assert.Equal(0.0f, scope.MeterCv, precision: 4);

        // Pitch bend +1.0 with default 2-semitone range => +2/12 V
        kbd.SetPitchBend(1.0f);
        engine.ProcessBlockInterleaved(dummy);
        Assert.Equal(2f / 12f, scope.MeterCv, precision: 4);

        // Release C4 -> Gate OFF
        kbd.NoteOff(60);
        engine.ProcessBlockInterleaved(dummy);
        Assert.False(kbd.IsGateHigh);

        // MIDI device enumeration never throws
        Assert.NotNull(MidiInputManager.GetMidiInputDevices());
    }

    [Fact]
    public void CableJunctionBranchingRoundTripsJsonAndDetachesWhenTrunkDeleted()
    {
        ModuleRegistry reg = DefaultModuleRegistry.Create();
        using var graph = new PatchGraph();
        graph.AddNode(reg.Create("oscillator", 1), Vector2.Zero);
        graph.AddNode(reg.Create("speaker_out", 2), new Vector2(300, 0));
        graph.AddNode(reg.Create("disk_writer", 3), new Vector2(300, 200));

        PatchCable trunk = graph.AddCable(1, 0, 2, 0)!;
        trunk.BendPoints.Add(new Vector2(150, 50));

        PatchCable branch = graph.AddCable(1, 0, 3, 0)!;
        branch.TrunkLinkId = trunk.Id;
        branch.TrunkPointIndex = 0;

        string json = PatchSerializer.Serialize(graph);
        using PatchGraph restored = PatchSerializer.Deserialize(json, reg, out _, out _);

        PatchCable rBranch = restored.FindCable(branch.Id)!;
        Assert.Equal(trunk.Id, rBranch.TrunkLinkId);
        Assert.Equal(0, rBranch.TrunkPointIndex);

        // Deleting trunk cleanly detaches branch into a normal standalone cable
        Assert.True(restored.RemoveCable(trunk.Id));
        Assert.Null(restored.FindCable(branch.Id)!.TrunkLinkId);
    }

    [Fact]
    public void BatchFolderRendererProcessesMultipleVideoFilesThroughPatchToFlac()
    {
        string inDir = Path.Combine(_tempDir, "in");
        string outDir = Path.Combine(_tempDir, "out");
        Directory.CreateDirectory(inDir);

        FfmpegIntegrationTests.GenerateTestMp4WithVideoAndAudio(Path.Combine(inDir, "clip_a.mp4"), 0.5, 330);
        FfmpegIntegrationTests.GenerateTestMp4WithVideoAndAudio(Path.Combine(inDir, "clip_b.mp4"), 0.5, 660);

        ModuleRegistry reg = DefaultModuleRegistry.Create();
        using var graph = new PatchGraph();
        graph.AddNode(reg.Create("file_reader", 1), Vector2.Zero);
        graph.AddNode(reg.Create("equalizer", 2), new Vector2(250, 0));
        graph.AddNode(reg.Create("disk_writer", 3), new Vector2(500, 0));
        graph.AddCable(1, FileReaderModule.OutAudio, 2, EqualizerModule.InAudio);
        graph.AddCable(2, EqualizerModule.OutAudio, 3, DiskWriterModule.InAudio);

        var req = new BatchFolderRenderRequest(
            PatchJson: PatchSerializer.Serialize(graph),
            InputDirectory: inDir,
            OutputDirectory: outDir,
            OutputFormat: OutputAudioFormat.Flac,
            TailSeconds: 0.25);

        BatchFolderRenderResult result = BatchFolderRenderer.RenderFolder(req, reg);
        Assert.Equal(2, result.TotalFiles);
        Assert.Equal(2, result.SucceededCount);
        Assert.Equal(0, result.FailedCount);
        Assert.False(result.Cancelled);

        Assert.True(File.Exists(Path.Combine(outDir, "clip_a.flac")));
        Assert.True(File.Exists(Path.Combine(outDir, "clip_b.flac")));
        Assert.Single(FfmpegMediaProbe.Probe(Path.Combine(outDir, "clip_a.flac")).AudioStreams);
        Assert.Single(FfmpegMediaProbe.Probe(Path.Combine(outDir, "clip_b.flac")).AudioStreams);
    }
}
