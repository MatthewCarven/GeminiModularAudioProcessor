using System.Text.Json;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

public enum MusicalScalePreset
{
    Chromatic = 0,
    Major = 1,
    NaturalMinor = 2,
    MajorPentatonic = 3,
    MinorPentatonic = 4,
    Dorian = 5,
    Phrygian = 6,
    Lydian = 7,
    Mixolydian = 8,
    Blues = 9,
    HarmonicMinor = 10,
    WholeTone = 11,
    Custom = 12,
}

/// <summary>
/// Musical Scale Quantizer for 1V/Oct Pitch CV.
/// Snaps continuous CV (e.g. LFO, Sample &amp; Hold, Sequencer, or probabilistic generator)
/// to exact semitones in any musical scale, and emits a 5 ms Change Trigger whenever the note changes!
/// </summary>
public sealed class QuantizerModule : ModuleBase
{
    public const int InPitchCv = 0;
    public const int InRootCv = 1;

    public const int OutQuantizedPitchCv = 0;
    public const int OutChangeTrigger = 1;

    public const int ParamScale = 0;
    public const int ParamRootNote = 1;
    public const int ParamOctaveShift = 2;
    public const int ParamInputScale = 3;

    public static readonly string[] NoteNames = ["C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B"];

    public static readonly string[] ScaleNames =
    [
        "Chromatic",
        "Major (Ionian)",
        "Natural Minor",
        "Major Pentatonic",
        "Minor Pentatonic",
        "Dorian",
        "Phrygian",
        "Lydian",
        "Mixolydian",
        "Blues",
        "Harmonic Minor",
        "Whole Tone",
        "Custom Mask",
    ];

    // Bitmask of allowed pitch classes (bit 0 = root, ..., bit 11 = major 7th)
    private static readonly int[] ScaleMasks =
    [
        0b1111_1111_1111, // Chromatic
        0b1010_1011_0101, // Major: 0,2,4,5,7,9,11
        0b0101_1010_1101, // Natural Minor: 0,2,3,5,7,8,10
        0b0010_1001_0101, // Major Pentatonic: 0,2,4,7,9
        0b0100_1010_1001, // Minor Pentatonic: 0,3,5,7,10
        0b0110_1010_1101, // Dorian: 0,2,3,5,7,9,10
        0b0101_1010_1011, // Phrygian: 0,1,3,5,7,8,10
        0b1010_1101_0101, // Lydian: 0,2,4,6,7,9,11
        0b0110_1011_0101, // Mixolydian: 0,2,4,5,7,9,10
        0b0100_1110_1001, // Blues: 0,3,5,6,7,10
        0b1001_1010_1101, // Harmonic Minor: 0,2,3,5,7,8,11
        0b0101_0101_0101, // Whole Tone: 0,2,4,6,8,10
        0b0100_1010_1001, // Custom initial (Minor Pentatonic)
    ];

    private int _customMask = ScaleMasks[(int)MusicalScalePreset.MinorPentatonic];
    private int _lastQuantizedSemitone = int.MinValue;
    private int _triggerRemainingSamples;
    private int _liveSemitoneOffset; // relative to base A3/C4 reference for display

    public override string TypeId => "quantizer";
    public override string DisplayName => "Scale Quantizer";
    public override ModuleCategory Category => ModuleCategory.Cv;

    public int LiveSemitoneOffset => Volatile.Read(ref _liveSemitoneOffset);

    public int ActiveScaleMask
    {
        get
        {
            var preset = (MusicalScalePreset)Math.Clamp((int)MathF.Round(GetParameter(ParamScale)), 0, ScaleMasks.Length - 1);
            return preset == MusicalScalePreset.Custom ? Volatile.Read(ref _customMask) : ScaleMasks[(int)preset];
        }
    }

    public bool IsPitchClassEnabled(int semitoneInOctave)
    {
        int bit = 1 << ((semitoneInOctave % 12 + 12) % 12);
        return (ActiveScaleMask & bit) != 0;
    }

    public void ToggleCustomPitchClass(int semitoneInOctave)
    {
        int currentMask = ActiveScaleMask;
        int bit = 1 << ((semitoneInOctave % 12 + 12) % 12);
        int toggled = currentMask ^ bit;
        if (toggled == 0)
        {
            toggled = 1; // Always keep at least root enabled
        }
        Volatile.Write(ref _customMask, toggled);
        SetParameter(ParamScale, (float)MusicalScalePreset.Custom);
    }

    public string FormatLiveNoteName()
    {
        // Reference: 0.0V = C4 (MIDI 60) display label
        int midi = 60 + LiveSemitoneOffset;
        int noteClass = ((midi % 12) + 12) % 12;
        int octave = (int)Math.Floor(midi / 12.0) - 1;
        return $"{NoteNames[noteClass]}{octave}";
    }

