using System.Diagnostics;
using ModularAudioRouter.Core.Engine;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace ModularAudioRouter.Audio.Windows;

public sealed class WasapiOutputDriver : IDisposable
{
    private readonly object _lock = new();
    private readonly AudioEngine _engine;
    private WasapiPlayer? _player;
    private MMDevice? _device;
    private Thread? _fallbackThread;
    private CancellationTokenSource? _fallbackCts;

    private string? _activeDeviceId;
    private string _activeDeviceName = "Default";
    private int _latencyMs = 30;
    private volatile bool _isRunning;
    private volatile bool _usingFallbackClock;
    private string? _lastError;

    public bool IsRunning => _isRunning;
    public bool UsingFallbackClock => _usingFallbackClock;
    public string? ActiveDeviceId => _activeDeviceId;
    public string ActiveDeviceName => _activeDeviceName;
    public int LatencyMs => _latencyMs;
    public string? LastError => Volatile.Read(ref _lastError);

    public WasapiOutputDriver(AudioEngine engine)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
    }

    public bool Start(string? deviceId = null, int latencyMs = 30)
    {
        Stop();

        lock (_lock)
        {
            _latencyMs = Math.Clamp(latencyMs, 10, 200);
            Volatile.Write(ref _lastError, null);
            _usingFallbackClock = false;

            if (OperatingSystem.IsWindows())
            {
                MMDevice? device = WasapiDeviceEnumerator.ResolveDevice(DataFlow.Render, deviceId);
                if (device is not null)
                {
                    try
                    {
                        _device = device;
                        _activeDeviceId = device.ID;
                        _activeDeviceName = device.FriendlyName;

                        ISampleProvider provider = new EngineBlockSampleProvider(_engine);
                        int deviceRate;
                        using (AudioClient probeClient = device.CreateAudioClient())
                        {
                            deviceRate = probeClient.MixFormat.SampleRate;
                        }
                        if (deviceRate != _engine.SampleRate && deviceRate >= 8000)
                        {
                            provider = new WdlResamplingSampleProvider(provider, deviceRate);
                        }

                        WasapiPlayer player = new WasapiPlayerBuilder()
                            .WithDevice(device)
                            .WithSharedMode()
                            .WithEventSync()
                            .WithLatency(_latencyMs)
                            .WithMmcssThreadPriority("Pro Audio")
                            .Build();

                        player.PlaybackStopped += OnPlaybackStopped;
                        player.Init(provider);
                        player.Play();

                        _player = player;
                        _isRunning = true;
                        return true;
                    }
                    catch (Exception ex)
                    {
                        Volatile.Write(ref _lastError, $"WASAPI start failed ({ex.Message}); running headless clock.");
                        CleanupWasapiLocked();
                    }
                }
                else
                {
                    Volatile.Write(ref _lastError, "No active Windows speaker output device found; running headless clock.");
                }
            }
            else
            {
                Volatile.Write(ref _lastError, "WASAPI output requires Windows; running headless clock.");
            }

            StartFallbackClockLocked();
            return false;
        }
    }

    public bool SwitchDevice(string? deviceId, int latencyMs = 30) => Start(deviceId, latencyMs);

    public void Stop()
    {
        Thread? fallbackThread;
        CancellationTokenSource? fallbackCts;

        lock (_lock)
        {
            _isRunning = false;
            _usingFallbackClock = false;
            CleanupWasapiLocked();

            fallbackThread = _fallbackThread;
            _fallbackThread = null;
            fallbackCts = _fallbackCts;
            _fallbackCts = null;
        }

        try { fallbackCts?.Cancel(); } catch { }
        if (fallbackThread is not null && fallbackThread.IsAlive && fallbackThread != Thread.CurrentThread)
        {
            fallbackThread.Join(1000);
        }
        fallbackCts?.Dispose();
    }

    private void OnPlaybackStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception is not null)
        {
            Volatile.Write(ref _lastError, $"Audio device stopped: {e.Exception.Message}");
        }
    }

    private void CleanupWasapiLocked()
    {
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

    private void StartFallbackClockLocked()
    {
        _activeDeviceId = null;
        _activeDeviceName = "Headless Clock (No Speaker)";
        _usingFallbackClock = true;
        _isRunning = true;

        var cts = new CancellationTokenSource();
        _fallbackCts = cts;
        _fallbackThread = new Thread(() => FallbackClockLoop(cts.Token))
        {
            Name = "FallbackAudioClock",
            IsBackground = true,
        };
        _fallbackThread.Start();
    }

    private void FallbackClockLoop(CancellationToken ct)
    {
        float[] scratch = new float[_engine.BlockSize * 2];
        double blockDurationMs = (double)_engine.BlockSize * 1000.0 / _engine.SampleRate;
        var sw = Stopwatch.StartNew();
        double nextTickMs = 0.0;

        while (!ct.IsCancellationRequested)
        {
            if (scratch.Length != _engine.BlockSize * 2)
            {
                scratch = new float[_engine.BlockSize * 2];
                blockDurationMs = (double)_engine.BlockSize * 1000.0 / _engine.SampleRate;
            }

            _engine.ProcessBlockInterleaved(scratch);
            nextTickMs += blockDurationMs;
            double waitMs = nextTickMs - sw.Elapsed.TotalMilliseconds;
            if (waitMs > 1.0)
            {
                Thread.Sleep((int)waitMs);
            }
            else if (waitMs < -100.0)
            {
                nextTickMs = sw.Elapsed.TotalMilliseconds;
            }
        }
    }

    public void Dispose()
    {
        Stop();
    }
}
