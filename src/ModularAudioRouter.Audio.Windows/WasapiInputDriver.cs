using System.Runtime.InteropServices;
using ModularAudioRouter.Core.Modules;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace ModularAudioRouter.Audio.Windows;

/// <summary>
/// Converts raw WASAPI capture buffers (IEEE float32 or PCM 16/24/32-bit, any channel count, any sample rate)
/// to interleaved stereo float32 at the engine's canonical sample rate using 4-point Cubic Hermite resampling.
/// </summary>
public sealed class CaptureFormatConverter
{
    private float[] _stereoIn = new float[4096];
    private float[] _resampledOut = new float[4096];
    private double _phase;

    // 3-sample streaming history per channel for seamless 4-point Cubic Hermite interpolation across chunk edges
    private float _histL0, _histL1, _histL2; // oldest -> newest (-3, -2, -1)
    private float _histR0, _histR1, _histR2;
    private bool _hasHistory;

    public ReadOnlySpan<float> ConvertToStereoFloat(
        ReadOnlySpan<byte> buffer,
        WaveFormat sourceFormat,
        int targetSampleRate,
        bool isSilent = false)
    {
        int bytesRecorded = buffer.Length;
        if (bytesRecorded <= 0 || sourceFormat.Channels <= 0)
        {
            return ReadOnlySpan<float>.Empty;
        }

        int channels = sourceFormat.Channels;
        int bytesPerSample = sourceFormat.BitsPerSample / 8;
        int frameBytes = channels * bytesPerSample;
        if (frameBytes <= 0)
        {
            return ReadOnlySpan<float>.Empty;
        }

        int inFrames = bytesRecorded / frameBytes;
        if (inFrames <= 0)
        {
            return ReadOnlySpan<float>.Empty;
        }

        if (_stereoIn.Length < inFrames * 2)
        {
            _stereoIn = new float[inFrames * 2];
        }

        if (isSilent)
        {
            _stereoIn.AsSpan(0, inFrames * 2).Clear();
        }
        else
        {
            bool isFloat = sourceFormat.Encoding == WaveFormatEncoding.IeeeFloat ||
                           (sourceFormat is WaveFormatExtensible ext && ext.SubFormat == new Guid("00000003-0000-0010-8000-00aa00389b71"));

            if (isFloat && bytesPerSample == 4)
            {
                ReadOnlySpan<float> floats = MemoryMarshal.Cast<byte, float>(buffer.Slice(0, inFrames * frameBytes));
                for (int f = 0; f < inFrames; f++)
                {
                    int baseIdx = f * channels;
                    float l = floats[baseIdx];
                    float r = channels > 1 ? floats[baseIdx + 1] : l;
                    _stereoIn[f * 2] = l;
                    _stereoIn[f * 2 + 1] = r;
                }
            }
            else if (bytesPerSample == 2)
            {
                ReadOnlySpan<short> shorts = MemoryMarshal.Cast<byte, short>(buffer.Slice(0, inFrames * frameBytes));
                const float inv16 = 1f / 32768f;
                for (int f = 0; f < inFrames; f++)
                {
                    int baseIdx = f * channels;
                    float l = shorts[baseIdx] * inv16;
                    float r = channels > 1 ? shorts[baseIdx + 1] * inv16 : l;
                    _stereoIn[f * 2] = l;
                    _stereoIn[f * 2 + 1] = r;
                }
            }
            else if (bytesPerSample == 3)
            {
                // 24-bit little-endian signed PCM (common on USB audio interfaces & studio mics)
                const float inv24 = 1f / 8388608f;
                for (int f = 0; f < inFrames; f++)
                {
                    int b0 = f * frameBytes;
                    int sL = (buffer[b0] | (buffer[b0 + 1] << 8) | (buffer[b0 + 2] << 16));
                    if ((sL & 0x800000) != 0) sL |= unchecked((int)0xFF000000);
                    float l = sL * inv24;

                    float r = l;
                    if (channels > 1)
                    {
                        int b1 = b0 + 3;
                        int sR = (buffer[b1] | (buffer[b1 + 1] << 8) | (buffer[b1 + 2] << 16));
                        if ((sR & 0x800000) != 0) sR |= unchecked((int)0xFF000000);
                        r = sR * inv24;
                    }
                    _stereoIn[f * 2] = l;
                    _stereoIn[f * 2 + 1] = r;
                }
            }
            else if (!isFloat && bytesPerSample == 4)
            {
                ReadOnlySpan<int> ints = MemoryMarshal.Cast<byte, int>(buffer.Slice(0, inFrames * frameBytes));
                const float inv32 = 1f / 2147483648f;
                for (int f = 0; f < inFrames; f++)
                {
                    int baseIdx = f * channels;
                    float l = ints[baseIdx] * inv32;
                    float r = channels > 1 ? ints[baseIdx + 1] * inv32 : l;
                    _stereoIn[f * 2] = l;
                    _stereoIn[f * 2 + 1] = r;
                }
            }
            else
            {
                return ReadOnlySpan<float>.Empty;
            }
        }

        if (sourceFormat.SampleRate == targetSampleRate)
        {
            return _stereoIn.AsSpan(0, inFrames * 2);
        }

        // Smooth 4-point Cubic Hermite streaming resampler (much cleaner than linear for 44.1k <-> 48k mic audio!)
        double step = (double)sourceFormat.SampleRate / Math.Max(8000, targetSampleRate);
        int estimatedOutFrames = (int)Math.Ceiling(inFrames / step) + 8;
        if (_resampledOut.Length < estimatedOutFrames * 2)
        {
            _resampledOut = new float[estimatedOutFrames * 2];
        }

        if (!_hasHistory)
        {
            _histL0 = _histL1 = _histL2 = _stereoIn[0];
            _histR0 = _histR1 = _histR2 = _stereoIn[1];
            _hasHistory = true;
        }

        int outFrames = 0;
        while (_phase < inFrames)
        {
            // Interpolate at position (_phase - 2) so all 4 Hermite taps [i1-1, i1, i1+1, i1+2]
            // stay strictly inside [-3 .. inFrames-1] with zero edge clamping across chunk boundaries
            int i1 = (int)Math.Floor(_phase) - 2;
            float frac = (float)(_phase - (i1 + 2));

            GetStereoSample(i1 - 1, inFrames, out float lm1, out float rm1);
            GetStereoSample(i1, inFrames, out float l0, out float r0);
            GetStereoSample(i1 + 1, inFrames, out float l1, out float r1);
            GetStereoSample(i1 + 2, inFrames, out float l2, out float r2);

            _resampledOut[outFrames * 2] = CubicHermite(lm1, l0, l1, l2, frac);
            _resampledOut[outFrames * 2 + 1] = CubicHermite(rm1, r0, r1, r2, frac);
            outFrames++;
            _phase += step;
        }

        _phase -= inFrames;

        // Shift last 3 frames into streaming history
        if (inFrames >= 3)
        {
            _histL0 = _stereoIn[(inFrames - 3) * 2]; _histR0 = _stereoIn[(inFrames - 3) * 2 + 1];
            _histL1 = _stereoIn[(inFrames - 2) * 2]; _histR1 = _stereoIn[(inFrames - 2) * 2 + 1];
            _histL2 = _stereoIn[(inFrames - 1) * 2]; _histR2 = _stereoIn[(inFrames - 1) * 2 + 1];
        }
        else
        {
            for (int f = 0; f < inFrames; f++)
            {
                _histL0 = _histL1; _histL1 = _histL2; _histL2 = _stereoIn[f * 2];
                _histR0 = _histR1; _histR1 = _histR2; _histR2 = _stereoIn[f * 2 + 1];
            }
        }

        return _resampledOut.AsSpan(0, outFrames * 2);
    }

