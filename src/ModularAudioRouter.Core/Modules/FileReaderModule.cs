using System.Text.Json;
using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;
using ModularAudioRouter.Core.Media;

namespace ModularAudioRouter.Core.Modules;

public sealed class FileReaderModule : ModuleBase, IOfflineFileSourceModule
{
    public const int InSpeedCv = 0;
    public const int OutAudio = 0;
    public const int OutPlayingGate = 1;

    public const int ParamGainDb = 0;
    public const int ParamLoop = 1;

    private readonly FfmpegAudioDecoder _decoder = new();
    private ParameterSmoother _gainSmoother;
    private float[] _pullScratch = new float[AudioConstants.DefaultBlockSize * 2];

    private MediaProbeResult? _probeResult;
    private string _filePath = string.Empty;
    private int _selectedTrackIndex;
    private volatile bool _isPlaying;
    private double _pausedPositionSeconds;
    private string? _statusError;
    private bool _offlineActive;

    public override string TypeId => "file_reader";
    public override string DisplayName => "File Reader";
    public override ModuleCategory Category => ModuleCategory.Input;

    public string FilePath => _filePath;
    public MediaProbeResult? ProbeResult => _probeResult;
    public int SelectedTrackIndex => _selectedTrackIndex;
    public bool IsPlaying => _isPlaying;
    public string? StatusError => _statusError ?? _decoder.LastError;
    public double DurationSeconds => _probeResult?.DurationSeconds ?? 0.0;

    public double PositionSeconds => _isPlaying ? _decoder.CurrentPositionSeconds : _pausedPositionSeconds;

    public bool HasActiveMediaForOffline => !string.IsNullOrWhiteSpace(_filePath) && File.Exists(_filePath) && _probeResult is not null;
    public bool OfflineEndOfStream => _decoder.EndOfStream;

