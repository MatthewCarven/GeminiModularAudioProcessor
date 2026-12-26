using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

public enum ArpeggiatorMode
{
    Up = 0,
    Down = 1,
    UpDown = 2,
    DownUp = 3,
    Random = 4,
    ChordStrum = 5,
}

/// <summary>
/// Musical Arpeggiator &amp; Chord Strum CV Generator.
/// Converts a 1V/Oct Root Pitch CV + Clock (or Gate trigger in Chord Strum mode) into spanning
/// 1-to-4 octave arpeggios across 10 chord qualities, emitting calibrated 1V/Oct Pitch CV,
/// Clock-Proportional Gate, Root/Peak Accent CV, and End-of-Cycle trigger!
/// Zero allocations and zero locks on the real-time audio thread.
/// </summary>
public sealed class ArpeggiatorModule : ModuleBase
{
    public const int InClock = 0;
    public const int InRootPitchCv = 1;
    public const int InGateStrum = 2;
    public const int InChordCv = 3;
    public const int InReset = 4;

    public const int OutPitchCv = 0;
    public const int OutGate = 1;
    public const int OutAccentCv = 2;
    public const int OutEocTrig = 3;

    public const int ParamMode = 0;
    public const int ParamChordType = 1;
    public const int ParamOctaves = 2;
    public const int ParamGateLen = 3;
    public const int ParamStrumMs = 4;
    public const int ParamTranspose = 5;
    public const int ParamLatch = 6;

    public static readonly string[] ModeLabels =
    [
        "Up",
        "Down",
        "Up-Down",
        "Down-Up",
        "Random",
        "Chord Strum",
    ];

    public static readonly string[] ChordLabels =
    [
        "Major",
        "Minor",
        "Sus2",
        "Sus4",
        "Maj7",
        "Min7",
        "Dom7",
        "Dim7",
        "Add9",
        "Octave/5th",
    ];

    private static readonly int[][] ChordIntervals =
    [
        [0, 4, 7],        // Major
        [0, 3, 7],        // Minor
        [0, 2, 7],        // Sus2
        [0, 5, 7],        // Sus4
        [0, 4, 7, 11],    // Maj7
        [0, 3, 7, 10],    // Min7
        [0, 4, 7, 10],    // Dom7
        [0, 3, 6, 9],     // Dim7
        [0, 4, 7, 14],    // Add9
        [0, 7, 12],       // Octave/5th
    ];

    private const int MaxPatternNotes = 16;

    private readonly int[] _patternSemitones = new int[MaxPatternNotes];
    private int _patternLength = 3;
    private int _stepIndex;
    private int _pingPongDir = 1;
    private float _latchedRootCv;
    private float _currentPitchCv;
    private float _currentAccentCv;
    private int _gateRemainingSamples;
    private int _eocRemainingSamples;
    private int _samplesSinceLastClock = 6000;
    private int _estimatedClockPeriod = 6000;
    private float _prevClock;
    private float _prevGateIn;
    private float _prevReset;

    // Strum burst state (for Chord Strum mode)
    private bool _strumActive;
    private int _strumNoteIndex;
    private int _strumCountdownSamples;

    private uint _rngState = 0x31415926u;
    private int _liveActiveNoteIdx;
    private int _livePatternLen = 3;
    private int _liveChordIdx;
    private float _livePitchCv;

    public override string TypeId => "arpeggiator";
    public override string DisplayName => "Arpeggiator & Strum CV";
    public override ModuleCategory Category => ModuleCategory.Cv;

    public int LiveActiveNoteIndex => Volatile.Read(ref _liveActiveNoteIdx);
    public int LivePatternLength => Volatile.Read(ref _livePatternLen);
    public int LiveChordIndex => Volatile.Read(ref _liveChordIdx);
    public float LivePitchCv => Volatile.Read(ref _livePitchCv);

