using System.Diagnostics;
using ModularAudioRouter.Core.Media;

namespace ModularAudioRouter.Tests.Media;

public sealed class FfmpegIntegrationTests : IDisposable
{
    private readonly string _tempDir;

    public FfmpegIntegrationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ModularAudioRouterTests_{Guid.NewGuid():N}");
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
        catch
        {
            // Best-effort cleanup
        }
    }

    [Fact]
    public void FfmpegLocatorFindsWorkingFfmpeg()
    {
        bool ok = FfmpegLocator.TryValidate(out string versionLine, out string? error);
        Assert.True(ok, $"Expected ffmpeg on PATH. Error: {error}");
        Assert.Contains("ffmpeg", versionLine, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ProbeAndAudioOnlyDecodeFromMp4VideoFileExtractsExact440HzAudio()
    {
        string mp4Path = Path.Combine(_tempDir, "video_with_audio.mp4");
        GenerateTestMp4WithVideoAndAudio(mp4Path, durationSeconds: 1.0, freqHz: 440);

        MediaProbeResult probe = FfmpegMediaProbe.Probe(mp4Path);
        Assert.Single(probe.AudioStreams);
        Assert.InRange(probe.DurationSeconds, 0.85, 1.25);

        using var decoder = new FfmpegAudioDecoder(48000);
        decoder.StartOffline(mp4Path, audioTrackIndex: 0, sampleRate: 48000);

        var allLeft = new List<float>(48000);
        float[] chunk = new float[512];
        while (!decoder.EndOfStream)
        {
            int frames = decoder.ReadOfflineFrames(chunk);
            for (int i = 0; i < frames; i++)
            {
                allLeft.Add(chunk[i * 2]);
            }
            if (frames == 0) break;
        }

        Assert.InRange(allLeft.Count, 44000, 52000);

        // Verify non-silent RMS and dominant frequency ~440 Hz via positive zero-crossings
        double sumSq = 0.0;
        int crossings = 0;
        int start = 4800;
        int end = Math.Min(allLeft.Count - 1, 43200);
        for (int i = start; i < end; i++)
        {
            sumSq += allLeft[i] * allLeft[i];
            if (allLeft[i] <= 0f && allLeft[i + 1] > 0f)
            {
                crossings++;
            }
        }

        double rms = Math.Sqrt(sumSq / (end - start));
        double measuredHz = crossings / ((end - start) / 48000.0);
        // FFmpeg lavfi sine defaults to -18 dBFS (peak 0.125), so stereo-panned RMS is ~0.0625
        Assert.InRange(rms, 0.04, 0.90);
        Assert.InRange(measuredHz, 430.0, 450.0);
    }

    [Theory]
    [InlineData(OutputAudioFormat.Wav24)]
    [InlineData(OutputAudioFormat.Wav32Float)]
    [InlineData(OutputAudioFormat.Flac)]
    [InlineData(OutputAudioFormat.Mp3)]
    [InlineData(OutputAudioFormat.OggVorbis)]
    [InlineData(OutputAudioFormat.Opus)]
    [InlineData(OutputAudioFormat.M4aAac)]
    public void EncoderWritesValidFinalizedMultiFormatAudioFiles(OutputAudioFormat format)
    {
        string ext = OutputAudioFormatInfo.GetExtension(format);
        string outPath = Path.Combine(_tempDir, $"encoded_{format}{ext}");

        const int sr = 48000;
        const int totalFrames = 24000; // 0.5 seconds
        float[] block = new float[256 * 2];

        using (var encoder = new FfmpegAudioEncoder())
        {
            encoder.StartOffline(outPath, format, sr, OutputAudioFormatInfo.GetDefaultBitrateKbps(format));
            int written = 0;
            while (written < totalFrames)
            {
                int frames = Math.Min(256, totalFrames - written);
                for (int i = 0; i < frames; i++)
                {
                    int n = written + i;
                    float s = 0.5f * MathF.Sin(2f * MathF.PI * 440f * n / sr);
                    block[i * 2] = s;
                    block[i * 2 + 1] = s;
                }
                encoder.WriteOfflineSamples(block.AsSpan(0, frames * 2));
                written += frames;
            }
            encoder.StopAndFinalize();
            Assert.Null(encoder.LastError);
        }

        Assert.True(File.Exists(outPath));
        Assert.True(new FileInfo(outPath).Length > 500);

        MediaProbeResult probed = FfmpegMediaProbe.Probe(outPath);
        Assert.NotEmpty(probed.AudioStreams);
        Assert.InRange(probed.DurationSeconds, 0.40, 0.65);
    }

    internal static void GenerateTestMp4WithVideoAndAudio(string outputPath, double durationSeconds, int freqHz)
    {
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
        args.Add("-f");
        args.Add("lavfi");
        args.Add("-i");
        args.Add($"color=c=blue:s=160x90:r=15:d={durationSeconds:0.###}");
        args.Add("-f");
        args.Add("lavfi");
        args.Add("-i");
        args.Add($"sine=frequency={freqHz}:sample_rate=48000:duration={durationSeconds:0.###}");
        args.Add("-c:v");
        args.Add("mpeg4");
        args.Add("-c:a");
        args.Add("aac");
        args.Add("-b:a");
        args.Add("192k");
        args.Add(outputPath);

        Assert.True(proc.Start());
        string stderr = proc.StandardError.ReadToEnd();
        Assert.True(proc.WaitForExit(15_000), "ffmpeg test fixture generation timed out");
        Assert.True(proc.ExitCode == 0, $"ffmpeg fixture generation failed: {stderr}");
    }
}