    public FileReaderModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InSpeedCv, "Gate/Run CV", PortKind.Cv, PortDirection.Input, "Optional gate/run control (> 0.1 plays when patched)"),
            ],
            [
                new PortDescriptor(OutAudio, "Audio Out", PortKind.Audio, PortDirection.Output, "Decoded stereo audio (video/subtitles stripped)"),
                new PortDescriptor(OutPlayingGate, "Playing CV", PortKind.Cv, PortDirection.Output, "1.0 while playing, 0.0 while stopped/paused"),
            ],
            [
                new ParameterDescriptor(ParamGainDb, "gain_db", "Gain", -60f, 12f, 0f, "dB"),
                new ParameterDescriptor(ParamLoop, "loop", "Loop", 0f, 1f, 1f, "", ParameterScale.Bool),
            ])
    {
        _gainSmoother.Prepare(SampleRate, 8f);
        _gainSmoother.Reset(1f);
    }

    protected override void OnParameterChanged(int paramIndex, float value)
    {
        if (paramIndex == ParamLoop)
        {
            _decoder.Loop = value >= 0.5f;
        }
    }

    public override void Prepare(int sampleRate, int blockSize)
    {
        bool rateChanged = sampleRate != SampleRate;
        base.Prepare(sampleRate, blockSize);
        _gainSmoother.Prepare(sampleRate, 8f);
        if (_pullScratch.Length < blockSize * 2)
        {
            _pullScratch = new float[blockSize * 2];
        }

        if (rateChanged && _isPlaying && !string.IsNullOrEmpty(_filePath))
        {
            double pos = PositionSeconds;
            _decoder.StartStreaming(_filePath, _selectedTrackIndex, sampleRate, pos, GetParameter(ParamLoop) >= 0.5f);
        }
    }

    public bool LoadFile(string path, bool autoPlay = false)
    {
        Stop();
        _statusError = null;
        _filePath = path?.Trim() ?? string.Empty;
        _probeResult = null;
        _selectedTrackIndex = 0;
        _pausedPositionSeconds = 0.0;

        if (string.IsNullOrEmpty(_filePath))
        {
            return false;
        }

        try
        {
            _probeResult = FfmpegMediaProbe.Probe(_filePath);
            if (autoPlay)
            {
                Play();
            }
            return true;
        }
        catch (Exception ex)
        {
            _statusError = ex.Message;
            return false;
        }
    }

    public void SelectTrack(int trackIndex)
    {
        if (_probeResult is null || _probeResult.AudioStreams.Count == 0)
        {
            return;
        }

        int clamped = Math.Clamp(trackIndex, 0, _probeResult.AudioStreams.Count - 1);
        if (clamped == _selectedTrackIndex)
        {
            return;
        }

        _selectedTrackIndex = clamped;
        if (_isPlaying)
        {
            double pos = PositionSeconds;
            _decoder.StartStreaming(_filePath, _selectedTrackIndex, SampleRate, pos, GetParameter(ParamLoop) >= 0.5f);
        }
    }

    public void Play()
    {
        if (_probeResult is null || string.IsNullOrEmpty(_filePath))
        {
            return;
        }

        _statusError = null;
        double startPos = _pausedPositionSeconds;
        if (DurationSeconds > 0.1 && startPos >= DurationSeconds - 0.05)
        {
            startPos = 0.0;
            _pausedPositionSeconds = 0.0;
        }

        _decoder.StartStreaming(_filePath, _selectedTrackIndex, SampleRate, startPos, GetParameter(ParamLoop) >= 0.5f);
        _isPlaying = true;
    }

    public void Pause()
    {
        if (!_isPlaying)
        {
            return;
        }

        _pausedPositionSeconds = _decoder.CurrentPositionSeconds;
        _isPlaying = false;
        _decoder.Stop();
    }

    public void Stop()
    {
        _isPlaying = false;
        _pausedPositionSeconds = 0.0;
        _decoder.Stop();
    }

    public void Seek(double seconds)
    {
        double target = Math.Max(0.0, seconds);
        if (DurationSeconds > 0.0)
        {
            target = Math.Min(target, Math.Max(0.0, DurationSeconds - 0.05));
        }

        _pausedPositionSeconds = target;
        if (_isPlaying && _probeResult is not null)
        {
            _decoder.StartStreaming(_filePath, _selectedTrackIndex, SampleRate, target, GetParameter(ParamLoop) >= 0.5f);
        }
    }

    public void BeginOfflinePlayback()
    {
        if (!HasActiveMediaForOffline)
        {
            return;
        }

        _offlineActive = true;
        _isPlaying = true;
        _decoder.StartOffline(_filePath, _selectedTrackIndex, SampleRate, 0.0);
    }

    public void EndOfflinePlayback()
    {
        _offlineActive = false;
        _isPlaying = false;
        _decoder.Stop();
    }

    public override void Reset()
    {
        base.Reset();
        _gainSmoother.Reset(AudioConstants.DbToLinear(GetParameter(ParamGainDb)));
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer audioOut = ctx.GetAudioOut(OutAudio);
        CvBuffer gateOut = ctx.GetCvOut(OutPlayingGate);
        float targetGain = AudioConstants.DbToLinear(GetParameter(ParamGainDb));

        if (ctx.IsOfflineRender)
        {
            if (!_offlineActive || _decoder.EndOfStream)
            {
                audioOut.Clear();
                gateOut.Clear();
                return;
            }

            Span<float> interleaved = _pullScratch.AsSpan(0, ctx.BlockSize * 2);
            int framesRead = _decoder.ReadOfflineFrames(interleaved);

            for (int i = 0; i < ctx.BlockSize; i++)
            {
                float g = _gainSmoother.Next(targetGain);
                audioOut.Left[i] = interleaved[i * 2] * g;
                audioOut.Right[i] = interleaved[i * 2 + 1] * g;
                gateOut.Values[i] = i < framesRead ? 1.0f : 0.0f;
            }

            UpdateAudioMeters(audioOut);
            UpdateCvMeter(gateOut);
            return;
        }

        if (!_isPlaying)
        {
            audioOut.Clear();
            gateOut.Clear();
            UpdateAudioMeters(audioOut);
            UpdateCvMeter(gateOut);
            return;
        }

        bool gateActive = true;
        if (ctx.IsInputConnected(InSpeedCv))
        {
            CvBuffer runCv = ctx.GetCvIn(InSpeedCv);
            gateActive = runCv.Values[0] > 0.1f;
        }

        if (!gateActive)
        {
            audioOut.Clear();
            gateOut.Clear();
            UpdateAudioMeters(audioOut);
            UpdateCvMeter(gateOut);
            return;
        }

        Span<float> liveInterleaved = _pullScratch.AsSpan(0, ctx.BlockSize * 2);
        int liveFrames = _decoder.ReadRealtimeFrames(liveInterleaved);
        if (liveFrames == 0 && _decoder.EndOfStream && GetParameter(ParamLoop) < 0.5f)
        {
            _isPlaying = false;
            _pausedPositionSeconds = DurationSeconds;
        }

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            float g = _gainSmoother.Next(targetGain);
            audioOut.Left[i] = liveInterleaved[i * 2] * g;
            audioOut.Right[i] = liveInterleaved[i * 2 + 1] * g;
            gateOut.Values[i] = _isPlaying ? 1.0f : 0.0f;
        }

        UpdateAudioMeters(audioOut);
        UpdateCvMeter(gateOut);
    }

    public override void WriteCustomState(Utf8JsonWriter writer)
    {
        if (!string.IsNullOrEmpty(_filePath))
        {
            writer.WriteString("filePath", _filePath);
            writer.WriteNumber("trackIndex", _selectedTrackIndex);
        }
    }

    public override void ReadCustomState(JsonElement element)
    {
        if (element.TryGetProperty("filePath", out JsonElement fp) && fp.ValueKind == JsonValueKind.String)
        {
            string? loadedPath = fp.GetString();
            if (!string.IsNullOrWhiteSpace(loadedPath))
            {
                LoadFile(loadedPath, autoPlay: false);
            }
        }

        if (element.TryGetProperty("trackIndex", out JsonElement ti) && ti.TryGetInt32(out int track))
        {
            SelectTrack(track);
        }
    }

    public override void Dispose()
    {
        Stop();
        _decoder.Dispose();
        base.Dispose();
    }
}
