namespace ModularAudioRouter.Core.Media;

public enum OutputAudioFormat
{
    Wav24,
    Wav32Float,
    Flac,
    Mp3,
    OggVorbis,
    Opus,
    M4aAac,
}

public static class OutputAudioFormatInfo
{
    public static readonly OutputAudioFormat[] AllFormats =
    [
        OutputAudioFormat.Wav24,
        OutputAudioFormat.Wav32Float,
        OutputAudioFormat.Flac,
        OutputAudioFormat.Mp3,
        OutputAudioFormat.OggVorbis,
        OutputAudioFormat.Opus,
        OutputAudioFormat.M4aAac,
    ];

    public static string GetDisplayName(OutputAudioFormat format) => format switch
    {
        OutputAudioFormat.Wav24 => "WAV (24-bit PCM)",
        OutputAudioFormat.Wav32Float => "WAV (32-bit Float)",
        OutputAudioFormat.Flac => "FLAC (Lossless)",
        OutputAudioFormat.Mp3 => "MP3 (LAME)",
        OutputAudioFormat.OggVorbis => "OGG Vorbis",
        OutputAudioFormat.Opus => "Opus",
        OutputAudioFormat.M4aAac => "M4A (AAC)",
        _ => format.ToString(),
    };

    public static string GetExtension(OutputAudioFormat format) => format switch
    {
        OutputAudioFormat.Wav24 or OutputAudioFormat.Wav32Float => ".wav",
        OutputAudioFormat.Flac => ".flac",
        OutputAudioFormat.Mp3 => ".mp3",
        OutputAudioFormat.OggVorbis => ".ogg",
        OutputAudioFormat.Opus => ".opus",
        OutputAudioFormat.M4aAac => ".m4a",
        _ => ".wav",
    };

    public static bool UsesBitrate(OutputAudioFormat format) => format switch
    {
        OutputAudioFormat.Mp3 or OutputAudioFormat.Opus or OutputAudioFormat.M4aAac => true,
        _ => false,
    };

    public static int GetDefaultBitrateKbps(OutputAudioFormat format) => format switch
    {
        OutputAudioFormat.Mp3 => 320,
        OutputAudioFormat.Opus => 192,
        OutputAudioFormat.M4aAac => 256,
        _ => 192,
    };

    public static IReadOnlyList<string> GetFfmpegCodecArguments(OutputAudioFormat format, int bitrateKbps)
    {
        int clampedBitrate = Math.Clamp(bitrateKbps, 64, 512);
        return format switch
        {
            OutputAudioFormat.Wav24 => ["-c:a", "pcm_s24le"],
            OutputAudioFormat.Wav32Float => ["-c:a", "pcm_f32le"],
            OutputAudioFormat.Flac => ["-c:a", "flac", "-compression_level", "5"],
            OutputAudioFormat.Mp3 => ["-c:a", "libmp3lame", "-b:a", $"{clampedBitrate}k"],
            OutputAudioFormat.OggVorbis => ["-c:a", "libvorbis", "-q:a", "6"],
            OutputAudioFormat.Opus => ["-c:a", "libopus", "-b:a", $"{clampedBitrate}k"],
            OutputAudioFormat.M4aAac => ["-c:a", "aac", "-b:a", $"{clampedBitrate}k", "-movflags", "+faststart"],
            _ => ["-c:a", "pcm_s24le"],
        };
    }
}
