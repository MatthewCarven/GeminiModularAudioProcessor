using ModularAudioRouter.Core.Engine;
using ModularAudioRouter.Core.Modules;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace ModularAudioRouter.Audio.Windows;

/// <summary>
/// Pulls interleaved stereo float32 audio from a <see cref="SpeakerOutModule"/>'s dedicated <see cref="Core.Dsp.AdaptiveDriftBuffer"/>
/// using PI-controlled Cubic Hermite ASRC so secondary output devices stay smoothly clock-locked with zero drift clicks.
/// </summary>
public sealed class SpeakerRingSampleProvider : ISampleProvider
{
    private readonly SpeakerOutModule _module;
    private readonly Func<bool>? _isMasterMuted;

    public WaveFormat WaveFormat { get; }

    public SpeakerRingSampleProvider(SpeakerOutModule module, int engineSampleRate, Func<bool>? isMasterMuted = null)
    {
        _module = module ?? throw new ArgumentNullException(nameof(module));
        _isMasterMuted = isMasterMuted;
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(engineSampleRate, 2);
    }

    public int Read(Span<float> buffer)
    {
        _module.ReadDedicatedAdaptiveStereo(buffer);
        if (_isMasterMuted is not null && _isMasterMuted())
        {
            buffer.Clear();
        }
        return buffer.Length;
    }

    public int Read(float[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
}

/// <summary>
/// Dedicated per-node WASAPI render stream bound to a specific <see cref="SpeakerOutModule"/>.
/// Enables simultaneous routing to multiple hardware/virtual Windows output devices (e.g. Headphones + Studio Monitors + VB-Cable).
/// </summary>
public sealed class WasapiSpeakerOutputSession : IDisposable
{
    private readonly SpeakerOutModule _module;
    private readonly int _engineSampleRate;
    private readonly int _latencyMs;
    private readonly Func<bool>? _isMasterMuted;
    private WasapiPlayer? _player;
    private MMDevice? _device;

    public string ActiveDeviceId { get; private set; } = string.Empty;
    public string ActiveDeviceName { get; private set; } = string.Empty;
    public bool IsRunning => _player is not null;

    public WasapiSpeakerOutputSession(SpeakerOutModule module, int engineSampleRate, int latencyMs, Func<bool>? isMasterMuted = null)
    {
        _module = module;
        _engineSampleRate = engineSampleRate;
        _latencyMs = Math.Clamp(latencyMs, 3, 200);
        _isMasterMuted = isMasterMuted;
    }

    public bool Start()
    {
        Stop();
        _module.StatusError = null;

        if (!OperatingSystem.IsWindows())
        {
            _module.StatusError = "Dedicated WASAPI output requires Windows.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(_module.DeviceId))
        {
            return false;
        }

        MMDevice? device = WasapiDeviceEnumerator.ResolveExactDevice(DataFlow.Render, _module.DeviceId);
        if (device is null)
        {
            _module.StatusError = "Device unavailable (using Default)";
            return false;
        }

        try
        {
            _device = device;
            ActiveDeviceId = device.ID;
            ActiveDeviceName = device.FriendlyName;
            _module.DeviceName = ActiveDeviceName;

            ISampleProvider provider = new SpeakerRingSampleProvider(_module, _engineSampleRate, _isMasterMuted);
            int deviceRate;
            using (AudioClient probeClient = device.CreateAudioClient())
            {
                deviceRate = probeClient.MixFormat.SampleRate;
            }
            if (deviceRate != _engineSampleRate && deviceRate >= 8000)
            {
                provider = new WdlResamplingSampleProvider(provider, deviceRate);
            }

            WasapiPlayer player = new WasapiPlayerBuilder()
                .WithDevice(device)
                .WithSharedMode()
                .WithLowLatency(required: false)
                .WithEventSync()
                .WithLatency(_latencyMs)
                .WithMmcssThreadPriority("Pro Audio")
                .Build();

            player.PlaybackStopped += OnPlaybackStopped;
            _module.SetDedicatedOutputActive(true);
            player.Init(provider);
            player.Play();

            _player = player;
            return true;
        }
        catch (Exception ex)
        {
            _module.StatusError = ex.Message;
            Stop();
            return false;
        }
    }

    private void OnPlaybackStopped(object? sender, StoppedEventArgs e)
    {
        _module.SetDedicatedOutputActive(false);
        if (e.Exception is not null)
        {
            _module.StatusError = e.Exception.Message;
        }
    }

    public void Stop()
    {
        _module.SetDedicatedOutputActive(false);
        if (!OperatingSystem.IsWindows())
        {
            _player = null;
            _device = null;
            return;
        }

        if (_player is not null)
        {
            try
            {
                _player.PlaybackStopped -= OnPlaybackStopped;
                _player.Stop();
            }
            catch { }
            try { _player.Dispose(); } catch { }
            _player = null;
        }

        if (_device is not null)
        {
            try { _device.Dispose(); } catch { }
            _device = null;
        }
    }

    public void Dispose() => Stop();
}

/// <summary>
/// Manages dedicated per-node WASAPI speaker output streams mapped by <see cref="SpeakerOutModule"/> NodeId.
/// SpeakerOut nodes with empty <see cref="SpeakerOutModule.DeviceId"/> continue routing through the primary master bus.
/// </summary>
public sealed class WasapiSpeakerOutputManager : IDisposable
{
    private readonly Dictionary<int, WasapiSpeakerOutputSession> _sessions = [];
    private readonly Func<bool>? _isMasterMuted;

    public WasapiSpeakerOutputManager(Func<bool>? isMasterMuted = null)
    {
        _isMasterMuted = isMasterMuted;
    }

    public bool ConfigureNode(SpeakerOutModule module, int engineSampleRate, int latencyMs, bool hardwareAudioEnabled)
    {
        StopNode(module.Id);
        module.StatusError = null;

        if (string.IsNullOrWhiteSpace(module.DeviceId))
        {
            module.SetDedicatedOutputActive(false);
            return true;
        }

        if (!hardwareAudioEnabled)
        {
            module.SetDedicatedOutputActive(false);
            return true;
        }

        var session = new WasapiSpeakerOutputSession(module, engineSampleRate, latencyMs, _isMasterMuted);
        if (session.Start())
        {
            _sessions[module.Id] = session;
            return true;
        }

        session.Dispose();
        return false;
    }

    public void ReconcileGraph(PatchGraph graph, int engineSampleRate, int latencyMs, bool hardwareAudioEnabled)
    {
        StopAll();
        foreach (PatchNode node in graph.Nodes)
        {
            if (node.Module is SpeakerOutModule spk && !string.IsNullOrWhiteSpace(spk.DeviceId))
            {
                ConfigureNode(spk, engineSampleRate, latencyMs, hardwareAudioEnabled);
            }
        }
    }

    public void StopNode(int nodeId)
    {
        if (_sessions.Remove(nodeId, out WasapiSpeakerOutputSession? session))
        {
            session.Dispose();
        }
    }

    public void StopAll()
    {
        foreach (WasapiSpeakerOutputSession session in _sessions.Values)
        {
            session.Dispose();
        }
        _sessions.Clear();
    }

    public void Dispose() => StopAll();
}
