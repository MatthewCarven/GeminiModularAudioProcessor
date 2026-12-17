using System.Text.Json;
using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

public sealed class SpeakerOutModule : ModuleBase, ISpeakerSinkModule
{
    public const int InAudio = 0;

    public const int ParamVolumeDb = 0;
    public const int ParamMute = 1;
    public const int ParamSoftLimit = 2;

    private readonly AdaptiveDriftBuffer _dedicatedBuffer = new(48000 * 2); // ~1.36s stereo headroom + PI drift ASRC
    private float[] _renderedL = new float[AudioConstants.DefaultBlockSize];
    private float[] _renderedR = new float[AudioConstants.DefaultBlockSize];
    private float[] _interleavedScratch = new float[AudioConstants.DefaultBlockSize * 2];
    private ParameterSmoother _volSmoother;
    private volatile bool _clipped;
    private volatile bool _useDedicatedOutput;

    private string _deviceId = string.Empty;
    private string _deviceName = string.Empty;
    private string? _statusError;

    public override string TypeId => "speaker_out";
    public override string DisplayName => "Speaker Out";
    public override ModuleCategory Category => ModuleCategory.Output;

    public bool Clipped => _clipped;
    public void ResetClip() => _clipped = false;

    /// <summary>
    /// Selected Windows WASAPI Render Device ID. Empty string routes to the primary/default output bus.
    /// </summary>
    public string DeviceId
    {
        get => _deviceId;
        set => _deviceId = value ?? string.Empty;
    }

    /// <summary>
    /// Cached friendly name of the selected output device for display &amp; saved-patch fallback.
    /// </summary>
    public string DeviceName
    {
        get => _deviceName;
        set => _deviceName = value ?? string.Empty;
    }

    public string? StatusError
    {
        get => Volatile.Read(ref _statusError);
        set => Volatile.Write(ref _statusError, value);
    }

    /// <summary>
    /// True while a dedicated per-node WASAPI player is actively pulling this module's stereo ring buffer.
    /// When true, audio is isolated to that device instead of being summed into the primary master bus.
    /// </summary>
    public bool UseDedicatedOutput => _useDedicatedOutput;

    public int DedicatedAvailableToRead => _dedicatedBuffer.AvailableToRead;
    public float DedicatedFillMs => _dedicatedBuffer.LiveFillMs;
    public float DedicatedDriftPpm => _dedicatedBuffer.LiveDriftPpm;

    public SpeakerOutModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InAudio, "Audio In", PortKind.Audio, PortDirection.Input, "Stereo audio routed to speakers"),
            ],
            [],
            [
                new ParameterDescriptor(ParamVolumeDb, "volume_db", "Volume", -60f, 6f, 0f, "dB"),
                new ParameterDescriptor(ParamMute, "mute", "Mute", 0f, 1f, 0f, "", ParameterScale.Bool),
                new ParameterDescriptor(ParamSoftLimit, "soft_limit", "Soft Limiter", 0f, 1f, 1f, "", ParameterScale.Bool),
            ])
    {
        Prepare(SampleRate, BlockSize);
        Reset();
    }

    public void SetDedicatedOutputActive(bool active)
    {
        _dedicatedBuffer.Reset();
        _useDedicatedOutput = active;
    }

    public void ReadDedicatedAdaptiveStereo(Span<float> destination) => _dedicatedBuffer.ReadInterleavedStereo(destination);

    public override void Prepare(int sampleRate, int blockSize)
    {
        base.Prepare(sampleRate, blockSize);
        _volSmoother.Prepare(sampleRate, 8f);
        if (_renderedL.Length != blockSize)
        {
            _renderedL = new float[blockSize];
            _renderedR = new float[blockSize];
        }
        if (_interleavedScratch.Length < blockSize * 2)
        {
            _interleavedScratch = new float[blockSize * 2];
        }
        _dedicatedBuffer.Configure(sampleRate, blockSize, targetLatencyMs: 28);
    }

    public override void Reset()
    {
        base.Reset();
        Array.Clear(_renderedL);
        Array.Clear(_renderedR);
        _dedicatedBuffer.Reset();
        _volSmoother.Reset(AudioConstants.DbToLinear(GetParameter(ParamVolumeDb)));
        _clipped = false;
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer input = ctx.GetAudioIn(InAudio);
        bool muted = GetParameter(ParamMute) >= 0.5f;
        bool softLimit = GetParameter(ParamSoftLimit) >= 0.5f;
        float targetVol = muted ? 0f : AudioConstants.DbToLinear(GetParameter(ParamVolumeDb));

        float[] srcL = input.Left;
        float[] srcR = input.Right;
        float peakL = 0f;
        float peakR = 0f;

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            float v = _volSmoother.Next(targetVol);
            float l = srcL[i] * v;
            float r = srcR[i] * v;

            if (MathF.Abs(l) > 1.0f || MathF.Abs(r) > 1.0f)
            {
                _clipped = true;
            }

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

            _renderedL[i] = l;
            _renderedR[i] = r;
            peakL = MathF.Max(peakL, MathF.Abs(l));
            peakR = MathF.Max(peakR, MathF.Abs(r));
        }

        if (_useDedicatedOutput && !ctx.IsOfflineRender)
        {
            int count = ctx.BlockSize * 2;
            for (int i = 0; i < ctx.BlockSize; i++)
            {
                _interleavedScratch[i * 2] = _renderedL[i];
                _interleavedScratch[i * 2 + 1] = _renderedR[i];
            }
            _dedicatedBuffer.WriteInterleavedStereo(_interleavedScratch.AsSpan(0, count));
        }

        SetRawAudioMeterPeaks(peakL, peakR);
    }

    public void ConsumeRenderedOutput(Span<float> mixLeft, Span<float> mixRight)
    {
        if (_useDedicatedOutput)
        {
            return;
        }

        int n = Math.Min(_renderedL.Length, Math.Min(mixLeft.Length, mixRight.Length));
        for (int i = 0; i < n; i++)
        {
            mixLeft[i] += _renderedL[i];
            mixRight[i] += _renderedR[i];
        }
    }

    public override void WriteCustomState(Utf8JsonWriter writer)
    {
        if (!string.IsNullOrEmpty(_deviceId))
        {
            writer.WriteString("deviceId", _deviceId);
        }
        if (!string.IsNullOrEmpty(_deviceName))
        {
            writer.WriteString("deviceName", _deviceName);
        }
    }

    public override void ReadCustomState(JsonElement element)
    {
        if (element.TryGetProperty("deviceId", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String)
        {
            _deviceId = idEl.GetString() ?? string.Empty;
        }
        if (element.TryGetProperty("deviceName", out JsonElement nameEl) && nameEl.ValueKind == JsonValueKind.String)
        {
            _deviceName = nameEl.GetString() ?? string.Empty;
        }
    }
}
