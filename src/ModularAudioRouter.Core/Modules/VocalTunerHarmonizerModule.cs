using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

public enum HarmonyIntervalOption
{
    Off = 0,
    MinusOctave = 1,
    MinusSixth = 2,
    MinusFifth = 3,
    MinusFourth = 4,
    MinusThird = 5,
    PlusThird = 6,
    PlusFourth = 7,
    PlusFifth = 8,
    PlusSixth = 9,
    PlusOctave = 10,
    ExternalCv = 11,
}

/// <summary>
/// Real-Time Vocal Pitch Corrector (Auto-Tune) &amp; 2-Voice Diatonic Musical Harmonizer.
/// Uses a zero-allocation YIN fundamental pitch tracker coupled with pitch-synchronous dual-head
/// Hann-windowed fractional delay shifters (PSOLA-aligned windowing = 2 * T0 when voiced) for
/// clean studio pitch correction (subtle polish to hard T-Pain snap) plus 2 stereo-spread
/// scale-locked harmony voices (or external Keyboard/MIDI CV harmony control).
/// </summary>
public sealed class VocalTunerHarmonizerModule : ModuleBase
{
    public const int InAudio = 0;
    public const int InRootCv = 1;
    public const int InExtPitchCv = 2;
    public const int InRetuneCv = 3;
    public const int InHarmMixCv = 4;

    public const int OutAudio = 0;
    public const int OutDetectedPitchCv = 1;

    public const int ParamKey = 0;
    public const int ParamScale = 1;
    public const int ParamRetuneMs = 2;
    public const int ParamAmount = 3;
    public const int ParamHumanize = 4;
    public const int ParamHarm1 = 5;
    public const int ParamHarm2 = 6;
    public const int ParamHarmMix = 7;
    public const int ParamHarmSpread = 8;
    public const int ParamWetMix = 9;

    public static readonly string[] TunerScaleNames =
    [
        "Chromatic",
        "Major (Ionian)",
        "Natural Minor",
        "Major Pentatonic",
        "Minor Pentatonic",
        "Dorian",
        "Mixolydian",
        "Blues",
        "Harmonic Minor",
        "Ext Pitch CV",
    ];

    private static readonly int[] TunerScaleMasks =
    [
        0b1111_1111_1111, // Chromatic
        0b1010_1011_0101, // Major: 0,2,4,5,7,9,11
        0b0101_1010_1101, // Natural Minor: 0,2,3,5,7,8,10
        0b0010_1001_0101, // Major Pentatonic: 0,2,4,7,9
        0b0100_1010_1001, // Minor Pentatonic: 0,3,5,7,10
        0b0110_1010_1101, // Dorian: 0,2,3,5,7,9,10
        0b0110_1011_0101, // Mixolydian: 0,2,4,5,7,9,10
        0b0100_1110_1001, // Blues: 0,3,5,6,7,10
        0b1001_1010_1101, // Harmonic Minor: 0,2,3,5,7,8,11
        0b1111_1111_1111, // Ext Pitch CV
    ];

    public static readonly string[] HarmonyLabels =
    [
        "Off",
        "-Oct (-12)",
        "-6th (Key)",
        "-5th (Key)",
        "-4th (Key)",
        "-3rd (Key)",
        "+3rd (Key)",
        "+4th (Key)",
        "+5th (Key)",
        "+6th (Key)",
        "+Oct (+12)",
        "Ext Pitch CV",
    ];

    private const float MaxWindowMs = 65f;
    private const float MinDelaySamples = 4f;

    private readonly YinPitchDetector _yin = new();
    private readonly FractionalDelayLine _delayL;
    private readonly FractionalDelayLine _delayR;

    // Dual-head phase accumulators for Lead Corrected Voice + Harmony 1 + Harmony 2
    private double _leadPhase;
    private double _harm1Phase;
    private double _harm2Phase;

    private float _smoothedLeadShiftSemi;
    private float _smoothedHarm1ShiftSemi;
    private float _smoothedHarm2ShiftSemi;
    private float _smoothedWinSamples = 1200f;
    private float _lastTargetMidi = 60f;
    private float _lastDetectedMidi = 60f;
    private float _lastHarm1Midi = 64f;
    private float _lastHarm2Midi = 67f;

