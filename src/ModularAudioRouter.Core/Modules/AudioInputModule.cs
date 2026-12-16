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
/// Hardware WASAPI drivers push resampled stereo float32 frames into this module's lock-free ring buffer.
/// </summary>
public sealed class AudioInputModule : ModuleBase
{
    public const int OutAudio = 0;
    public const int ParamGainDb = 0;
    public const int ParamMute = 1;

    private readonly SpscRingBuffer _captureRing = new(48000 * 2); // ~1 second stereo headroom
    private ParameterSmoother _gainSmoother;
    private float[] _pullScratch = new float[AudioConstants.DefaultBlockSize * 2];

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
    }

    public override void Reset()
    {
        base.Reset();
        _captureRing.Clear();
        _gainSmoother.Reset(AudioConstants.DbToLinear(GetParameter(ParamGainDb)));
    }

    /// <summary>
    /// Called by the Windows WASAPI capture callback thread to push resampled interleaved stereo floats.
    /// </summary>
    public void PushCapturedInterleavedStereo(ReadOnlySpan<float> interleavedStereo)
    {
        _captureRing.Write(interleavedStereo);
    }

    public void ClearCaptureBuffer() => _captureRing.Clear();

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer output = ctx.GetAudioOut(OutAudio);
        if (ctx.IsOfflineRender || GetParameter(ParamMute) >= 0.5f || !_isCapturing)
        {
            output.Clear();
            UpdateAudioMeters(output);
            return;
        }

        Span<float> scratch = _pullScratch.AsSpan(0, ctx.BlockSize * 2);
        int read = _captureRing.Read(scratch);
        if (read < scratch.Length)
        {
            scratch.Slice(read).Clear();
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
