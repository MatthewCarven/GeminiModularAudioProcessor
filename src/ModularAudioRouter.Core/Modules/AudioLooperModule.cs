using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

public enum LooperTransportState
{
    Empty = 0,
    Recording = 1,
    Playing = 2,
    Overdubbing = 3,
    Stopped = 4,
}

/// <summary>
/// Stereo Live Audio Looper (up to 30 seconds at 48 kHz) with Record, Overdub, Play, Stop,
/// Undo Last Layer, Clear, Reverse, Half-Speed (0.5x), Feedback decay, Clock-beat arming,
/// CV trigger inputs, and live circular waveform telemetry.
/// </summary>
public sealed class AudioLooperModule : ModuleBase
{
    public const int MaxLoopSeconds = 30;
    public const int WaveformBins = 64;

    public const int InAudio = 0;
    public const int InRecOverdubTrig = 1;
    public const int InStopClearTrig = 2;
    public const int InClockCv = 3;
    public const int OutAudio = 0;
    public const int OutEocTrig = 1;

    public const int ParamFeedback = 0;
    public const int ParamMix = 1;
    public const int ParamReverse = 2;
    public const int ParamHalfSpeed = 3;
    public const int ParamClockSync = 4;
    public const int ParamSyncBeats = 5;

    private float[] _loopL = [];
    private float[] _loopR = [];
    private float[] _undoL = [];
    private float[] _undoR = [];
    private int _maxSamples;

    private LooperTransportState _state = LooperTransportState.Empty;
    private bool _armPending;
    private int _loopLengthSamples;
    private double _playPos;
    private int _recWritePos;
    private bool _hasUndoSnapshot;
    private int _undoLengthSamples;

    // Crossfade smoothing at loop seam & play/stop edges
    private float _outFade;
    private int _eocPulseSamples;
    private bool _prevRecTrig;
    private bool _prevStopTrig;
    private bool _prevClock;
    private int _beatsRecorded;

    // UI -> Audio thread lock-free command flags
    private int _cmdRecOverdub;
    private int _cmdPlayStop;
    private int _cmdUndo;
    private int _cmdClear;

    // Lock-free UI telemetry
    private readonly float[] _waveformPeaks = new float[WaveformBins];
    private int _liveState;
    private int _liveArmPending;
    private float _liveProgress;
    private float _liveLoopSeconds;
    private int _liveCanUndo;

    public override string TypeId => "audio_looper";
    public override string DisplayName => "Stereo Audio Looper";
    public override ModuleCategory Category => ModuleCategory.Effect;
    public override bool SupportsBypass => true;

    public LooperTransportState LiveState => (LooperTransportState)Volatile.Read(ref _liveState);
    public bool LiveArmPending => Volatile.Read(ref _liveArmPending) != 0;
    public float LiveProgress => Volatile.Read(ref _liveProgress);
    public float LiveLoopSeconds => Volatile.Read(ref _liveLoopSeconds);
    public bool LiveCanUndo => Volatile.Read(ref _liveCanUndo) != 0;

