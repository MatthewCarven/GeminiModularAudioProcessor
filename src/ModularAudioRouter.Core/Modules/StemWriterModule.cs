using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;
using ModularAudioRouter.Core.Media;

namespace ModularAudioRouter.Core.Modules;

/// <summary>
/// 6-Track Synchronized Stereo Stem Writer.
/// Records up to 6 independent stereo buses (e.g. Vocals, Drums, Bass, Synth, FX Bus, Master)
/// sample-locked to the exact same audio block — both live via lock-free SPSC ring buffers
/// and faster-than-realtime via Offline Render (with optional two-pass Auto-LUFS mastering).
/// </summary>
public sealed class StemWriterModule : ModuleBase, IOfflineMultiStemSinkModule
{
    public const int StemCount = 6;
    public const int ParamGainDb = 0;
    public const int ParamSoftLimit = 1;

    private static readonly string[] DefaultStemNames =
    [
        "Vocals",
        "Drums",
        "Bass",
        "Synth",
        "FX_Bus",
        "Master",
    ];

    private readonly FfmpegAudioEncoder[] _encoders = new FfmpegAudioEncoder[StemCount];
    private readonly Stream?[] _offlineRawStreams = new Stream?[StemCount];
    private readonly bool[] _activeRunMask = new bool[StemCount];
    private readonly string[] _stemNames = new string[StemCount];
    private readonly bool[] _stemArmed = new bool[StemCount];
    private readonly float[] _stemPeakL = new float[StemCount];
    private readonly float[] _stemPeakR = new float[StemCount];
    private readonly bool[] _stemConnected = new bool[StemCount];

    private ParameterSmoother _gainSmoother;
    private float[] _interleavedScratch = new float[AudioConstants.DefaultBlockSize * 2];

