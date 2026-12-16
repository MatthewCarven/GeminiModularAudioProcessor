using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using ModularAudioRouter.Core.Dsp;

namespace ModularAudioRouter.Core.Media;

/// <summary>
/// Encodes stereo 32-bit float PCM to WAV/FLAC/MP3/OGG/Opus/M4A via FFmpeg stdin pipe.
/// Supports both non-blocking real-time live capture (SPSC ring buffer -> background writer thread)
/// and deterministic synchronous offline writes, guaranteeing proper header finalization on close.
/// </summary>
public sealed class FfmpegAudioEncoder : IDisposable
{
    private readonly object _lifecycleLock = new();
    private SpscRingBuffer? _ringBuffer;
    private Process? _process;
    private Stream? _stdinStream;
    private Task<string>? _stderrTask;
    private Thread? _writerThread;
    private volatile bool _stopRequested;
    private volatile bool _isRunning;
    private long _framesWritten;
    private int _sampleRate = 48000;
    private string? _lastError;

    public bool IsRunning => _isRunning;
    public long FramesWritten => Volatile.Read(ref _framesWritten);
    public long DroppedSamples => _ringBuffer?.DroppedSamples ?? 0;
    public string? LastError => Volatile.Read(ref _lastError);
    public double RecordedSeconds => (double)FramesWritten / Math.Max(1, Volatile.Read(ref _sampleRate));

    public void StartLive(string outputPath, OutputAudioFormat format, int sampleRate, int bitrateKbps)
    {
        StopAndFinalize();

        lock (_lifecycleLock)
        {
            EnsureParentDirectory(outputPath);
            _sampleRate = Math.Max(8000, sampleRate);
            _ringBuffer = new SpscRingBuffer(_sampleRate * 2 * 4); // 4 seconds stereo float headroom
            _stopRequested = false;
            Volatile.Write(ref _framesWritten, 0);
            Volatile.Write(ref _lastError, null);

            _process = SpawnEncodeProcess(outputPath, format, _sampleRate, bitrateKbps);
            _stdinStream = _process.StandardInput.BaseStream;
            _stderrTask = _process.StandardError.ReadToEndAsync();
            _isRunning = true;

            _writerThread = new Thread(LiveDrainLoop)
            {
                Name = $"FfmpegEncoder-{Path.GetFileName(outputPath)}",
                IsBackground = true,
            };
            _writerThread.Start();
        }
    }

    public void PushLiveSamples(ReadOnlySpan<float> interleavedStereo)
    {
        if (!_isRunning) return;
        SpscRingBuffer? rb = _ringBuffer;
        if (rb is null) return;

        int written = rb.Write(interleavedStereo);
        if (written > 0)
        {
            Interlocked.Add(ref _framesWritten, written / 2);
        }
    }

    public void StartOffline(string outputPath, OutputAudioFormat format, int sampleRate, int bitrateKbps)
    {
        StopAndFinalize();

        lock (_lifecycleLock)
        {
            EnsureParentDirectory(outputPath);
            _sampleRate = Math.Max(8000, sampleRate);
            _ringBuffer = null;
            _stopRequested = false;
            Volatile.Write(ref _framesWritten, 0);
            Volatile.Write(ref _lastError, null);

            _process = SpawnEncodeProcess(outputPath, format, _sampleRate, bitrateKbps);
            _stdinStream = _process.StandardInput.BaseStream;
            _stderrTask = _process.StandardError.ReadToEndAsync();
            _isRunning = true;
        }
    }

    public void WriteOfflineSamples(ReadOnlySpan<float> interleavedStereo)
    {
        if (!_isRunning || _stdinStream is null)
        {
            throw new InvalidOperationException("Encoder is not running in offline mode.");
        }

        ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(interleavedStereo);
        _stdinStream.Write(bytes);
        Interlocked.Add(ref _framesWritten, interleavedStereo.Length / 2);
    }

    public void StopAndFinalize()
    {
        Thread? writerThread;
        Process? proc;
        Stream? stdin;
        Task<string>? stderrTask;

        lock (_lifecycleLock)
        {
            if (!_isRunning && _process is null)
            {
                return;
            }

            _stopRequested = true;
            _isRunning = false;
            writerThread = _writerThread;
            _writerThread = null;
            proc = _process;
            _process = null;
            stdin = _stdinStream;
            _stdinStream = null;
            stderrTask = _stderrTask;
            _stderrTask = null;
        }

        // Wait for live writer thread to drain remaining buffered samples & close stdin cleanly
        if (writerThread is not null && writerThread.IsAlive && writerThread != Thread.CurrentThread)
        {
            writerThread.Join(5000);
        }
        else if (stdin is not null)
        {
            // Offline mode: flush and close stdin here so ffmpeg finalizes headers
            try
            {
                stdin.Flush();
                stdin.Close();
            }
            catch
            {
                // Ignore broken pipe
            }
        }

        if (proc is not null)
        {
            try
            {
                if (!proc.WaitForExit(10_000))
                {
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(2000);
                    Volatile.Write(ref _lastError, "FFmpeg encoder timed out finalizing output file.");
                }
                else
                {
                    string stderr = stderrTask is not null ? stderrTask.GetAwaiter().GetResult().Trim() : string.Empty;
                    if (proc.ExitCode != 0)
                    {
                        Volatile.Write(ref _lastError, string.IsNullOrEmpty(stderr) ? $"FFmpeg exited with code {proc.ExitCode}." : stderr);
                    }
                }
            }
            catch (Exception ex)
            {
                Volatile.Write(ref _lastError, ex.Message);
            }
            finally
            {
                try { proc.Dispose(); } catch { }
            }
        }
    }

    private void LiveDrainLoop()
    {
        float[] chunk = new float[2048]; // 1024 stereo frames per write
        SpscRingBuffer? rb = _ringBuffer;
        Stream? stdin = _stdinStream;

        try
        {
            while (rb is not null && stdin is not null)
            {
                int read = rb.Read(chunk);
                if (read > 0)
                {
                    ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(chunk.AsSpan(0, read));
                    stdin.Write(bytes);
                    continue;
                }

                if (_stopRequested)
                {
                    break;
                }

                Thread.Sleep(2);
            }

            if (stdin is not null)
            {
                stdin.Flush();
                stdin.Close();
            }
        }
        catch (Exception ex)
        {
            Volatile.Write(ref _lastError, ex.Message);
            _isRunning = false;
        }
    }

    private static void EnsureParentDirectory(string outputPath)
    {
        string? dir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }
    }

    private static Process SpawnEncodeProcess(string outputPath, OutputAudioFormat format, int sampleRate, int bitrateKbps)
    {
        string ffmpeg = FfmpegLocator.ResolveFfmpegExecutable();
        var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = ffmpeg,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            },
        };

        var args = proc.StartInfo.ArgumentList;
        args.Add("-nostdin");
        args.Add("-y");
        args.Add("-v");
        args.Add("error");
        args.Add("-f");
        args.Add("f32le");
        args.Add("-ar");
        args.Add(sampleRate.ToString(CultureInfo.InvariantCulture));
        args.Add("-ac");
        args.Add("2");
        args.Add("-i");
        args.Add("pipe:0");

        foreach (string codecArg in OutputAudioFormatInfo.GetFfmpegCodecArguments(format, bitrateKbps))
        {
            args.Add(codecArg);
        }

        args.Add(outputPath);

        if (!proc.Start())
        {
            proc.Dispose();
            throw new InvalidOperationException("Failed to launch ffmpeg encoder.");
        }

        return proc;
    }

    public void Dispose()
    {
        StopAndFinalize();
    }
}
