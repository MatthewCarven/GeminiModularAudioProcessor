using System.Text.Json;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

/// <summary>
/// Hardware &amp; Virtual USB MIDI Out Module (CV-to-MIDI Bridge).
/// Translates modular 1V/Oct Pitch, Gate, Velocity, Clock, and 2 CC Modulation CV signals
/// into zero-allocation lock-free WinMM short MIDI messages (Note On/Off, Velocity, CC, 24 PPQN Clock).
/// Drives external hardware synths, Microsoft GS Wavetable Synth, or DAWs via virtual MIDI loopback (e.g. loopMIDI).
/// </summary>
public sealed class MidiOutModule : ModuleBase
{
    public const int InPitchCv = 0;
    public const int InGateCv = 1;
    public const int InVelocityCv = 2;
    public const int InClockCv = 3;
    public const int InCcACv = 4;
    public const int InCcBCv = 5;

    public const int ParamChannel = 0;
    public const int ParamOctave = 1;
    public const int ParamCcANum = 2;
    public const int ParamCcBNum = 3;
    public const int ParamCcBipolar = 4;
    public const int ParamSendClock = 5;
    public const int ParamGateThresh = 6;
    public const int ParamCcRateHz = 7;

    private const int QueueSize = 512;
    private const int QueueMask = QueueSize - 1;

    private readonly int[] _txRing = new int[QueueSize];
    private int _txWrite;
    private int _txRead;

    private bool _gateHigh;
    private int _activeNote = -1;
    private int _activeNoteChannel = -1;

    private bool _prevClockHigh;
    private long _sampleCounter;
    private long _lastClockEdgeSample = -1;
    private double _clockTickIntervalSamples;
    private double _nextClockTickSample = -1.0;
    private int _remainingSubTicks;
    private bool _clockRunning;

    private int _ccSampleCountdown;
    private int _lastCcAValue = -1;
    private int _lastCcBValue = -1;

    // Scheduled test-note release countdown (processed inside audio thread)
    private int _pendingTestOffNote = -1;
    private int _pendingTestOffChannel;
    private int _pendingTestOffSamples;

    private int _midiDeviceIndex = -1;
    private string _midiDeviceName = "None (Disconnected)";
    private string? _statusError;

    private long _messagesSentCount;
    private int _lastSentNote = -1;
    private int _lastSentCcNum = -1;
    private int _lastSentCcVal;
    private float _activityPulse;

    public override string TypeId => "midi_out";
    public override string DisplayName => "MIDI Out (USB / Virtual)";
    public override ModuleCategory Category => ModuleCategory.Output;
    public override bool SupportsBypass => true;

    public int MidiDeviceIndex
    {
        get => Volatile.Read(ref _midiDeviceIndex);
        set => Volatile.Write(ref _midiDeviceIndex, value);
    }

    public string MidiDeviceName
    {
        get => Volatile.Read(ref _midiDeviceName);
        set => Volatile.Write(ref _midiDeviceName, value ?? "None (Disconnected)");
    }

    public string? StatusError
    {
        get => Volatile.Read(ref _statusError);
        set => Volatile.Write(ref _statusError, value);
    }

    public long MessagesSentCount => Interlocked.Read(ref _messagesSentCount);
    public int LastSentNote => Volatile.Read(ref _lastSentNote);
    public int LastSentCcNum => Volatile.Read(ref _lastSentCcNum);
    public int LastSentCcVal => Volatile.Read(ref _lastSentCcVal);
    public float ActivityPulse => Volatile.Read(ref _activityPulse);