    private ParameterSmoother _harmMixSmoother;
    private ParameterSmoother _wetMixSmoother;
    private ParameterSmoother _spreadSmoother;

    // Lock-free telemetry for UI tuner widget
    private float _liveDetectedMidi = 60f;
    private float _liveTargetMidi = 60f;
    private float _liveCentsError;
    private float _liveCorrectionSemi;
    private float _liveHarm1Midi = 64f;
    private float _liveHarm2Midi = 67f;
    private int _liveIsVoiced;

    public override string TypeId => "vocal_tuner";
    public override string DisplayName => "Vocal Tuner & Harmonizer";
    public override ModuleCategory Category => ModuleCategory.Effect;
    public override bool SupportsBypass => true;

    public float LiveDetectedMidi => Volatile.Read(ref _liveDetectedMidi);
    public float LiveTargetMidi => Volatile.Read(ref _liveTargetMidi);
    public float LiveCentsError => Volatile.Read(ref _liveCentsError);
    public float LiveCorrectionSemi => Volatile.Read(ref _liveCorrectionSemi);
    public float LiveHarm1Midi => Volatile.Read(ref _liveHarm1Midi);
    public float LiveHarm2Midi => Volatile.Read(ref _liveHarm2Midi);
    public bool LiveIsVoiced => Volatile.Read(ref _liveIsVoiced) != 0;

    public VocalTunerHarmonizerModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InAudio, "Vocal In", PortKind.Audio, PortDirection.Input, "Live microphone or vocal audio input"),
                new PortDescriptor(InRootCv, "Key Root CV", PortKind.Cv, PortDirection.Input, "Optional 1V/Oct transposition of musical key"),
                new PortDescriptor(InExtPitchCv, "Ext Pitch CV", PortKind.Cv, PortDirection.Input, "Keyboard / MIDI 1V/Oct pitch for Ext CV target or harmony"),
                new PortDescriptor(InRetuneCv, "Retune CV", PortKind.Cv, PortDirection.Input, "Modulates retune snap speed"),
                new PortDescriptor(InHarmMixCv, "Harmony CV", PortKind.Cv, PortDirection.Input, "Modulates harmony voices mix level"),
            ],
            [
                new PortDescriptor(OutAudio, "Tuned Vocal Out", PortKind.Audio, PortDirection.Output, "Pitch-corrected lead vocal + stereo diatonic harmonies"),
                new PortDescriptor(OutDetectedPitchCv, "Voice Pitch CV", PortKind.Cv, PortDirection.Output, "Live detected vocal pitch (1V/Oct, 0V = C4)"),
            ],
            [
                new ParameterDescriptor(ParamKey, "key", "Root Key", 0f, 11f, 0f, "", ParameterScale.Enum, QuantizerModule.NoteNames),
                new ParameterDescriptor(ParamScale, "scale", "Scale", 0f, TunerScaleNames.Length - 1, 1f, "", ParameterScale.Enum, TunerScaleNames),
                new ParameterDescriptor(ParamRetuneMs, "retune_ms", "Retune Speed", 0f, 200f, 25f, "ms"),
                new ParameterDescriptor(ParamAmount, "amount", "Correction", 0f, 1f, 0.85f),
                new ParameterDescriptor(ParamHumanize, "humanize", "Vibrato Keep", 0f, 1f, 0.20f),
                new ParameterDescriptor(ParamHarm1, "harm1", "Harmony 1", 0f, HarmonyLabels.Length - 1, (float)HarmonyIntervalOption.PlusThird, "", ParameterScale.Enum, HarmonyLabels),
                new ParameterDescriptor(ParamHarm2, "harm2", "Harmony 2", 0f, HarmonyLabels.Length - 1, (float)HarmonyIntervalOption.PlusFifth, "", ParameterScale.Enum, HarmonyLabels),
                new ParameterDescriptor(ParamHarmMix, "harm_mix", "Harmony Mix", 0f, 1f, 0.30f),
                new ParameterDescriptor(ParamHarmSpread, "harm_spread", "Harmony Width", 0f, 1f, 0.65f),
                new ParameterDescriptor(ParamWetMix, "wet_mix", "Wet/Dry Mix", 0f, 1f, 1.0f),
            ])
    {
        int cap = (int)Math.Ceiling(SampleRate * (MaxWindowMs * 0.001 + 0.03));
        _delayL = new FractionalDelayLine(cap);
        _delayR = new FractionalDelayLine(cap);
        Prepare(SampleRate, BlockSize);
        Reset();
    }

    public override void Prepare(int sampleRate, int blockSize)
    {
        base.Prepare(sampleRate, blockSize);
        int cap = (int)Math.Ceiling(sampleRate * (MaxWindowMs * 0.001 + 0.03));
        _delayL.Resize(cap);
        _delayR.Resize(cap);
        _yin.Prepare(sampleRate);
        _harmMixSmoother.Prepare(sampleRate, 12f);
        _wetMixSmoother.Prepare(sampleRate, 10f);
        _spreadSmoother.Prepare(sampleRate, 12f);
        _smoothedWinSamples = sampleRate * 0.024f;
    }

    public override void Reset()
    {
        base.Reset();
        _delayL.Clear();
        _delayR.Clear();
        _yin.Reset();
        _leadPhase = 0.0;
        _harm1Phase = 0.25;
        _harm2Phase = 0.5;
        _smoothedLeadShiftSemi = 0f;
        _smoothedHarm1ShiftSemi = 0f;
        _smoothedHarm2ShiftSemi = 0f;
        _smoothedWinSamples = SampleRate * 0.024f;
        _lastTargetMidi = 60f;
        _lastDetectedMidi = 60f;
        _lastHarm1Midi = 64f;
        _lastHarm2Midi = 67f;
        _harmMixSmoother.Reset(GetParameter(ParamHarmMix));
        _wetMixSmoother.Reset(GetParameter(ParamWetMix));
        _spreadSmoother.Reset(GetParameter(ParamHarmSpread));

        Volatile.Write(ref _liveDetectedMidi, 60f);
        Volatile.Write(ref _liveTargetMidi, 60f);
        Volatile.Write(ref _liveCentsError, 0f);
        Volatile.Write(ref _liveCorrectionSemi, 0f);
        Volatile.Write(ref _liveHarm1Midi, 64f);
        Volatile.Write(ref _liveHarm2Midi, 67f);
        Volatile.Write(ref _liveIsVoiced, 0);
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer input = ctx.GetAudioIn(InAudio);
        AudioBuffer output = ctx.GetAudioOut(OutAudio);
        CvBuffer pitchCvOut = ctx.GetCvOut(OutDetectedPitchCv);

        int baseRoot = Math.Clamp((int)MathF.Round(GetParameter(ParamKey)), 0, 11);
        int scaleIdx = Math.Clamp((int)MathF.Round(GetParameter(ParamScale)), 0, TunerScaleMasks.Length - 1);
        bool leadUsesExtCv = scaleIdx == TunerScaleNames.Length - 1;
        int scaleMask = TunerScaleMasks[scaleIdx];

        float baseRetuneMs = Math.Clamp(GetParameter(ParamRetuneMs), 0f, 200f);
        float amount = Math.Clamp(GetParameter(ParamAmount), 0f, 1f);
        float humanize = Math.Clamp(GetParameter(ParamHumanize), 0f, 1f);
        var harm1Opt = (HarmonyIntervalOption)Math.Clamp((int)MathF.Round(GetParameter(ParamHarm1)), 0, HarmonyLabels.Length - 1);
        var harm2Opt = (HarmonyIntervalOption)Math.Clamp((int)MathF.Round(GetParameter(ParamHarm2)), 0, HarmonyLabels.Length - 1);
        float baseHarmMix = Math.Clamp(GetParameter(ParamHarmMix), 0f, 1f);
        float spreadTarget = Math.Clamp(GetParameter(ParamHarmSpread), 0f, 1f);
        float wetMixTarget = Math.Clamp(GetParameter(ParamWetMix), 0f, 1f);

        float[]? rootCv = ctx.IsInputConnected(InRootCv) ? ctx.GetCvIn(InRootCv).Values : null;
        float[]? extPitchCv = ctx.IsInputConnected(InExtPitchCv) ? ctx.GetCvIn(InExtPitchCv).Values : null;
        float[]? retuneCv = ctx.IsInputConnected(InRetuneCv) ? ctx.GetCvIn(InRetuneCv).Values : null;
        float[]? harmMixCv = ctx.IsInputConnected(InHarmMixCv) ? ctx.GetCvIn(InHarmMixCv).Values : null;

        float[] srcL = input.Left;
        float[] srcR = input.Right;
        float[] dstL = output.Left;
        float[] dstR = output.Right;
        float[] pDst = pitchCvOut.Values;

        float maxDelay = _delayL.MaxDelaySamples;
        float minWinSamples = ctx.SampleRate * 0.012f;
        float maxWinSamples = MathF.Min(ctx.SampleRate * 0.048f, maxDelay - MinDelaySamples - 4f);
        float defaultWinSamples = ctx.SampleRate * 0.026f;
        float winAlpha = 1f - MathF.Exp(-1f / (0.025f * ctx.SampleRate));
        float harmSlewAlpha = 1f - MathF.Exp(-1f / (0.014f * ctx.SampleRate));

        float centsErr = 0f;

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            float inL = srcL[i];
            float inR = srcR[i];
            float mono = 0.5f * (inL + inR);

            // Feed real-time YIN vocal tracker
            _yin.PushSample(mono);

            int root = baseRoot;
            if (rootCv is not null)
            {
                root = ((baseRoot + (int)MathF.Round(rootCv[i] * 12f)) % 12 + 12) % 12;
            }

            float extMidi = extPitchCv is not null ? 60.0f + extPitchCv[i] * 12.0f : _lastTargetMidi;

            // Compute pitch correction & harmony intervals
            float targetLeadShiftSemi;
            float targetWinSamples = defaultWinSamples;

            if (_yin.IsVoiced)
            {
                float detMidi = _yin.MidiNote;
                _lastDetectedMidi = detMidi;

                float targetMidi;
                if (leadUsesExtCv && extPitchCv is not null)
                {
                    targetMidi = Math.Clamp(extMidi, 36f, 96f);
                }
                else
                {
                    targetMidi = QuantizerModule.QuantizeToMask(detMidi, root, scaleMask);
                }

                _lastTargetMidi = targetMidi;

                float rawErrorSemi = targetMidi - detMidi; // positive = sing sharper to reach target
                centsErr = -rawErrorSemi * 100f;

                // Vibrato Keep / Humanize: leave subtle natural vibrato within +/- 38 cents intact
                if (humanize > 0.01f)
                {
                    float deadbandSemi = humanize * 0.38f;
                    float absErr = MathF.Abs(rawErrorSemi);
                    if (absErr < deadbandSemi)
                    {
                        rawErrorSemi *= (absErr / MathF.Max(1e-4f, deadbandSemi)) * (1f - humanize * 0.85f);
                    }
                }

                targetLeadShiftSemi = Math.Clamp(rawErrorSemi * amount, -12f, 12f);

                // Pitch-synchronous Hann window (2 * T0): phase-aligns dual heads for near-zero comb phasiness!
                float periodSamples = ctx.SampleRate / MathF.Max(65f, _yin.FrequencyHz);
                float mult = periodSamples < minWinSamples * 0.6f ? 3f : 2f;
                targetWinSamples = Math.Clamp(periodSamples * mult, minWinSamples, maxWinSamples);

                int quantizedBaseMidi = (int)MathF.Round(targetMidi);
                _lastHarm1Midi = ComputeHarmonyMidi(quantizedBaseMidi, root, scaleMask, harm1Opt, extMidi, extPitchCv is not null);
                _lastHarm2Midi = ComputeHarmonyMidi(quantizedBaseMidi, root, scaleMask, harm2Opt, extMidi, extPitchCv is not null);
            }
            else
            {
                // On unvoiced consonants / breath ('s', 't', 'f', 'h'), smoothly relax pitch shift toward 0 so consonants stay crisp!
                targetLeadShiftSemi = 0f;
            }

            // Smooth correction speed controlled by RetuneMs (0 ms = instant T-Pain snap!)
            float retuneMs = Math.Clamp(baseRetuneMs + (retuneCv is not null ? retuneCv[i] * 80f : 0f), 0f, 200f);
            float retuneAlpha = retuneMs <= 0.5f
                ? 1f - MathF.Exp(-1f / (0.0025f * ctx.SampleRate)) // 2.5 ms anti-click instant snap
                : 1f - MathF.Exp(-1f / (retuneMs * 0.001f * ctx.SampleRate));

            _smoothedLeadShiftSemi += retuneAlpha * (targetLeadShiftSemi - _smoothedLeadShiftSemi);
            _smoothedWinSamples += winAlpha * (targetWinSamples - _smoothedWinSamples);

            float targetH1Shift = harm1Opt == HarmonyIntervalOption.Off
                ? 0f
                : Math.Clamp(_lastHarm1Midi - _lastDetectedMidi, -18f, 18f);
            float targetH2Shift = harm2Opt == HarmonyIntervalOption.Off
                ? 0f
                : Math.Clamp(_lastHarm2Midi - _lastDetectedMidi, -18f, 18f);

            _smoothedHarm1ShiftSemi += harmSlewAlpha * (targetH1Shift - _smoothedHarm1ShiftSemi);
            _smoothedHarm2ShiftSemi += harmSlewAlpha * (targetH2Shift - _smoothedHarm2ShiftSemi);

            // Write current input into stereo delay line
            _delayL.Write(inL);
            _delayR.Write(inR);

            // 1) Lead Corrected Voice (bypass shifter when shift is practically zero & dry/bypassed)
            float leadL;
            float leadR;
            if (MathF.Abs(_smoothedLeadShiftSemi) < 0.005f)
            {
                leadL = inL;
                leadR = inR;
            }
            else
            {
                ReadDualHeadStereo(_delayL, _delayR, ref _leadPhase, _smoothedLeadShiftSemi, _smoothedWinSamples, maxDelay, out leadL, out leadR);
            }

            // 2) Stereo-Spread Diatonic Harmony Voices 1 & 2
            float harmMix = _harmMixSmoother.Next(Math.Clamp(baseHarmMix + (harmMixCv is not null ? harmMixCv[i] * 0.5f : 0f), 0f, 1f));
            float spread = _spreadSmoother.Next(spreadTarget);
            float hL = 0f;
            float hR = 0f;

            if (harmMix > 0.001f)
            {
                int activeHarms = 0;
                if (harm1Opt != HarmonyIntervalOption.Off)
                {
                    ReadDualHeadStereo(_delayL, _delayR, ref _harm1Phase, _smoothedHarm1ShiftSemi, _smoothedWinSamples, maxDelay, out float v1L, out float v1R);
                    float v1Mono = 0.5f * (v1L + v1R);
                    float panL = 0.5f + 0.42f * spread;
                    float panR = 0.5f - 0.42f * spread;
                    hL += v1Mono * panL;
                    hR += v1Mono * panR;
                    activeHarms++;
                }
                if (harm2Opt != HarmonyIntervalOption.Off)
                {
                    ReadDualHeadStereo(_delayL, _delayR, ref _harm2Phase, _smoothedHarm2ShiftSemi, _smoothedWinSamples, maxDelay, out float v2L, out float v2R);
                    float v2Mono = 0.5f * (v2L + v2R);
                    float panL = 0.5f - 0.42f * spread;
                    float panR = 0.5f + 0.42f * spread;
                    hL += v2Mono * panL;
                    hR += v2Mono * panR;
                    activeHarms++;
                }

                if (activeHarms > 0)
                {
                    float norm = activeHarms == 2 ? 0.92f : 1.15f;
                    hL *= harmMix * norm;
                    hR *= harmMix * norm;
                }
            }

            float wetMix = _wetMixSmoother.Next(wetMixTarget);
            float dry = 1f - wetMix;
            dstL[i] = inL * dry + (leadL + hL) * wetMix;
            dstR[i] = inR * dry + (leadR + hR) * wetMix;

            // Live 1V/Oct Pitch CV Out (0.0V = C4 = MIDI 60)
            pDst[i] = (_lastDetectedMidi - 60.0f) / 12.0f;
        }

        Volatile.Write(ref _liveDetectedMidi, _lastDetectedMidi);
        Volatile.Write(ref _liveTargetMidi, _lastTargetMidi);
        Volatile.Write(ref _liveCentsError, centsErr);
        Volatile.Write(ref _liveCorrectionSemi, _smoothedLeadShiftSemi);
        Volatile.Write(ref _liveHarm1Midi, _lastHarm1Midi);
        Volatile.Write(ref _liveHarm2Midi, _lastHarm2Midi);
        Volatile.Write(ref _liveIsVoiced, _yin.IsVoiced ? 1 : 0);
        UpdateAudioMeters(output);
    }

    private static void ReadDualHeadStereo(
        FractionalDelayLine delayL,
        FractionalDelayLine delayR,
        ref double phase,
        float shiftSemitones,
        float winSamples,
        float maxDelay,
        out float outL,
        out float outR)
    {
        double ratio = Math.Pow(2.0, shiftSemitones / 12.0);
        double pA = phase;
        double pB = pA + 0.5;
        if (pB >= 1.0) pB -= 1.0;

        float s = (float)Math.Sin(Math.PI * pA);
        float wA = s * s; // sin^2(pi*pA)
        float wB = 1.0f - wA; // cos^2(pi*pA)

        float dA = Math.Clamp(MinDelaySamples + (float)(pA * winSamples), 1f, maxDelay);
        float dB = Math.Clamp(MinDelaySamples + (float)(pB * winSamples), 1f, maxDelay);

        outL = delayL.Read(dA) * wA + delayL.Read(dB) * wB;
        outR = delayR.Read(dA) * wA + delayR.Read(dB) * wB;

        phase += (1.0 - ratio) / Math.Max(32.0, winSamples);
        phase -= Math.Floor(phase);
    }

    public static float ComputeHarmonyMidi(
        int baseMidi,
        int rootNote,
        int scaleMask,
        HarmonyIntervalOption option,
        float extMidi,
        bool hasExtCv)
    {
        return option switch
        {
            HarmonyIntervalOption.Off => baseMidi,
            HarmonyIntervalOption.MinusOctave => baseMidi - 12,
            HarmonyIntervalOption.PlusOctave => baseMidi + 12,
            HarmonyIntervalOption.ExternalCv => hasExtCv ? Math.Clamp(extMidi, 36f, 96f) : baseMidi,
            HarmonyIntervalOption.MinusSixth => StepDiatonic(baseMidi, rootNote, scaleMask, -5, chromaticFallback: -9),
            HarmonyIntervalOption.MinusFifth => StepDiatonic(baseMidi, rootNote, scaleMask, -4, chromaticFallback: -7),
            HarmonyIntervalOption.MinusFourth => StepDiatonic(baseMidi, rootNote, scaleMask, -3, chromaticFallback: -5),
            HarmonyIntervalOption.MinusThird => StepDiatonic(baseMidi, rootNote, scaleMask, -2, chromaticFallback: -4),
            HarmonyIntervalOption.PlusThird => StepDiatonic(baseMidi, rootNote, scaleMask, +2, chromaticFallback: +4),
            HarmonyIntervalOption.PlusFourth => StepDiatonic(baseMidi, rootNote, scaleMask, +3, chromaticFallback: +5),
            HarmonyIntervalOption.PlusFifth => StepDiatonic(baseMidi, rootNote, scaleMask, +4, chromaticFallback: +7),
            HarmonyIntervalOption.PlusSixth => StepDiatonic(baseMidi, rootNote, scaleMask, +5, chromaticFallback: +9),
            _ => baseMidi,
        };
    }

    private static int StepDiatonic(int baseMidi, int rootNote, int scaleMask, int scaleSteps, int chromaticFallback)
    {
        if (scaleMask == 0b1111_1111_1111 || scaleMask == 0)
        {
            return baseMidi + chromaticFallback;
        }

        int dir = scaleSteps > 0 ? 1 : -1;
        int remaining = Math.Abs(scaleSteps);
        int cursor = baseMidi;

        // Walk strictly along enabled pitch classes of the active scale
        for (int guard = 0; guard < 36 && remaining > 0; guard++)
        {
            cursor += dir;
            int rel = ((cursor - rootNote) % 12 + 12) % 12;
            if ((scaleMask & (1 << rel)) != 0)
            {
                remaining--;
            }
        }

        return cursor;
    }

    public static string FormatMidiNoteName(float midi)
    {
        int rounded = (int)MathF.Round(midi);
        int noteClass = ((rounded % 12) + 12) % 12;
        int octave = (int)Math.Floor(rounded / 12.0) - 1;
        return $"{QuantizerModule.NoteNames[noteClass]}{octave}";
    }
}