    private void GetStereoSample(int idx, int inFrames, out float l, out float r)
    {
        if (idx >= 0)
        {
            int c = Math.Min(idx, inFrames - 1);
            l = _stereoIn[c * 2];
            r = _stereoIn[c * 2 + 1];
            return;
        }

        switch (idx)
        {
            case -1: l = _histL2; r = _histR2; break;
            case -2: l = _histL1; r = _histR1; break;
            default: l = _histL0; r = _histR0; break;
        }
    }

    private static float CubicHermite(float ym1, float y0, float y1, float y2, float t)
    {
        float c0 = y0;
        float c1 = 0.5f * (y1 - ym1);
        float c2 = ym1 - 2.5f * y0 + 2.0f * y1 - 0.5f * y2;
        float c3 = 0.5f * (y2 - ym1) + 1.5f * (y0 - y1);
        return ((c3 * t + c2) * t + c1) * t + c0;
    }
}

public sealed class WasapiInputSession : IDisposable
{
    private readonly AudioInputModule _targetModule;
    private readonly int _engineSampleRate;
    private readonly WasapiAudioMode _requestedMode;
    private readonly int _bufferMs;
    private readonly CaptureFormatConverter _converter = new();
    private WasapiRecorder? _recorder;
    private MMDevice? _device;

