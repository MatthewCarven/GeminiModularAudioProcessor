using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace ModularAudioRouter.Core.Media;

public sealed record AudioStreamInfo(
    int AudioTrackIndex,
    int ContainerStreamIndex,
    string CodecName,
    int Channels,
    int SampleRate,
    string? Language,
    string? Title)
{
    public string DisplayLabel
    {
        get
        {
            string lang = string.IsNullOrWhiteSpace(Language) ? "" : $" [{Language}]";
            string title = string.IsNullOrWhiteSpace(Title) ? "" : $" - {Title}";
            return $"Track {AudioTrackIndex}: {CodecName} {Channels}ch {SampleRate}Hz{lang}{title}";
        }
    }
}

public sealed record MediaProbeResult(
    string FilePath,
    string FormatName,
    double DurationSeconds,
    IReadOnlyList<AudioStreamInfo> AudioStreams,
    bool HasVideoStream = false);

public static class FfmpegMediaProbe
{
    public static MediaProbeResult Probe(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            throw new FileNotFoundException("Media file not found.", filePath);
        }

        string ffprobe = FfmpegLocator.ResolveFfprobeExecutable();
        using var proc = new Process();
        proc.StartInfo = new ProcessStartInfo
        {
            FileName = ffprobe,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        proc.StartInfo.ArgumentList.Add("-v");
        proc.StartInfo.ArgumentList.Add("error");
        proc.StartInfo.ArgumentList.Add("-show_entries");
        proc.StartInfo.ArgumentList.Add("format=duration,format_name:stream=index,codec_type,codec_name,channels,sample_rate:stream_disposition=attached_pic:stream_tags=language,title");
        proc.StartInfo.ArgumentList.Add("-of");
        proc.StartInfo.ArgumentList.Add("json");
        proc.StartInfo.ArgumentList.Add(filePath);

        if (!proc.Start())
        {
            throw new InvalidOperationException("Failed to start ffprobe process.");
        }

        Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync();
        Task<string> stderrTask = proc.StandardError.ReadToEndAsync();

        if (!proc.WaitForExit(15_000))
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException("ffprobe timed out inspecting media file.");
        }

        string stdout = stdoutTask.GetAwaiter().GetResult();
        string stderr = stderrTask.GetAwaiter().GetResult();

        if (proc.ExitCode != 0)
        {
            throw new InvalidDataException($"ffprobe failed (exit {proc.ExitCode}): {stderr.Trim()}");
        }

        using JsonDocument doc = JsonDocument.Parse(stdout);
        JsonElement root = doc.RootElement;

        string formatName = "unknown";
        double duration = 0.0;
        if (root.TryGetProperty("format", out JsonElement fmt))
        {
            if (fmt.TryGetProperty("format_name", out JsonElement fn) && fn.ValueKind == JsonValueKind.String)
            {
                formatName = fn.GetString() ?? "unknown";
            }
            if (fmt.TryGetProperty("duration", out JsonElement dur) &&
                dur.ValueKind == JsonValueKind.String &&
                double.TryParse(dur.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double d) &&
                double.IsFinite(d) && d > 0)
            {
                duration = d;
            }
        }

        var audioStreams = new List<AudioStreamInfo>();
        bool hasVideoStream = false;
        if (root.TryGetProperty("streams", out JsonElement streams) && streams.ValueKind == JsonValueKind.Array)
        {
            int audioTrackIndex = 0;
            foreach (JsonElement stream in streams.EnumerateArray())
            {
                if (!stream.TryGetProperty("codec_type", out JsonElement ct) || ct.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                string? codecType = ct.GetString();
                if (string.Equals(codecType, "video", StringComparison.OrdinalIgnoreCase))
                {
                    bool isAttachedPic = stream.TryGetProperty("disposition", out JsonElement disp) &&
                                         disp.ValueKind == JsonValueKind.Object &&
                                         disp.TryGetProperty("attached_pic", out JsonElement ap) &&
                                         ap.TryGetInt32(out int apVal) &&
                                         apVal != 0;
                    if (!isAttachedPic)
                    {
                        hasVideoStream = true;
                    }
                    continue;
                }

                if (!string.Equals(codecType, "audio", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                int containerIndex = stream.TryGetProperty("index", out JsonElement idx) && idx.TryGetInt32(out int ci) ? ci : audioTrackIndex;
                string codec = stream.TryGetProperty("codec_name", out JsonElement cn) && cn.ValueKind == JsonValueKind.String ? cn.GetString() ?? "audio" : "audio";
                int channels = stream.TryGetProperty("channels", out JsonElement ch) && ch.TryGetInt32(out int chVal) ? chVal : 2;
                int sr = 48000;
                if (stream.TryGetProperty("sample_rate", out JsonElement srElem))
                {
                    if (srElem.ValueKind == JsonValueKind.String && int.TryParse(srElem.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int srParsed))
                    {
                        sr = srParsed;
                    }
                    else if (srElem.ValueKind == JsonValueKind.Number && srElem.TryGetInt32(out int srInt))
                    {
                        sr = srInt;
                    }
                }

                string? language = null;
                string? title = null;
                if (stream.TryGetProperty("tags", out JsonElement tags) && tags.ValueKind == JsonValueKind.Object)
                {
                    if (tags.TryGetProperty("language", out JsonElement l) && l.ValueKind == JsonValueKind.String)
                    {
                        language = l.GetString();
                    }
                    if (tags.TryGetProperty("title", out JsonElement t) && t.ValueKind == JsonValueKind.String)
                    {
                        title = t.GetString();
                    }
                }

                audioStreams.Add(new AudioStreamInfo(audioTrackIndex++, containerIndex, codec, channels, sr, language, title));
            }
        }

        if (audioStreams.Count == 0)
        {
            throw new InvalidDataException("No usable audio stream found in file.");
        }

        return new MediaProbeResult(filePath, formatName, duration, audioStreams, hasVideoStream);
    }
}
