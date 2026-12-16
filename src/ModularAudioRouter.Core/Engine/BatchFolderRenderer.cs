using ModularAudioRouter.Core.Media;
using ModularAudioRouter.Core.Modules;
using ModularAudioRouter.Core.Serialization;

namespace ModularAudioRouter.Core.Engine;

public sealed record BatchFolderRenderRequest(
    string PatchJson,
    string InputDirectory,
    string OutputDirectory,
    OutputAudioFormat OutputFormat,
    int SampleRate = AudioConstants.DefaultSampleRate,
    int BlockSize = AudioConstants.DefaultBlockSize,
    int BitrateKbps = 320,
    double TailSeconds = 3.0,
    bool IncludeSubdirectories = false);

public sealed record BatchFolderRenderProgress(
    int CompletedFiles,
    int TotalFiles,
    string CurrentFileName,
    float OverallFraction);

public sealed record BatchFolderRenderResult(
    int TotalFiles,
    int SucceededCount,
    int FailedCount,
    bool Cancelled,
    IReadOnlyList<string> Errors);

/// <summary>
/// Batch-processes every supported audio/video file in an input directory through the current patch's
/// File Reader -> ... -> Disk Writer chain using isolated OfflineRenderer passes.
/// </summary>
public static class BatchFolderRenderer
{
    private static readonly HashSet<string> SupportedMediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".wav", ".flac", ".mp3", ".ogg", ".opus", ".m4a", ".aac", ".wma", ".aiff", ".aif",
        ".mp4", ".mkv", ".mov", ".webm", ".avi", ".m4v", ".ts",
    };

    public static IReadOnlyList<string> DiscoverMediaFiles(string inputDirectory, bool includeSubdirectories = false)
    {
        if (string.IsNullOrWhiteSpace(inputDirectory) || !Directory.Exists(inputDirectory))
        {
            return [];
        }

        SearchOption opt = includeSubdirectories ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
        return Directory.EnumerateFiles(inputDirectory, "*.*", opt)
            .Where(f => SupportedMediaExtensions.Contains(Path.GetExtension(f)))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static BatchFolderRenderResult RenderFolder(
        BatchFolderRenderRequest request,
        ModuleRegistry registry,
        IProgress<BatchFolderRenderProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<string> files = DiscoverMediaFiles(request.InputDirectory, request.IncludeSubdirectories);
        if (files.Count == 0)
        {
            return new BatchFolderRenderResult(0, 0, 0, false, ["No supported audio/video files found in input folder."]);
        }

        Directory.CreateDirectory(request.OutputDirectory);

        string outExt = OutputAudioFormatInfo.GetExtension(request.OutputFormat);
        int succeeded = 0;
        int failed = 0;
        var errors = new List<string>();

        for (int i = 0; i < files.Count; i++)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return new BatchFolderRenderResult(files.Count, succeeded, failed, Cancelled: true, errors);
            }

            string inputFile = files[i];
            string fileName = Path.GetFileName(inputFile);
            string baseName = Path.GetFileNameWithoutExtension(inputFile);
            string outPath = Path.Combine(request.OutputDirectory, baseName + outExt);

            progress?.Report(new BatchFolderRenderProgress(i, files.Count, fileName, (float)i / files.Count));

            try
            {
                // Inject this input file into the patch's first FileReaderModule (cloned cleanly via JSON)
                using PatchGraph tempGraph = PatchSerializer.Deserialize(request.PatchJson, registry, out _, out _);
                FileReaderModule? fileReader = tempGraph.Nodes.Select(n => n.Module).OfType<FileReaderModule>().FirstOrDefault();
                DiskWriterModule? diskWriter = tempGraph.Nodes.Select(n => n.Module).OfType<DiskWriterModule>().FirstOrDefault();

                if (fileReader is null)
                {
                    return new BatchFolderRenderResult(files.Count, succeeded, failed + 1, false, ["Current patch must contain a File Reader module."]);
                }
                if (diskWriter is null)
                {
                    return new BatchFolderRenderResult(files.Count, succeeded, failed + 1, false, ["Current patch must contain a Disk Writer module."]);
                }

                if (!fileReader.LoadFile(inputFile, autoPlay: false))
                {
                    failed++;
                    errors.Add($"{fileName}: {fileReader.StatusError ?? "Could not probe audio stream"}");
                    continue;
                }

                string perFileJson = PatchSerializer.Serialize(tempGraph, request.SampleRate, request.BlockSize);
                var offlineReq = new OfflineRenderRequest(
                    PatchJson: perFileJson,
                    TargetDiskWriterNodeId: diskWriter.Id,
                    OutputPath: outPath,
                    Format: request.OutputFormat,
                    SampleRate: request.SampleRate,
                    BlockSize: request.BlockSize,
                    BitrateKbps: request.BitrateKbps,
                    DurationMode: OfflineDurationMode.AutoUntilFilesEndPlusTail,
                    TailSeconds: request.TailSeconds);

                OfflineRenderResult res = OfflineRenderer.Render(offlineReq, registry, progress: null, cancellationToken);
                if (res.Cancelled)
                {
                    return new BatchFolderRenderResult(files.Count, succeeded, failed, Cancelled: true, errors);
                }
                if (res.Succeeded)
                {
                    succeeded++;
                }
                else
                {
                    failed++;
                    errors.Add($"{fileName}: {res.ErrorMessage}");
                }
            }
            catch (Exception ex)
            {
                failed++;
                errors.Add($"{fileName}: {ex.Message}");
            }
        }

        progress?.Report(new BatchFolderRenderProgress(files.Count, files.Count, "Complete", 1f));
        return new BatchFolderRenderResult(files.Count, succeeded, failed, Cancelled: false, errors);
    }
}