    public ArpeggiatorModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InClock, "Clock In", PortKind.Cv, PortDirection.Input, "Advances arpeggio on rising edge (>0.5)"),
                new PortDescriptor(InRootPitchCv, "Root Pitch CV", PortKind.Cv, PortDirection.Input, "1V/Oct root pitch (from Keyboard, Voice-to-CV, or Sequencer)"),
                new PortDescriptor(InGateStrum, "Gate / Strum In", PortKind.Cv, PortDirection.Input, "Enables arp while high (or triggers strum burst in Strum mode); free-runs if unpatched"),
                new PortDescriptor(InChordCv, "Chord Type CV", PortKind.Cv, PortDirection.Input, "Modulates active chord quality (0..1 V sweeps all 10 chords)"),
                new PortDescriptor(InReset, "Reset In", PortKind.Cv, PortDirection.Input, "Rising edge resets arpeggio back to step 0"),
            ],
            [
                new PortDescriptor(OutPitchCv, "Arp Pitch CV", PortKind.Cv, PortDirection.Output, "1V/Oct arpeggiated / strummed pitch CV"),
                new PortDescriptor(OutGate, "Arp Gate Out", PortKind.Cv, PortDirection.Output, "Clean gate/trigger pulse per arpeggiated note"),
                new PortDescriptor(OutAccentCv, "Accent CV", PortKind.Cv, PortDirection.Output, "1.0 V accent on root/downbeat note, 0.0 V otherwise"),
                new PortDescriptor(OutEocTrig, "EOC Trig", PortKind.Cv, PortDirection.Output, "5 ms End-of-Cycle trigger when pattern wraps"),
            ],
            [
                new ParameterDescriptor(ParamMode, "mode", "Mode", 0f, ModeLabels.Length - 1, 0f, "", ParameterScale.Enum, ModeLabels),
                new ParameterDescriptor(ParamChordType, "chord_type", "Chord", 0f, ChordLabels.Length - 1, 4f, "", ParameterScale.Enum, ChordLabels),
                new ParameterDescriptor(ParamOctaves, "octaves", "Octaves", 1f, 4f, 2f, "oct"),
                new ParameterDescriptor(ParamGateLen, "gate_len", "Gate Len", 0.05f, 0.95f, 0.55f),
                new ParameterDescriptor(ParamStrumMs, "strum_ms", "Strum Speed", 5f, 180f, 32f, "ms"),
                new ParameterDescriptor(ParamTranspose, "transpose", "Transpose", -24f, 24f, 0f, "st"),
                new ParameterDescriptor(ParamLatch, "latch", "Latch / Hold", 0f, 1f, 1f, "", ParameterScale.Bool),
            ])
    {
        BuildPattern(4, 2);
    }

    public int CopyActivePatternSemitones(Span<int> destination)
    {
        int n = Math.Min(destination.Length, Math.Clamp(Volatile.Read(ref _livePatternLen), 1, MaxPatternNotes));
        for (int i = 0; i < n; i++)
        {
            destination[i] = _patternSemitones[i];
        }
        return n;
    }

    public string FormatLiveNoteName()
    {
        int midi = 60 + (int)MathF.Round(LivePitchCv * 12f);
        int pc = ((midi % 12) + 12) % 12;
        int oct = (midi / 12) - 1;
        return $"{QuantizerModule.NoteNames[pc]}{oct}";
    }

    public override void Reset()
    {
        base.Reset();
        _stepIndex = 0;
        _pingPongDir = 1;
        _latchedRootCv = 0f;
        _currentPitchCv = 0f;
        _currentAccentCv = 0f;
        _gateRemainingSamples = 0;
        _eocRemainingSamples = 0;
        _samplesSinceLastClock = 6000;
        _estimatedClockPeriod = Math.Max(64, SampleRate / 8);
        _prevClock = 0f;
        _prevGateIn = 0f;
        _prevReset = 0f;
        _strumActive = false;
        _strumNoteIndex = 0;
        _strumCountdownSamples = 0;
        Volatile.Write(ref _liveActiveNoteIdx, 0);
        Volatile.Write(ref _livePitchCv, 0f);
    }

    public override void Process(in ProcessContext ctx)
    {
        var mode = (ArpeggiatorMode)Math.Clamp((int)MathF.Round(GetParameter(ParamMode)), 0, ModeLabels.Length - 1);
        int baseChord = Math.Clamp((int)MathF.Round(GetParameter(ParamChordType)), 0, ChordLabels.Length - 1);
        int octaves = Math.Clamp((int)MathF.Round(GetParameter(ParamOctaves)), 1, 4);
        float gateLen = Math.Clamp(GetParameter(ParamGateLen), 0.05f, 0.95f);
        float strumMs = Math.Clamp(GetParameter(ParamStrumMs), 5f, 180f);
        float transposeSemi = MathF.Round(GetParameter(ParamTranspose));
        bool latch = GetParameter(ParamLatch) >= 0.5f;

        float[]? clockIn = ctx.IsInputConnected(InClock) ? ctx.GetCvIn(InClock).Values : null;
        float[]? rootIn = ctx.IsInputConnected(InRootPitchCv) ? ctx.GetCvIn(InRootPitchCv).Values : null;
        float[]? gateIn = ctx.IsInputConnected(InGateStrum) ? ctx.GetCvIn(InGateStrum).Values : null;
        float[]? chordCv = ctx.IsInputConnected(InChordCv) ? ctx.GetCvIn(InChordCv).Values : null;
        float[]? resetIn = ctx.IsInputConnected(InReset) ? ctx.GetCvIn(InReset).Values : null;

        float[] outPitch = ctx.GetCvOut(OutPitchCv).Values;
        float[] outGate = ctx.GetCvOut(OutGate).Values;
        float[] outAccent = ctx.GetCvOut(OutAccentCv).Values;
        float[] outEoc = ctx.GetCvOut(OutEocTrig).Values;

        int pulseSamples = Math.Max(4, (int)(ctx.SampleRate * 0.005));
        int strumStepSamples = Math.Max(16, (int)(strumMs * 0.001f * ctx.SampleRate));

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            _samplesSinceLastClock++;

            // Reset rising edge
            if (resetIn is not null)
            {
                float r = resetIn[i];
                if (r >= 0.5f && _prevReset < 0.5f)
                {
                    _stepIndex = 0;
                    _pingPongDir = 1;
                    _strumActive = false;
                }
                _prevReset = r;
            }

            // Compute active chord pattern (supports dynamic Chord CV!)
            int chordIdx = baseChord;
            if (chordCv is not null)
            {
                int offset = (int)MathF.Round(chordCv[i] * (ChordLabels.Length - 1));
                chordIdx = ((baseChord + offset) % ChordLabels.Length + ChordLabels.Length) % ChordLabels.Length;
            }
            BuildPattern(chordIdx, octaves);

            bool gateConnected = gateIn is not null;
            float gSample = gateConnected ? gateIn![i] : 1f;
            bool gateHigh = !gateConnected || gSample >= 0.5f;
            bool gateRise = gateConnected && gSample >= 0.5f && _prevGateIn < 0.5f;
            _prevGateIn = gSample;

            // Update latched root pitch when gate is high (or always if gate unconnected)
            if (rootIn is not null && (gateHigh || !latch))
            {
                _latchedRootCv = rootIn[i];
            }

            bool clockConnected = clockIn is not null;
            float cSample = clockConnected ? clockIn![i] : 0f;
            bool clockRise = clockConnected && cSample >= 0.5f && _prevClock < 0.5f;
            _prevClock = cSample;

            if (mode == ArpeggiatorMode.ChordStrum)
            {
                // Trigger rapid chord strum burst on Gate/Strum rising edge OR Clock rising edge
                if (gateRise || (!gateConnected && clockRise))
                {
                    _strumActive = true;
                    _strumNoteIndex = 0;
                    _strumCountdownSamples = 0;
                }

                if (_strumActive)
                {
                    if (_strumCountdownSamples <= 0)
                    {
                        EmitNote(_strumNoteIndex, transposeSemi, Math.Max(pulseSamples, (int)(strumStepSamples * gateLen)), pulseSamples,
                            isCycleEnd: _strumNoteIndex == _patternLength - 1);
                        _strumNoteIndex++;
                        if (_strumNoteIndex >= _patternLength)
                        {
                            _strumActive = false;
                        }
                        else
                        {
                            _strumCountdownSamples = strumStepSamples;
                        }
                    }
                    else
                    {
                        _strumCountdownSamples--;
                    }
                }
            }
            else if (clockRise)
            {
                if (_samplesSinceLastClock > 32 && _samplesSinceLastClock < ctx.SampleRate * 4)
                {
                    _estimatedClockPeriod = (int)(_estimatedClockPeriod * 0.5f + _samplesSinceLastClock * 0.5f);
                }
                _samplesSinceLastClock = 0;

                bool canPlay = gateHigh || latch;
                if (canPlay)
                {
                    int playIdx = SelectNextArpNoteIndex(mode, out bool wrapped);
                    int noteGateSamples = Math.Max(pulseSamples, (int)(_estimatedClockPeriod * gateLen));
                    EmitNote(playIdx, transposeSemi, noteGateSamples, pulseSamples, isCycleEnd: wrapped);
                }
            }

            outPitch[i] = _currentPitchCv;
            outAccent[i] = _currentAccentCv;

            if (_gateRemainingSamples > 0)
            {
                outGate[i] = 1f;
                _gateRemainingSamples--;
            }
            else
            {
                outGate[i] = 0f;
            }

            if (_eocRemainingSamples > 0)
            {
                outEoc[i] = 1f;
                _eocRemainingSamples--;
            }
            else
            {
                outEoc[i] = 0f;
            }
        }

        Volatile.Write(ref _livePitchCv, _currentPitchCv);
        UpdateCvMeter(ctx.GetCvOut(OutPitchCv));
    }

    private void EmitNote(int noteIdx, float transposeSemi, int gateSamples, int eocPulseSamples, bool isCycleEnd)
    {
        int clampedIdx = Math.Clamp(noteIdx, 0, Math.Max(0, _patternLength - 1));
        int semi = _patternSemitones[clampedIdx];
        _currentPitchCv = _latchedRootCv + (semi + transposeSemi) / 12.0f;
        _currentAccentCv = (clampedIdx == 0 || clampedIdx == _patternLength - 1) ? 1f : 0f;
        _gateRemainingSamples = gateSamples;
        if (isCycleEnd)
        {
            _eocRemainingSamples = eocPulseSamples;
        }
        Volatile.Write(ref _liveActiveNoteIdx, clampedIdx);
    }

    private int SelectNextArpNoteIndex(ArpeggiatorMode mode, out bool wrapped)
    {
        wrapped = false;
        int len = Math.Max(1, _patternLength);
        if (len == 1)
        {
            wrapped = true;
            return 0;
        }

        int playIdx;
        switch (mode)
        {
            case ArpeggiatorMode.Down:
                playIdx = len - 1 - (_stepIndex % len);
                _stepIndex++;
                if (_stepIndex >= len)
                {
                    _stepIndex = 0;
                    wrapped = true;
                }
                return playIdx;

            case ArpeggiatorMode.UpDown:
                playIdx = Math.Clamp(_stepIndex, 0, len - 1);
                _stepIndex += _pingPongDir;
                if (_stepIndex >= len - 1)
                {
                    _stepIndex = len - 1;
                    _pingPongDir = -1;
                }
                else if (_stepIndex <= 0)
                {
                    _stepIndex = 0;
                    _pingPongDir = 1;
                    wrapped = true;
                }
                return playIdx;

            case ArpeggiatorMode.DownUp:
                playIdx = len - 1 - Math.Clamp(_stepIndex, 0, len - 1);
                _stepIndex += _pingPongDir;
                if (_stepIndex >= len - 1)
                {
                    _stepIndex = len - 1;
                    _pingPongDir = -1;
                }
                else if (_stepIndex <= 0)
                {
                    _stepIndex = 0;
                    _pingPongDir = 1;
                    wrapped = true;
                }
                return playIdx;

            case ArpeggiatorMode.Random:
                playIdx = (int)(NextRng() % (uint)len);
                _stepIndex++;
                if (_stepIndex >= len)
                {
                    _stepIndex = 0;
                    wrapped = true;
                }
                return playIdx;

            default: // Up
                playIdx = _stepIndex % len;
                _stepIndex++;
                if (_stepIndex >= len)
                {
                    _stepIndex = 0;
                    wrapped = true;
                }
                return playIdx;
        }
    }

    private void BuildPattern(int chordIdx, int octaves)
    {
        int[] intervals = ChordIntervals[chordIdx];
        int count = 0;
        for (int oct = 0; oct < octaves && count < MaxPatternNotes; oct++)
        {
            int octOffset = oct * 12;
            for (int n = 0; n < intervals.Length && count < MaxPatternNotes; n++)
            {
                _patternSemitones[count++] = intervals[n] + octOffset;
            }
        }

        _patternLength = Math.Max(1, count);
        Volatile.Write(ref _livePatternLen, _patternLength);
        Volatile.Write(ref _liveChordIdx, chordIdx);
    }

    private uint NextRng()
    {
        uint x = _rngState;
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        _rngState = x;
        return x;
    }
}