    public AudioInputModule TargetModule => _targetModule;
    public bool IsRunning => _targetModule.IsCapturing;
    public double EffectiveLatencyMs => OperatingSystem.IsWindows() && _recorder is not null && _recorder.LatencyMilliseconds > 0
        ? _recorder.LatencyMilliseconds
        : _bufferMs;
    public bool LowLatencyActive => OperatingSystem.IsWindows() && _recorder is not null && _recorder.LowLatencyActive;

    public WasapiInputSession(
        AudioInputModule targetModule,
        int engineSampleRate,
        WasapiAudioMode requestedMode = WasapiAudioMode.Shared,
        int bufferMs = 30)
    {
        _targetModule = targetModule;
        _engineSampleRate = engineSampleRate;
        _requestedMode = requestedMode;
        _bufferMs = Math.Clamp(bufferMs, 5, 120);
    }

    public bool Start()
    {
        Stop();
        _targetModule.StatusError = null;
        _targetModule.ClearCaptureBuffer();

        if (!OperatingSystem.IsWindows())
        {
            _targetModule.StatusError = "WASAPI capture requires Windows.";
            return false;
        }

        DataFlow flow = _targetModule.CaptureMode == AudioCaptureMode.SystemLoopback
            ? DataFlow.Render
            : DataFlow.Capture;

        MMDevice? device = WasapiDeviceEnumerator.ResolveDevice(flow, _targetModule.DeviceId);
        if (device is null)
        {
            _targetModule.StatusError = _targetModule.CaptureMode == AudioCaptureMode.SystemLoopback
                ? "No speaker device found for System Audio Loopback."
                : "No microphone/capture device found.";
            return false;
        }

        try
        {
            _device = device;
            bool isLoopback = _targetModule.CaptureMode == AudioCaptureMode.SystemLoopback;

            // System loopback requires shared mode per WASAPI spec; live microphones benefit from IAudioClient3 low-latency!
            WasapiRecorderBuilder builder = new WasapiRecorderBuilder()
                .WithDevice(device)
                .WithEventSync()
                .WithBufferLength(_bufferMs)
                .WithMmcssThreadPriority("Pro Audio");

            if (isLoopback)
            {
                builder = builder.WithSharedMode().WithLoopbackCapture();
            }
            else if (_requestedMode == WasapiAudioMode.Exclusive)
            {
                // Try low-latency shared first (or exclusive with automatic shared fallback below)
                builder = builder.WithExclusiveMode();
            }
            else if (_requestedMode == WasapiAudioMode.LowLatencyShared)
            {
                builder = builder.WithSharedMode().WithLowLatency(required: false);
            }
            else
            {
                builder = builder.WithSharedMode();
            }

            try
            {
                _recorder = builder.Build();
                _recorder.DataAvailable += OnDataAvailable;
                _recorder.RecordingStopped += OnRecordingStopped;
                _recorder.StartRecording();
            }
            catch when (!isLoopback && _requestedMode == WasapiAudioMode.Exclusive)
            {
                // Graceful fallback if mic refuses Exclusive mode
                if (_recorder is not null)
                {
                    try { _recorder.Dispose(); } catch { }
                    _recorder = null;
                }

                _recorder = new WasapiRecorderBuilder()
                    .WithDevice(device)
                    .WithSharedMode()
                    .WithLowLatency(required: false)
                    .WithEventSync()
                    .WithBufferLength(_bufferMs)
                    .WithMmcssThreadPriority("Pro Audio")
                    .Build();
                _recorder.DataAvailable += OnDataAvailable;
                _recorder.RecordingStopped += OnRecordingStopped;
                _recorder.StartRecording();
            }

            _targetModule.IsCapturing = true;
            return true;
        }
        catch (Exception ex)
        {
            _targetModule.StatusError = ex.Message;
            Stop();
            return false;
        }
    }

