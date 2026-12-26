using System.Globalization;
using System.Text;
using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Media;
using ModularAudioRouter.Core.Modules;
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
    DateTime? TimestampOverride = null,
    LufsNormalizationOptions? LufsNormalization = null,
    bool RemuxIntoSourceVideo = false,
    string? SourceVideoPathOverride = null,
    bool RenderMultiTrackStems = false,
    string? StemOutputDirectory = null,
    string? StemSessionPrefix = null);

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
    string? ErrorMessage,
    IReadOnlyList<string>? OutputPaths = null,
    LoudnessMeasurement? Loudness = null,
    bool VideoRemuxed = false);

/// <summary>
/// Renders any patch faster-than-realtime on a completely isolated cloned graph instance,
/// supporting:
/// - Single Disk Writer export (WAV/FLAC/MP3/OGG/Opus/M4A)
/// - Two-pass ITU-R BS.1770-4 Auto-LUFS Loudness Mastering + True-Peak brickwall limiting
/// - Lossless Video Audio-Remux (<c>-c:v copy</c>) back into the source MP4/MKV/MOV/WEBM
/// - Sample-locked Multi-Track Synchronized Stem export (6-Track Stem Writer or all Disk Writers).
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

        using PatchGraph clonedGraph = PatchSerializer.Deserialize(request.PatchJson, registry, out _, out _);

        // Determine if this render targets a 6-Track Stem Writer or Multi-Track all Disk Writers
        StemWriterModule? targetStemWriter = null;
        if (request.TargetDiskWriterNodeId > 0)
        {
            targetStemWriter = clonedGraph.FindNode(request.TargetDiskWriterNodeId)?.Module as StemWriterModule;
        }
        if (targetStemWriter is null && request.RenderMultiTrackStems)
        {
            targetStemWriter = clonedGraph.Nodes
                .Select(n => n.Module)
                .OfType<StemWriterModule>()
                .FirstOrDefault();
        }

        if (targetStemWriter is not null)
        {
            return RenderStemWriter(request, clonedGraph, targetStemWriter, progress, cancellationToken);
        }

        if (request.RenderMultiTrackStems)
        {
            List<PatchNode> allDiskNodes = clonedGraph.Nodes
                .Where(n => n.Module is DiskWriterModule)
                .ToList();
            if (allDiskNodes.Count > 0)
            {
                return RenderMultipleDiskWriters(request, clonedGraph, allDiskNodes, progress, cancellationToken);
            }
            return new OfflineRenderResult(false, false, request.OutputPath, 0, 0,
                "No 6-Track Stem Writer or Disk Writer modules exist in the patch.");
        }

        return RenderSingleDiskWriter(request, clonedGraph, progress, cancellationToken);
    }

    private static OfflineRenderResult RenderSingleDiskWriter(
        OfflineRenderRequest request,
        PatchGraph clonedGraph,
        IProgress<OfflineRenderProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.OutputPath))
        {
            return new OfflineRenderResult(false, false, string.Empty, 0, 0, "Output path is required.");
        }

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

        DateTime timestamp = request.TimestampOverride ?? DateTime.Now;
        bool lufsEnabled = request.LufsNormalization is { Enabled: true };

        // Resolve lossless video remux target if requested
        string? sourceVideoPath = null;
        bool remuxVideo = false;
        if (request.RemuxIntoSourceVideo)
        {
            sourceVideoPath = ResolveSourceVideoPath(clonedGraph, request.SourceVideoPathOverride);
            if (string.IsNullOrWhiteSpace(sourceVideoPath) || !File.Exists(sourceVideoPath))
            {
                return new OfflineRenderResult(false, false, request.OutputPath, 0, 0,
                    "Video Remux requested, but no source video file was found in any File Reader node.");
            }
            remuxVideo = true;
        }

        string baseOutPath = request.OutputPath;
        if (remuxVideo && !FfmpegVideoRemuxer.IsVideoContainerPath(baseOutPath))
        {
            baseOutPath = Path.ChangeExtension(baseOutPath, Path.GetExtension(sourceVideoPath!));
        }

        string resolvedOutputPath = request.AppendTimestamp
            ? DiskWriterModule.AppendTimestampToPath(baseOutPath, timestamp)
            : baseOutPath;

        var feedbackPool = new FeedbackBufferPool(request.BlockSize);
        CompiledGraph compiled = GraphCompiler.Compile(clonedGraph, request.SampleRate, request.BlockSize, feedbackPool);
        var activeSources = compiled.FileSources.Where(s => s.HasActiveMediaForOffline).ToList();

        double? estimatedTotalSec = ComputeEstimatedDuration(request, clonedGraph, activeSources);
        bool useAutoEof = request.DurationMode == OfflineDurationMode.AutoUntilFilesEndPlusTail && activeSources.Count > 0;

        string? tempRawPcmPath = null;
        string? tempMuxAudioWavPath = null;
        FileStream? rawPcmStream = null;
        bool captureStarted = false;
        bool rawCaptureActive = false;
        long renderedFrames = 0;

        try
        {
            foreach (IOfflineFileSourceModule src in activeSources)
            {
                src.BeginOfflinePlayback();
            }

            if (lufsEnabled && diskSink is IOfflineRawPcmSinkModule rawSink)
            {
                tempRawPcmPath = Path.Combine(Path.GetTempPath(), $"mar_lufs_{Guid.NewGuid():N}.f32");
                rawPcmStream = new FileStream(tempRawPcmPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536);
                rawSink.BeginOfflineRawPcmCapture(rawPcmStream);
                rawCaptureActive = true;
            }
            else if (remuxVideo)
            {
                tempMuxAudioWavPath = Path.Combine(Path.GetTempPath(), $"mar_remux_{Guid.NewGuid():N}.wav");
                diskSink.BeginOfflineCapture(tempMuxAudioWavPath, OutputAudioFormat.Wav32Float, request.SampleRate, 320);
                captureStarted = true;
            }
            else
            {
                diskSink.BeginOfflineCapture(resolvedOutputPath, request.Format, request.SampleRate, request.BitrateKbps);
                captureStarted = true;
            }

            float pass1Weight = lufsEnabled ? (remuxVideo ? 0.55f : 0.65f) : (remuxVideo ? 0.85f : 1.0f);
            string pass1Label = lufsEnabled ? "Pass 1/2: Rendering & measuring..." : "Rendering audio...";

            bool cancelled = ExecuteGraphLoop(
                compiled, activeSources, request, useAutoEof, estimatedTotalSec,
                pass1Weight, pass1Label, progress, cancellationToken, out renderedFrames);

            if (rawCaptureActive && diskSink is IOfflineRawPcmSinkModule rs)
            {
                rs.EndOfflineRawPcmCapture();
                rawCaptureActive = false;
            }
            rawPcmStream?.Dispose();
            rawPcmStream = null;

            if (captureStarted)
            {
                diskSink.EndOfflineCapture();
                captureStarted = false;
            }

            double finalSeconds = (double)renderedFrames / request.SampleRate;
            if (cancelled)
            {
                return new OfflineRenderResult(false, true, resolvedOutputPath, finalSeconds, renderedFrames, "Cancelled by user.");
            }

            string? diskError = (diskSink as DiskWriterModule)?.StatusError;
            if (!string.IsNullOrEmpty(diskError))
            {
                return new OfflineRenderResult(false, false, resolvedOutputPath, finalSeconds, renderedFrames, diskError);
            }

            LoudnessMeasurement? loudness = null;

            // Pass 2: Auto-LUFS Mastering + True-Peak Limiter
            if (lufsEnabled && tempRawPcmPath is not null)
            {
                string encodeTarget;
                OutputAudioFormat encodeFormat;
                int encodeBitrate;
                if (remuxVideo)
                {
                    tempMuxAudioWavPath = Path.Combine(Path.GetTempPath(), $"mar_remux_{Guid.NewGuid():N}.wav");
                    encodeTarget = tempMuxAudioWavPath;
                    encodeFormat = OutputAudioFormat.Wav32Float;
                    encodeBitrate = 320;
                }
                else
                {
                    encodeTarget = resolvedOutputPath;
                    encodeFormat = request.Format;
                    encodeBitrate = request.BitrateKbps;
                }

                float pass2Base = pass1Weight;
                float pass2Span = remuxVideo ? 0.30f : 0.35f;
                progress?.Report(new OfflineRenderProgress(finalSeconds, finalSeconds, pass2Base,
                    $"Pass 2/2: Mastering to {request.LufsNormalization!.TargetLufs:0.0} LUFS..."));

                using var encoder = new FfmpegAudioEncoder();
                encoder.StartOffline(encodeTarget, encodeFormat, request.SampleRate, encodeBitrate);
                loudness = LufsMasterProcessor.NormalizeAndLimitRawPcmFile(
                    tempRawPcmPath,
                    request.SampleRate,
                    request.LufsNormalization!,
                    encoder.WriteOfflineSamples,
                    f => progress?.Report(new OfflineRenderProgress(
                        finalSeconds, finalSeconds,
                        pass2Base + f * pass2Span,
                        $"Pass 2/2: Mastering to {request.LufsNormalization!.TargetLufs:0.0} LUFS...")),
                    cancellationToken);
                encoder.StopAndFinalize();

                if (!string.IsNullOrEmpty(encoder.LastError))
                {
                    return new OfflineRenderResult(false, false, resolvedOutputPath, finalSeconds, renderedFrames, encoder.LastError, Loudness: loudness);
                }
            }

            // Pass 3 (optional): Lossless Video Audio-Remux (-c:v copy)
            if (remuxVideo && tempMuxAudioWavPath is not null && sourceVideoPath is not null)
            {
                progress?.Report(new OfflineRenderProgress(finalSeconds, finalSeconds, 0.90f, "Muxing audio into video (-c:v copy)..."));
                FfmpegVideoRemuxer.RemuxAudioIntoVideo(
                    sourceVideoPath,
                    tempMuxAudioWavPath,
                    resolvedOutputPath,
                    request.Format,
                    request.BitrateKbps,
                    cancellationToken);
            }

            progress?.Report(new OfflineRenderProgress(finalSeconds, finalSeconds, 1f, "Complete"));
            return new OfflineRenderResult(
                Succeeded: true,
                Cancelled: false,
                OutputPath: resolvedOutputPath,
                RenderedSeconds: finalSeconds,
                RenderedFrames: renderedFrames,
                ErrorMessage: null,
                OutputPaths: [resolvedOutputPath],
                Loudness: loudness,
                VideoRemuxed: remuxVideo);
        }
        catch (OperationCanceledException)
        {
            return new OfflineRenderResult(false, true, resolvedOutputPath, (double)renderedFrames / request.SampleRate, renderedFrames, "Cancelled by user.");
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
            if (rawCaptureActive && diskSink is IOfflineRawPcmSinkModule rs)
            {
                try { rs.EndOfflineRawPcmCapture(); } catch { }
            }
            try { rawPcmStream?.Dispose(); } catch { }
            if (captureStarted)
            {
                try { diskSink.EndOfflineCapture(); } catch { }
            }
            foreach (IOfflineFileSourceModule src in activeSources)
            {
                try { src.EndOfflinePlayback(); } catch { }
            }
            SafeDeleteFile(tempRawPcmPath);
            SafeDeleteFile(tempMuxAudioWavPath);
        }
    }

    private static OfflineRenderResult RenderStemWriter(
        OfflineRenderRequest request,
        PatchGraph clonedGraph,
        StemWriterModule stemSink,
        IProgress<OfflineRenderProgress>? progress,
        CancellationToken cancellationToken)
    {
        string outDir = !string.IsNullOrWhiteSpace(request.StemOutputDirectory)
            ? request.StemOutputDirectory
            : (!string.IsNullOrWhiteSpace(stemSink.OutputDirectory)
                ? stemSink.OutputDirectory
                : Path.GetDirectoryName(Path.GetFullPath(string.IsNullOrWhiteSpace(request.OutputPath) ? "stems.wav" : request.OutputPath))!);
        string prefix = !string.IsNullOrWhiteSpace(request.StemSessionPrefix)
            ? request.StemSessionPrefix
            : stemSink.SessionPrefix;
        DateTime timestamp = request.TimestampOverride ?? DateTime.Now;
        bool lufsEnabled = request.LufsNormalization is { Enabled: true };

        // Compute exact connected input port mask from clonedGraph cables
        bool[] connectedMask = new bool[StemWriterModule.StemCount];
        foreach (PatchCable c in clonedGraph.Cables)
        {
            if (c.TargetNodeId == stemSink.Id && (uint)c.TargetPortIndex < StemWriterModule.StemCount)
            {
                connectedMask[c.TargetPortIndex] = true;
            }
        }

        var feedbackPool = new FeedbackBufferPool(request.BlockSize);
        CompiledGraph compiled = GraphCompiler.Compile(clonedGraph, request.SampleRate, request.BlockSize, feedbackPool);
        var activeSources = compiled.FileSources.Where(s => s.HasActiveMediaForOffline).ToList();
        double? estimatedTotalSec = ComputeEstimatedDuration(request, clonedGraph, activeSources);
        bool useAutoEof = request.DurationMode == OfflineDurationMode.AutoUntilFilesEndPlusTail && activeSources.Count > 0;

        IReadOnlyList<OfflineStemTarget> targets = [];
        bool captureStarted = false;
        long renderedFrames = 0;

        try
        {
            foreach (IOfflineFileSourceModule src in activeSources)
            {
                src.BeginOfflinePlayback();
            }

            targets = stemSink.BeginOfflineStemCapture(
                outDir,
                prefix,
                request.Format,
                request.SampleRate,
                request.BitrateKbps,
                request.AppendTimestamp,
                timestamp,
                captureRawPcmForMastering: lufsEnabled,
                connectedInputMask: connectedMask);
            captureStarted = true;

            float pass1Weight = lufsEnabled ? 0.65f : 1.0f;
            bool cancelled = ExecuteGraphLoop(
                compiled, activeSources, request, useAutoEof, estimatedTotalSec,
                pass1Weight, $"Rendering {targets.Count} synchronized stems...", progress, cancellationToken, out renderedFrames);

            stemSink.EndOfflineStemCapture();
            captureStarted = false;

            double finalSeconds = (double)renderedFrames / request.SampleRate;
            if (cancelled)
            {
                return new OfflineRenderResult(false, true, outDir, finalSeconds, renderedFrames, "Cancelled by user.");
            }

            if (!string.IsNullOrEmpty(stemSink.StatusError))
            {
                return new OfflineRenderResult(false, false, outDir, finalSeconds, renderedFrames, stemSink.StatusError);
            }

            LoudnessMeasurement? lastLoudness = null;
            if (lufsEnabled)
            {
                for (int i = 0; i < targets.Count; i++)
                {
                    OfflineStemTarget t = targets[i];
                    if (string.IsNullOrEmpty(t.RawPcmTempPath)) continue;

                    progress?.Report(new OfflineRenderProgress(
                        finalSeconds, finalSeconds,
                        0.65f + 0.35f * ((float)i / Math.Max(1, targets.Count)),
                        $"Mastering stem {i + 1}/{targets.Count}: {t.StemName}..."));

                    using var encoder = new FfmpegAudioEncoder();
                    encoder.StartOffline(t.FinalOutputPath, request.Format, request.SampleRate, request.BitrateKbps);
                    lastLoudness = LufsMasterProcessor.NormalizeAndLimitRawPcmFile(
                        t.RawPcmTempPath,
                        request.SampleRate,
                        request.LufsNormalization!,
                        encoder.WriteOfflineSamples,
                        ct: cancellationToken);
                    encoder.StopAndFinalize();

                    if (!string.IsNullOrEmpty(encoder.LastError))
                    {
                        return new OfflineRenderResult(false, false, t.FinalOutputPath, finalSeconds, renderedFrames, encoder.LastError);
                    }
                }
            }

            string[] paths = targets.Select(t => t.FinalOutputPath).ToArray();
            progress?.Report(new OfflineRenderProgress(finalSeconds, finalSeconds, 1f, $"Complete ({paths.Length} stems)"));
            return new OfflineRenderResult(true, false, outDir, finalSeconds, renderedFrames, null, OutputPaths: paths, Loudness: lastLoudness);
        }
        catch (OperationCanceledException)
        {
            return new OfflineRenderResult(false, true, outDir, (double)renderedFrames / request.SampleRate, renderedFrames, "Cancelled by user.");
        }
        catch (Exception ex)
        {
            return new OfflineRenderResult(false, cancellationToken.IsCancellationRequested, outDir,
                (double)renderedFrames / request.SampleRate, renderedFrames, ex.Message);
        }
        finally
        {
            if (captureStarted)
            {
                try { stemSink.EndOfflineStemCapture(); } catch { }
            }
            foreach (IOfflineFileSourceModule src in activeSources)
            {
                try { src.EndOfflinePlayback(); } catch { }
            }
            foreach (OfflineStemTarget t in targets)
            {
                SafeDeleteFile(t.RawPcmTempPath);
            }
        }
    }

    private static OfflineRenderResult RenderMultipleDiskWriters(
        OfflineRenderRequest request,
        PatchGraph clonedGraph,
        List<PatchNode> diskNodes,
        IProgress<OfflineRenderProgress>? progress,
        CancellationToken cancellationToken)
    {
        string outDir = !string.IsNullOrWhiteSpace(request.StemOutputDirectory)
            ? request.StemOutputDirectory
            : Path.GetDirectoryName(Path.GetFullPath(string.IsNullOrWhiteSpace(request.OutputPath) ? "stems.wav" : request.OutputPath))!;
        Directory.CreateDirectory(outDir);

        string prefix = !string.IsNullOrWhiteSpace(request.StemSessionPrefix)
            ? request.StemSessionPrefix
            : Path.GetFileNameWithoutExtension(string.IsNullOrWhiteSpace(request.OutputPath) ? "stems" : request.OutputPath);
        DateTime timestamp = request.TimestampOverride ?? DateTime.Now;
        string stampPart = request.AppendTimestamp
            ? "_" + timestamp.ToString(DiskWriterModule.TimestampFormat, CultureInfo.InvariantCulture)
            : string.Empty;
        string ext = OutputAudioFormatInfo.GetExtension(request.Format);
        bool lufsEnabled = request.LufsNormalization is { Enabled: true };

        var feedbackPool = new FeedbackBufferPool(request.BlockSize);
        CompiledGraph compiled = GraphCompiler.Compile(clonedGraph, request.SampleRate, request.BlockSize, feedbackPool);
        var activeSources = compiled.FileSources.Where(s => s.HasActiveMediaForOffline).ToList();
        double? estimatedTotalSec = ComputeEstimatedDuration(request, clonedGraph, activeSources);
        bool useAutoEof = request.DurationMode == OfflineDurationMode.AutoUntilFilesEndPlusTail && activeSources.Count > 0;

        var activeSinks = new List<(DiskWriterModule Sink, string FinalPath, string? RawPath, FileStream? RawStream)>();
        long renderedFrames = 0;

        try
        {
            foreach (IOfflineFileSourceModule src in activeSources)
            {
                src.BeginOfflinePlayback();
            }

            for (int i = 0; i < diskNodes.Count; i++)
            {
                PatchNode node = diskNodes[i];
                var dw = (DiskWriterModule)node.Module;
                string rawLabel = string.IsNullOrWhiteSpace(node.CustomLabel) ? $"DiskWriter_{node.Id}" : node.CustomLabel!;
                string safeLabel = SanitizeToken(rawLabel);
                string finalPath = Path.Combine(outDir, $"{SanitizeToken(prefix)}{stampPart}_{i + 1:00}_{safeLabel}{ext}");

                if (lufsEnabled)
                {
                    string tempRaw = Path.Combine(Path.GetTempPath(), $"mar_mstem_{Guid.NewGuid():N}_{i + 1:00}.f32");
                    var fs = new FileStream(tempRaw, FileMode.Create, FileAccess.Write, FileShare.None, 65536);
                    dw.BeginOfflineRawPcmCapture(fs);
                    activeSinks.Add((dw, finalPath, tempRaw, fs));
                }
                else
                {
                    dw.BeginOfflineCapture(finalPath, request.Format, request.SampleRate, request.BitrateKbps);
                    activeSinks.Add((dw, finalPath, null, null));
                }
            }

            float pass1Weight = lufsEnabled ? 0.65f : 1.0f;
            bool cancelled = ExecuteGraphLoop(
                compiled, activeSources, request, useAutoEof, estimatedTotalSec,
                pass1Weight, $"Rendering {activeSinks.Count} Disk Writers...", progress, cancellationToken, out renderedFrames);

            foreach (var s in activeSinks)
            {
                if (s.RawStream is not null)
                {
                    s.Sink.EndOfflineRawPcmCapture();
                    s.RawStream.Dispose();
                }
                else
                {
                    s.Sink.EndOfflineCapture();
                }
            }

            double finalSeconds = (double)renderedFrames / request.SampleRate;
            if (cancelled)
            {
                return new OfflineRenderResult(false, true, outDir, finalSeconds, renderedFrames, "Cancelled by user.");
            }

            foreach (var s in activeSinks)
            {
                if (!string.IsNullOrEmpty(s.Sink.StatusError))
                {
                    return new OfflineRenderResult(false, false, s.FinalPath, finalSeconds, renderedFrames, s.Sink.StatusError);
                }
            }

            LoudnessMeasurement? lastLoudness = null;
            if (lufsEnabled)
            {
                for (int i = 0; i < activeSinks.Count; i++)
                {
                    var s = activeSinks[i];
                    if (s.RawPath is null) continue;
                    using var encoder = new FfmpegAudioEncoder();
                    encoder.StartOffline(s.FinalPath, request.Format, request.SampleRate, request.BitrateKbps);
                    lastLoudness = LufsMasterProcessor.NormalizeAndLimitRawPcmFile(
                        s.RawPath, request.SampleRate, request.LufsNormalization!, encoder.WriteOfflineSamples, ct: cancellationToken);
                    encoder.StopAndFinalize();
                    if (!string.IsNullOrEmpty(encoder.LastError))
                    {
                        return new OfflineRenderResult(false, false, s.FinalPath, finalSeconds, renderedFrames, encoder.LastError);
                    }
                }
            }

            string[] paths = activeSinks.Select(s => s.FinalPath).ToArray();
            progress?.Report(new OfflineRenderProgress(finalSeconds, finalSeconds, 1f, $"Complete ({paths.Length} tracks)"));
            return new OfflineRenderResult(true, false, outDir, finalSeconds, renderedFrames, null, OutputPaths: paths, Loudness: lastLoudness);
        }
        catch (OperationCanceledException)
        {
            return new OfflineRenderResult(false, true, outDir, (double)renderedFrames / request.SampleRate, renderedFrames, "Cancelled by user.");
        }
        catch (Exception ex)
        {
            return new OfflineRenderResult(false, cancellationToken.IsCancellationRequested, outDir,
                (double)renderedFrames / request.SampleRate, renderedFrames, ex.Message);
        }
        finally
        {
            foreach (var s in activeSinks)
            {
                try
                {
                    if (s.RawStream is not null)
                    {
                        s.Sink.EndOfflineRawPcmCapture();
                        s.RawStream.Dispose();
                    }
                    else
                    {
                        s.Sink.EndOfflineCapture();
                    }
                }
                catch { }
                SafeDeleteFile(s.RawPath);
            }
            foreach (IOfflineFileSourceModule src in activeSources)
            {
                try { src.EndOfflinePlayback(); } catch { }
            }
        }
    }

    private static bool ExecuteGraphLoop(
        CompiledGraph compiled,
        List<IOfflineFileSourceModule> activeSources,
        OfflineRenderRequest request,
        bool useAutoEof,
        double? estimatedTotalSec,
        float progressWeight,
        string statusLabel,
        IProgress<OfflineRenderProgress>? progress,
        CancellationToken cancellationToken,
        out long renderedFrames)
    {
        renderedFrames = 0;
        long tailFramesRemaining = (long)Math.Round(Math.Max(0.0, request.TailSeconds) * request.SampleRate);
        long maxFrames = (long)Math.Round(Math.Max(1.0, request.MaxSafetyDurationSeconds) * request.SampleRate);
        long fixedTargetFrames = (long)Math.Round(Math.Max(0.1, request.FixedDurationSeconds) * request.SampleRate);

        bool inTailPhase = false;
        float[] masterL = new float[request.BlockSize];
        float[] masterR = new float[request.BlockSize];
        int blocksSinceReport = 0;

        while (renderedFrames < maxFrames)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return true;
            }

            compiled.ProcessBlock(masterL, masterR, isOfflineRender: true);
            renderedFrames += request.BlockSize;

            if (++blocksSinceReport >= 32)
            {
                blocksSinceReport = 0;
                double renderedSec = (double)renderedFrames / request.SampleRate;
                float rawFrac = estimatedTotalSec is > 0 ? Math.Clamp((float)(renderedSec / estimatedTotalSec.Value), 0f, 0.99f) : 0f;
                string status = inTailPhase ? "Rendering reverb/echo tail..." : statusLabel;
                progress?.Report(new OfflineRenderProgress(renderedSec, estimatedTotalSec, rawFrac * progressWeight, status));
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
                    if (allEnded) inTailPhase = true;
                }

                if (inTailPhase)
                {
                    tailFramesRemaining -= request.BlockSize;
                    if (tailFramesRemaining <= 0) break;
                }
            }
            else if (renderedFrames >= fixedTargetFrames)
            {
                break;
            }
        }

        return false;
    }

    private static double? ComputeEstimatedDuration(
        OfflineRenderRequest request,
        PatchGraph clonedGraph,
        List<IOfflineFileSourceModule> activeSources)
    {
        if (request.DurationMode == OfflineDurationMode.FixedDuration || activeSources.Count == 0)
        {
            return Math.Max(0.1, request.FixedDurationSeconds);
        }

        double maxDur = 0.0;
        foreach (PatchNode node in clonedGraph.Nodes)
        {
            if (node.Module is FileReaderModule fr && fr.HasActiveMediaForOffline)
            {
                maxDur = Math.Max(maxDur, fr.DurationSeconds);
            }
        }
        return maxDur > 0.0 ? maxDur + Math.Max(0.0, request.TailSeconds) : null;
    }

    public static string? ResolveSourceVideoPath(PatchGraph graph, string? explicitOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitOverride) && File.Exists(explicitOverride))
        {
            return explicitOverride;
        }

        foreach (PatchNode node in graph.Nodes)
        {
            if (node.Module is FileReaderModule fr &&
                fr.HasActiveMediaForOffline &&
                (fr.ProbeResult?.HasVideoStream == true || FfmpegVideoRemuxer.IsVideoContainerPath(fr.FilePath)))
            {
                return fr.FilePath;
            }
        }
        return null;
    }

    private static void SafeDeleteFile(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static string SanitizeToken(string raw)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(raw.Length);
        foreach (char ch in raw.Trim())
        {
            sb.Append(Array.IndexOf(invalid, ch) >= 0 || char.IsWhiteSpace(ch) ? '_' : ch);
        }
        string cleaned = sb.ToString().Trim('_');
        return string.IsNullOrEmpty(cleaned) ? "track" : cleaned;
    }
}
