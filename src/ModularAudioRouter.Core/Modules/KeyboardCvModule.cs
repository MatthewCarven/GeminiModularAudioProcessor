using System.Text.Json;
using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

/// <summary>
/// Live Monophonic Keyboard &amp; USB MIDI-to-CV Controller.
/// Playable via on-screen 2-octave piano, computer QWERTY keyboard, or any Windows USB MIDI device.
/// Outputs 1V/Oct Pitch CV (0.0V = C4 = MIDI 60 = 261.63 Hz), Gate, Velocity, Mod Wheel, and Retrig pulse.
/// </summary>
public sealed class KeyboardCvModule : ModuleBase
{
    public const int OutPitchCv = 0;
    public const int OutGate = 1;
    public const int OutVelocityCv = 2;
    public const int OutModWheelCv = 3;
    public const int OutRetrig = 4;

    public const int ParamOctave = 0;
    public const int ParamGlideMs = 1;
    public const int ParamBendSemitones = 2;
    public const int ParamQwertyArmed = 3;

    private readonly object _noteLock = new();
    private readonly List<(int MidiNote, float Velocity)> _heldNotes = [];

    // Atomic state read lock-free by the audio thread
    private int _activeMidiNote = 60; // C4 (0.0V)
    private int _gateHigh;
    private float _velocity = 0.85f;
    private float _modWheel;
    private float _pitchBendNormalized; // [-1, +1]
    private int _retrigPending;

    private int _retrigRemainingSamples;
    private ParameterSmoother _pitchSmoother;

    // MIDI configuration stored in custom state
    private int _midiDeviceIndex = -1; // -1 = Off / None
    private string _midiDeviceName = "None (Mouse / QWERTY)";

    public override string TypeId => "keyboard_cv";
    public override string DisplayName => "Keyboard / MIDI CV";
    public override ModuleCategory Category => ModuleCategory.Cv;

    public int MidiDeviceIndex
    {
        get => _midiDeviceIndex;
        set => _midiDeviceIndex = value;
    }

    public string MidiDeviceName
    {
        get => _midiDeviceName;
        set => _midiDeviceName = value ?? "None";
    }

    public int ActiveMidiNote => Volatile.Read(ref _activeMidiNote);
    public bool IsGateHigh => Volatile.Read(ref _gateHigh) != 0;
    public float ModWheelValue
    {
        get => Volatile.Read(ref _modWheel);
        set => Volatile.Write(ref _modWheel, Math.Clamp(value, 0f, 1f));
    }

    public KeyboardCvModule(int id)
        : base(
            id,
            [],
            [
                new PortDescriptor(OutPitchCv, "Pitch CV (1V/Oct)", PortKind.Cv, PortDirection.Output, "0.0V = C4 (MIDI 60); wire to Oscillator tuned to 261.63 Hz"),
                new PortDescriptor(OutGate, "Gate Out", PortKind.Cv, PortDirection.Output, "1.0 while any key is held"),
                new PortDescriptor(OutVelocityCv, "Velocity CV", PortKind.Cv, PortDirection.Output, "Note velocity in [0, 1]"),
                new PortDescriptor(OutModWheelCv, "Mod Wheel CV", PortKind.Cv, PortDirection.Output, "MIDI CC1 / On-screen Mod Wheel in [0, 1]"),
                new PortDescriptor(OutRetrig, "Retrig Trig", PortKind.Cv, PortDirection.Output, "5 ms trigger pulse on every new Note On"),
            ],
            [
                new ParameterDescriptor(ParamOctave, "octave", "Base Octave", 1f, 6f, 4f),
                new ParameterDescriptor(ParamGlideMs, "glide_ms", "Glide / Slew", 0f, 300f, 0f, "ms"),
                new ParameterDescriptor(ParamBendSemitones, "bend_semis", "Bend Range", 1f, 12f, 2f, "st"),
                new ParameterDescriptor(ParamQwertyArmed, "qwerty_armed", "Arm QWERTY Keys", 0f, 1f, 1f, "", ParameterScale.Bool),
            ])
    {
        Prepare(SampleRate, BlockSize);
        Reset();
    }

    public void NoteOn(int midiNote, float velocity = 0.85f)
    {
        int clampedNote = Math.Clamp(midiNote, 0, 127);
        float clampedVel = Math.Clamp(velocity, 0.05f, 1f);

        lock (_noteLock)
        {
            _heldNotes.RemoveAll(n => n.MidiNote == clampedNote);
            _heldNotes.Add((clampedNote, clampedVel));

            Volatile.Write(ref _activeMidiNote, clampedNote);
            Volatile.Write(ref _velocity, clampedVel);
            Volatile.Write(ref _gateHigh, 1);
            Interlocked.Exchange(ref _retrigPending, 1);
        }
    }

