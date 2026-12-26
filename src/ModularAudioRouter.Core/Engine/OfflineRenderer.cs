using ModularAudioRouter.Core.Media;
using ModularAudioRouter.Core.Serialization;

namespace ModularAudioRouter.Core.Engine;

public enum OfflineDurationMode
{
    AutoUntilFilesEndPlusTail,
    FixedDuration,
}

public sealed record OfflineRenderRequest(
    string PatchJson,
    int TargetDiskWriterNodeId,
    string OutputPath,
    OutputAudioFormat Format,
    int SampleRate = AudioConstants.DefaultSampleRate,
    int BlockSize = AudioConstants.DefaultBlockSize,
    int BitrateKbps = 320,
    OfflineDurationMode DurationMode = OfflineDurationMode.AutoUntilFilesEndPlusTail,
    double FixedDurationSeconds = 10.0,
    double TailSeconds = 3.0,
    double MaxSafetyDurationSeconds = 3600.0,
    bool AppendTimestamp = false,
    DateTime? TimestampOverride = null);

public sealed record OfflineRenderProgress(
    double RenderedSeconds,
    double? EstimatedTotalSeconds,
    float Fraction,
    string StatusText);

public sealed record OfflineRenderResult(
    bool Succeeded,
    bool Cancelled,
    string OutputPath,
    double RenderedSeconds,
    long RenderedFrames,
    string? ErrorMessage);