    public QuantizerModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InPitchCv, "Pitch CV In", PortKind.Cv, PortDirection.Input, "Continuous 1V/Oct CV to quantize"),
                new PortDescriptor(InRootCv, "Root CV In", PortKind.Cv, PortDirection.Input, "Optional 1V/Oct transposition of root note"),
            ],
            [
                new PortDescriptor(OutQuantizedPitchCv, "Quant Pitch CV", PortKind.Cv, PortDirection.Output, "Scale-snapped 1V/Oct pitch CV"),
                new PortDescriptor(OutChangeTrigger, "Note Change Trig", PortKind.Cv, PortDirection.Output, "5 ms trigger pulse whenever quantized note changes"),
            ],
            [
                new ParameterDescriptor(ParamScale, "scale", "Scale", 0f, 12f, (float)MusicalScalePreset.MinorPentatonic, "", ParameterScale.Enum, ScaleNames),
                new ParameterDescriptor(ParamRootNote, "root_note", "Root Key", 0f, 11f, 0f, "", ParameterScale.Enum, NoteNames),
                new ParameterDescriptor(ParamOctaveShift, "octave_shift", "Octave Shift", -3f, 3f, 0f, "oct"),
                new ParameterDescriptor(ParamInputScale, "input_scale", "Input Scale", 0.25f, 4f, 1f, "x"),
            ])
    { }

    public override void Reset()
    {
        base.Reset();
        _lastQuantizedSemitone = int.MinValue;
        _triggerRemainingSamples = 0;
        Volatile.Write(ref _liveSemitoneOffset, 0);
    }

    public override void Process(in ProcessContext ctx)
    {
        CvBuffer pitchIn = ctx.GetCvIn(InPitchCv);
        CvBuffer pitchOut = ctx.GetCvOut(OutQuantizedPitchCv);
        CvBuffer trigOut = ctx.GetCvOut(OutChangeTrigger);

        int mask = ActiveScaleMask;
        if (mask == 0) mask = 1;

        int baseRoot = Math.Clamp((int)MathF.Round(GetParameter(ParamRootNote)), 0, 11);
        int octShiftSemis = (int)MathF.Round(GetParameter(ParamOctaveShift)) * 12;
        float inputScale = GetParameter(ParamInputScale);

        float[] src = pitchIn.Values;
        float[]? rootCv = ctx.IsInputConnected(InRootCv) ? ctx.GetCvIn(InRootCv).Values : null;
        float[] pDst = pitchOut.Values;
        float[] tDst = trigOut.Values;

        int trigSamples = Math.Max(4, (int)(ctx.SampleRate * 0.005));

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            int rootOffset = baseRoot;
            if (rootCv is not null)
            {
                rootOffset += (int)MathF.Round(rootCv[i] * 12f);
            }

            float rawSemitones = src[i] * inputScale * 12.0f;
            int quantizedSemi = QuantizeToMask(rawSemitones, rootOffset, mask) + octShiftSemis;

            if (quantizedSemi != _lastQuantizedSemitone)
            {
                if (_lastQuantizedSemitone != int.MinValue)
                {
                    _triggerRemainingSamples = trigSamples;
                }
                _lastQuantizedSemitone = quantizedSemi;
            }

            pDst[i] = quantizedSemi / 12.0f;

            if (_triggerRemainingSamples > 0)
            {
                tDst[i] = 1.0f;
                _triggerRemainingSamples--;
            }
            else
            {
                tDst[i] = 0.0f;
            }
        }

        if (_lastQuantizedSemitone != int.MinValue)
        {
            Volatile.Write(ref _liveSemitoneOffset, _lastQuantizedSemitone);
        }
        UpdateCvMeter(pitchOut);
    }

    public static int QuantizeToMask(float rawSemitones, int rootSemitone, int scaleMask)
    {
        float relative = rawSemitones - rootSemitone;
        int nearestInt = (int)MathF.Round(relative);

        // Search outward symmetrically from nearest semitone for the closest enabled scale degree
        int bestSemi = nearestInt;
        float bestDist = float.MaxValue;

        for (int delta = -6; delta <= 6; delta++)
        {
            int candidate = nearestInt + delta;
            int pitchClass = ((candidate % 12) + 12) % 12;
            if ((scaleMask & (1 << pitchClass)) == 0)
            {
                continue;
            }

            float dist = MathF.Abs(candidate - relative);
            if (dist < bestDist)
            {
                bestDist = dist;
                bestSemi = candidate;
            }
        }

        return bestSemi + rootSemitone;
    }

    public override void WriteCustomState(Utf8JsonWriter writer)
    {
        writer.WriteNumber("customMask", Volatile.Read(ref _customMask));
    }

    public override void ReadCustomState(JsonElement element)
    {
        if (element.TryGetProperty("customMask", out JsonElement cm) && cm.TryGetInt32(out int m) && m > 0)
        {
            Volatile.Write(ref _customMask, m & 0xFFF);
        }
    }
}
