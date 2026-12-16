using System.Runtime.InteropServices;
using ModularAudioRouter.Core.Modules;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace ModularAudioRouter.Audio.Windows;

/// <summary>
/// Converts raw WASAPI capture buffers (IEEE float or PCM 16-bit, any channel count, any sample rate)
/// to interleaved stereo float32 at the engine's canonical sample rate.
/// </summary>
public sealed class CaptureFormatConverter
{
    private float[] _stereoIn = new float[4096];
    private float[] _resampledOut = new float[4096];
    private double _phase;
    private float _prevL;
    private float _prevR;
    private bool _hasPrev;

    public ReadOnlySpan<float> ConvertToStereoFloat(
        ReadOnlySpan<byte> buffer,
        WaveFormat sourceFormat,
        int targetSampleRate)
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
        else
        {
            return ReadOnlySpan<float>.Empty;
        }

        if (sourceFormat.SampleRate == targetSampleRate)
        {
            return _stereoIn.AsSpan(0, inFrames * 2);
        }

        // Linear streaming resampler
        double step = (double)sourceFormat.SampleRate / Math.Max(8000, targetSampleRate);
        int estimatedOutFrames = (int)Math.Ceiling(inFrames / step) + 4;
        if (_resampledOut.Length < estimatedOutFrames * 2)
        {
            _resampledOut = new float[estimatedOutFrames * 2];
        }

        int outFrames = 0;
        if (!_hasPrev)
        {
            _prevL = _stereoIn[0];
            _prevR = _stereoIn[1];
            _hasPrev = true;
        }

        while (_phase < inFrames)
        {
            int idx = (int)Math.Floor(_phase);
            float frac = (float)(_phase - idx);

            float l0 = idx <= 0 ? _prevL : _stereoIn[(idx - 1) * 2];
            float r0 = idx <= 0 ? _prevR : _stereoIn[(idx - 1) * 2 + 1];
            int idx1 = Math.Clamp(idx, 0, inFrames - 1);
            float l1 = _stereoIn[idx1 * 2];
            float r1 = _stereoIn[idx1 * 2 + 1];

            _resampledOut[outFrames * 2] = l0 + (l1 - l0) * frac;
            _resampledOut[outFrames * 2 + 1] = r0 + (r1 - r0) * frac;
            outFrames++;
            _phase += step;
        }

        _phase -= inFrames;
        _prevL = _stereoIn[(inFrames - 1) * 2];
        _prevR = _stereoIn[(inFrames - 1) * 2 + 1];

        return _resampledOut.AsSpan(0, outFrames * 2);
    }
}

public sealed class WasapiInputSession : IDisposable
{
    private readonly AudioInputModule _targetModule;
    private readonly int _engineSampleRate;
    private readonly CaptureFormatConverter _converter = new();
    private WasapiRecorder? _recorder;
    private MMDevice? _device;

    public bool IsRunning => _targetModule.IsCapturing;

    public WasapiInputSession(AudioInputModule targetModule, int engineSampleRate)
    {
        _targetModule = targetModule;
        _engineSampleRate = engineSampleRate;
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
            WasapiRecorderBuilder builder = new WasapiRecorderBuilder()
                .WithDevice(device)
                .WithSharedMode()
                .WithEventSync()
                .WithMmcssThreadPriority("Pro Audio");

            if (_targetModule.CaptureMode == AudioCaptureMode.SystemLoopback)
            {
                builder = builder.WithLoopbackCapture();
            }

            _recorder = builder.Build();
            _recorder.DataAvailable += OnDataAvailable;
            _recorder.RecordingStopped += OnRecordingStopped;
            _recorder.StartRecording();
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

        if ((flags & AudioClientBufferFlags.Silent) != 0)
        {
            return;
        }

        ReadOnlySpan<float> stereo = _converter.ConvertToStereoFloat(buffer, rec.WaveFormat, _engineSampleRate);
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

    public bool StartCapture(AudioInputModule module, int engineSampleRate)
    {
        StopCapture(module.Id);
        var session = new WasapiInputSession(module, engineSampleRate);
        if (session.Start())
        {
            _sessions[module.Id] = session;
            return true;
        }

        session.Dispose();
        return false;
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