    private string _outputDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
        "ModularStems");
    private string _sessionPrefix = "session";
    private OutputAudioFormat _format = OutputAudioFormat.Wav24;
    private int _bitrateKbps = 320;
    private bool _appendTimestamp = true;
    private bool _onlyConnectedStems = true;

    private volatile bool _liveRecordingActive;
    private volatile bool _offlineCaptureActive;
    private int _activeStemCount;
    private string? _statusError;
    private string[] _lastWrittenPaths = [];

    public override string TypeId => "stem_writer";
    public override string DisplayName => "6-Track Stem Writer";
    public override ModuleCategory Category => ModuleCategory.Output;

    public string OutputDirectory
    {
        get => _outputDirectory;
        set => _outputDirectory = value?.Trim() ?? string.Empty;
    }

    public string SessionPrefix
    {
        get => _sessionPrefix;
        set => _sessionPrefix = string.IsNullOrWhiteSpace(value) ? "session" : value.Trim();
    }

    public OutputAudioFormat Format
    {
        get => _format;
        set => _format = value;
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

    public bool OnlyConnectedStems
    {
        get => _onlyConnectedStems;
        set => _onlyConnectedStems = value;
    }

    public bool IsRecording => _liveRecordingActive;
    public int ActiveRecordingStemCount => Volatile.Read(ref _activeStemCount);
    public IReadOnlyList<string> LastWrittenPaths => _lastWrittenPaths;

    public double RecordedSeconds
    {
        get
        {
            double maxSec = 0.0;
            for (int i = 0; i < StemCount; i++)
            {
                if (_activeRunMask[i])
                {
                    maxSec = Math.Max(maxSec, _encoders[i].RecordedSeconds);
                }
            }
            return maxSec;
        }
    }

    public string? StatusError
    {
        get
        {
            if (!string.IsNullOrEmpty(_statusError)) return _statusError;
            for (int i = 0; i < StemCount; i++)
            {
                string? err = _encoders[i].LastError;
                if (!string.IsNullOrEmpty(err)) return $"Stem {i + 1}: {err}";
            }
            return null;
        }
    }

    public StemWriterModule(int id)
        : base(
            id,
            BuildInputPorts(),
            [],
            [
                new ParameterDescriptor(ParamGainDb, "gain_db", "Stem Gain", -60f, 12f, 0f, "dB"),
                new ParameterDescriptor(ParamSoftLimit, "soft_limit", "Soft Limiter", 0f, 1f, 1f, "", ParameterScale.Bool),
            ])
    {
        for (int i = 0; i < StemCount; i++)
        {
            _encoders[i] = new FfmpegAudioEncoder();
            _stemNames[i] = DefaultStemNames[i];
            _stemArmed[i] = true;
        }

        _gainSmoother.Prepare(SampleRate, 8f);
        _gainSmoother.Reset(1f);
    }

    private static PortDescriptor[] BuildInputPorts()
    {
        var ports = new PortDescriptor[StemCount];
        for (int i = 0; i < StemCount; i++)
        {
            ports[i] = new PortDescriptor(
                i,
                $"Stem {i + 1} ({DefaultStemNames[i]})",
                PortKind.Audio,
                PortDirection.Input,
                $"Synchronized stereo audio bus for Stem {i + 1}");
        }
        return ports;
    }

    public string GetStemName(int stemIndex) =>
        (uint)stemIndex < StemCount ? _stemNames[stemIndex] : string.Empty;

    public void SetStemName(int stemIndex, string name)
    {
        if ((uint)stemIndex >= StemCount) return;
        _stemNames[stemIndex] = string.IsNullOrWhiteSpace(name) ? $"Stem_{stemIndex + 1}" : name.Trim();
    }

    public bool IsStemArmed(int stemIndex) =>
        (uint)stemIndex < StemCount && _stemArmed[stemIndex];

    public void SetStemArmed(int stemIndex, bool armed)
    {
        if ((uint)stemIndex >= StemCount) return;
        _stemArmed[stemIndex] = armed;
    }

    public bool IsStemConnected(int stemIndex) =>
        (uint)stemIndex < StemCount && Volatile.Read(ref _stemConnected[stemIndex]);

    public (float Left, float Right) GetStemPeaks(int stemIndex) =>
        (uint)stemIndex < StemCount
            ? (Volatile.Read(ref _stemPeakL[stemIndex]), Volatile.Read(ref _stemPeakR[stemIndex]))
            : (0f, 0f);

    public string BuildStemFilePath(
        int stemIndex,
        string outputDir,
        string prefix,
        OutputAudioFormat format,
        bool appendTimestamp,
        DateTime timestamp)
    {
        string safePrefix = SanitizeFileToken(string.IsNullOrWhiteSpace(prefix) ? "session" : prefix);
        string safeStem = SanitizeFileToken(GetStemName(stemIndex));
        string ext = OutputAudioFormatInfo.GetExtension(format);
        string stampPart = appendTimestamp
            ? "_" + timestamp.ToString(DiskWriterModule.TimestampFormat, CultureInfo.InvariantCulture)
            : string.Empty;
        string fileName = $"{safePrefix}{stampPart}_{stemIndex + 1:00}_{safeStem}{ext}";
        return Path.Combine(outputDir, fileName);
    }

    public bool StartLiveRecording(IReadOnlyList<bool>? connectedPortsOverride = null) =>
        StartLiveRecording(DateTime.Now, connectedPortsOverride);

    public bool StartLiveRecording(DateTime timestamp, IReadOnlyList<bool>? connectedPortsOverride = null)
    {
        StopLiveRecording();
        _statusError = null;

        if (string.IsNullOrWhiteSpace(_outputDirectory))
        {
            _statusError = "Select a stem output folder first.";
            return false;
        }

        try
        {
            Directory.CreateDirectory(_outputDirectory);
        }
        catch (Exception ex)
        {
            _statusError = $"Cannot create output directory: {ex.Message}";
            return false;
        }

        var selectedIndices = ResolveActiveStemIndices(connectedPortsOverride);
        if (selectedIndices.Count == 0)
        {
            _statusError = _onlyConnectedStems
                ? "No armed & connected stems to record. Wire at least one stem input or uncheck 'Connected Only'."
                : "Arm at least one stem lane before recording.";
            return false;
        }

        var writtenPaths = new List<string>(selectedIndices.Count);
        try
        {
            Array.Clear(_activeRunMask);
            foreach (int idx in selectedIndices)
            {
                string path = BuildStemFilePath(idx, _outputDirectory, _sessionPrefix, _format, _appendTimestamp, timestamp);
                _encoders[idx].StartLive(path, _format, SampleRate, _bitrateKbps);
                _activeRunMask[idx] = true;
                writtenPaths.Add(path);
            }

            _lastWrittenPaths = writtenPaths.ToArray();
            Volatile.Write(ref _activeStemCount, selectedIndices.Count);
            _offlineCaptureActive = false;

            // Flip the gate atomically AFTER every encoder is armed -> 0 samples of inter-stem drift!
            _liveRecordingActive = true;
            return true;
        }
        catch (Exception ex)
        {
            _statusError = ex.Message;
            StopLiveRecording();
            return false;
        }
    }

    public void StopLiveRecording()
    {
        _liveRecordingActive = false;
        Volatile.Write(ref _activeStemCount, 0);
        for (int i = 0; i < StemCount; i++)
        {
            _activeRunMask[i] = false;
            try { _encoders[i].StopAndFinalize(); } catch { }
        }
    }

    public IReadOnlyList<OfflineStemTarget> BeginOfflineStemCapture(
        string outputDirectory,
        string sessionPrefix,
        OutputAudioFormat format,
        int sampleRate,
        int bitrateKbps,
        bool appendTimestamp,
        DateTime timestamp,
        bool captureRawPcmForMastering,
        IReadOnlyList<bool>? connectedInputMask = null)
    {
        EndOfflineStemCapture();
        _statusError = null;
        Directory.CreateDirectory(outputDirectory);

        List<int> indices = ResolveActiveStemIndices(connectedInputMask);
        if (indices.Count == 0)
        {
            throw new InvalidOperationException("No armed & connected stems found on 6-Track Stem Writer.");
        }

        var targets = new List<OfflineStemTarget>(indices.Count);
        Array.Clear(_activeRunMask);
        Array.Clear(_offlineRawStreams);

        try
        {
            foreach (int idx in indices)
            {
                string finalPath = BuildStemFilePath(idx, outputDirectory, sessionPrefix, format, appendTimestamp, timestamp);
                if (captureRawPcmForMastering)
                {
                    string tempRaw = Path.Combine(
                        Path.GetTempPath(),
                        $"mar_stem_{Guid.NewGuid():N}_{idx + 1:00}.f32");
                    _offlineRawStreams[idx] = new FileStream(tempRaw, FileMode.Create, FileAccess.Write, FileShare.None, 65536);
                    targets.Add(new OfflineStemTarget(idx, GetStemName(idx), finalPath, tempRaw));
                }
                else
                {
                    _encoders[idx].StartOffline(finalPath, format, sampleRate, bitrateKbps);
                    targets.Add(new OfflineStemTarget(idx, GetStemName(idx), finalPath, null));
                }

                _activeRunMask[idx] = true;
            }

            _lastWrittenPaths = targets.Select(t => t.FinalOutputPath).ToArray();
            _liveRecordingActive = false;
            _offlineCaptureActive = true;
            return targets;
        }
        catch
        {
            EndOfflineStemCapture();
            throw;
        }
    }

    public void EndOfflineStemCapture()
    {
        _offlineCaptureActive = false;
        for (int i = 0; i < StemCount; i++)
        {
            _activeRunMask[i] = false;
            try { _encoders[i].StopAndFinalize(); } catch { }

            Stream? s = _offlineRawStreams[i];
            _offlineRawStreams[i] = null;
            if (s is not null)
            {
                try { s.Flush(); s.Dispose(); } catch { }
            }
        }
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

    public override void Reset()
    {
        base.Reset();
        _gainSmoother.Reset(AudioConstants.DbToLinear(GetParameter(ParamGainDb)));
        for (int i = 0; i < StemCount; i++)
        {
            Volatile.Write(ref _stemPeakL[i], 0f);
            Volatile.Write(ref _stemPeakR[i], 0f);
        }
    }

    public override void Process(in ProcessContext ctx)
    {
        float targetGain = AudioConstants.DbToLinear(GetParameter(ParamGainDb));
        bool softLimit = GetParameter(ParamSoftLimit) >= 0.5f;
        bool recordOffline = ctx.IsOfflineRender && _offlineCaptureActive;
        bool recordLive = !ctx.IsOfflineRender && _liveRecordingActive;

        // Advance gain smoother once per block cleanly for identical gain across all 6 stems!
        float blockGain = targetGain;
        for (int i = 0; i < ctx.BlockSize; i++)
        {
            blockGain = _gainSmoother.Next(targetGain);
        }

        Span<float> interleaved = _interleavedScratch.AsSpan(0, ctx.BlockSize * 2);
        float maxOverallL = 0f;
        float maxOverallR = 0f;

        for (int s = 0; s < StemCount; s++)
        {
            bool connected = ctx.IsInputConnected(s);
            Volatile.Write(ref _stemConnected[s], connected);

            AudioBuffer input = ctx.GetAudioIn(s);
            float peakL = 0f;
            float peakR = 0f;
            bool needInterleaved = (recordOffline || recordLive) && _activeRunMask[s];

            if (connected || needInterleaved)
            {
                float[] srcL = input.Left;
                float[] srcR = input.Right;
                for (int i = 0; i < ctx.BlockSize; i++)
                {
                    float l = srcL[i] * blockGain;
                    float r = srcR[i] * blockGain;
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

                    if (needInterleaved)
                    {
                        interleaved[i * 2] = l;
                        interleaved[i * 2 + 1] = r;
                    }

                    float al = MathF.Abs(l);
                    float ar = MathF.Abs(r);
                    if (al > peakL) peakL = al;
                    if (ar > peakR) peakR = ar;
                }
            }

            float prevL = Volatile.Read(ref _stemPeakL[s]);
            float prevR = Volatile.Read(ref _stemPeakR[s]);
            Volatile.Write(ref _stemPeakL[s], MathF.Max(peakL, prevL * 0.88f));
            Volatile.Write(ref _stemPeakR[s], MathF.Max(peakR, prevR * 0.88f));
            if (peakL > maxOverallL) maxOverallL = peakL;
            if (peakR > maxOverallR) maxOverallR = peakR;

            if (needInterleaved)
            {
                if (recordOffline)
                {
                    Stream? raw = _offlineRawStreams[s];
                    if (raw is not null)
                    {
                        raw.Write(MemoryMarshal.AsBytes(interleaved));
                    }
                    else if (_encoders[s].IsRunning)
                    {
                        _encoders[s].WriteOfflineSamples(interleaved);
                    }
                }
                else if (recordLive && _encoders[s].IsRunning)
                {
                    _encoders[s].PushLiveSamples(interleaved);
                }
            }
        }

        SetRawAudioMeterPeaks(maxOverallL, maxOverallR);
    }

    public override void WriteCustomState(Utf8JsonWriter writer)
    {
        writer.WriteString("outputDirectory", _outputDirectory);
        writer.WriteString("sessionPrefix", _sessionPrefix);
        writer.WriteString("format", _format.ToString());
        writer.WriteNumber("bitrateKbps", _bitrateKbps);
        writer.WriteBoolean("appendTimestamp", _appendTimestamp);
        writer.WriteBoolean("onlyConnectedStems", _onlyConnectedStems);

        writer.WriteStartArray("stems");
        for (int i = 0; i < StemCount; i++)
        {
            writer.WriteStartObject();
            writer.WriteString("name", _stemNames[i]);
            writer.WriteBoolean("armed", _stemArmed[i]);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
    }

    public override void ReadCustomState(JsonElement element)
    {
        if (element.TryGetProperty("outputDirectory", out JsonElement dir) && dir.ValueKind == JsonValueKind.String)
        {
            _outputDirectory = dir.GetString() ?? _outputDirectory;
        }
        if (element.TryGetProperty("sessionPrefix", out JsonElement pref) && pref.ValueKind == JsonValueKind.String)
        {
            SessionPrefix = pref.GetString() ?? _sessionPrefix;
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
        if (element.TryGetProperty("onlyConnectedStems", out JsonElement oc) &&
            (oc.ValueKind == JsonValueKind.True || oc.ValueKind == JsonValueKind.False))
        {
            _onlyConnectedStems = oc.GetBoolean();
        }

        if (element.TryGetProperty("stems", out JsonElement stemsEl) && stemsEl.ValueKind == JsonValueKind.Array)
        {
            int idx = 0;
            foreach (JsonElement item in stemsEl.EnumerateArray())
            {
                if (idx >= StemCount) break;
                if (item.TryGetProperty("name", out JsonElement nEl) && nEl.ValueKind == JsonValueKind.String)
                {
                    SetStemName(idx, nEl.GetString() ?? DefaultStemNames[idx]);
                }
                if (item.TryGetProperty("armed", out JsonElement aEl) &&
                    (aEl.ValueKind == JsonValueKind.True || aEl.ValueKind == JsonValueKind.False))
                {
                    _stemArmed[idx] = aEl.GetBoolean();
                }
                idx++;
            }
        }
    }

    public override void Dispose()
    {
        StopLiveRecording();
        EndOfflineStemCapture();
        for (int i = 0; i < StemCount; i++)
        {
            _encoders[i].Dispose();
        }
        base.Dispose();
    }

    private List<int> ResolveActiveStemIndices(IReadOnlyList<bool>? connectedMask)
    {
        var list = new List<int>(StemCount);
        for (int i = 0; i < StemCount; i++)
        {
            if (!_stemArmed[i]) continue;
            if (_onlyConnectedStems)
            {
                bool conn = connectedMask is not null && i < connectedMask.Count
                    ? connectedMask[i]
                    : Volatile.Read(ref _stemConnected[i]);
                if (!conn) continue;
            }
            list.Add(i);
        }
        return list;
    }

    private static string SanitizeFileToken(string raw)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(raw.Length);
        foreach (char ch in raw.Trim())
        {
            if (Array.IndexOf(invalid, ch) >= 0 || char.IsWhiteSpace(ch))
            {
                sb.Append('_');
            }
            else
            {
                sb.Append(ch);
            }
        }
        string cleaned = sb.ToString().Trim('_');
        return string.IsNullOrEmpty(cleaned) ? "stem" : cleaned;
    }
}
