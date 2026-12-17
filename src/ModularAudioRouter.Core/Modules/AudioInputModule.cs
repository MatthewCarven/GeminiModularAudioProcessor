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
/// Hardware WASAPI drivers push resampled stereo float32 frames into an <see cref="AdaptiveDriftBuffer"/>
/// whose critically damped PI clock-drift follower + Cubic Hermite ASRC eliminates periodic crystal-drift clicks
/// across independent Mic ADC and Speaker DAC hardware clocks.
/// </summary>
public sealed class AudioInputModule : ModuleBase
{
    public const int OutAudio = 0;
    public const int ParamGainDb = 0;
    public const int ParamMute = 1;

    private readonly AdaptiveDriftBuffer _driftBuffer = new(48000 * 2); // ~1.36s headroom (pow2 = 131072)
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

    public int CaptureAvailableToRead => _driftBuffer.AvailableToRead;
    public float LiveBufferFillMs => _driftBuffer.LiveFillMs;
    public float LiveDriftPpm => _driftBuffer.LiveDriftPpm;
    public long CaptureUnderruns => _driftBuffer.UnderrunCount;
    public long CaptureResyncs => _driftBuffer.ResyncCount;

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
        _driftBuffer.Configure(sampleRate, blockSize, targetLatencyMs: 25);
    }

    public override void Reset()
    {
        base.Reset();
        _driftBuffer.Reset();
        bool muted = GetParameter(ParamMute) >= 0.5f;
        _gainSmoother.Reset(muted ? 0f : AudioConstants.DbToLinear(GetParameter(ParamGainDb)));
    }

    /// <summary>
    /// Called by the Windows WASAPI capture callback thread to push resampled interleaved stereo floats.
    /// </summary>
    public void PushCapturedInterleavedStereo(ReadOnlySpan<float> interleavedStereo)
    {
        _driftBuffer.WriteInterleavedStereo(interleavedStereo);
    }

    public void ClearCaptureBuffer() => _driftBuffer.Reset();

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer output = ctx.GetAudioOut(OutAudio);
        if (ctx.IsOfflineRender || !_isCapturing)
        {
            output.Clear();
            UpdateAudioMeters(output);
            return;
        }

        // Keep adaptive drift buffer drained and PI-locked even while muted so unmuting is instant & click-free
        Span<float> scratch = _pullScratch.AsSpan(0, ctx.BlockSize * 2);
        _driftBuffer.ReadInterleavedStereo(scratch);

        bool muted = GetParameter(ParamMute) >= 0.5f;
        float targetGain = muted ? 0f : AudioConstants.DbToLinear(GetParameter(ParamGainDb));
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