/// <summary>
/// Renders any patch faster-than-realtime on a completely isolated cloned graph instance,
/// never interrupting live playback or live File Reader playheads.
/// </summary>
public static class OfflineRenderer
{
    public static OfflineRenderResult Render(
        OfflineRenderRequest request,
        ModuleRegistry registry,
        IProgress<OfflineRenderProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(registry);

        if (string.IsNullOrWhiteSpace(request.OutputPath))
        {
            return new OfflineRenderResult(false, false, string.Empty, 0, 0, "Output path is required.");
        }

        using PatchGraph clonedGraph = PatchSerializer.Deserialize(request.PatchJson, registry, out _, out _);

        // Locate target DiskWriter sink
        IOfflineDiskSinkModule? diskSink = null;
        if (request.TargetDiskWriterNodeId > 0)
        {
            diskSink = clonedGraph.FindNode(request.TargetDiskWriterNodeId)?.Module as IOfflineDiskSinkModule;
        }
        diskSink ??= clonedGraph.Nodes
            .Select(n => n.Module)
            .OfType<IOfflineDiskSinkModule>()
            .FirstOrDefault();

        if (diskSink is null)
        {
            return new OfflineRenderResult(false, false, request.OutputPath, 0, 0, "No Disk Writer module exists in the patch.");
        }

        string resolvedOutputPath = request.AppendTimestamp
            ? Modules.DiskWriterModule.AppendTimestampToPath(request.OutputPath, request.TimestampOverride ?? DateTime.Now)
            : request.OutputPath;

        var feedbackPool = new FeedbackBufferPool(request.BlockSize);
        CompiledGraph compiled = GraphCompiler.Compile(clonedGraph, request.SampleRate, request.BlockSize, feedbackPool);

        var activeSources = compiled.FileSources.Where(s => s.HasActiveMediaForOffline).ToList();
        double? estimatedTotalSec = null;

        if (request.DurationMode == OfflineDurationMode.FixedDuration)
        {
            estimatedTotalSec = Math.Max(0.1, request.FixedDurationSeconds);
        }
        else if (activeSources.Count == 0)
        {
            // No file sources loaded — fall back cleanly to FixedDurationSeconds so pure synth patches render!
            estimatedTotalSec = Math.Max(0.1, request.FixedDurationSeconds);
        }
        else
        {
            double maxDur = 0.0;
            foreach (PatchNode node in clonedGraph.Nodes)
            {
                if (node.Module is Modules.FileReaderModule fr && fr.HasActiveMediaForOffline)
                {
                    maxDur = Math.Max(maxDur, fr.DurationSeconds);
                }
            }
            if (maxDur > 0.0)
            {
                estimatedTotalSec = maxDur + Math.Max(0.0, request.TailSeconds);
            }
        }

        long renderedFrames = 0;
        long tailFramesRemaining = (long)Math.Round(Math.Max(0.0, request.TailSeconds) * request.SampleRate);
        long maxFrames = (long)Math.Round(Math.Max(1.0, request.MaxSafetyDurationSeconds) * request.SampleRate);
        long fixedTargetFrames = (long)Math.Round(Math.Max(0.1, request.FixedDurationSeconds) * request.SampleRate);

        bool useAutoEof = request.DurationMode == OfflineDurationMode.AutoUntilFilesEndPlusTail && activeSources.Count > 0;
        bool inTailPhase = false;
        bool captureStarted = false;

        try
        {
            foreach (IOfflineFileSourceModule src in activeSources)
            {
                src.BeginOfflinePlayback();
            }

            diskSink.BeginOfflineCapture(resolvedOutputPath, request.Format, request.SampleRate, request.BitrateKbps);
            captureStarted = true;

            float[] masterL = new float[request.BlockSize];
            float[] masterR = new float[request.BlockSize];
            int blocksSinceReport = 0;

            while (renderedFrames < maxFrames)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return new OfflineRenderResult(
                        Succeeded: false,
                        Cancelled: true,
                        OutputPath: resolvedOutputPath,
                        RenderedSeconds: (double)renderedFrames / request.SampleRate,
                        RenderedFrames: renderedFrames,
                        ErrorMessage: "Cancelled by user.");
                }

                compiled.ProcessBlock(masterL, masterR, isOfflineRender: true);
                renderedFrames += request.BlockSize;

                if (++blocksSinceReport >= 32)
                {
                    blocksSinceReport = 0;
                    double renderedSec = (double)renderedFrames / request.SampleRate;
                    float frac = estimatedTotalSec is > 0 ? Math.Clamp((float)(renderedSec / estimatedTotalSec.Value), 0f, 0.99f) : 0f;
                    string status = inTailPhase ? "Rendering reverb/echo tail..." : "Rendering audio...";
                    progress?.Report(new OfflineRenderProgress(renderedSec, estimatedTotalSec, frac, status));
                }

                if (useAutoEof)
                {
                    if (!inTailPhase)
                    {
                        bool allEnded = true;
                        for (int i = 0; i < activeSources.Count; i++)
                        {
                            if (!activeSources[i].OfflineEndOfStream)
                            {
                                allEnded = false;
                                break;
                            }
                        }

                        if (allEnded)
                        {
                            inTailPhase = true;
                        }
                    }

                    if (inTailPhase)
                    {
                        tailFramesRemaining -= request.BlockSize;
                        if (tailFramesRemaining <= 0)
                        {
                            break;
                        }
                    }
                }
                else
                {
                    if (renderedFrames >= fixedTargetFrames)
                    {
                        break;
                    }
                }
            }

            diskSink.EndOfflineCapture();
            captureStarted = false;

            double finalSeconds = (double)renderedFrames / request.SampleRate;
            string? diskError = (diskSink as Modules.DiskWriterModule)?.StatusError;
            if (!string.IsNullOrEmpty(diskError))
            {
                return new OfflineRenderResult(false, false, resolvedOutputPath, finalSeconds, renderedFrames, diskError);
            }

            progress?.Report(new OfflineRenderProgress(finalSeconds, finalSeconds, 1f, "Complete"));
            return new OfflineRenderResult(true, false, resolvedOutputPath, finalSeconds, renderedFrames, null);
        }
        catch (Exception ex)
        {
            return new OfflineRenderResult(
                false,
                cancellationToken.IsCancellationRequested,
                resolvedOutputPath,
                (double)renderedFrames / request.SampleRate,
                renderedFrames,
                ex.Message);
        }
        finally
        {
            if (captureStarted)
            {
                try { diskSink.EndOfflineCapture(); } catch { }
            }

            foreach (IOfflineFileSourceModule src in activeSources)
            {
                try { src.EndOfflinePlayback(); } catch { }
            }
        }
    }
}
