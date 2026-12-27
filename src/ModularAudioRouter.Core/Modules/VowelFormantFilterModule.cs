using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

/// <summary>
/// 2D Vowel / Formant Filter &amp; Talkbox Synthesizer.
/// Runs 3 parallel resonant Cytomic TPT SVF vocal-tract formant resonators (F1, F2, F3) per stereo channel
/// using Peterson &amp; Barney acoustic human vowel tables, smoothly morphable across a 2D Vowel Space
/// (I / E / A / O / U) via the draggable 2D pad, LFO/Env/XY CV, with Gender Formant Shift (-12..+12 st)
/// and warm Talkbox Drive! Zero allocations on the real-time audio thread.
/// </summary>
public sealed class VowelFormantFilterModule : ModuleBase
{
    public const int InAudio = 0;
    public const int InVowelXCv = 1;
    public const int InVowelYCv = 2;
    public const int InShiftCv = 3;

    public const int OutAudio = 0;

    public const int ParamVowelX = 0;
    public const int ParamVowelY = 1;
    public const int ParamFormantShift = 2;
    public const int ParamResonance = 3;
    public const int ParamDrive = 4;
    public const int ParamStereoSpread = 5;
    public const int ParamMix = 6;

    // 2D Vowel Space corners:
    // Top-Left (0, 0) = "I" (Ee), Bottom-Left (0, 1) = "E" / "A" (Ah),
    // Top-Right (1, 0) = "U" (Oo), Bottom-Right (1, 1) = "O" (Oh)
    // Exact Peterson & Barney human vocal formant frequencies (F1, F2, F3 Hz) & relative amplitudes
    private static readonly (float F1, float F2, float F3) VowelI = (270f, 2290f, 3010f);  // Top-Left
    private static readonly (float F1, float F2, float F3) VowelU = (300f, 870f, 2240f);   // Top-Right
    private static readonly (float F1, float F2, float F3) VowelA = (730f, 1090f, 2440f);  // Bottom-Center/Left
    private static readonly (float F1, float F2, float F3) VowelE = (530f, 1840f, 2480f);  // Mid-Left
    private static readonly (float F1, float F2, float F3) VowelO = (570f, 840f, 2410f);   // Bottom-Right

    private TptSvfFilter _f1L, _f2L, _f3L;
    private TptSvfFilter _f1R, _f2R, _f3R;
    private ParameterSmoother _xSmoother;
    private ParameterSmoother _ySmoother;

    private float _liveX = 0.25f;
    private float _liveY = 0.35f;
    private float _liveF1 = 550f;
    private float _liveF2 = 1400f;
    private float _liveF3 = 2500f;

    public override string TypeId => "vowel_filter";
    public override string DisplayName => "Vowel / Formant Filter";
    public override ModuleCategory Category => ModuleCategory.Effect;
    public override bool SupportsBypass => true;

    public float LiveX => Volatile.Read(ref _liveX);
    public float LiveY => Volatile.Read(ref _liveY);
    public float LiveF1Hz => Volatile.Read(ref _liveF1);
    public float LiveF2Hz => Volatile.Read(ref _liveF2);
    public float LiveF3Hz => Volatile.Read(ref _liveF3);

