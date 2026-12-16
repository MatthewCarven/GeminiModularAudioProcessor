using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using ModularAudioRouter.Core.Dsp;

namespace ModularAudioRouter.Core.Media;

/// <summary>
/// Decodes strictly audio data (-vn -sn -dn -map 0:a:trackIdx) from any FFmpeg-readable container
/// as stereo 32-bit float PCM at the target sample rate.
/// Supports both lock-free real-time streaming (via SpscRingBuffer) and synchronous offline pull.
/// </summary>
public sealed class FfmpegAudioDecoder : IDisposable
{
    private readonly object _lifecycleLock = new();
    private SpscRingBuffer _ringBuffer;
    private Process? _activeProcess;
    private Thread? _readerThread;
    private CancellationTokenSource? _cts;
    private int _sampleRate;
    private long _generation;
    private volatile bool _endOfStream;
    private volatile bool _loop;
    private string? _lastError;
    private long _decodedFramesEmitted;
    private double _startOffsetSeconds;

    // Offline synchronous state
    private Process? _offlineProcess;
    private Stream? _offlineStream;
    private byte[] _offlineByteBuffer = new byte[8192];

    public bool EndOfStream => _endOfStream;
    public string? LastError => Volatile.Read(ref _lastError);

    public bool Loop
    {
        get => _loop;
        set => _loop = value;
    }

    public double CurrentPositionSeconds
    {
        get
        {
            int sr = Math.Max(1, Volatile.Read(ref _sampleRate));
            long frames = Volatile.Read(ref _decodedFramesEmitted);
            return _startOffsetSeconds + (double)frames / sr;
        }
    }

    public FfmpegAudioDecoder(int sampleRate = 48000)
    {
        _sampleRate = Math.Max(8000, sampleRate);
        _ringBuffer = new SpscRingBuffer(_sampleRate * 2 * 2); // ~2 seconds stereo float32
    }

    public void StartStreaming(string filePath, int audioTrackIndex, int sampleRate, double startSeconds = 0.0, bool loop = true)
    {
        Stop();

        lock (_lifecycleLock)
        {
            _sampleRate = Math.Max(8000, sampleRate);
            int targetCap = _sampleRate * 2 * 2;
            if (_ringBuffer.Capacity < targetCap)
            {
                _ringBuffer = new SpscRingBuffer(targetCap);
            }
            else
            {
                _ringBuffer.Clear();
            }

            _loop = loop;
            _endOfStream = false;
            Volatile.Write(ref _lastError, null);
            _startOffsetSeconds = Math.Max(0.0, startSeconds);
            Volatile.Write(ref _decodedFramesEmitted, 0);

            long gen = Interlocked.Increment(ref _generation);
            var cts = new CancellationTokenSource();
            _cts = cts;

            _readerThread = new Thread(() => StreamLoop(filePath, audioTrackIndex, _sampleRate, _startOffsetSeconds, gen, cts.Token))
            {
                Name = $"FfmpegDecoder-{Path.GetFileName(filePath)}",
                IsBackground = true,
            };
            _readerThread.Start();
        }
    }

    public int ReadRealtimeFrames(Span<float> interleavedStereoOut)
    {
        int readFloats = _ringBuffer.Read(interleavedStereoOut);
        if (readFloats < interleavedStereoOut.Length)
        {
            interleavedStereoOut.Slice(readFloats).Clear();
        }

        int frames = readFloats / 2;
        if (frames > 0)
        {
            Interlocked.Add(ref _decodedFramesEmitted, frames);
        }
        return frames;
    }

    public void StartOffline(string filePath, int audioTrackIndex, int sampleRate, double startSeconds = 0.0)
    {
        Stop();

        lock (_lifecycleLock)
        {
            _sampleRate = Math.Max(8000, sampleRate);
            _endOfStream = false;
            Volatile.Write(ref _lastError, null);
            _startOffsetSeconds = Math.Max(0.0, startSeconds);
            Volatile.Write(ref _decodedFramesEmitted, 0);

            _offlineProcess = SpawnDecodeProcess(filePath, audioTrackIndex, _sampleRate, _startOffsetSeconds);
            _offlineStream = _offlineProcess.StandardOutput.BaseStream;
        }
    }

