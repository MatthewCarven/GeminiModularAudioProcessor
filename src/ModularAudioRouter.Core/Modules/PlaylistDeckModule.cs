using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;
using ModularAudioRouter.Core.Media;

namespace ModularAudioRouter.Core.Modules;

public enum PlaylistRepeatMode
{
    LoopPlaylist = 0,
    RepeatOne = 1,
    StopAtEnd = 2,
}

public sealed record PlaylistTrackItem(string FilePath, string Title, double DurationSeconds);

/// <summary>
/// Multi-Track Playlist / Jukebox Deck powered by FFmpeg audio-only decoding:
/// - Queue folders or individual audio/video files with Next/Prev, Shuffle, Auto-Advance &amp; Repeat modes.
/// - Background-computed 96-bin clickable waveform overview for instant visual scrubbing.
/// - Real-time 0.50x - 2.00x Speed/Tempo control with both classic Vinyl Pitch AND DJ Key Lock (pitch-preserved).
/// </summary>
public sealed class PlaylistDeckModule : ModuleBase, IOfflineFileSourceModule
{
    public const int InGateRunCv = 0;
    public const int InSpeedCv = 1;
    public const int InNextTrigCv = 2;

    public const int OutAudio = 0;
    public const int OutPlayingCv = 1;
    public const int OutTrackEndTrigCv = 2;

    public const int ParamGainDb = 0;
    public const int ParamSpeed = 1;
    public const int ParamKeyLock = 2;
    public const int ParamRepeatMode = 3;
    public const int ParamShuffle = 4;
    public const int ParamSpeedCvDepth = 5;

    public const int WaveformBins = 96;

    public static readonly string[] RepeatModeLabels =
    [
        "Loop Playlist",
        "Repeat Track",
        "Play Once",
    ];

    private readonly object _playlistLock = new();
    private readonly List<PlaylistTrackItem> _tracks = [];
    private readonly FfmpegAudioDecoder _decoder = new();
    private readonly Random _rng = new();

    // Streaming Cubic Hermite varispeed reader (zero-alloc on audio thread)
    private float[] _pullScratch = new float[2048];
    private readonly float[] _srcChunk = new float[1024]; // 512 stereo frames staged from decoder
    private int _srcChunkPos;
    private int _srcChunkLen;
    private float _hL0, _hL1, _hL2, _hL3;
    private float _hR0, _hR1, _hR2, _hR3;
    private double _fracPos;
    private bool _hermitePrimed;

    // Optional DJ Key Lock compensating dual-head Hann pitch shifter (counters speed pitch shift!)
    private readonly FractionalDelayLine _keyLockDelayL;
    private readonly FractionalDelayLine _keyLockDelayR;
    private double _keyLockPhase;

    // Background 96-bin waveform overview
    private readonly float[] _waveformPeaks = new float[WaveformBins];
    private CancellationTokenSource? _waveformCts;
    private volatile bool _waveformReady;

    private ParameterSmoother _gainSmoother;
    private ParameterSmoother _speedSmoother;

    private int _currentIndex = -1;
    private double _currentDurationSeconds;
    private double _pausedPositionSeconds;
    private volatile bool _isPlaying;
    private string? _statusError;
    private bool _offlineActive;

    // Trigger & auto-advance synchronization (lock-free audio thread -> background ThreadPool)
    private bool _prevNextTrigHigh;
    private int _nextTrigCooldownSamples;
    private int _trackEndTrigRemainingSamples;
    private int _advanceScheduled;
    private float _liveSpeed = 1.0f;
    private double _livePlayheadSeconds;

    public override string TypeId => "playlist_deck";
    public override string DisplayName => "Playlist / Jukebox Deck";
    public override ModuleCategory Category => ModuleCategory.Input;

    public int TrackCount { get { lock (_playlistLock) return _tracks.Count; } }
    public int CurrentIndex => Volatile.Read(ref _currentIndex);
    public bool IsPlaying => _isPlaying;
    public bool WaveformReady => _waveformReady;
    public string? StatusError => Volatile.Read(ref _statusError) ?? _decoder.LastError;
    public double DurationSeconds => Volatile.Read(ref _currentDurationSeconds);
    public double PositionSeconds => _isPlaying ? Volatile.Read(ref _livePlayheadSeconds) : _pausedPositionSeconds;
    public float LiveSpeed => Volatile.Read(ref _liveSpeed);

