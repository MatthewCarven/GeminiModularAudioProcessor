using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;
using ModularAudioRouter.Core.Media;

namespace ModularAudioRouter.Core.Modules;

public sealed class DiskWriterModule : ModuleBase, IOfflineRawPcmSinkModule
{
    public const int InAudio = 0;
    public const int ParamGainDb = 0;
    public const int ParamSoftLimit = 1;
    public const string TimestampFormat = "yyyy-MM-dd HH-mm";

    private readonly FfmpegAudioEncoder _encoder = new();
    private ParameterSmoother _gainSmoother;
    private float[] _interleavedScratch = new float[AudioConstants.DefaultBlockSize * 2];

    private string _outputPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
        "modular_recording.wav");
    private OutputAudioFormat _format = OutputAudioFormat.Wav24;
    private int _bitrateKbps = 320;
    private bool _appendTimestamp = true;
    private string? _lastOutputPath;
    private bool _offlineCaptureActive;
    private Stream? _offlineRawPcmStream;
    private string? _statusError;

    public override string TypeId => "disk_writer";
    public override string DisplayName => "Disk Writer";
    public override ModuleCategory Category => ModuleCategory.Output;

    public string OutputPath
    {
        get => _outputPath;
        set => _outputPath = value?.Trim() ?? string.Empty;
    }

    public OutputAudioFormat Format
    {
        get => _format;
        set
        {
            _format = value;
            if (!string.IsNullOrWhiteSpace(_outputPath))
            {
                string desiredExt = OutputAudioFormatInfo.GetExtension(value);
                if (!Path.GetExtension(_outputPath).Equals(desiredExt, StringComparison.OrdinalIgnoreCase))
                {
                    _outputPath = Path.ChangeExtension(_outputPath, desiredExt);
                }
            }
        }
    }

    public int BitrateKbps
    {
        get => _bitrateKbps;
        set => _bitrateKbps = Math.Clamp(value, 64, 512);
    }

    public bool AppendTimestamp
    {
        get => _appendTimestamp;
        set => _appendTimestamp = value;
    }

    public string? LastOutputPath => _lastOutputPath;

    public bool IsRecording => _encoder.IsRunning && !_offlineCaptureActive;
    public double RecordedSeconds => _encoder.RecordedSeconds;
    public long DroppedSamples => _encoder.DroppedSamples;
    public string? StatusError => _statusError ?? _encoder.LastError;

    public DiskWriterModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InAudio, "Audio In", PortKind.Audio, PortDirection.Input, "Stereo audio to capture live or render offline"),
            ],
            [],
            [
                new ParameterDescriptor(ParamGainDb, "gain_db", "Record Gain", -60f, 12f, 0f, "dB"),
                new ParameterDescriptor(ParamSoftLimit, "soft_limit", "Soft Limiter", 0f, 1f, 1f, "", ParameterScale.Bool),
            ])
    {
        _gainSmoother.Prepare(SampleRate, 8f);
        _gainSmoother.Reset(1f);
    }

    public override void Prepare(int sampleRate, int blockSize)
    {
        base.Prepare(sampleRate, blockSize);
        _gainSmoother.Prepare(sampleRate, 8f);
        if (_interleavedScratch.Length < blockSize * 2)
        {
            _interleavedScratch = new float[blockSize * 2];
        }
    }

    public static string AppendTimestampToPath(string outputPath, DateTime timestamp)
    {
        if (string.IsNullOrWhiteSpace(outputPath))
        {
            return string.Empty;
        }

        string trimmed = outputPath.Trim();
        string? directory = Path.GetDirectoryName(trimmed);
        string fileNameWithoutExt = Path.GetFileNameWithoutExtension(trimmed);
        string extension = Path.GetExtension(trimmed);
        string stamp = timestamp.ToString(TimestampFormat, CultureInfo.InvariantCulture);
        string stampedFileName = string.IsNullOrEmpty(fileNameWithoutExt)
            ? $"{stamp}{extension}"
            : $"{fileNameWithoutExt} {stamp}{extension}";

        return string.IsNullOrEmpty(directory)
            ? stampedFileName
            : Path.Combine(directory, stampedFileName);
    }

    public string ResolveOutputPath(DateTime? timestamp = null)
    {
        if (string.IsNullOrWhiteSpace(_outputPath))
        {
            return string.Empty;
        }

        return _appendTimestamp
            ? AppendTimestampToPath(_outputPath, timestamp ?? DateTime.Now)
            : _outputPath;
    }

    public bool StartLiveRecording() => StartLiveRecording(DateTime.Now);

    public bool StartLiveRecording(DateTime timestamp)
    {
        _statusError = null;
        string targetPath = ResolveOutputPath(timestamp);
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            _statusError = "Select an output file path first.";
            return false;
        }

        try
        {
            _offlineCaptureActive = false;
            _encoder.StartLive(targetPath, _format, SampleRate, _bitrateKbps);
            _lastOutputPath = targetPath;
            return true;
        }
        catch (Exception ex)
        {
            _statusError = ex.Message;
            return false;
        }
    }

    public void StopLiveRecording()
    {
        _encoder.StopAndFinalize();
    }

    public void BeginOfflineCapture(string outputPath, OutputAudioFormat format, int sampleRate, int bitrateKbps)
    {
        _statusError = null;
        _offlineRawPcmStream = null;
        _outputPath = outputPath;
        _lastOutputPath = outputPath;
        _format = format;
        _bitrateKbps = bitrateKbps;
        _offlineCaptureActive = true;
        _encoder.StartOffline(outputPath, format, sampleRate, bitrateKbps);
    }

    public void EndOfflineCapture()
    {
        _encoder.StopAndFinalize();
        _offlineRawPcmStream = null;
        _offlineCaptureActive = false;
    }

    public void BeginOfflineRawPcmCapture(Stream rawFloat32Stream)
    {
        ArgumentNullException.ThrowIfNull(rawFloat32Stream);
        _statusError = null;
        _encoder.StopAndFinalize();
        _offlineRawPcmStream = rawFloat32Stream;
        _offlineCaptureActive = true;
    }

    public void EndOfflineRawPcmCapture()
    {
        Stream? raw = _offlineRawPcmStream;
        _offlineRawPcmStream = null;
        _offlineCaptureActive = false;
        try { raw?.Flush(); } catch { }
    }

    public override void Reset()
    {
        base.Reset();
        _gainSmoother.Reset(AudioConstants.DbToLinear(GetParameter(ParamGainDb)));
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer input = ctx.GetAudioIn(InAudio);
        float targetGain = AudioConstants.DbToLinear(GetParameter(ParamGainDb));
        bool softLimit = GetParameter(ParamSoftLimit) >= 0.5f;

        Span<float> interleaved = _interleavedScratch.AsSpan(0, ctx.BlockSize * 2);
        float peakL = 0f;
        float peakR = 0f;

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            float g = _gainSmoother.Next(targetGain);
            float l = input.Left[i] * g;
            float r = input.Right[i] * g;
            if (softLimit)
            {
                l = AudioConstants.SoftLimit(l);
                r = AudioConstants.SoftLimit(r);
            }
            else
            {
                l = Math.Clamp(l, -1f, 1f);
                r = Math.Clamp(r, -1f, 1f);
            }

            interleaved[i * 2] = l;
            interleaved[i * 2 + 1] = r;
            peakL = MathF.Max(peakL, MathF.Abs(l));
            peakR = MathF.Max(peakR, MathF.Abs(r));
        }

        SetRawAudioMeterPeaks(peakL, peakR);

        if (ctx.IsOfflineRender && _offlineCaptureActive)
        {
            Stream? rawStream = _offlineRawPcmStream;
            if (rawStream is not null)
            {
                rawStream.Write(MemoryMarshal.AsBytes(interleaved));
                return;
            }
            if (_encoder.IsRunning)
            {
                _encoder.WriteOfflineSamples(interleaved);
            }
            return;
        }

        if (!_encoder.IsRunning)
        {
            return;
        }

        if (!ctx.IsOfflineRender && !_offlineCaptureActive)
        {
            _encoder.PushLiveSamples(interleaved);
        }
    }

    public override void WriteCustomState(Utf8JsonWriter writer)
    {
        writer.WriteString("outputPath", _outputPath);
        writer.WriteString("format", _format.ToString());
        writer.WriteNumber("bitrateKbps", _bitrateKbps);
        writer.WriteBoolean("appendTimestamp", _appendTimestamp);
    }

    public override void ReadCustomState(JsonElement element)
    {
        if (element.TryGetProperty("outputPath", out JsonElement op) && op.ValueKind == JsonValueKind.String)
        {
            _outputPath = op.GetString() ?? _outputPath;
        }
        if (element.TryGetProperty("format", out JsonElement fmt) &&
            fmt.ValueKind == JsonValueKind.String &&
            Enum.TryParse<OutputAudioFormat>(fmt.GetString(), ignoreCase: true, out OutputAudioFormat parsed))
        {
            _format = parsed;
        }
        if (element.TryGetProperty("bitrateKbps", out JsonElement br) && br.TryGetInt32(out int kbps))
        {
            _bitrateKbps = Math.Clamp(kbps, 64, 512);
        }
        if (element.TryGetProperty("appendTimestamp", out JsonElement ts) &&
            (ts.ValueKind == JsonValueKind.True || ts.ValueKind == JsonValueKind.False))
        {
            _appendTimestamp = ts.GetBoolean();
        }
    }

    public override void Dispose()
    {
        _encoder.Dispose();
        base.Dispose();
    }
}