    public MidiOutModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InPitchCv, "Pitch (1V/Oct)", PortKind.Cv, PortDirection.Input, "1V/Oct pitch CV (0V = C4 / MIDI 60)"),
                new PortDescriptor(InGateCv, "Gate / Trig", PortKind.Cv, PortDirection.Input, "Gate CV triggering MIDI Note On / Note Off"),
                new PortDescriptor(InVelocityCv, "Velocity CV", PortKind.Cv, PortDirection.Input, "0..1V MIDI velocity (defaults to 100 if unpatched)"),
                new PortDescriptor(InClockCv, "Clock In (16th)", PortKind.Cv, PortDirection.Input, "Master Clock 16th-note pulse -> 24 PPQN MIDI Clock (0xF8)"),
                new PortDescriptor(InCcACv, "CC Mod A", PortKind.Cv, PortDirection.Input, "Modulation CV sent as MIDI CC A (default CC #1 Mod Wheel)"),
                new PortDescriptor(InCcBCv, "CC Mod B", PortKind.Cv, PortDirection.Input, "Modulation CV sent as MIDI CC B (default CC #74 Cutoff)"),
            ],
            [],
            [
                new ParameterDescriptor(ParamChannel, "channel", "MIDI Channel", 1f, 16f, 1f, ""),
                new ParameterDescriptor(ParamOctave, "octave", "Octave Shift", -3f, 3f, 0f, "oct"),
                new ParameterDescriptor(ParamCcANum, "cc_a_num", "CC A Number", 0f, 127f, 1f, ""),
                new ParameterDescriptor(ParamCcBNum, "cc_b_num", "CC B Number", 0f, 127f, 74f, ""),
                new ParameterDescriptor(ParamCcBipolar, "cc_bipolar", "Bipolar CC (-1..1)", 0f, 1f, 0f, "", ParameterScale.Bool),
                new ParameterDescriptor(ParamSendClock, "send_clock", "Send MIDI Clock", 0f, 1f, 1f, "", ParameterScale.Bool),
                new ParameterDescriptor(ParamGateThresh, "gate_thresh", "Gate Thresh", 0.05f, 0.85f, 0.30f, "V"),
                new ParameterDescriptor(ParamCcRateHz, "cc_rate_hz", "CC Rate", 10f, 100f, 40f, "Hz"),
            ])
    {
        Reset();
    }

    public override void Reset()
    {
        base.Reset();
        _gateHigh = false;
        _activeNote = -1;
        _activeNoteChannel = -1;
        _prevClockHigh = false;
        _lastClockEdgeSample = -1;
        _clockTickIntervalSamples = 0;
        _nextClockTickSample = -1;
        _remainingSubTicks = 0;
        _clockRunning = false;
        _lastCcAValue = -1;
        _lastCcBValue = -1;
        _ccSampleCountdown = 0;
        Volatile.Write(ref _activityPulse, 0f);
    }

    /// <summary>
    /// Packs a standard MIDI 1.0 short message into Windows midiOutShortMsg DWORD format:
    /// status | (data1 &lt;&lt; 8) | (data2 &lt;&lt; 16).
    /// </summary>
    public static int PackShortMessage(int status, int data1 = 0, int data2 = 0)
        => (status & 0xFF) | ((data1 & 0x7F) << 8) | ((data2 & 0x7F) << 16);

    public bool TryDequeueMessage(out int packedMsg)
    {
        int read = Volatile.Read(ref _txRead);
        int write = Volatile.Read(ref _txWrite);
        if (read == write)
        {
            packedMsg = 0;
            return false;
        }

        packedMsg = _txRing[read];
        Volatile.Write(ref _txRead, (read + 1) & QueueMask);
        return true;
    }

    /// <summary>
    /// Enqueues All Notes Off (CC 123) and All Sound Off (CC 120) on the active MIDI channel.
    /// </summary>
    public void Panic()
    {
        int ch = Math.Clamp((int)MathF.Round(GetParameter(ParamChannel)) - 1, 0, 15);
        if (_activeNote >= 0)
        {
            int offCh = _activeNoteChannel >= 0 ? _activeNoteChannel : ch;
            EnqueueMessage(PackShortMessage(0x80 | offCh, _activeNote, 0));
            _activeNote = -1;
        }
        EnqueueMessage(PackShortMessage(0xB0 | ch, 123, 0)); // All Notes Off
        EnqueueMessage(PackShortMessage(0xB0 | ch, 120, 0)); // All Sound Off
        if (_clockRunning)
        {
            EnqueueMessage(PackShortMessage(0xFC)); // MIDI Stop
            _clockRunning = false;
        }
    }

    /// <summary>
    /// Triggers a brief C4 audition note on the current MIDI channel to verify hardware/DAW routing.
    /// </summary>
    public void TriggerTestNote(int midiNote = 60, int velocity = 104)
    {
        int ch = Math.Clamp((int)MathF.Round(GetParameter(ParamChannel)) - 1, 0, 15);
        int note = Math.Clamp(midiNote, 0, 127);
        int vel = Math.Clamp(velocity, 1, 127);
        EnqueueMessage(PackShortMessage(0x90 | ch, note, vel));
        Volatile.Write(ref _lastSentNote, note);
        Volatile.Write(ref _activityPulse, 1f);
        Volatile.Write(ref _pendingTestOffChannel, ch);
        Volatile.Write(ref _pendingTestOffSamples, Math.Max(1, SampleRate / 5)); // 200 ms gate
        Volatile.Write(ref _pendingTestOffNote, note);
    }

    public override void Process(in ProcessContext ctx)
    {
        // Decay visual LED activity smoothly
        float pulse = Volatile.Read(ref _activityPulse);
        if (pulse > 0.001f)
        {
            pulse *= MathF.Exp(-(float)ctx.BlockSize / (ctx.SampleRate * 0.14f));
            Volatile.Write(ref _activityPulse, pulse < 0.005f ? 0f : pulse);
        }

        // Complete any pending test note release
        int testNote = Volatile.Read(ref _pendingTestOffNote);
        if (testNote >= 0)
        {
            int rem = Volatile.Read(ref _pendingTestOffSamples) - ctx.BlockSize;
            if (rem <= 0)
            {
                int chOff = Volatile.Read(ref _pendingTestOffChannel);
                EnqueueMessage(PackShortMessage(0x80 | chOff, testNote, 0));
                Volatile.Write(ref _pendingTestOffNote, -1);
            }
            else
            {
                Volatile.Write(ref _pendingTestOffSamples, rem);
            }
        }

        if (ctx.IsOfflineRender)
        {
            return;
        }

        int channel = Math.Clamp((int)MathF.Round(GetParameter(ParamChannel)) - 1, 0, 15);
        int octaveShift = Math.Clamp((int)MathF.Round(GetParameter(ParamOctave)), -3, 3);
        int ccANum = Math.Clamp((int)MathF.Round(GetParameter(ParamCcANum)), 0, 127);
        int ccBNum = Math.Clamp((int)MathF.Round(GetParameter(ParamCcBNum)), 0, 127);
        bool bipolarCc = GetParameter(ParamCcBipolar) >= 0.5f;
        bool sendClock = GetParameter(ParamSendClock) >= 0.5f;
        float gateThresh = Math.Clamp(GetParameter(ParamGateThresh), 0.05f, 0.85f);
        float ccRateHz = Math.Clamp(GetParameter(ParamCcRateHz), 10f, 100f);

        bool pitchConn = ctx.IsInputConnected(InPitchCv);
        bool gateConn = ctx.IsInputConnected(InGateCv);
        bool velConn = ctx.IsInputConnected(InVelocityCv);
        bool clockConn = ctx.IsInputConnected(InClockCv);
        bool ccAConn = ctx.IsInputConnected(InCcACv);
        bool ccBConn = ctx.IsInputConnected(InCcBCv);

        float[]? pitchBuf = pitchConn ? ctx.GetCvIn(InPitchCv).Values : null;
        float[]? gateBuf = gateConn ? ctx.GetCvIn(InGateCv).Values : null;
        float[]? velBuf = velConn ? ctx.GetCvIn(InVelocityCv).Values : null;
        float[]? clockBuf = clockConn ? ctx.GetCvIn(InClockCv).Values : null;
        float[]? ccABuf = ccAConn ? ctx.GetCvIn(InCcACv).Values : null;
        float[]? ccBBuf = ccBConn ? ctx.GetCvIn(InCcBCv).Values : null;

        int ccPeriodSamples = Math.Max(64, (int)(ctx.SampleRate / ccRateHz));

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            long nowSample = _sampleCounter++;

            // 1. Gate / Pitch / Velocity -> MIDI Note On / Note Off (plus legato pitch change retrigger)
            if (gateBuf is not null)
            {
                bool high = gateBuf[i] >= gateThresh;
                if (high && !_gateHigh)
                {
                    float pitchV = pitchBuf is not null ? pitchBuf[i] : 0f;
                    int note = Math.Clamp((int)MathF.Round(60f + pitchV * 12f) + octaveShift * 12, 0, 127);
                    float velNorm = velBuf is not null ? Math.Clamp(velBuf[i], 0.02f, 1f) : 0.80f;
                    int vel = Math.Clamp((int)MathF.Round(velNorm * 127f), 1, 127);

                    if (_activeNote >= 0)
                    {
                        EnqueueMessage(PackShortMessage(0x80 | _activeNoteChannel, _activeNote, 0));
                    }

                    EnqueueMessage(PackShortMessage(0x90 | channel, note, vel));
                    _activeNote = note;
                    _activeNoteChannel = channel;
                    Volatile.Write(ref _lastSentNote, note);
                    Volatile.Write(ref _activityPulse, 1f);
                }
                else if (!high && _gateHigh)
                {
                    if (_activeNote >= 0)
                    {
                        EnqueueMessage(PackShortMessage(0x80 | _activeNoteChannel, _activeNote, 0));
                        _activeNote = -1;
                    }
                }
                else if (high && pitchBuf is not null && _activeNote >= 0)
                {
                    // If Pitch CV steps to a new semitone while gate stays held (legato/sequencer), emit clean transition
                    int note = Math.Clamp((int)MathF.Round(60f + pitchBuf[i] * 12f) + octaveShift * 12, 0, 127);
                    if (note != _activeNote)
                    {
                        float velNorm = velBuf is not null ? Math.Clamp(velBuf[i], 0.02f, 1f) : 0.80f;
                        int vel = Math.Clamp((int)MathF.Round(velNorm * 127f), 1, 127);
                        EnqueueMessage(PackShortMessage(0x90 | channel, note, vel));
                        EnqueueMessage(PackShortMessage(0x80 | _activeNoteChannel, _activeNote, 0));
                        _activeNote = note;
                        _activeNoteChannel = channel;
                        Volatile.Write(ref _lastSentNote, note);
                        Volatile.Write(ref _activityPulse, 1f);
                    }
                }

                _gateHigh = high;
            }
            else if (_gateHigh && _activeNote >= 0)
            {
                EnqueueMessage(PackShortMessage(0x80 | _activeNoteChannel, _activeNote, 0));
                _activeNote = -1;
                _gateHigh = false;
            }

            // 2. External 16th Clock -> 24 PPQN MIDI Real-Time Clock (6 sub-ticks per 16th pulse!)
            if (sendClock && clockBuf is not null)
            {
                bool clkHigh = clockBuf[i] >= 0.5f;
                if (clkHigh && !_prevClockHigh)
                {
                    if (!_clockRunning)
                    {
                        EnqueueMessage(PackShortMessage(0xFA)); // MIDI Start
                        _clockRunning = true;
                    }

                    // Emit tick 0 right on the 16th clock edge
                    EnqueueMessage(PackShortMessage(0xF8));
                    Volatile.Write(ref _activityPulse, 0.7f);

                    if (_lastClockEdgeSample >= 0)
                    {
                        long stepSamples = nowSample - _lastClockEdgeSample;
                        if (stepSamples > 64 && stepSamples < ctx.SampleRate * 4L)
                        {
                            _clockTickIntervalSamples = stepSamples / 6.0;
                            _nextClockTickSample = nowSample + _clockTickIntervalSamples;
                            _remainingSubTicks = 5;
                        }
                    }

                    _lastClockEdgeSample = nowSample;
                }
                else if (_remainingSubTicks > 0 && nowSample >= _nextClockTickSample)
                {
                    EnqueueMessage(PackShortMessage(0xF8));
                    _remainingSubTicks--;
                    _nextClockTickSample += _clockTickIntervalSamples;
                }

                _prevClockHigh = clkHigh;
            }
            else if (_clockRunning && (!sendClock || clockBuf is null))
            {
                EnqueueMessage(PackShortMessage(0xFC)); // MIDI Stop
                _clockRunning = false;
                _remainingSubTicks = 0;
                _lastClockEdgeSample = -1;
            }

            // 3. Rate-limited CC A & CC B emission (only when value actually changes!)
            if (_ccSampleCountdown <= 0)
            {
                _ccSampleCountdown = ccPeriodSamples;
                if (ccABuf is not null)
                {
                    int v = CvToMidiCc(ccABuf[i], bipolarCc);
                    if (v != _lastCcAValue)
                    {
                        _lastCcAValue = v;
                        EnqueueMessage(PackShortMessage(0xB0 | channel, ccANum, v));
                        Volatile.Write(ref _lastSentCcNum, ccANum);
                        Volatile.Write(ref _lastSentCcVal, v);
                        Volatile.Write(ref _activityPulse, 0.85f);
                    }
                }

                if (ccBBuf is not null)
                {
                    int v = CvToMidiCc(ccBBuf[i], bipolarCc);
                    if (v != _lastCcBValue)
                    {
                        _lastCcBValue = v;
                        EnqueueMessage(PackShortMessage(0xB0 | channel, ccBNum, v));
                        Volatile.Write(ref _lastSentCcNum, ccBNum);
                        Volatile.Write(ref _lastSentCcVal, v);
                        Volatile.Write(ref _activityPulse, 0.85f);
                    }
                }
            }
            else
            {
                _ccSampleCountdown--;
            }
        }
    }

    private static int CvToMidiCc(float cv, bool bipolar)
    {
        float norm = bipolar ? cv * 0.5f + 0.5f : cv;
        return Math.Clamp((int)MathF.Round(norm * 127f), 0, 127);
    }

    private void EnqueueMessage(int packedMsg)
    {
        int write = Volatile.Read(ref _txWrite);
        int next = (write + 1) & QueueMask;
        int read = Volatile.Read(ref _txRead);
        if (next == read)
        {
            // Drop oldest if consumer stalled
            Volatile.Write(ref _txRead, (read + 1) & QueueMask);
        }

        _txRing[write] = packedMsg;
        Volatile.Write(ref _txWrite, next);
        Interlocked.Increment(ref _messagesSentCount);
    }

    public override void WriteCustomState(Utf8JsonWriter writer)
    {
        writer.WriteString("deviceName", MidiDeviceName);
    }

    public override void ReadCustomState(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object) return;
        if (element.TryGetProperty("deviceName", out JsonElement dn) && dn.ValueKind == JsonValueKind.String)
        {
            string? saved = dn.GetString();
            if (!string.IsNullOrWhiteSpace(saved))
            {
                MidiDeviceName = saved;
            }
        }
    }
}