    public AudioLooperModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InAudio, "Audio In", PortKind.Audio, PortDirection.Input, "Stereo audio to record / overdub (always passes dry through)"),
                new PortDescriptor(InRecOverdubTrig, "Rec / Overdub CV", PortKind.Cv, PortDirection.Input, "Rising edge (>0.5 V) cycles Empty->Rec->Play->Overdub->Play"),
                new PortDescriptor(InStopClearTrig, "Stop / Play CV", PortKind.Cv, PortDirection.Input, "Rising edge (>0.5 V) toggles Play / Stop"),
                new PortDescriptor(InClockCv, "Clock Sync CV", PortKind.Cv, PortDirection.Input, "Optional Master Clock input for quantized bar-synced loops"),
            ],
            [
                new PortDescriptor(OutAudio, "Audio Out", PortKind.Audio, PortDirection.Output, "Dry input + stereo loop playback output"),
                new PortDescriptor(OutEocTrig, "Loop Start Trig", PortKind.Cv, PortDirection.Output, "5 ms +1.0 V trigger pulse each time the loop wraps to start"),
            ],
            [
                new ParameterDescriptor(ParamFeedback, "feedback", "Overdub Feedback", 0.0f, 1.0f, 0.96f),
                new ParameterDescriptor(ParamMix, "loop_level", "Loop Level", 0.0f, 1.0f, 0.85f),
                new ParameterDescriptor(ParamReverse, "reverse", "Reverse", 0.0f, 1.0f, 0.0f, "", ParameterScale.Bool),
                new ParameterDescriptor(ParamHalfSpeed, "half_speed", "Half-Speed (0.5x)", 0.0f, 1.0f, 0.0f, "", ParameterScale.Bool),
                new ParameterDescriptor(ParamClockSync, "clock_sync", "Clock Quantize", 0.0f, 1.0f, 0.0f, "", ParameterScale.Bool),
                new ParameterDescriptor(ParamSyncBeats, "sync_beats", "Sync Beats", 1.0f, 32.0f, 8.0f, "beats"),
            ])
    {
        Prepare(SampleRate, BlockSize);
        Reset();
    }

    public void TriggerRecOverdub() => Interlocked.Exchange(ref _cmdRecOverdub, 1);
    public void TriggerPlayStop() => Interlocked.Exchange(ref _cmdPlayStop, 1);
    public void TriggerUndo() => Interlocked.Exchange(ref _cmdUndo, 1);
    public void TriggerClear() => Interlocked.Exchange(ref _cmdClear, 1);

    public void CopyWaveform(Span<float> dest)
    {
        int n = Math.Min(dest.Length, WaveformBins);
        for (int i = 0; i < n; i++)
        {
            dest[i] = Volatile.Read(ref _waveformPeaks[i]);
        }
    }

    public override void Prepare(int sampleRate, int blockSize)
    {
        base.Prepare(sampleRate, blockSize);
        int cap = Math.Max(4096, sampleRate * MaxLoopSeconds);
        if (_maxSamples != cap)
        {
            _maxSamples = cap;
            _loopL = new float[cap];
            _loopR = new float[cap];
            _undoL = new float[cap];
            _undoR = new float[cap];
            _loopLengthSamples = 0;
            _state = LooperTransportState.Empty;
        }
    }

    public override void Reset()
    {
        base.Reset();
        ClearLoopImmediate();
        _prevRecTrig = false;
        _prevStopTrig = false;
        _prevClock = false;
    }

    private void ClearLoopImmediate()
    {
        _state = LooperTransportState.Empty;
        _armPending = false;
        _loopLengthSamples = 0;
        _playPos = 0.0;
        _recWritePos = 0;
        _hasUndoSnapshot = false;
        _undoLengthSamples = 0;
        _outFade = 0f;
        _eocPulseSamples = 0;
        _beatsRecorded = 0;
        Array.Clear(_waveformPeaks);
        PublishTelemetry();
    }

    private void SaveUndoSnapshot()
    {
        if (_loopLengthSamples <= 0) return;
        Array.Copy(_loopL, _undoL, _loopLengthSamples);
        Array.Copy(_loopR, _undoR, _loopLengthSamples);
        _undoLengthSamples = _loopLengthSamples;
        _hasUndoSnapshot = true;
    }

    private void RebuildWaveformSummary()
    {
        if (_loopLengthSamples <= 0)
        {
            Array.Clear(_waveformPeaks);
            return;
        }

        int stride = Math.Max(1, _loopLengthSamples / WaveformBins);
        for (int b = 0; b < WaveformBins; b++)
        {
            int start = (int)((long)b * _loopLengthSamples / WaveformBins);
            int end = Math.Min(_loopLengthSamples, start + stride);
            // Sample up to 64 points per bin to keep rebuild instant and glitch-free on audio thread
            int step = Math.Max(1, (end - start) / 64);
            float pk = 0f;
            for (int k = start; k < end; k += step)
            {
                float a = MathF.Max(MathF.Abs(_loopL[k]), MathF.Abs(_loopR[k]));
                if (a > pk) pk = a;
            }
            Volatile.Write(ref _waveformPeaks[b], Math.Clamp(pk, 0f, 1.2f));
        }
    }

    private void HandleRecOverdubAction(bool clockConnected, bool clockSync)
    {
        switch (_state)
        {
            case LooperTransportState.Empty:
                if (clockSync && clockConnected)
                {
                    _armPending = !_armPending;
                }
                else
                {
                    BeginRecording();
                }
                break;

            case LooperTransportState.Recording:
                FinishRecordingAndPlay();
                break;

            case LooperTransportState.Playing:
                SaveUndoSnapshot();
                _state = LooperTransportState.Overdubbing;
                break;

            case LooperTransportState.Overdubbing:
                _state = LooperTransportState.Playing;
                RebuildWaveformSummary();
                break;

            case LooperTransportState.Stopped:
                if (_loopLengthSamples > 0)
                {
                    SaveUndoSnapshot();
                    _state = LooperTransportState.Overdubbing;
                }
                else
                {
                    BeginRecording();
                }
                break;
        }
    }

    private void BeginRecording()
    {
        _armPending = false;
        _state = LooperTransportState.Recording;
        _recWritePos = 0;
        _loopLengthSamples = 0;
        _playPos = 0.0;
        _beatsRecorded = 0;
        _hasUndoSnapshot = false;
        Array.Clear(_waveformPeaks);
    }

    private void FinishRecordingAndPlay()
    {
        if (_recWritePos < 128)
        {
            ClearLoopImmediate();
            return;
        }

        _loopLengthSamples = _recWritePos;
        // Apply tiny 4 ms crossfade taper at loop boundaries for completely click-free seamless looping
        int fadeSamples = Math.Min(192, _loopLengthSamples / 8);
        for (int k = 0; k < fadeSamples; k++)
        {
            float g = (float)k / fadeSamples;
            _loopL[k] *= g;
            _loopR[k] *= g;
            int tail = _loopLengthSamples - 1 - k;
            _loopL[tail] *= g;
            _loopR[tail] *= g;
        }

        _playPos = 0.0;
        _state = LooperTransportState.Playing;
        _eocPulseSamples = Math.Max(1, SampleRate * 5 / 1000);
        RebuildWaveformSummary();
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer input = ctx.GetAudioIn(InAudio);
        AudioBuffer output = ctx.GetAudioOut(OutAudio);
        float[] eocOut = ctx.GetCvOut(OutEocTrig).Values;

        float feedback = Math.Clamp(GetParameter(ParamFeedback), 0f, 1f);
        float loopLevel = Math.Clamp(GetParameter(ParamMix), 0f, 1f);
        bool reverse = GetParameter(ParamReverse) >= 0.5f;
        bool halfSpeed = GetParameter(ParamHalfSpeed) >= 0.5f;
        bool clockSync = GetParameter(ParamClockSync) >= 0.5f;
        int syncBeats = Math.Clamp((int)MathF.Round(GetParameter(ParamSyncBeats)), 1, 32);

        bool clockConnected = ctx.IsInputConnected(InClockCv);
        float[]? recTrigIn = ctx.IsInputConnected(InRecOverdubTrig) ? ctx.GetCvIn(InRecOverdubTrig).Values : null;
        float[]? stopTrigIn = ctx.IsInputConnected(InStopClearTrig) ? ctx.GetCvIn(InStopClearTrig).Values : null;
        float[]? clockIn = clockConnected ? ctx.GetCvIn(InClockCv).Values : null;

        // Process pending UI commands
        if (Interlocked.Exchange(ref _cmdClear, 0) != 0)
        {
            ClearLoopImmediate();
        }
        if (Interlocked.Exchange(ref _cmdUndo, 0) != 0 && _hasUndoSnapshot && _undoLengthSamples > 0)
        {
            Array.Copy(_undoL, _loopL, _undoLengthSamples);
            Array.Copy(_undoR, _loopR, _undoLengthSamples);
            _loopLengthSamples = _undoLengthSamples;
            if (_playPos >= _loopLengthSamples) _playPos = 0.0;
            _hasUndoSnapshot = false;
            if (_state == LooperTransportState.Overdubbing) _state = LooperTransportState.Playing;
            RebuildWaveformSummary();
        }
        if (Interlocked.Exchange(ref _cmdRecOverdub, 0) != 0)
        {
            HandleRecOverdubAction(clockConnected, clockSync);
        }
        if (Interlocked.Exchange(ref _cmdPlayStop, 0) != 0)
        {
            if (_state == LooperTransportState.Recording)
            {
                FinishRecordingAndPlay();
            }
            else if (_state is LooperTransportState.Playing or LooperTransportState.Overdubbing)
            {
                _state = LooperTransportState.Stopped;
            }
            else if (_state == LooperTransportState.Stopped && _loopLengthSamples > 0)
            {
                _playPos = 0.0;
                _state = LooperTransportState.Playing;
            }
        }

        float[] srcL = input.Left, srcR = input.Right;
        float[] dstL = output.Left, dstR = output.Right;
        double playStep = (halfSpeed ? 0.5 : 1.0) * (reverse ? -1.0 : 1.0);
        int eocPulseLen = Math.Max(1, ctx.SampleRate * 5 / 1000);
        const float fadeRate = 0.01f; // ~2 ms anti-click play/stop ramp

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            // Edge-detect CV triggers
            bool recHigh = recTrigIn is not null && recTrigIn[i] >= 0.5f;
            if (recHigh && !_prevRecTrig)
            {
                HandleRecOverdubAction(clockConnected, clockSync);
            }
            _prevRecTrig = recHigh;

            bool stopHigh = stopTrigIn is not null && stopTrigIn[i] >= 0.5f;
            if (stopHigh && !_prevStopTrig)
            {
                if (_state is LooperTransportState.Playing or LooperTransportState.Overdubbing)
                    _state = LooperTransportState.Stopped;
                else if (_state == LooperTransportState.Stopped && _loopLengthSamples > 0)
                    _state = LooperTransportState.Playing;
            }
            _prevStopTrig = stopHigh;

            bool clkHigh = clockIn is not null && clockIn[i] >= 0.5f;
            if (clkHigh && !_prevClock && clockSync)
            {
                if (_armPending && _state == LooperTransportState.Empty)
                {
                    BeginRecording();
                }
                else if (_state == LooperTransportState.Recording)
                {
                    _beatsRecorded++;
                    if (_beatsRecorded >= syncBeats)
                    {
                        FinishRecordingAndPlay();
                    }
                }
            }
            _prevClock = clkHigh;

            float inL = srcL[i];
            float inR = srcR[i];
            float loopSampleL = 0f;
            float loopSampleR = 0f;

            if (_state == LooperTransportState.Recording)
            {
                if (_recWritePos < _maxSamples)
                {
                    _loopL[_recWritePos] = inL;
                    _loopR[_recWritePos] = inR;
                    int bin = Math.Clamp((int)((long)_recWritePos * WaveformBins / Math.Max(1, _maxSamples)), 0, WaveformBins - 1);
                    float pk = MathF.Max(MathF.Abs(inL), MathF.Abs(inR));
                    float prevPk = Volatile.Read(ref _waveformPeaks[bin]);
                    if (pk > prevPk) Volatile.Write(ref _waveformPeaks[bin], Math.Clamp(pk, 0f, 1.2f));
                    _recWritePos++;
                }
                if (_recWritePos >= _maxSamples)
                {
                    FinishRecordingAndPlay();
                }
            }
            else if ((_state == LooperTransportState.Playing || _state == LooperTransportState.Overdubbing) && _loopLengthSamples > 1)
            {
                int len = _loopLengthSamples;
                int idx0 = (int)_playPos;
                if (idx0 >= len) idx0 -= len;
                else if (idx0 < 0) idx0 += len;
                int idx1 = idx0 + 1;
                if (idx1 >= len) idx1 = 0;
                float frac = (float)(_playPos - Math.Floor(_playPos));

                loopSampleL = _loopL[idx0] + (_loopL[idx1] - _loopL[idx0]) * frac;
                loopSampleR = _loopR[idx0] + (_loopR[idx1] - _loopR[idx0]) * frac;

                if (_state == LooperTransportState.Overdubbing)
                {
                    float nextL = AudioConstants.SoftLimit(_loopL[idx0] * feedback + inL, 1.35f);
                    float nextR = AudioConstants.SoftLimit(_loopR[idx0] * feedback + inR, 1.35f);
                    _loopL[idx0] = nextL;
                    _loopR[idx0] = nextR;
                }

                _playPos += playStep;
                if (_playPos >= len)
                {
                    _playPos -= len;
                    _eocPulseSamples = eocPulseLen;
                    if (_state == LooperTransportState.Overdubbing) RebuildWaveformSummary();
                }
                else if (_playPos < 0.0)
                {
                    _playPos += len;
                    _eocPulseSamples = eocPulseLen;
                    if (_state == LooperTransportState.Overdubbing) RebuildWaveformSummary();
                }
            }

            float targetFade = (_state is LooperTransportState.Playing or LooperTransportState.Overdubbing) ? 1f : 0f;
            _outFade += (targetFade - _outFade) * fadeRate;

            dstL[i] = AudioConstants.SoftLimit(inL + loopSampleL * loopLevel * _outFade, 0.98f);
            dstR[i] = AudioConstants.SoftLimit(inR + loopSampleR * loopLevel * _outFade, 0.98f);

            if (_eocPulseSamples > 0)
            {
                eocOut[i] = 1.0f;
                _eocPulseSamples--;
            }
            else
            {
                eocOut[i] = 0.0f;
            }
        }

        PublishTelemetry();
        UpdateAudioMeters(output);
    }

    private void PublishTelemetry()
    {
        Volatile.Write(ref _liveState, (int)_state);
        Volatile.Write(ref _liveArmPending, _armPending ? 1 : 0);
        Volatile.Write(ref _liveCanUndo, _hasUndoSnapshot ? 1 : 0);

        if (_state == LooperTransportState.Recording)
        {
            Volatile.Write(ref _liveLoopSeconds, (float)_recWritePos / Math.Max(1, SampleRate));
            Volatile.Write(ref _liveProgress, (float)_recWritePos / Math.Max(1, _maxSamples));
        }
        else if (_loopLengthSamples > 0)
        {
            Volatile.Write(ref _liveLoopSeconds, (float)_loopLengthSamples / Math.Max(1, SampleRate));
            Volatile.Write(ref _liveProgress, Math.Clamp((float)(_playPos / _loopLengthSamples), 0f, 1f));
        }
        else
        {
            Volatile.Write(ref _liveLoopSeconds, 0f);
            Volatile.Write(ref _liveProgress, 0f);
        }
    }
}