    private void OnDataAvailable(ReadOnlySpan<byte> buffer, AudioClientBufferFlags flags, long devicePosition, long qpcPosition)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        WasapiRecorder? rec = _recorder;
        if (rec is null || buffer.IsEmpty)
        {
            return;
        }

        // Keep ring buffer clocked continuously even during OS-flagged Silent packets so capture never underruns
        bool silent = (flags & AudioClientBufferFlags.Silent) != 0;
        ReadOnlySpan<float> stereo = _converter.ConvertToStereoFloat(buffer, rec.WaveFormat, _engineSampleRate, silent);
        if (!stereo.IsEmpty)
        {
            _targetModule.PushCapturedInterleavedStereo(stereo);
        }
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        _targetModule.IsCapturing = false;
        if (e.Exception is not null)
        {
            _targetModule.StatusError = e.Exception.Message;
        }
    }

    public void Stop()
    {
        _targetModule.IsCapturing = false;
        if (!OperatingSystem.IsWindows())
        {
            _recorder = null;
            _device = null;
            return;
        }

        if (_recorder is not null)
        {
            try
            {
                _recorder.DataAvailable -= OnDataAvailable;
                _recorder.RecordingStopped -= OnRecordingStopped;
                _recorder.StopRecording();
            }
            catch { }
            try { _recorder.Dispose(); } catch { }
            _recorder = null;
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
/// Manages active WASAPI capture sessions mapped by AudioInputModule NodeId.
/// </summary>
public sealed class WasapiInputManager : IDisposable
{
    private readonly Dictionary<int, WasapiInputSession> _sessions = [];

    public double MaxActiveCaptureLatencyMs
    {
        get
        {
            double max = 0.0;
            foreach (WasapiInputSession s in _sessions.Values)
            {
                if (s.IsRunning && s.EffectiveLatencyMs > max)
                {
                    max = s.EffectiveLatencyMs;
                }
            }
            return max;
        }
    }

    public bool HasActiveCapture => _sessions.Count > 0;

    public bool StartCapture(
        AudioInputModule module,
        int engineSampleRate,
        WasapiAudioMode mode = WasapiAudioMode.Shared,
        int bufferMs = 30)
    {
        StopCapture(module.Id);
        var session = new WasapiInputSession(module, engineSampleRate, mode, bufferMs);
        if (session.Start())
        {
            _sessions[module.Id] = session;
            return true;
        }

        session.Dispose();
        return false;
    }

    public void RestartAll(int newEngineSampleRate, WasapiAudioMode mode = WasapiAudioMode.Shared, int bufferMs = 30)
    {
        if (_sessions.Count == 0)
        {
            return;
        }

        List<AudioInputModule> activeModules = _sessions.Values.Select(s => s.TargetModule).ToList();
        StopAll();
        foreach (AudioInputModule mod in activeModules)
        {
            StartCapture(mod, newEngineSampleRate, mode, bufferMs);
        }
    }

    public void StopCapture(int nodeId)
    {
        if (_sessions.Remove(nodeId, out WasapiInputSession? session))
        {
            session.Dispose();
        }
    }

    public void StopAll()
    {
        foreach (WasapiInputSession session in _sessions.Values)
        {
            session.Dispose();
        }
        _sessions.Clear();
    }

    public void Dispose() => StopAll();
}