    public void NoteOff(int midiNote)
    {
        lock (_noteLock)
        {
            _heldNotes.RemoveAll(n => n.MidiNote == midiNote);
            if (_heldNotes.Count > 0)
            {
                // Monophonic last-note priority: smoothly return to previously held key
                var (prevNote, prevVel) = _heldNotes[^1];
                Volatile.Write(ref _activeMidiNote, prevNote);
                Volatile.Write(ref _velocity, prevVel);
                Volatile.Write(ref _gateHigh, 1);
            }
            else
            {
                Volatile.Write(ref _gateHigh, 0);
            }
        }
    }

    public void AllNotesOff()
    {
        lock (_noteLock)
        {
            _heldNotes.Clear();
            Volatile.Write(ref _gateHigh, 0);
        }
    }

    public bool IsNoteHeld(int midiNote)
    {
        lock (_noteLock)
        {
            for (int i = 0; i < _heldNotes.Count; i++)
            {
                if (_heldNotes[i].MidiNote == midiNote) return true;
            }
            return false;
        }
    }

    public void SetPitchBend(float normalizedMinusOneToOne) =>
        Volatile.Write(ref _pitchBendNormalized, Math.Clamp(normalizedMinusOneToOne, -1f, 1f));

    public string FormatActiveNoteName()
    {
        int midi = ActiveMidiNote;
        int pc = ((midi % 12) + 12) % 12;
        int oct = (midi / 12) - 1;
        return $"{QuantizerModule.NoteNames[pc]}{oct}";
    }

    public override void Prepare(int sampleRate, int blockSize)
    {
        base.Prepare(sampleRate, blockSize);
        _pitchSmoother.Prepare(sampleRate, GetParameter(ParamGlideMs));
    }

    public override void Reset()
    {
        base.Reset();
        AllNotesOff();
        _retrigRemainingSamples = 0;
        Volatile.Write(ref _pitchBendNormalized, 0f);
        _pitchSmoother.Reset((ActiveMidiNote - 60) / 12.0f);
    }

    public override void Process(in ProcessContext ctx)
    {
        CvBuffer pitchOut = ctx.GetCvOut(OutPitchCv);
        CvBuffer gateOut = ctx.GetCvOut(OutGate);
        CvBuffer velOut = ctx.GetCvOut(OutVelocityCv);
        CvBuffer modOut = ctx.GetCvOut(OutModWheelCv);
        CvBuffer retrigOut = ctx.GetCvOut(OutRetrig);

        float glideMs = GetParameter(ParamGlideMs);
        float bendRange = GetParameter(ParamBendSemitones);
        _pitchSmoother.Prepare(ctx.SampleRate, glideMs);

        int midiNote = Volatile.Read(ref _activeMidiNote);
        float gateVal = Volatile.Read(ref _gateHigh) != 0 ? 1.0f : 0.0f;
        float velVal = Volatile.Read(ref _velocity);
        float modVal = Volatile.Read(ref _modWheel);
        float bendOct = (Volatile.Read(ref _pitchBendNormalized) * bendRange) / 12.0f;
        float targetPitch = (midiNote - 60) / 12.0f + bendOct;

        if (Interlocked.Exchange(ref _retrigPending, 0) != 0)
        {
            _retrigRemainingSamples = Math.Max(4, (int)(ctx.SampleRate * 0.005));
        }

        float[] pDst = pitchOut.Values;
        float[] gDst = gateOut.Values;
        float[] vDst = velOut.Values;
        float[] mDst = modOut.Values;
        float[] rDst = retrigOut.Values;

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            pDst[i] = glideMs > 0.5f ? _pitchSmoother.Next(targetPitch) : targetPitch;
            if (glideMs <= 0.5f) _pitchSmoother.Reset(targetPitch);

            gDst[i] = gateVal;
            vDst[i] = velVal;
            mDst[i] = modVal;

            if (_retrigRemainingSamples > 0)
            {
                rDst[i] = 1.0f;
                _retrigRemainingSamples--;
            }
            else
            {
                rDst[i] = 0.0f;
            }
        }

        UpdateCvMeter(pitchOut);
    }

    public override void WriteCustomState(Utf8JsonWriter writer)
    {
        writer.WriteNumber("midiDeviceIndex", _midiDeviceIndex);
        writer.WriteString("midiDeviceName", _midiDeviceName);
    }

    public override void ReadCustomState(JsonElement element)
    {
        if (element.TryGetProperty("midiDeviceIndex", out JsonElement idx) && idx.TryGetInt32(out int i))
        {
            _midiDeviceIndex = i;
        }
        if (element.TryGetProperty("midiDeviceName", out JsonElement name) && name.ValueKind == JsonValueKind.String)
        {
            _midiDeviceName = name.GetString() ?? "None";
        }
    }
}
