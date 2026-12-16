using System.Numerics;
using ModularAudioRouter.Core.Engine;
using ModularAudioRouter.Core.Media;
using ModularAudioRouter.Core.Modules;
using ModularAudioRouter.Core.Serialization;

namespace ModularAudioRouter.Tests.Media;

public sealed class OfflineRendererTests : IDisposable
{
    private readonly string _tempDir;

    public OfflineRendererTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ModularAudioRouterOffline_{Guid.NewGuid():N}");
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
    public void OfflineRenderDecodesMp4AndWritesFlacWithConfiguredTail()
    {
        string inputMp4 = Path.Combine(_tempDir, "input.mp4");
        string outputFlac = Path.Combine(_tempDir, "rendered.flac");
        FfmpegIntegrationTests.GenerateTestMp4WithVideoAndAudio(inputMp4, durationSeconds: 0.75, freqHz: 330);

        var registry = new ModuleRegistry();
        registry.Register(new ModuleRegistration("file_reader", "File Reader", ModuleCategory.Input, "", id => new FileReaderModule(id)));
        registry.Register(new ModuleRegistration("disk_writer", "Disk Writer", ModuleCategory.Output, "", id => new DiskWriterModule(id)));

        using var graph = new PatchGraph();
        var reader = new FileReaderModule(1);
        Assert.True(reader.LoadFile(inputMp4));
        var writer = new DiskWriterModule(2);

        graph.AddNode(reader, new Vector2(0, 0));
        graph.AddNode(writer, new Vector2(300, 0));
        graph.AddCable(1, FileReaderModule.OutAudio, 2, DiskWriterModule.InAudio);

        string json = PatchSerializer.Serialize(graph);
        var req = new OfflineRenderRequest(
            PatchJson: json,
            TargetDiskWriterNodeId: 2,
            OutputPath: outputFlac,
            Format: OutputAudioFormat.Flac,
            SampleRate: 48000,
            BlockSize: 256,
            DurationMode: OfflineDurationMode.AutoUntilFilesEndPlusTail,
            TailSeconds: 0.5);

        OfflineRenderResult result = OfflineRenderer.Render(req, registry);

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.False(result.Cancelled);
        Assert.True(File.Exists(outputFlac));
        Assert.InRange(result.RenderedSeconds, 1.15, 1.45); // ~0.75s audio + 0.5s tail

        MediaProbeResult outProbe = FfmpegMediaProbe.Probe(outputFlac);
        Assert.Single(outProbe.AudioStreams);
        Assert.InRange(outProbe.DurationSeconds, 1.15, 1.45);
    }
}
