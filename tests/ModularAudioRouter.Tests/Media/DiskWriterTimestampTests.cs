using System.Numerics;
using ModularAudioRouter.Core.Engine;
using ModularAudioRouter.Core.Media;
using ModularAudioRouter.Core.Modules;
using ModularAudioRouter.Core.Serialization;

namespace ModularAudioRouter.Tests.Media;

public sealed class DiskWriterTimestampTests : IDisposable
{
    private readonly string _tempDir;

    public DiskWriterTimestampTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ModularAudioRouterTimestamp_{Guid.NewGuid():N}");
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
    public void AppendTimestampToPathFormatsYyyyMmDdHhMmBeforeExtension()
    {
        var stamp = new DateTime(2026, 1, 5, 7, 3, 49);
        string input = Path.Combine(_tempDir, "modular_recording.wav");

        string result = DiskWriterModule.AppendTimestampToPath(input, stamp);

        Assert.Equal(Path.Combine(_tempDir, "modular_recording 2026-01-05 07-03.wav"), result);
    }

    [Fact]
    public void AppendTimestampToPathHandlesMultiDotNoDirectoryNoExtensionAndEmpty()
    {
        var stamp = new DateTime(2026, 12, 25, 23, 59, 0);

        Assert.Equal(
            Path.Combine(_tempDir, "my.cool.mix 2026-12-25 23-59.flac"),
            DiskWriterModule.AppendTimestampToPath(Path.Combine(_tempDir, "my.cool.mix.flac"), stamp));

        Assert.Equal(
            "session 2026-12-25 23-59.mp3",
            DiskWriterModule.AppendTimestampToPath("session.mp3", stamp));

        Assert.Equal(
            Path.Combine(_tempDir, "raw_take 2026-12-25 23-59"),
            DiskWriterModule.AppendTimestampToPath(Path.Combine(_tempDir, "raw_take"), stamp));

        Assert.Equal(string.Empty, DiskWriterModule.AppendTimestampToPath("   ", stamp));
    }

    [Fact]
    public void ResolveOutputPathDefaultsToEnabledAndPreservesBaseOutputPath()
    {
        var stamp = new DateTime(2026, 12, 25, 10, 55, 12);
        string basePath = Path.Combine(_tempDir, "take.wav");

        using var writer = new DiskWriterModule(1) { OutputPath = basePath };

        Assert.True(writer.AppendTimestamp);
        Assert.Equal(Path.Combine(_tempDir, "take 2026-12-25 10-55.wav"), writer.ResolveOutputPath(stamp));
        Assert.Equal(basePath, writer.OutputPath);

        writer.AppendTimestamp = false;
        Assert.Equal(basePath, writer.ResolveOutputPath(stamp));
    }

    [Fact]
    public void PatchSerializationRoundTripsAppendTimestampFlag()
    {
        ModuleRegistry registry = DefaultModuleRegistry.Create();
        using var graph = new PatchGraph();
        var writerOn = (DiskWriterModule)registry.Create("disk_writer", 1);
        writerOn.OutputPath = Path.Combine(_tempDir, "jam.flac");
        writerOn.Format = OutputAudioFormat.Flac;
        writerOn.AppendTimestamp = true;
        graph.AddNode(writerOn, Vector2.Zero);

        var writerOff = (DiskWriterModule)registry.Create("disk_writer", 2);
        writerOff.OutputPath = Path.Combine(_tempDir, "plain.wav");
        writerOff.AppendTimestamp = false;
        graph.AddNode(writerOff, new Vector2(200, 0));

        string json = PatchSerializer.Serialize(graph);
        using PatchGraph restored = PatchSerializer.Deserialize(json, registry, out _, out _);

        var restoredOn = Assert.IsType<DiskWriterModule>(restored.FindNode(1)!.Module);
        Assert.True(restoredOn.AppendTimestamp);
        Assert.Equal(writerOn.OutputPath, restoredOn.OutputPath);
        Assert.Equal(OutputAudioFormat.Flac, restoredOn.Format);

        var restoredOff = Assert.IsType<DiskWriterModule>(restored.FindNode(2)!.Module);
        Assert.False(restoredOff.AppendTimestamp);
        Assert.Equal(writerOff.OutputPath, restoredOff.OutputPath);
    }

