using System.Diagnostics;

namespace ModularAudioRouter.Core.Media;

/// <summary>
/// Losslessly muxes processed modular audio back into an original video container using FFmpeg
/// stream-copy (<c>-c:v copy</c>) — zero video re-encoding, near-instant output, automatic
/// container-safe audio codec selection (MP4/MOV/MKV/WEBM/AVI/M4V/TS).
/// </summary>
public static class FfmpegVideoRemuxer
{
    private static readonly HashSet<string> VideoContainerExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".mov", ".webm", ".avi", ".m4v", ".ts", ".mts", ".m2ts", ".flv", ".wmv",
    };

    public static bool IsVideoContainerPath(string? filePath) =>
        !string.IsNullOrWhiteSpace(filePath) &&
        VideoContainerExtensions.Contains(Path.GetExtension(filePath));

    /// <summary>
    /// Chooses an FFmpeg audio codec compatible with the target video container while honoring
    /// the user's preferred format wherever the container supports it.
    /// </summary>
    public static IReadOnlyList<string> GetContainerCompatibleAudioCodecArgs(
        string outputVideoPath,
        OutputAudioFormat preferredFormat,
        int bitrateKbps)
    {
        string ext = Path.GetExtension(outputVideoPath).ToLowerInvariant();
        int kbps = Math.Clamp(bitrateKbps, 64, 512);

        return ext switch
        {
            ".webm" => preferredFormat == OutputAudioFormat.OggVorbis
                ? ["-c:a", "libvorbis", "-q:a", "6"]
                : ["-c:a", "libopus", "-b:a", $"{Math.Clamp(kbps, 64, 320)}k"],

            ".mp4" or ".m4v" => preferredFormat switch
            {
                OutputAudioFormat.Mp3 => ["-c:a", "libmp3lame", "-b:a", $"{kbps}k", "-movflags", "+faststart"],
                OutputAudioFormat.Opus => ["-c:a", "libopus", "-b:a", $"{Math.Clamp(kbps, 64, 320)}k", "-movflags", "+faststart"],
                _ => ["-c:a", "aac", "-b:a", $"{Math.Clamp(kbps, 96, 320)}k", "-movflags", "+faststart"],
            },

            ".mov" => preferredFormat switch
            {
                OutputAudioFormat.Wav24 => ["-c:a", "pcm_s24le", "-movflags", "+faststart"],
                OutputAudioFormat.Wav32Float => ["-c:a", "pcm_f32le", "-movflags", "+faststart"],
                OutputAudioFormat.Mp3 => ["-c:a", "libmp3lame", "-b:a", $"{kbps}k", "-movflags", "+faststart"],
                _ => ["-c:a", "aac", "-b:a", $"{Math.Clamp(kbps, 96, 320)}k", "-movflags", "+faststart"],
            },

            ".mkv" => OutputAudioFormatInfo.GetFfmpegCodecArguments(preferredFormat, kbps)
                .Where(a => a is not "-movflags" and not "+faststart")
                .ToArray(),

            ".avi" => preferredFormat is OutputAudioFormat.Wav24 or OutputAudioFormat.Wav32Float or OutputAudioFormat.Flac
                ? ["-c:a", "pcm_s24le"]
                : ["-c:a", "libmp3lame", "-b:a", $"{kbps}k"],

            _ => ["-c:a", "aac", "-b:a", $"{Math.Clamp(kbps, 96, 320)}k"],
        };
    }

    /// <summary>
    /// Replaces the audio track of <paramref name="sourceVideoPath"/> with <paramref name="processedAudioPath"/>
    /// while copying video bit-for-bit (<c>-c:v copy</c>).
    /// </summary>
    public static void RemuxAudioIntoVideo(
        string sourceVideoPath,
        string processedAudioPath,
        string outputVideoPath,
        OutputAudioFormat preferredAudioFormat,
        int bitrateKbps,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sourceVideoPath) || !File.Exists(sourceVideoPath))
        {
            throw new FileNotFoundException("Source video file not found for remuxing.", sourceVideoPath);
        }
        if (string.IsNullOrWhiteSpace(processedAudioPath) || !File.Exists(processedAudioPath))
        {
            throw new FileNotFoundException("Processed audio file not found for remuxing.", processedAudioPath);
        }

        string fullSource = Path.GetFullPath(sourceVideoPath);
        string fullOut = Path.GetFullPath(outputVideoPath);
        string? outDir = Path.GetDirectoryName(fullOut);
        if (!string.IsNullOrEmpty(outDir) && !Directory.Exists(outDir))
        {
            Directory.CreateDirectory(outDir);
        }

        // Guard against overwriting an active source file in-place: mux to a sibling temp file first
        bool sameFile = string.Equals(fullSource, fullOut, StringComparison.OrdinalIgnoreCase);
        string muxTarget = sameFile
            ? Path.Combine(outDir!, $"{Path.GetFileNameWithoutExtension(fullOut)}.__remux_tmp{Path.GetExtension(fullOut)}")
            : fullOut;

        string ffmpeg = FfmpegLocator.ResolveFfmpegExecutable();
        using var proc = new Process();
        proc.StartInfo = new ProcessStartInfo
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        var args = proc.StartInfo.ArgumentList;
        args.Add("-nostdin");
        args.Add("-y");
        args.Add("-v");
        args.Add("error");
        args.Add("-i");
        args.Add(fullSource);
        args.Add("-i");
        args.Add(processedAudioPath);

        // Take video from source (input 0) and processed audio from input 1
        args.Add("-map");
        args.Add("0:v:0");
        args.Add("-map");
        args.Add("1:a:0");

        // Preserve subtitles cleanly for MKV containers
        if (Path.GetExtension(muxTarget).Equals(".mkv", StringComparison.OrdinalIgnoreCase))
        {
            args.Add("-map");
            args.Add("0:s?");
            args.Add("-c:s");
            args.Add("copy");
        }

        // Lossless video stream copy (zero video re-encoding!)
        args.Add("-c:v");
        args.Add("copy");

        foreach (string codecArg in GetContainerCompatibleAudioCodecArgs(muxTarget, preferredAudioFormat, bitrateKbps))
        {
            args.Add(codecArg);
        }

        args.Add(muxTarget);

        if (!proc.Start())
        {
            throw new InvalidOperationException("Failed to start FFmpeg video remux process.");
        }

        Task<string> stderrTask = proc.StandardError.ReadToEndAsync(ct);

        while (!proc.WaitForExit(100))
        {
            if (ct.IsCancellationRequested)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                try { if (File.Exists(muxTarget)) File.Delete(muxTarget); } catch { }
                ct.ThrowIfCancellationRequested();
            }
        }

        string stderr = stderrTask.GetAwaiter().GetResult().Trim();
        if (proc.ExitCode != 0)
        {
            try { if (File.Exists(muxTarget)) File.Delete(muxTarget); } catch { }
            throw new InvalidOperationException(
                string.IsNullOrEmpty(stderr)
                    ? $"FFmpeg video remux exited with code {proc.ExitCode}."
                    : $"FFmpeg video remux failed: {stderr}");
        }

        if (sameFile)
        {
            File.Move(muxTarget, fullOut, overwrite: true);
        }
    }
}