    public VowelFormantFilterModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InAudio, "Audio In", PortKind.Audio, PortDirection.Input, "Synth, guitar, drums, or voice to sculpt into talking vowels"),
                new PortDescriptor(InVowelXCv, "Vowel X CV", PortKind.Cv, PortDirection.Input, "Morphs Front <-> Back vowels (I/E <-> U/O)"),
                new PortDescriptor(InVowelYCv, "Vowel Y CV", PortKind.Cv, PortDirection.Input, "Morphs Closed <-> Open vowels (I/U <-> A/O)"),
                new PortDescriptor(InShiftCv, "Gender/Shift CV", PortKind.Cv, PortDirection.Input, "Scales vocal-tract size (±1 octave)"),
            ],
            [
                new PortDescriptor(OutAudio, "Audio Out", PortKind.Audio, PortDirection.Output, "Stereo talking formant-filtered output"),
            ],
            [
                new ParameterDescriptor(ParamVowelX, "vowel_x", "Vowel X (Front-Back)", 0f, 1f, 0.25f),
                new ParameterDescriptor(ParamVowelY, "vowel_y", "Vowel Y (Close-Open)", 0f, 1f, 0.72f),
                new ParameterDescriptor(ParamFormantShift, "formant_shift", "Tract Shift", -12f, 12f, 0f, "st"),
                new ParameterDescriptor(ParamResonance, "resonance", "Formant Q", 0.55f, 0.96f, 0.85f),
                new ParameterDescriptor(ParamDrive, "drive", "Talkbox Grit", 0f, 1f, 0.28f),
                new ParameterDescriptor(ParamStereoSpread, "stereo_spread", "Choir Spread", 0f, 1f, 0.25f),
                new ParameterDescriptor(ParamMix, "mix", "Dry/Wet Mix", 0f, 1f, 0.88f),
            ])
    {
        Prepare(SampleRate, BlockSize);
        Reset();
    }

    public override void Prepare(int sampleRate, int blockSize)
    {
        base.Prepare(sampleRate, blockSize);
        _xSmoother.Prepare(sampleRate, 12f);
        _ySmoother.Prepare(sampleRate, 12f);
    }

    public override void Reset()
    {
        base.Reset();
        _f1L.Reset(); _f2L.Reset(); _f3L.Reset();
        _f1R.Reset(); _f2R.Reset(); _f3R.Reset();
        float x = GetParameter(ParamVowelX);
        float y = GetParameter(ParamVowelY);
        _xSmoother.Reset(x);
        _ySmoother.Reset(y);
        Volatile.Write(ref _liveX, x);
        Volatile.Write(ref _liveY, y);
    }

    public void SetVowelPreset(char vowel)
    {
        switch (char.ToUpperInvariant(vowel))
        {
            case 'I': SetParameter(ParamVowelX, 0.05f); SetParameter(ParamVowelY, 0.05f); break;
            case 'E': SetParameter(ParamVowelX, 0.12f); SetParameter(ParamVowelY, 0.52f); break;
            case 'A': SetParameter(ParamVowelX, 0.35f); SetParameter(ParamVowelY, 0.95f); break;
            case 'O': SetParameter(ParamVowelX, 0.90f); SetParameter(ParamVowelY, 0.85f); break;
            case 'U': SetParameter(ParamVowelX, 0.95f); SetParameter(ParamVowelY, 0.08f); break;
        }
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer input = ctx.GetAudioIn(InAudio);
        AudioBuffer output = ctx.GetAudioOut(OutAudio);

        float[]? xCv = ctx.IsInputConnected(InVowelXCv) ? ctx.GetCvIn(InVowelXCv).Values : null;
        float[]? yCv = ctx.IsInputConnected(InVowelYCv) ? ctx.GetCvIn(InVowelYCv).Values : null;
        float[]? shiftCv = ctx.IsInputConnected(InShiftCv) ? ctx.GetCvIn(InShiftCv).Values : null;

        float baseX = Math.Clamp(GetParameter(ParamVowelX), 0f, 1f);
        float baseY = Math.Clamp(GetParameter(ParamVowelY), 0f, 1f);
        float shiftSemi = Math.Clamp(GetParameter(ParamFormantShift), -12f, 12f);
        float res = Math.Clamp(GetParameter(ParamResonance), 0.55f, 0.96f);
        float drive = Math.Clamp(GetParameter(ParamDrive), 0f, 1f);
        float spread = Math.Clamp(GetParameter(ParamStereoSpread), 0f, 1f);
        float mix = Math.Clamp(GetParameter(ParamMix), 0f, 1f);

        float targetX = Math.Clamp(baseX + (xCv is not null ? xCv[0] * 0.5f : 0f), 0f, 1f);
        float targetY = Math.Clamp(baseY + (yCv is not null ? yCv[0] * 0.5f : 0f), 0f, 1f);
        float shiftRatio = MathF.Pow(2f, (shiftSemi + (shiftCv is not null ? shiftCv[0] * 12f : 0f)) / 12f);

        float curX = targetX;
        float curY = targetY;
        for (int i = 0; i < ctx.BlockSize; i++)
        {
            curX = _xSmoother.Next(targetX);
            curY = _ySmoother.Next(targetY);
        }

        EvaluateFormants(curX, curY, shiftRatio, out float f1, out float f2, out float f3);

        // Stereo choir spread slightly shifts Left & Right vocal tract lengths (±6%)
        float spreadUp = 1f + spread * 0.06f;
        float spreadDn = 1f / spreadUp;

        _f1L.Configure(ctx.SampleRate, f1 * spreadDn, res);
        _f2L.Configure(ctx.SampleRate, f2 * spreadDn, Math.Clamp(res + 0.02f, 0.55f, 0.97f));
        _f3L.Configure(ctx.SampleRate, f3 * spreadDn, Math.Clamp(res + 0.01f, 0.55f, 0.97f));

        _f1R.Configure(ctx.SampleRate, f1 * spreadUp, res);
        _f2R.Configure(ctx.SampleRate, f2 * spreadUp, Math.Clamp(res + 0.02f, 0.55f, 0.97f));
        _f3R.Configure(ctx.SampleRate, f3 * spreadUp, Math.Clamp(res + 0.01f, 0.55f, 0.97f));

        float preGain = 1.0f + drive * 4.0f;
        // Compensate bandpass narrowing at higher Q so perceived output level stays consistent
        float qComp = 0.55f + (1f - res) * 2.2f;

        float[] srcL = input.Left, srcR = input.Right;
        float[] dstL = output.Left, dstR = output.Right;

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            float dryL = srcL[i];
            float dryR = srcR[i];
            float drvL = drive > 0.01f ? MathF.Tanh(dryL * preGain) : dryL;
            float drvR = drive > 0.01f ? MathF.Tanh(dryR * preGain) : dryR;

            _f1L.ProcessSample(drvL, out _, out float bp1L, out _, out _);
            _f2L.ProcessSample(drvL, out _, out float bp2L, out _, out _);
            _f3L.ProcessSample(drvL, out _, out float bp3L, out _, out _);

            _f1R.ProcessSample(drvR, out _, out float bp1R, out _, out _);
            _f2R.ProcessSample(drvR, out _, out float bp2R, out _, out _);
            _f3R.ProcessSample(drvR, out _, out float bp3R, out _, out _);

            // Standard vocal-tract formant weights (F1 loudest, F2 crisp clarity, F3 presence)
            float wetL = (bp1L * 1.0f + bp2L * 0.72f + bp3L * 0.36f) * qComp;
            float wetR = (bp1R * 1.0f + bp2R * 0.72f + bp3R * 0.36f) * qComp;

            dstL[i] = AudioConstants.SoftLimit(dryL * (1f - mix) + wetL * mix);
            dstR[i] = AudioConstants.SoftLimit(dryR * (1f - mix) + wetR * mix);
        }

        Volatile.Write(ref _liveX, curX);
        Volatile.Write(ref _liveY, curY);
        Volatile.Write(ref _liveF1, f1);
        Volatile.Write(ref _liveF2, f2);
        Volatile.Write(ref _liveF3, f3);
        UpdateAudioMeters(output);
    }

    public static void EvaluateFormants(float x, float y, float shiftRatio, out float f1, out float f2, out float f3)
    {
        float cx = Math.Clamp(x, 0f, 1f);
        float cy = Math.Clamp(y, 0f, 1f);

        // Smooth 2D bilinear blend across I (top-left), U (top-right), E (mid-left), A (bottom-left/center), O (bottom-right)
        float leftF1, leftF2, leftF3;
        if (cy < 0.5f)
        {
            float t = cy * 2f;
            leftF1 = Lerp(VowelI.F1, VowelE.F1, t);
            leftF2 = Lerp(VowelI.F2, VowelE.F2, t);
            leftF3 = Lerp(VowelI.F3, VowelE.F3, t);
        }
        else
        {
            float t = (cy - 0.5f) * 2f;
            leftF1 = Lerp(VowelE.F1, VowelA.F1, t);
            leftF2 = Lerp(VowelE.F2, VowelA.F2, t);
            leftF3 = Lerp(VowelE.F3, VowelA.F3, t);
        }

        float rightF1 = Lerp(VowelU.F1, VowelO.F1, cy);
        float rightF2 = Lerp(VowelU.F2, VowelO.F2, cy);
        float rightF3 = Lerp(VowelU.F3, VowelO.F3, cy);

        f1 = Math.Clamp(Lerp(leftF1, rightF1, cx) * shiftRatio, 120f, 2400f);
        f2 = Math.Clamp(Lerp(leftF2, rightF2, cx) * shiftRatio, 400f, 5200f);
        f3 = Math.Clamp(Lerp(leftF3, rightF3, cx) * shiftRatio, 1200f, 8200f);
    }

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;
}
