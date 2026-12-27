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
    private WasapiAudioMode _requestedMode = WasapiAudioMode.Shared;
    private WasapiAudioMode _activeMode = WasapiAudioMode.Shared;
    private bool _useRawMode;
    private bool _isRawActive;
    private double _actualLatencyMs = 30.0;
    private volatile bool _isRunning;
    private volatile bool _usingFallbackClock;
    private string? _lastError;
    private string _modeStatusSummary = "Shared";

    public bool IsRunning => _isRunning;
    public bool UsingFallbackClock => _usingFallbackClock;
    public string? ActiveDeviceId => _activeDeviceId;
    public string ActiveDeviceName => _activeDeviceName;
    public int LatencyMs => _latencyMs;
    public double ActualLatencyMs => Volatile.Read(ref _actualLatencyMs);
    public WasapiAudioMode RequestedMode => _requestedMode;
    public WasapiAudioMode ActiveMode => _activeMode;
    public bool UseRawMode => _useRawMode;
    public bool IsRawActive => _isRawActive;
    public bool IsExclusiveActive => _isRunning && !_usingFallbackClock && _activeMode == WasapiAudioMode.Exclusive;
    public bool IsLowLatencyActive => _isRunning && !_usingFallbackClock && (_activeMode == WasapiAudioMode.LowLatencyShared || _activeMode == WasapiAudioMode.Exclusive);
    public string ModeStatusSummary => Volatile.Read(ref _modeStatusSummary);
    public string? LastError => Volatile.Read(ref _lastError);

    public WasapiOutputDriver(AudioEngine engine)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
    }

    public bool Start(
        string? deviceId = null,
        int latencyMs = 30,
        WasapiAudioMode? mode = null,
        bool? useRawMode = null)
    {
        Stop();

        lock (_lock)
        {
            _latencyMs = Math.Clamp(latencyMs, 3, 200);
            if (mode.HasValue) _requestedMode = mode.Value;
            if (useRawMode.HasValue) _useRawMode = useRawMode.Value;

            Volatile.Write(ref _lastError, null);
            _usingFallbackClock = false;
            _activeMode = WasapiAudioMode.Shared;
            _isRawActive = false;
            Volatile.Write(ref _actualLatencyMs, _latencyMs);
            Volatile.Write(ref _modeStatusSummary, "Headless");

            if (OperatingSystem.IsWindows())
            {
                MMDevice? device = WasapiDeviceEnumerator.ResolveDevice(DataFlow.Render, deviceId);
                if (device is not null)
                {
                    _device = device;
                    _activeDeviceId = device.ID;
                    _activeDeviceName = device.FriendlyName;

                    int deviceRate = _engine.SampleRate;
                    try
                    {
                        using AudioClient probeClient = device.CreateAudioClient();
                        deviceRate = probeClient.MixFormat.SampleRate;
                    }
                    catch
                    {
                        deviceRate = _engine.SampleRate;
                    }

                    // Try requested transport mode first; if Exclusive or Raw is rejected by the hardware/OS,
                    // gracefully cascade down to LowLatencyShared -> standard Shared so audio stays live!
                    if (TryStartWithModeLocked(device, deviceRate, _requestedMode, _useRawMode, out string? primaryErr))
                    {
                        return true;
                    }

                    if (_useRawMode && TryStartWithModeLocked(device, deviceRate, _requestedMode, false, out _))
                    {
                        Volatile.Write(ref _lastError, $"Raw APO bypass unsupported on device; running {_activeMode}.");
                        return true;
                    }

                    if (_requestedMode == WasapiAudioMode.Exclusive)
                    {
                        if (TryStartWithModeLocked(device, deviceRate, WasapiAudioMode.LowLatencyShared, false, out _) ||
                            TryStartWithModeLocked(device, deviceRate, WasapiAudioMode.Shared, false, out _))
                        {
                            Volatile.Write(ref _lastError, $"WASAPI Exclusive unavailable ({primaryErr}); fell back to {_modeStatusSummary}.");
                            return true;
                        }
                    }
                    else if (_requestedMode == WasapiAudioMode.LowLatencyShared)
                    {
                        if (TryStartWithModeLocked(device, deviceRate, WasapiAudioMode.Shared, false, out _))
                        {
                            Volatile.Write(ref _lastError, $"Low-Latency Shared unavailable ({primaryErr}); fell back to Shared.");
                            return true;
                        }
                    }

                    Volatile.Write(ref _lastError, $"WASAPI start failed ({primaryErr}); running headless clock.");
                    CleanupWasapiLocked();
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

    private bool TryStartWithModeLocked(
        MMDevice device,
        int deviceRate,
        WasapiAudioMode mode,
        bool rawMode,
        out string? error)
    {
        error = null;
        if (!OperatingSystem.IsWindows())
        {
            error = "Requires Windows";
            return false;
        }

        WasapiPlayer? player = null;
        try
        {
            ISampleProvider provider = new EngineBlockSampleProvider(_engine);
            if (mode != WasapiAudioMode.Exclusive && deviceRate != _engine.SampleRate && deviceRate >= 8000)
            {
                provider = new WdlResamplingSampleProvider(provider, deviceRate);
            }

            WasapiPlayerBuilder builder = new WasapiPlayerBuilder()
                .WithDevice(device)
                .WithEventSync()
                .WithLatency(_latencyMs)
                .WithMmcssThreadPriority("Pro Audio");

            switch (mode)
            {
                case WasapiAudioMode.Exclusive:
                    builder = builder.WithExclusiveMode();
                    break;
                case WasapiAudioMode.LowLatencyShared:
                    builder = builder.WithSharedMode().WithLowLatency(required: false);
                    break;
                default:
                    builder = builder.WithSharedMode();
                    break;
            }

            if (rawMode)
            {
                builder = builder.WithRawMode();
            }

            player = builder.Build();
            player.PlaybackStopped += OnPlaybackStopped;
            player.Init(provider);
            player.Play();

            _player = player;
            _isRunning = true;
            _isRawActive = rawMode;

            double effMs = player.LatencyMilliseconds > 0.1 ? player.LatencyMilliseconds : _latencyMs;
            Volatile.Write(ref _actualLatencyMs, effMs);

            if (mode == WasapiAudioMode.Exclusive)
            {
                _activeMode = WasapiAudioMode.Exclusive;
                Volatile.Write(ref _modeStatusSummary, rawMode ? $"Exclusive+Raw ({effMs:0.0} ms)" : $"Exclusive ({effMs:0.0} ms)");
            }
            else if (mode == WasapiAudioMode.LowLatencyShared && player.LowLatencyActive)
            {
                _activeMode = WasapiAudioMode.LowLatencyShared;
                Volatile.Write(ref _modeStatusSummary, rawMode ? $"Low-Lat Shared+Raw ({effMs:0.0} ms)" : $"Low-Lat Shared ({effMs:0.0} ms)");
            }
            else
            {
                _activeMode = WasapiAudioMode.Shared;
                string suffix = !string.IsNullOrEmpty(player.LowLatencyUnavailableReason) ? " [Std]" : "";
                Volatile.Write(ref _modeStatusSummary, rawMode ? $"Shared+Raw{suffix} ({effMs:0.0} ms)" : $"Shared{suffix} ({effMs:0.0} ms)");
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            if (player is not null)
            {
                try { player.PlaybackStopped -= OnPlaybackStopped; } catch { }
                try { player.Stop(); } catch { }
                try { player.Dispose(); } catch { }
            }
            return false;
        }
    }

    public bool SwitchDevice(string? deviceId, int latencyMs = 30, WasapiAudioMode? mode = null, bool? useRawMode = null)
        => Start(deviceId, latencyMs, mode, useRawMode);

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
        Volatile.Write(ref _modeStatusSummary, "Headless Clock");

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
