using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

public enum ChordSynthWaveform
{
    SuperSaw = 0,
    WarmTriangle = 1,
    LushSquare = 2,
    OrganSine = 3,
}

/// <summary>
/// 4-Voice Polyphonic Chord &amp; Detuned SuperSaw Synthesizer (8 stereo twin PolyBLEP oscillators + Sub-Oscillator).
/// Instant 1-cable harmony with CV-modulatable Chord Quality, Inversions, SuperSaw stereo detune,
/// and VCA/Drone Amp CV mode (ideal both as a lush synth pad and as a polyphonic Carrier for the 16-Band Vocoder).
/// </summary>
public sealed class ChordSynthModule : ModuleBase
{
    public const int ChordNotes = 4;
    public const int ChordTypeCount = 10;

    public const int InPitchCv = 0;
    public const int InChordCv = 1;
    public const int InAmpCv = 2;
    public const int OutAudio = 0;

    public const int ParamWaveform = 0;
    public const int ParamRootHz = 1;
    public const int ParamChordType = 2;
    public const int ParamInversion = 3;
    public const int ParamDetuneCents = 4;
    public const int ParamSubLevel = 5;
    public const int ParamStereoSpread = 6;
    public const int ParamLevel = 7;
    public const int ParamAmpCvMode = 8;

    private static readonly string[] WaveformLabels = ["SuperSaw", "Warm Triangle", "Lush Square", "Organ Sine"];
    private static readonly string[] InversionLabels = ["Root Position", "1st Inversion", "2nd Inversion", "Drop-2 Open"];
    private static readonly string[] AmpCvLabels = ["Off (Drone)", "VCA Multiply"];

    public static readonly string[] ChordTypeNames =
    [
        "Major",
        "Minor",
        "Maj7",
        "Min7",
        "Dom7",
        "Sus2",
        "Sus4",
        "Dim7",
        "Power 5th",
        "Octave Super",
    ];

    private static readonly int[][] ChordIntervals =
    [
        [0, 4, 7, 12],    // Major
        [0, 3, 7, 12],    // Minor
        [0, 4, 7, 11],    // Maj7
        [0, 3, 7, 10],    // Min7
        [0, 4, 7, 10],    // Dom7
        [0, 2, 7, 12],    // Sus2
        [0, 5, 7, 12],    // Sus4
        [0, 3, 6, 9],     // Dim7
        [0, 7, 12, 19],   // Power 5th
        [-12, 0, 0, 12],  // Octave Super
    ];

    // 4 chord tones x 2 detuned stereo twin phases + 1 sub-oscillator phase
    private readonly double[] _phaseA = new double[ChordNotes];
    private readonly double[] _phaseB = new double[ChordNotes];
    private double _subPhase;

    private ParameterSmoother _rootSmoother;
    private ParameterSmoother _levelSmoother;
    private int _liveChordType;
    private int _liveInversion;
    private float _liveRootMidi = 48f;

    public override string TypeId => "chord_synth";
    public override string DisplayName => "Chord / SuperSaw Synth";
    public override ModuleCategory Category => ModuleCategory.Input;

    public int LiveChordType => Volatile.Read(ref _liveChordType);
    public int LiveInversion => Volatile.Read(ref _liveInversion);
    public float LiveRootMidi => Volatile.Read(ref _liveRootMidi);