    /// <summary>
    /// Synchronously pulls exact interleaved stereo floats from FFmpeg stdout for deterministic offline rendering.
    /// Returns the number of stereo frames actually read (less than requested only at EOF).
    /// </summary>
    public int ReadOfflineFrames(Span<float> interleavedStereoOut)
    {
        Stream? stream = _offlineStream;
        if (stream is null || _endOfStream)
        {
            interleavedStereoOut.Clear();
            return 0;
        }

        int bytesNeeded = interleavedStereoOut.Length * sizeof(float);
        if (_offlineByteBuffer.Length < bytesNeeded)
        {
            _offlineByteBuffer = new byte[bytesNeeded];
        }

        int totalRead = 0;
        while (totalRead < bytesNeeded)
        {
            int n = stream.Read(_offlineByteBuffer, totalRead, bytesNeeded - totalRead);
            if (n <= 0)
            {
                _endOfStream = true;
                break;
            }
            totalRead += n;
        }

        // Align down to whole stereo float frames (8 bytes per stereo frame)
        int alignedBytes = totalRead - (totalRead % 8);
        int floatsRead = alignedBytes / sizeof(float);
        if (floatsRead > 0)
        {
            ReadOnlySpan<float> floatSpan = MemoryMarshal.Cast<byte, float>(_offlineByteBuffer.AsSpan(0, alignedBytes));
            floatSpan.CopyTo(interleavedStereoOut);
        }

        if (floatsRead < interleavedStereoOut.Length)
        {
            interleavedStereoOut.Slice(floatsRead).Clear();
        }

        int frames = floatsRead / 2;
        Interlocked.Add(ref _decodedFramesEmitted, frames);
        return frames;
    }

    public void Stop()
    {
        CancellationTokenSource? cts;
        Thread? thread;
        Process? liveProc;
        Process? offProc;

        lock (_lifecycleLock)
        {
            Interlocked.Increment(ref _generation);
            cts = _cts;
            _cts = null;
            thread = _readerThread;
            _readerThread = null;
            liveProc = _activeProcess;
            _activeProcess = null;
            offProc = _offlineProcess;
            _offlineProcess = null;
            _offlineStream = null;
        }

        try { cts?.Cancel(); } catch { }
        KillProcessSafely(liveProc);
        KillProcessSafely(offProc);

        if (thread is not null && thread.IsAlive && thread != Thread.CurrentThread)
        {
            thread.Join(1500);
        }

        cts?.Dispose();
        _ringBuffer.Clear();
    }