    [Fact]
    public void LiveRecordingWritesDistinctTimestampedFilesWithoutMutatingBasePath()
    {
        string basePath = Path.Combine(_tempDir, "live_take.wav");
        var firstTime = new DateTime(2026, 12, 25, 10, 55, 0);
        var secondTime = new DateTime(2026, 12, 25, 10, 56, 0);

        ModuleRegistry registry = DefaultModuleRegistry.Create();
        using var graph = new PatchGraph();
        var osc = (OscillatorModule)registry.Create("oscillator", 1);
        osc.SetParameter(OscillatorModule.ParamLevel, 0.25f);
        var writer = (DiskWriterModule)registry.Create("disk_writer", 2);
        writer.OutputPath = basePath;
        writer.Format = OutputAudioFormat.Wav24;
        writer.AppendTimestamp = true;

        graph.AddNode(osc, Vector2.Zero);
        graph.AddNode(writer, new Vector2(200, 0));
        graph.AddCable(1, OscillatorModule.OutAudio, 2, DiskWriterModule.InAudio);

        var feedbackPool = new FeedbackBufferPool(256);
        CompiledGraph compiled = GraphCompiler.Compile(graph, 48000, 256, feedbackPool);
        float[] masterL = new float[256];
        float[] masterR = new float[256];

        Assert.True(writer.StartLiveRecording(firstTime), writer.StatusError);
        for (int i = 0; i < 40; i++)
        {
            compiled.ProcessBlock(masterL, masterR, isOfflineRender: false);
        }
        writer.StopLiveRecording();

        string expectedFirst = Path.Combine(_tempDir, "live_take 2026-12-25 10-55.wav");
        Assert.Equal(expectedFirst, writer.LastOutputPath);
        Assert.Equal(basePath, writer.OutputPath);
        Assert.True(File.Exists(expectedFirst));

        Assert.True(writer.StartLiveRecording(secondTime), writer.StatusError);
        for (int i = 0; i < 40; i++)
        {
            compiled.ProcessBlock(masterL, masterR, isOfflineRender: false);
        }
        writer.StopLiveRecording();

        string expectedSecond = Path.Combine(_tempDir, "live_take 2026-12-25 10-56.wav");
        Assert.Equal(expectedSecond, writer.LastOutputPath);
        Assert.Equal(basePath, writer.OutputPath);
        Assert.True(File.Exists(expectedSecond));
        Assert.False(File.Exists(basePath));
    }

    [Fact]
    public void OfflineRendererAppendsTimestampWhenRequested()
    {
        ModuleRegistry registry = DefaultModuleRegistry.Create();
        using var graph = new PatchGraph();
        var osc = (OscillatorModule)registry.Create("oscillator", 1);
        var writer = (DiskWriterModule)registry.Create("disk_writer", 2);

        graph.AddNode(osc, Vector2.Zero);
        graph.AddNode(writer, new Vector2(200, 0));
        graph.AddCable(1, OscillatorModule.OutAudio, 2, DiskWriterModule.InAudio);

        string json = PatchSerializer.Serialize(graph);
        string baseOut = Path.Combine(_tempDir, "offline_mix.wav");
        var stamp = new DateTime(2026, 12, 25, 11, 5, 0);

        var stampedReq = new OfflineRenderRequest(
            PatchJson: json,
            TargetDiskWriterNodeId: 2,
            OutputPath: baseOut,
            Format: OutputAudioFormat.Wav24,
            SampleRate: 48000,
            BlockSize: 256,
            DurationMode: OfflineDurationMode.FixedDuration,
            FixedDurationSeconds: 0.25,
            AppendTimestamp: true,
            TimestampOverride: stamp);

        OfflineRenderResult stampedResult = OfflineRenderer.Render(stampedReq, registry);
        string expectedStamped = Path.Combine(_tempDir, "offline_mix 2026-12-25 11-05.wav");
        Assert.True(stampedResult.Succeeded, stampedResult.ErrorMessage);
        Assert.Equal(expectedStamped, stampedResult.OutputPath);
        Assert.True(File.Exists(expectedStamped));

        var untimestampedReq = stampedReq with { AppendTimestamp = false };
        OfflineRenderResult untimestampedResult = OfflineRenderer.Render(untimestampedReq, registry);
        Assert.True(untimestampedResult.Succeeded, untimestampedResult.ErrorMessage);
        Assert.Equal(baseOut, untimestampedResult.OutputPath);
        Assert.True(File.Exists(baseOut));
    }
}
