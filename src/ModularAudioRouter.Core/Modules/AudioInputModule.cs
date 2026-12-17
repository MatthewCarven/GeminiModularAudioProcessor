using System.Text.Json;
using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

public enum AudioCaptureMode
{
    Microphone = 0,
    SystemLoopback = 1,
}

/// <summary>
/// Live Windows audio capture source (Microphone or System Audio Loopback).
/// Hardware WASAPI drivers push resampled stereo float32 frames into this module's lock-free ring buffer
/// with jitter priming and stereo-frame-aligned drift trimming for glitch-free capture at any block size (128/256/512).
/// </summary>
public sealed class AudioInputModule : ModuleBase
{
    public const int OutAudio = 0;
    public const int ParamGainDb = 0;
    public const int ParamMute = 1;

    private readonly SpscRingBuffer _captureRing = new(48000 * 2); // ~1.36s stereo headroom (pow2 = 131072)
    private ParameterSmoother _gainSmoother;
    private float[] _pullScratch = new float[AudioConstants.DefaultBlockSize * 2];

    private int _targetJitterFloats;
    private int _maxJitterFloats;
    private volatile bool _priming = true;

    private AudioCaptureMode _captureMode = AudioCaptureMode.Microphone;
    private string _deviceId = string.Empty;
    private volatile bool _isCapturing;
    private string? _statusError;

    public override string TypeId => "audio_input";
    public override string DisplayName => "Mic / System Input";
    public override ModuleCategory Category => ModuleCategory.Input;

    public AudioCaptureMode CaptureMode
    {
        get => _captureMode;
        set => _captureMode = value;
    }

    public string DeviceId
    {
        get => _deviceId;
        set => _deviceId = value ?? string.Empty;
    }

    public bool IsCapturing
    {
        get => _isCapturing;
        set => _isCapturing = value;
    }

    public string? StatusError
    {
        get => Volatile.Read(ref _statusError);
        set => Volatile.Write(ref _statusError, value);
    }

    public int CaptureAvailableToRead => _captureRing.AvailableToRead;

    public AudioInputModule(int id)
        : base(
            id,
            [],
            [
                new PortDescriptor(OutAudio, "Audio Out", PortKind.Audio, PortDirection.Output, "Live captured stereo audio"),
            ],
            [
                new ParameterDescriptor(ParamGainDb, "gain_db", "Input Gain", -60f, 24f, 0f, "dB"),
                new ParameterDescriptor(ParamMute, "mute", "Mute", 0f, 1f, 0f, "", ParameterScale.Bool),
            ])
    {
        Prepare(SampleRate, BlockSize);
        Reset();
    }

    public override void Prepare(int sampleRate, int blockSize)
    {
        base.Prepare(sampleRate, blockSize);
        _gainSmoother.Prepare(sampleRate, 8f);
        if (_pullScratch.Length < blockSize * 2)
        {
            _pullScratch = new float[blockSize * 2];
        }

        // ~22 ms jitter cushion cleanly absorbs 10 ms Windows WASAPI capture packets even at 128-frame (2.9 ms) blocks
        int targetFrames = Math.Max(blockSize * 2, sampleRate * 22 / 1000);
        _targetJitterFloats = targetFrames * 2;
        _maxJitterFloats = _targetJitterFloats * 3;
        _priming = true;
    }

    public override void Reset()
    {
        base.Reset();
        _captureRing.Clear();
        _priming = true;
        _gainSmoother.Reset(AudioConstants.DbToLinear(GetParameter(ParamGainDb)));
    }

    /// <summary>
    /// Called by the Windows WASAPI capture callback thread to push resampled interleaved stereo floats.
    /// </summary>
    public void PushCapturedInterleavedStereo(ReadOnlySpan<float> interleavedStereo)
    {
        _captureRing.Write(interleavedStereo);
    }

    public void ClearCaptureBuffer()
    {
        _captureRing.Clear();
        _priming = true;
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer output = ctx.GetAudioOut(OutAudio);
        if (ctx.IsOfflineRender || GetParameter(ParamMute) >= 0.5f || !_isCapturing)
        {
            output.Clear();
            UpdateAudioMeters(output);
            return;
        }

        int requested = ctx.BlockSize * 2;
        Span<float> scratch = _pullScratch.AsSpan(0, requested);
        int available = _captureRing.AvailableToRead;

        if (_priming)
        {
            if (available < _targetJitterFloats)
            {
                output.Clear();
                UpdateAudioMeters(output);
                return;
            }
            _priming = false;
        }

        // Trim gradual crystal-clock drift between independent mic & speaker hardware keeping L/R alignment
        if (available > _maxJitterFloats)
        {
            int excess = (available - _targetJitterFloats) & ~1;
            if (excess > 0)
            {
                _captureRing.Discard(excess);
            }
        }

        int read = _captureRing.Read(scratch);
        if (read < requested)
        {
            // Soft short fade-out on partial read eliminates harsh digital clicks if an OS capture packet stalls
            if (read >= 4)
            {
                int fadeStart = Math.Max(0, read - 16) & ~1;
                int fadePairs = (read - fadeStart) / 2;
                for (int p = 0; p < fadePairs; p++)
                {
                    float fg = 1.0f - (float)(p + 1) / (fadePairs + 1);
                    scratch[fadeStart + p * 2] *= fg;
                    scratch[fadeStart + p * 2 + 1] *= fg;
                }
            }
            scratch.Slice(read).Clear();
            if (read == 0)
            {
                _priming = true;
            }
        }

        float targetGain = AudioConstants.DbToLinear(GetParameter(ParamGainDb));
        float[] dstL = output.Left;
        float[] dstR = output.Right;
        for (int i = 0; i < ctx.BlockSize; i++)
        {
            float g = _gainSmoother.Next(targetGain);
            dstL[i] = scratch[i * 2] * g;
            dstR[i] = scratch[i * 2 + 1] * g;
        }

        UpdateAudioMeters(output);
    }

    public override void WriteCustomState(Utf8JsonWriter writer)
    {
        writer.WriteString("captureMode", _captureMode.ToString());
        if (!string.IsNullOrEmpty(_deviceId))
        {
            writer.WriteString("deviceId", _deviceId);
        }
    }

    public override void ReadCustomState(JsonElement element)
    {
        if (element.TryGetProperty("captureMode", out JsonElement cm) &&
            cm.ValueKind == JsonValueKind.String &&
            Enum.TryParse<AudioCaptureMode>(cm.GetString(), ignoreCase: true, out AudioCaptureMode parsed))
        {
            _captureMode = parsed;
        }
        if (element.TryGetProperty("deviceId", out JsonElement dev) && dev.ValueKind == JsonValueKind.String)
        {
            _deviceId = dev.GetString() ?? string.Empty;
        }
    }
}