    private void StreamLoop(string filePath, int trackIdx, int sampleRate, double initialSeekSeconds, long gen, CancellationToken ct)
    {
        double seekSec = initialSeekSeconds;
        byte[] rawBuf = new byte[4096 * sizeof(float)]; // 2048 stereo frames per read chunk
        int carryBytes = 0;

        while (!ct.IsCancellationRequested && Volatile.Read(ref _generation) == gen)
        {
            Process? proc = null;
            try
            {
                proc = SpawnDecodeProcess(filePath, trackIdx, sampleRate, seekSec);
                lock (_lifecycleLock)
                {
                    if (ct.IsCancellationRequested || Volatile.Read(ref _generation) != gen)
                    {
                        KillProcessSafely(proc);
                        return;
                    }
                    _activeProcess = proc;
                }

                Task<string> stderrTask = proc.StandardError.ReadToEndAsync();
                Stream stdout = proc.StandardOutput.BaseStream;
                carryBytes = 0;

                while (!ct.IsCancellationRequested && Volatile.Read(ref _generation) == gen)
                {
                    // Backpressure: keep ring buffer below ~75% full so long videos use bounded RAM
                    while (!ct.IsCancellationRequested &&
                           Volatile.Read(ref _generation) == gen &&
                           _ringBuffer.AvailableToWrite < 4096)
                    {
                        Thread.Sleep(2);
                    }

                    if (ct.IsCancellationRequested || Volatile.Read(ref _generation) != gen)
                    {
                        break;
                    }

                    int bytesRead = stdout.Read(rawBuf, carryBytes, rawBuf.Length - carryBytes);
                    if (bytesRead <= 0)
                    {
                        break; // EOF for this pass
                    }

                    int totalBytes = carryBytes + bytesRead;
                    int alignedBytes = totalBytes - (totalBytes % 8); // stereo f32 frame = 8 bytes
                    carryBytes = totalBytes - alignedBytes;

                    if (alignedBytes > 0)
                    {
                        ReadOnlySpan<float> floats = MemoryMarshal.Cast<byte, float>(rawBuf.AsSpan(0, alignedBytes));
                        int written = 0;
                        while (written < floats.Length && !ct.IsCancellationRequested && Volatile.Read(ref _generation) == gen)
                        {
                            int n = _ringBuffer.Write(floats.Slice(written));
                            written += n;
                            if (n == 0)
                            {
                                Thread.Sleep(2);
                            }
                        }
                    }

                    if (carryBytes > 0)
                    {
                        Buffer.BlockCopy(rawBuf, alignedBytes, rawBuf, 0, carryBytes);
                    }
                }

                if (!ct.IsCancellationRequested)
                {
                    proc.WaitForExit(3000);
                    string err = stderrTask.GetAwaiter().GetResult().Trim();
                    if (proc.ExitCode != 0 && !string.IsNullOrEmpty(err))
                    {
                        Volatile.Write(ref _lastError, err);
                        _endOfStream = true;
                        return;
                    }
                }
            }
            catch (Exception ex)
            {
                if (!ct.IsCancellationRequested)
                {
                    Volatile.Write(ref _lastError, ex.Message);
                    _endOfStream = true;
                }
                return;
            }
            finally
            {
                lock (_lifecycleLock)
                {
                    if (ReferenceEquals(_activeProcess, proc))
                    {
                        _activeProcess = null;
                    }
                }
                KillProcessSafely(proc);
            }

            if (ct.IsCancellationRequested || Volatile.Read(ref _generation) != gen)
            {
                return;
            }

            if (_loop)
            {
                seekSec = 0.0;
                _startOffsetSeconds = 0.0;
                Volatile.Write(ref _decodedFramesEmitted, 0);
            }
            else
            {
                _endOfStream = true;
                return;
            }
        }
    }

    private static Process SpawnDecodeProcess(string filePath, int trackIdx, int sampleRate, double startSeconds)
    {
        string ffmpeg = FfmpegLocator.ResolveFfmpegExecutable();
        var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = ffmpeg,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            },
        };

        var args = proc.StartInfo.ArgumentList;
        args.Add("-nostdin");
        args.Add("-v");
        args.Add("error");
        if (startSeconds > 0.001)
        {
            args.Add("-ss");
            args.Add(startSeconds.ToString("0.###", CultureInfo.InvariantCulture));
        }
        args.Add("-i");
        args.Add(filePath);
        args.Add("-map");
        args.Add($"0:a:{Math.Max(0, trackIdx)}");
        args.Add("-vn");
        args.Add("-sn");
        args.Add("-dn");
        args.Add("-ac");
        args.Add("2");
        args.Add("-ar");
        args.Add(sampleRate.ToString(CultureInfo.InvariantCulture));
        args.Add("-f");
        args.Add("f32le");
        args.Add("-c:a");
        args.Add("pcm_f32le");
        args.Add("pipe:1");

        if (!proc.Start())
        {
            proc.Dispose();
            throw new InvalidOperationException("Failed to launch ffmpeg decoder.");
        }

        return proc;
    }

    private static void KillProcessSafely(Process? proc)
    {
        if (proc is null) return;
        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(1000);
            }
        }
        catch
        {
            // Ignore shutdown races
        }
        finally
        {
            try { proc.Dispose(); } catch { }
        }
    }

    public void Dispose()
    {
        Stop();
    }
}