    public ChordSynthModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InPitchCv, "Root Pitch CV", PortKind.Cv, PortDirection.Input, "1V/Oct root pitch transposing all 4 chord voices"),
                new PortDescriptor(InChordCv, "Chord Type CV", PortKind.Cv, PortDirection.Input, "Modulates active chord quality (0..1 V sweeps all 10 chord types)"),
                new PortDescriptor(InAmpCv, "Amp / Env CV", PortKind.Cv, PortDirection.Input, "VCA amplitude envelope (plays continuously when unconnected)"),
            ],
            [
                new PortDescriptor(OutAudio, "Audio Out", PortKind.Audio, PortDirection.Output, "Rich stereo 4-voice chord & SuperSaw output"),
            ],
            [
                new ParameterDescriptor(ParamWaveform, "waveform", "Waveform", 0f, 3f, 0f, "", ParameterScale.Enum, WaveformLabels),
                new ParameterDescriptor(ParamRootHz, "root_hz", "Root Pitch", 55.0f, 523.25f, 130.81f, "Hz", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamChordType, "chord_type", "Chord Type", 0f, ChordTypeCount - 1, 1f, "", ParameterScale.Enum, ChordTypeNames),
                new ParameterDescriptor(ParamInversion, "inversion", "Voicing / Inv", 0f, 3f, 0f, "", ParameterScale.Enum, InversionLabels),
                new ParameterDescriptor(ParamDetuneCents, "detune_cents", "SuperSaw Detune", 0f, 45f, 14f, "ct"),
                new ParameterDescriptor(ParamSubLevel, "sub_level", "Sub-Osc (-1 Oct)", 0f, 1f, 0.30f),
                new ParameterDescriptor(ParamStereoSpread, "stereo_spread", "Stereo Spread", 0f, 1f, 0.85f),
                new ParameterDescriptor(ParamLevel, "level", "Level", 0f, 1f, 0.55f),
                new ParameterDescriptor(ParamAmpCvMode, "amp_cv_mode", "Amp CV", 0f, 1f, 1f, "", ParameterScale.Enum, AmpCvLabels),
            ])
    {
        Prepare(SampleRate, BlockSize);
        Reset();
    }

    public static void GetVoicedSemitones(int chordType, int inversion, Span<int> dest)
    {
        int[] baseInts = ChordIntervals[Math.Clamp(chordType, 0, ChordTypeCount - 1)];
        int inv = Math.Clamp(inversion, 0, 3);
        for (int i = 0; i < ChordNotes; i++)
        {
            dest[i] = baseInts[i];
        }

        switch (inv)
        {
            case 1: // 1st Inversion: root goes +12
                dest[0] += 12;
                break;
            case 2: // 2nd Inversion: root & 3rd go +12
                dest[0] += 12;
                dest[1] += 12;
                break;
            case 3: // Drop-2 Open lush pad voicing: 2nd highest note drops -12
                dest[2] -= 12;
                break;
        }
    }

    public override void Prepare(int sampleRate, int blockSize)
    {
        base.Prepare(sampleRate, blockSize);
        _rootSmoother.Prepare(sampleRate, 8f);
        _levelSmoother.Prepare(sampleRate, 10f);
    }

    public override void Reset()
    {
        base.Reset();
        // Spread phases across the 4 chord notes (avoiding a giant initial thump) while keeping twin A/B phase-coherent at 0 detune
        double[] init = [0.00, 0.19, 0.41, 0.73];
        for (int n = 0; n < ChordNotes; n++)
        {
            _phaseA[n] = init[n];
            _phaseB[n] = init[n];
        }
        _subPhase = 0.0;
        _rootSmoother.Reset(GetParameter(ParamRootHz));
        _levelSmoother.Reset(GetParameter(ParamLevel));
        Volatile.Write(ref _liveChordType, Math.Clamp((int)MathF.Round(GetParameter(ParamChordType)), 0, ChordTypeCount - 1));
        Volatile.Write(ref _liveInversion, Math.Clamp((int)MathF.Round(GetParameter(ParamInversion)), 0, 3));
        Volatile.Write(ref _liveRootMidi, (float)(69.0 + 12.0 * Math.Log2(Math.Max(20.0, GetParameter(ParamRootHz)) / 440.0)));
    }

    private static float SampleOsc(ChordSynthWaveform wf, double phase, double inc) => wf switch
    {
        ChordSynthWaveform.SuperSaw => PolyBlep.Saw(phase, inc),
        ChordSynthWaveform.WarmTriangle => PolyBlep.Triangle(phase),
        ChordSynthWaveform.LushSquare => PolyBlep.Square(phase, inc),
        ChordSynthWaveform.OrganSine => (float)Math.Sin(phase * 2.0 * Math.PI),
        _ => PolyBlep.Saw(phase, inc),
    };

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer output = ctx.GetAudioOut(OutAudio);
        var wf = (ChordSynthWaveform)Math.Clamp((int)MathF.Round(GetParameter(ParamWaveform)), 0, 3);
        float rootTarget = GetParameter(ParamRootHz);
        int baseChord = Math.Clamp((int)MathF.Round(GetParameter(ParamChordType)), 0, ChordTypeCount - 1);
        int inversion = Math.Clamp((int)MathF.Round(GetParameter(ParamInversion)), 0, 3);
        float detuneCents = Math.Clamp(GetParameter(ParamDetuneCents), 0f, 45f);
        float subLevel = Math.Clamp(GetParameter(ParamSubLevel), 0f, 1f);
        float spread = Math.Clamp(GetParameter(ParamStereoSpread), 0f, 1f);
        float levelTarget = Math.Clamp(GetParameter(ParamLevel), 0f, 1f);
        bool useAmpCv = ctx.IsInputConnected(InAmpCv) && GetParameter(ParamAmpCvMode) >= 0.5f;

        float[]? pitchCv = ctx.IsInputConnected(InPitchCv) ? ctx.GetCvIn(InPitchCv).Values : null;
        float[]? chordCv = ctx.IsInputConnected(InChordCv) ? ctx.GetCvIn(InChordCv).Values : null;
        float[]? ampCv = useAmpCv ? ctx.GetCvIn(InAmpCv).Values : null;

        float[] outL = output.Left;
        float[] outR = output.Right;
        double sr = ctx.SampleRate;
        double invSr = 1.0 / sr;
        double maxFreq = sr * 0.44;

        // Precompute detune ratios for twin stereo oscillators
        double detuneDown = Math.Pow(2.0, -detuneCents / 1200.0);
        double detuneUp = Math.Pow(2.0, detuneCents / 1200.0);

        Span<int> semis = stackalloc int[ChordNotes];
        Span<double> ratios = stackalloc double[ChordNotes];

        // Voice stereo weights for twin oscillators (A leans left, B leans right; notes alternate subtly)
        float twinMain = 0.5f + 0.35f * spread;
        float twinCross = 1.0f - twinMain;

        int activeChord = baseChord;
        GetVoicedSemitones(activeChord, inversion, semis);
        for (int n = 0; n < ChordNotes; n++)
        {
            ratios[n] = Math.Pow(2.0, semis[n] / 12.0);
        }

        double lastRootHz = rootTarget;

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            if (chordCv is not null)
            {
                int nextChord = Math.Clamp(baseChord + (int)MathF.Round(chordCv[i] * (ChordTypeCount - 1)), 0, ChordTypeCount - 1);
                if (nextChord != activeChord)
                {
                    activeChord = nextChord;
                    GetVoicedSemitones(activeChord, inversion, semis);
                    for (int n = 0; n < ChordNotes; n++)
                    {
                        ratios[n] = Math.Pow(2.0, semis[n] / 12.0);
                    }
                }
            }

            double rootHz = _rootSmoother.Next(rootTarget);
            if (pitchCv is not null)
            {
                rootHz *= Math.Pow(2.0, Math.Clamp(pitchCv[i], -4.0, 4.0));
            }
            rootHz = Math.Clamp(rootHz, 20.0, maxFreq * 0.5);
            lastRootHz = rootHz;

            float sumL = 0f;
            float sumR = 0f;

            for (int n = 0; n < ChordNotes; n++)
            {
                double noteHz = rootHz * ratios[n];
                double incA = Math.Clamp(noteHz * detuneDown, 10.0, maxFreq) * invSr;
                double incB = Math.Clamp(noteHz * detuneUp, 10.0, maxFreq) * invSr;

                float sA = SampleOsc(wf, _phaseA[n], incA);
                float sB = SampleOsc(wf, _phaseB[n], incB);

                _phaseA[n] += incA;
                if (_phaseA[n] >= 1.0) _phaseA[n] -= Math.Floor(_phaseA[n]);

                _phaseB[n] += incB;
                if (_phaseB[n] >= 1.0) _phaseB[n] -= Math.Floor(_phaseB[n]);

                // Alternate L/R leaning per chord note so the 4 voices bloom wide across stereo field
                if ((n & 1) == 0)
                {
                    sumL += sA * twinMain + sB * twinCross;
                    sumR += sA * twinCross + sB * twinMain;
                }
                else
                {
                    sumL += sA * twinCross + sB * twinMain;
                    sumR += sA * twinMain + sB * twinCross;
                }
            }

            // Warm -1 octave sine sub-oscillator anchored dead center
            float sub = 0f;
            if (subLevel > 0.001f)
            {
                double subInc = Math.Clamp(rootHz * 0.5, 16.0, maxFreq) * invSr;
                sub = (float)Math.Sin(_subPhase * 2.0 * Math.PI) * subLevel;
                _subPhase += subInc;
                if (_subPhase >= 1.0) _subPhase -= Math.Floor(_subPhase);
            }

            // Normalize 4 stereo chord voices + sub cleanly
            float gain = _levelSmoother.Next(levelTarget) * 0.28f;
            if (ampCv is not null)
            {
                gain *= Math.Clamp(ampCv[i], 0f, 2f);
            }

            outL[i] = AudioConstants.SoftLimit((sumL + sub * 1.4f) * gain, 0.96f);
            outR[i] = AudioConstants.SoftLimit((sumR + sub * 1.4f) * gain, 0.96f);
        }

        Volatile.Write(ref _liveChordType, activeChord);
        Volatile.Write(ref _liveInversion, inversion);
        Volatile.Write(ref _liveRootMidi, (float)(69.0 + 12.0 * Math.Log2(Math.Max(20.0, lastRootHz) / 440.0)));
        UpdateAudioMeters(output);
    }
}