    public string CurrentTrackTitle
    {
        get
        {
            lock (_playlistLock)
            {
                return _currentIndex >= 0 && _currentIndex < _tracks.Count
                    ? _tracks[_currentIndex].Title
                    : "(Empty Playlist)";
            }
        }
    }

    public string CurrentFilePath
    {
        get
        {
            lock (_playlistLock)
            {
                return _currentIndex >= 0 && _currentIndex < _tracks.Count
                    ? _tracks[_currentIndex].FilePath
                    : string.Empty;
            }
        }
    }

    public bool HasActiveMediaForOffline
    {
        get
        {
            string path = CurrentFilePath;
            return !string.IsNullOrWhiteSpace(path) && File.Exists(path);
        }
    }

    public bool OfflineEndOfStream => _decoder.EndOfStream;

    public PlaylistDeckModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InGateRunCv, "Gate/Run CV", PortKind.Cv, PortDirection.Input, "Optional run gate (> 0.1 plays when patched)"),
                new PortDescriptor(InSpeedCv, "Speed / Tempo CV", PortKind.Cv, PortDirection.Input, "Modulates playback speed smoothly"),
                new PortDescriptor(InNextTrigCv, "Next Track Trig", PortKind.Cv, PortDirection.Input, "Rising trigger skips to next track"),
            ],
            [
                new PortDescriptor(OutAudio, "Deck Audio Out", PortKind.Audio, PortDirection.Output, "Stereo decoded playlist audio"),
                new PortDescriptor(OutPlayingCv, "Playing CV", PortKind.Cv, PortDirection.Output, "1.0 while playing, 0.0 when stopped/paused"),
                new PortDescriptor(OutTrackEndTrigCv, "Track End Trig", PortKind.Cv, PortDirection.Output, "5 ms trigger pulse when a song finishes"),
            ],
            [
                new ParameterDescriptor(ParamGainDb, "gain_db", "Deck Gain", -60f, 12f, 0f, "dB"),
                new ParameterDescriptor(ParamSpeed, "speed", "Tempo / Speed", 0.50f, 2.00f, 1.00f, "x"),
                new ParameterDescriptor(ParamKeyLock, "key_lock", "Key Lock (Pitch)", 0f, 1f, 0f, "", ParameterScale.Bool),
                new ParameterDescriptor(ParamRepeatMode, "repeat_mode", "Repeat Mode", 0f, 2f, 0f, "", ParameterScale.Enum, RepeatModeLabels),
                new ParameterDescriptor(ParamShuffle, "shuffle", "Shuffle", 0f, 1f, 0f, "", ParameterScale.Bool),
                new ParameterDescriptor(ParamSpeedCvDepth, "speed_cv_depth", "Speed CV Depth", -1f, 1f, 0.5f, "x"),
            ])
    {
        int cap = (int)Math.Ceiling(SampleRate * 0.085);
        _keyLockDelayL = new FractionalDelayLine(cap);
        _keyLockDelayR = new FractionalDelayLine(cap);
        Prepare(SampleRate, BlockSize);
        Reset();
    }

    public IReadOnlyList<PlaylistTrackItem> GetTracksSnapshot()
    {
        lock (_playlistLock)
        {
            return _tracks.ToArray();
        }
    }

    public void CopyWaveform(Span<float> destination)
    {
        int n = Math.Min(destination.Length, WaveformBins);
        for (int i = 0; i < n; i++)
        {
            destination[i] = Volatile.Read(ref _waveformPeaks[i]);
        }
    }

    public int AddFiles(IEnumerable<string> filePaths, bool autoPlayIfEmpty = true)
    {
        int added = 0;
        bool wasEmpty;
        lock (_playlistLock)
        {
            wasEmpty = _tracks.Count == 0;
            foreach (string raw in filePaths)
            {
                string path = raw?.Trim() ?? string.Empty;
                if (string.IsNullOrEmpty(path) || !File.Exists(path))
                {
                    continue;
                }
                string title = Path.GetFileNameWithoutExtension(path);
                _tracks.Add(new PlaylistTrackItem(path, title, 0.0));
                added++;
            }
        }

        if (added > 0 && wasEmpty)
        {
            SelectTrack(0, autoPlay: autoPlayIfEmpty);
        }
        return added;
    }

    public int AddFolder(string folderPath, bool includeSubdirectories = false, bool autoPlayIfEmpty = true)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
        {
            return 0;
        }
        IReadOnlyList<string> files = BatchFolderRenderer.DiscoverMediaFiles(folderPath, includeSubdirectories);
        return AddFiles(files, autoPlayIfEmpty);
    }

    public void RemoveTrack(int index)
    {
        bool needReload = false;
        int nextIdx = -1;
        bool wasPlaying = _isPlaying;

        lock (_playlistLock)
        {
            if (index < 0 || index >= _tracks.Count)
            {
                return;
            }
            _tracks.RemoveAt(index);
            if (_tracks.Count == 0)
            {
                Volatile.Write(ref _currentIndex, -1);
                needReload = true;
            }
            else if (index == _currentIndex)
            {
                nextIdx = Math.Min(index, _tracks.Count - 1);
                needReload = true;
            }
            else if (index < _currentIndex)
            {
                Volatile.Write(ref _currentIndex, _currentIndex - 1);
            }
        }

        if (needReload)
        {
            Stop();
            if (nextIdx >= 0)
            {
                SelectTrack(nextIdx, autoPlay: wasPlaying);
            }
            else
            {
                ClearWaveform();
                Volatile.Write(ref _currentDurationSeconds, 0.0);
            }
        }
    }

    public void ClearPlaylist()
    {
        Stop();
        lock (_playlistLock)
        {
            _tracks.Clear();
            Volatile.Write(ref _currentIndex, -1);
        }
        Volatile.Write(ref _currentDurationSeconds, 0.0);
        Volatile.Write(ref _statusError, null);
        ClearWaveform();
    }

    public bool SelectTrack(int index, bool autoPlay = false)
    {
        PlaylistTrackItem? item;
        lock (_playlistLock)
        {
            if (index < 0 || index >= _tracks.Count)
            {
                return false;
            }
            Volatile.Write(ref _currentIndex, index);
            item = _tracks[index];
        }

        Stop();
        Volatile.Write(ref _statusError, null);
        _pausedPositionSeconds = 0.0;
        Volatile.Write(ref _livePlayheadSeconds, 0.0);

        double duration = item.DurationSeconds;
        try
        {
            MediaProbeResult probe = FfmpegMediaProbe.Probe(item.FilePath);
            duration = probe.DurationSeconds;
            lock (_playlistLock)
            {
                if (index < _tracks.Count && _tracks[index].FilePath == item.FilePath)
                {
                    _tracks[index] = item with { DurationSeconds = duration };
                }
            }
        }
        catch (Exception ex)
        {
            Volatile.Write(ref _statusError, ex.Message);
            return false;
        }

        Volatile.Write(ref _currentDurationSeconds, duration);
        StartBackgroundWaveformBuild(item.FilePath);

        if (autoPlay)
        {
            Play();
        }
        return true;
    }

    public void Play()
    {
        string path = CurrentFilePath;
        if (string.IsNullOrEmpty(path))
        {
            if (TrackCount > 0)
            {
                SelectTrack(0, autoPlay: true);
            }
            return;
        }

        Volatile.Write(ref _statusError, null);
        double startPos = _pausedPositionSeconds;
        double dur = DurationSeconds;
        if (dur > 0.1 && startPos >= dur - 0.08)
        {
            startPos = 0.0;
            _pausedPositionSeconds = 0.0;
        }

        ResetResamplerState();
        bool repeatOne = GetRepeatMode() == PlaylistRepeatMode.RepeatOne;
        _decoder.StartStreaming(path, 0, SampleRate, startPos, loop: repeatOne);
        Volatile.Write(ref _livePlayheadSeconds, startPos);
        _isPlaying = true;
    }

    public void Pause()
    {
        if (!_isPlaying)
        {
            return;
        }

        _pausedPositionSeconds = Volatile.Read(ref _livePlayheadSeconds);
        _isPlaying = false;
        _decoder.Stop();
    }

    public void Stop()
    {
        _isPlaying = false;
        _pausedPositionSeconds = 0.0;
        Volatile.Write(ref _livePlayheadSeconds, 0.0);
        _decoder.Stop();
        ResetResamplerState();
    }

    public void Seek(double seconds)
    {
        double target = Math.Max(0.0, seconds);
        double dur = DurationSeconds;
        if (dur > 0.0)
        {
            target = Math.Min(target, Math.Max(0.0, dur - 0.05));
        }

        _pausedPositionSeconds = target;
        Volatile.Write(ref _livePlayheadSeconds, target);
        if (_isPlaying)
        {
            string path = CurrentFilePath;
            if (!string.IsNullOrEmpty(path))
            {
                ResetResamplerState();
                _decoder.StartStreaming(path, 0, SampleRate, target, loop: GetRepeatMode() == PlaylistRepeatMode.RepeatOne);
            }
        }
    }

    public void NextTrack(bool fromAutoAdvance = false)
    {
        int count = TrackCount;
        if (count == 0)
        {
            return;
        }

        PlaylistRepeatMode repeat = GetRepeatMode();
        bool shuffle = GetParameter(ParamShuffle) >= 0.5f;
        int cur = CurrentIndex;
        int next;

        if (fromAutoAdvance && repeat == PlaylistRepeatMode.RepeatOne)
        {
            next = Math.Clamp(cur, 0, count - 1);
        }
        else if (shuffle && count > 1)
        {
            lock (_playlistLock)
            {
                do { next = _rng.Next(count); } while (next == cur);
            }
        }
        else
        {
            next = cur + 1;
            if (next >= count)
            {
                if (fromAutoAdvance && repeat == PlaylistRepeatMode.StopAtEnd)
                {
                    Stop();
                    return;
                }
                next = 0;
            }
        }

        SelectTrack(next, autoPlay: true);
    }

    public void PreviousTrack()
    {
        int count = TrackCount;
        if (count == 0)
        {
            return;
        }

        // Classic CD/DJ deck behavior: > 3 seconds in restarts current track; else goes to previous track
        if (PositionSeconds > 3.0)
        {
            Seek(0.0);
            return;
        }

        int prev = CurrentIndex - 1;
        if (prev < 0) prev = count - 1;
        SelectTrack(prev, autoPlay: true);
    }

    protected override void OnParameterChanged(int paramIndex, float value)
    {
        if (paramIndex == ParamRepeatMode)
        {
            _decoder.Loop = GetRepeatMode() == PlaylistRepeatMode.RepeatOne;
        }
    }

    private PlaylistRepeatMode GetRepeatMode() =>
        (PlaylistRepeatMode)Math.Clamp((int)MathF.Round(GetParameter(ParamRepeatMode)), 0, 2);

    public override void Prepare(int sampleRate, int blockSize)
    {
        bool rateChanged = sampleRate != SampleRate;
        base.Prepare(sampleRate, blockSize);
        _gainSmoother.Prepare(sampleRate, 8f);
        _speedSmoother.Prepare(sampleRate, 15f);
        if (_pullScratch.Length < blockSize * 4)
        {
            _pullScratch = new float[blockSize * 4];
        }
        _keyLockDelayL.Resize((int)Math.Ceiling(sampleRate * 0.085));
        _keyLockDelayR.Resize((int)Math.Ceiling(sampleRate * 0.085));

        if (rateChanged && _isPlaying)
        {
            string path = CurrentFilePath;
            if (!string.IsNullOrEmpty(path))
            {
                double pos = PositionSeconds;
                ResetResamplerState();
                _decoder.StartStreaming(path, 0, sampleRate, pos, loop: GetRepeatMode() == PlaylistRepeatMode.RepeatOne);
            }
        }
    }

    public override void Reset()
    {
        base.Reset();
        ResetResamplerState();
        _gainSmoother.Reset(AudioConstants.DbToLinear(GetParameter(ParamGainDb)));
        _speedSmoother.Reset(GetParameter(ParamSpeed));
        _prevNextTrigHigh = false;
        _nextTrigCooldownSamples = 0;
        _trackEndTrigRemainingSamples = 0;
    }

    private void ResetResamplerState()
    {
        _srcChunkPos = 0;
        _srcChunkLen = 0;
        _hL0 = _hL1 = _hL2 = _hL3 = 0f;
        _hR0 = _hR1 = _hR2 = _hR3 = 0f;
        _fracPos = 0.0;
        _hermitePrimed = false;
        _keyLockDelayL.Clear();
        _keyLockDelayR.Clear();
        _keyLockPhase = 0.0;
    }

    public void BeginOfflinePlayback()
    {
        string path = CurrentFilePath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return;
        }
        _offlineActive = true;
        _isPlaying = true;
        ResetResamplerState();
        _decoder.StartOffline(path, 0, SampleRate, 0.0);
    }

    public void EndOfflinePlayback()
    {
        _offlineActive = false;
        _isPlaying = false;
        _decoder.Stop();
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer audioOut = ctx.GetAudioOut(OutAudio);
        CvBuffer playCvOut = ctx.GetCvOut(OutPlayingCv);
        CvBuffer endTrigOut = ctx.GetCvOut(OutTrackEndTrigCv);

        float targetGain = AudioConstants.DbToLinear(GetParameter(ParamGainDb));
        float baseSpeed = Math.Clamp(GetParameter(ParamSpeed), 0.50f, 2.00f);
        float speedCvDepth = GetParameter(ParamSpeedCvDepth);
        bool keyLock = GetParameter(ParamKeyLock) >= 0.5f;

        // Check Next Track Trigger CV (250 ms debounce so audio-rate signals cannot spam skips)
        if (!ctx.IsOfflineRender && ctx.IsInputConnected(InNextTrigCv))
        {
            float[] trigVals = ctx.GetCvIn(InNextTrigCv).Values;
            bool fired = false;
            for (int i = 0; i < ctx.BlockSize; i++)
            {
                if (_nextTrigCooldownSamples > 0) _nextTrigCooldownSamples--;
                bool high = trigVals[i] >= 0.5f;
                if (high && !_prevNextTrigHigh && _nextTrigCooldownSamples <= 0)
                {
                    fired = true;
                    _nextTrigCooldownSamples = ctx.SampleRate / 4;
                }
                _prevNextTrigHigh = high;
            }
            if (fired)
            {
                ScheduleBackgroundAdvance(fromAutoAdvance: false);
            }
        }
        else
        {
            _prevNextTrigHigh = false;
        }

        if (ctx.IsOfflineRender)
        {
            if (!_offlineActive || _decoder.EndOfStream)
            {
                audioOut.Clear();
                playCvOut.Clear();
                endTrigOut.Clear();
                return;
            }

            Span<float> interleaved = _pullScratch.AsSpan(0, ctx.BlockSize * 2);
            int framesRead = _decoder.ReadOfflineFrames(interleaved);
            for (int i = 0; i < ctx.BlockSize; i++)
            {
                float g = _gainSmoother.Next(targetGain);
                audioOut.Left[i] = interleaved[i * 2] * g;
                audioOut.Right[i] = interleaved[i * 2 + 1] * g;
                playCvOut.Values[i] = i < framesRead ? 1.0f : 0.0f;
                endTrigOut.Values[i] = 0.0f;
            }
            UpdateAudioMeters(audioOut);
            return;
        }

        bool gateActive = true;
        if (ctx.IsInputConnected(InGateRunCv))
        {
            gateActive = ctx.GetCvIn(InGateRunCv).Values[0] > 0.1f;
        }

        if (!_isPlaying || !gateActive)
        {
            audioOut.Clear();
            playCvOut.Clear();
            EmitTrackEndTrigger(endTrigOut.Values, ctx.BlockSize);
            UpdateAudioMeters(audioOut);
            return;
        }

        float[]? speedCv = ctx.IsInputConnected(InSpeedCv) ? ctx.GetCvIn(InSpeedCv).Values : null;
        float[] dstL = audioOut.Left;
        float[] dstR = audioOut.Right;
        float[] pDst = playCvOut.Values;

        float winSamples = ctx.SampleRate * 0.042f;
        float maxDelay = _keyLockDelayL.MaxDelaySamples;
        float lastSpeed = baseSpeed;
        double sourceFramesConsumed = 0.0;
        bool starvedAtEof = false;

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            float tgtSpeed = Math.Clamp(baseSpeed + (speedCv is not null ? speedCv[i] * speedCvDepth : 0f), 0.50f, 2.00f);
            float spd = _speedSmoother.Next(tgtSpeed);
            lastSpeed = spd;

            // Pull stereo audio from FFmpeg stream at fractional speed via 4-point Cubic Hermite interpolation
            if (!ReadVarispeedStereo(spd, out float rawL, out float rawR, ref sourceFramesConsumed))
            {
                if (_decoder.EndOfStream)
                {
                    starvedAtEof = true;
                }
            }

            // Optional DJ Key Lock (Pitch Preserve): dual-head Hann shifter compensates by exact 1 / spd!
            float outL = rawL;
            float outR = rawR;
            _keyLockDelayL.Write(rawL);
            _keyLockDelayR.Write(rawR);

            if (keyLock && MathF.Abs(spd - 1.0f) > 0.004f)
            {
                double compRatio = 1.0 / spd;
                double pA = _keyLockPhase;
                double pB = pA + 0.5;
                if (pB >= 1.0) pB -= 1.0;

                float s = (float)Math.Sin(Math.PI * pA);
                float wA = s * s;
                float wB = 1.0f - wA;

                float dA = Math.Clamp(4f + (float)(pA * winSamples), 1f, maxDelay);
                float dB = Math.Clamp(4f + (float)(pB * winSamples), 1f, maxDelay);
                outL = _keyLockDelayL.Read(dA) * wA + _keyLockDelayL.Read(dB) * wB;
                outR = _keyLockDelayR.Read(dA) * wA + _keyLockDelayR.Read(dB) * wB;

                _keyLockPhase += (1.0 - compRatio) / Math.Max(64.0, winSamples);
                _keyLockPhase -= Math.Floor(_keyLockPhase);
            }

            float g = _gainSmoother.Next(targetGain);
            dstL[i] = outL * g;
            dstR[i] = outR * g;
            pDst[i] = 1.0f;
        }

        if (sourceFramesConsumed > 0.0)
        {
            double curPos = Volatile.Read(ref _livePlayheadSeconds) + sourceFramesConsumed / ctx.SampleRate;
            double dur = DurationSeconds;
            if (dur > 0.1 && GetRepeatMode() == PlaylistRepeatMode.RepeatOne && curPos > dur)
            {
                curPos %= dur;
            }
            Volatile.Write(ref _livePlayheadSeconds, curPos);
        }

        if (starvedAtEof && GetRepeatMode() != PlaylistRepeatMode.RepeatOne)
        {
            _trackEndTrigRemainingSamples = Math.Max(8, (int)(ctx.SampleRate * 0.005));
            _isPlaying = false;
            ScheduleBackgroundAdvance(fromAutoAdvance: true);
        }

        EmitTrackEndTrigger(endTrigOut.Values, ctx.BlockSize);
        Volatile.Write(ref _liveSpeed, lastSpeed);
        UpdateAudioMeters(audioOut);
    }

    private void EmitTrackEndTrigger(float[] dst, int blockSize)
    {
        for (int i = 0; i < blockSize; i++)
        {
            if (_trackEndTrigRemainingSamples > 0)
            {
                dst[i] = 1.0f;
                _trackEndTrigRemainingSamples--;
            }
            else
            {
                dst[i] = 0.0f;
            }
        }
    }

    private bool ReadVarispeedStereo(float speed, out float outL, out float outR, ref double consumedFrames)
    {
        if (!_hermitePrimed)
        {
            if (!PullOneSourceFrame(out _hL0, out _hR0) ||
                !PullOneSourceFrame(out _hL1, out _hR1) ||
                !PullOneSourceFrame(out _hL2, out _hR2) ||
                !PullOneSourceFrame(out _hL3, out _hR3))
            {
                outL = 0f;
                outR = 0f;
                return false;
            }
            _hermitePrimed = true;
            _fracPos = 0.0;
            consumedFrames += 4.0;
        }

        float t = (float)_fracPos;
        outL = CubicHermite(_hL0, _hL1, _hL2, _hL3, t);
        outR = CubicHermite(_hR0, _hR1, _hR2, _hR3, t);

        _fracPos += speed;
        bool ok = true;
        while (_fracPos >= 1.0)
        {
            if (PullOneSourceFrame(out float nL, out float nR))
            {
                _hL0 = _hL1; _hL1 = _hL2; _hL2 = _hL3; _hL3 = nL;
                _hR0 = _hR1; _hR1 = _hR2; _hR2 = _hR3; _hR3 = nR;
                _fracPos -= 1.0;
                consumedFrames += 1.0;
            }
            else
            {
                _hL0 = _hL1; _hL1 = _hL2; _hL2 = _hL3; _hL3 *= 0.90f;
                _hR0 = _hR1; _hR1 = _hR2; _hR2 = _hR3; _hR3 *= 0.90f;
                _fracPos -= 1.0;
                ok = false;
            }
        }
        return ok;
    }

    private bool PullOneSourceFrame(out float l, out float r)
    {
        if (_srcChunkPos + 2 > _srcChunkLen)
        {
            int frames = _decoder.ReadRealtimeFrames(_srcChunk);
            if (frames <= 0)
            {
                l = 0f;
                r = 0f;
                return false;
            }
            _srcChunkLen = frames * 2;
            _srcChunkPos = 0;
        }

        l = _srcChunk[_srcChunkPos];
        r = _srcChunk[_srcChunkPos + 1];
        _srcChunkPos += 2;
        return true;
    }

    private void ScheduleBackgroundAdvance(bool fromAutoAdvance)
    {
        if (Interlocked.CompareExchange(ref _advanceScheduled, 1, 0) != 0)
        {
            return;
        }

        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                NextTrack(fromAutoAdvance);
            }
            catch (Exception ex)
            {
                Volatile.Write(ref _statusError, ex.Message);
            }
            finally
            {
                Interlocked.Exchange(ref _advanceScheduled, 0);
            }
        });
    }

    private void ClearWaveform()
    {
        _waveformReady = false;
        for (int i = 0; i < WaveformBins; i++)
        {
            Volatile.Write(ref _waveformPeaks[i], 0f);
        }
    }

    private void StartBackgroundWaveformBuild(string filePath)
    {
        try { _waveformCts?.Cancel(); } catch { }
        _waveformCts?.Dispose();
        var cts = new CancellationTokenSource();
        _waveformCts = cts;
        CancellationToken ct = cts.Token;

        ClearWaveform();

        Task.Run(() =>
        {
            try
            {
                // Fast low-rate mono peak scan via FFmpeg (scans a 4-minute track in ~80 ms!)
                var psi = new ProcessStartInfo
                {
                    FileName = FfmpegLocator.ResolveFfmpegExecutable(),
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                };
                psi.ArgumentList.Add("-nostdin");
                psi.ArgumentList.Add("-hide_banner");
                psi.ArgumentList.Add("-loglevel");
                psi.ArgumentList.Add("error");
                psi.ArgumentList.Add("-i");
                psi.ArgumentList.Add(filePath);
                psi.ArgumentList.Add("-vn");
                psi.ArgumentList.Add("-sn");
                psi.ArgumentList.Add("-dn");
                psi.ArgumentList.Add("-map");
                psi.ArgumentList.Add("0:a:0");
                psi.ArgumentList.Add("-ac");
                psi.ArgumentList.Add("1");
                psi.ArgumentList.Add("-ar");
                psi.ArgumentList.Add("2000");
                psi.ArgumentList.Add("-f");
                psi.ArgumentList.Add("f32le");
                psi.ArgumentList.Add("pipe:1");

                using System.Diagnostics.Process? proc = System.Diagnostics.Process.Start(psi);
                if (proc is null) return;

                var allSamples = new List<float>(65536);
                byte[] buf = new byte[8192];
                Stream stdout = proc.StandardOutput.BaseStream;
                int read;
                while (!ct.IsCancellationRequested && (read = stdout.Read(buf, 0, buf.Length)) > 0)
                {
                    int aligned = read - (read % sizeof(float));
                    ReadOnlySpan<float> floats = MemoryMarshal.Cast<byte, float>(buf.AsSpan(0, aligned));
                    for (int i = 0; i < floats.Length; i++)
                    {
                        allSamples.Add(MathF.Abs(floats[i]));
                    }
                    // Safety cap at 20 minutes @ 2 kHz (~2.4M samples)
                    if (allSamples.Count > 2_400_000) break;
                }

                if (ct.IsCancellationRequested)
                {
                    try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                    return;
                }

                proc.WaitForExit(1500);
                if (allSamples.Count == 0) return;

                float globalMax = 0.05f;
                float[] bins = new float[WaveformBins];
                double samplesPerBin = (double)allSamples.Count / WaveformBins;
                for (int b = 0; b < WaveformBins; b++)
                {
                    int s0 = (int)(b * samplesPerBin);
                    int s1 = Math.Min(allSamples.Count, (int)((b + 1) * samplesPerBin));
                    float peak = 0f;
                    for (int s = s0; s < s1; s++)
                    {
                        if (allSamples[s] > peak) peak = allSamples[s];
                    }
                    bins[b] = peak;
                    if (peak > globalMax) globalMax = peak;
                }

                float invMax = 1f / globalMax;
                for (int b = 0; b < WaveformBins; b++)
                {
                    Volatile.Write(ref _waveformPeaks[b], Math.Clamp(bins[b] * invMax, 0f, 1f));
                }
                _waveformReady = true;
            }
            catch
            {
                // Waveform preview is purely decorative; playback continues unaffected if FFmpeg is unavailable.
            }
        }, ct);
    }

    private static float CubicHermite(float ym1, float y0, float y1, float y2, float t)
    {
        float c0 = y0;
        float c1 = 0.5f * (y1 - ym1);
        float c2 = ym1 - 2.5f * y0 + 2.0f * y1 - 0.5f * y2;
        float c3 = 0.5f * (y2 - ym1) + 1.5f * (y0 - y1);
        return ((c3 * t + c2) * t + c1) * t + c0;
    }

    public override void WriteCustomState(Utf8JsonWriter writer)
    {
        List<PlaylistTrackItem> snapshot;
        int cur;
        lock (_playlistLock)
        {
            snapshot = [.. _tracks];
            cur = _currentIndex;
        }

        if (snapshot.Count > 0)
        {
            writer.WriteNumber("currentIndex", cur);
            writer.WriteStartArray("tracks");
            foreach (PlaylistTrackItem t in snapshot)
            {
                writer.WriteStringValue(t.FilePath);
            }
            writer.WriteEndArray();
        }
    }

    public override void ReadCustomState(JsonElement element)
    {
        ClearPlaylist();
        var paths = new List<string>();
        if (element.TryGetProperty("tracks", out JsonElement arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in arr.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    string? p = item.GetString();
                    if (!string.IsNullOrWhiteSpace(p)) paths.Add(p);
                }
            }
        }

        int savedIdx = 0;
        if (element.TryGetProperty("currentIndex", out JsonElement idxEl) && idxEl.TryGetInt32(out int parsedIdx))
        {
            savedIdx = parsedIdx;
        }

        if (paths.Count > 0)
        {
            AddFiles(paths, autoPlayIfEmpty: false);
            if (TrackCount > 0)
            {
                SelectTrack(Math.Clamp(savedIdx, 0, TrackCount - 1), autoPlay: false);
            }
        }
    }

    public override void Dispose()
    {
        try { _waveformCts?.Cancel(); } catch { }
        _waveformCts?.Dispose();
        Stop();
        _decoder.Dispose();
        base.Dispose();
    }
}
