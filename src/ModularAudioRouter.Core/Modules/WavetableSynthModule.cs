using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

public enum WavetableBank
{
    AnalogMorph = 0,
    VocalFormants = 1,
    PpgGlassBell = 2,
    AcidGrowl = 3,
    DrawbarOrgan = 4,
    MetallicBowed = 5,
}

/// <summary>
/// 4-Voice Polyphonic Morphing Wavetable Synthesizer.
/// Features 6 handcrafted 16-frame bandlimited wavetable banks (Analog Morph, Vocal Formants A-E-I-O-U,
/// PPG Glass Bell, Acid Growl, Drawbar Organ, Metallic Bowed) with silky bilinear frame/sample morphing,
/// WT Position CV, 3-osc stereo Unison Detune, -1 Oct Sub-Oscillator, Phase Modulation FM CV, and
/// built-in polyphonic Gate/Release envelopes. Zero allocations on the audio thread.
/// </summary>
public sealed class WavetableSynthModule : ModuleBase
{
    public const int VoiceCount = 4;
    public const int FrameCount = 16;
    public const int TableSize = 256;

    public const int InPitchCv = 0;
    public const int InGateTrig = 1;
    public const int InPositionCv = 2;
    public const int InFmCv = 3;
    public const int InAmpCv = 4;

    public const int OutAudio = 0;

    public const int ParamBank = 0;
    public const int ParamFreqHz = 1;
    public const int ParamPosition = 2;
    public const int ParamUnisonDetune = 3;
    public const int ParamSubLevel = 4;
    public const int ParamAttackMs = 5;
    public const int ParamReleaseMs = 6;
    public const int ParamFmDepth = 7;
    public const int ParamLevel = 8;

    public static readonly string[] BankLabels =
    [
        "Analog Morph",
        "Vocal Formants (A-E-I-O-U)",
        "PPG Glass Bell",
        "Acid Growl",
        "Drawbar Organ",
        "Metallic / Bowed",
    ];

    // Precomputed static wavetables: [bank][frame][sample] (read-only shared across all instances!)
    private static readonly float[][][] s_banks = BuildAllWavetableBanks();

    private struct WtVoice
    {
        public double PhaseMain;
        public double PhaseDetL;
        public double PhaseDetR;
        public double PhaseSub;
        public float FreqHz;
        public float Env;
        public bool GateHeld;
        public bool Active;
    }

    private readonly WtVoice[] _voices = new WtVoice[VoiceCount];
    private int _nextVoiceIdx;
    private float _prevGate;
    private float _livePos;
    private int _liveBank;

    public override string TypeId => "wavetable_synth";
    public override string DisplayName => "Wavetable Morph Synth";
    public override ModuleCategory Category => ModuleCategory.Input;

    public float LivePosition => Volatile.Read(ref _livePos);
    public int LiveBankIndex => Volatile.Read(ref _liveBank);

    public WavetableSynthModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InPitchCv, "Pitch CV", PortKind.Cv, PortDirection.Input, "1V/Oct pitch CV"),
                new PortDescriptor(InGateTrig, "Gate / Trig", PortKind.Cv, PortDirection.Input, "Triggers polyphonic voices (>0.5); drones continuously if unpatched"),
                new PortDescriptor(InPositionCv, "WT Pos CV", PortKind.Cv, PortDirection.Input, "Audio-rate wavetable morph position CV (-1..+1)"),
                new PortDescriptor(InFmCv, "FM / PM CV", PortKind.Cv, PortDirection.Input, "Audio-rate phase-modulation CV"),
                new PortDescriptor(InAmpCv, "Amp CV", PortKind.Cv, PortDirection.Input, "Optional external VCA amplitude CV"),
            ],
            [
                new PortDescriptor(OutAudio, "Audio Out", PortKind.Audio, PortDirection.Output, "Stereo unison morphing wavetable output"),
            ],
            [
                new ParameterDescriptor(ParamBank, "bank", "Wavetable", 0f, BankLabels.Length - 1, 1f, "", ParameterScale.Enum, BankLabels),
                new ParameterDescriptor(ParamFreqHz, "freq_hz", "Base Freq", 32f, 2000f, 130.81f, "Hz", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamPosition, "position", "WT Position", 0f, 1f, 0.25f),
                new ParameterDescriptor(ParamUnisonDetune, "detune_cents", "Unison Detune", 0f, 40f, 10f, "ct"),
                new ParameterDescriptor(ParamSubLevel, "sub_level", "Sub Osc (-1 Oct)", 0f, 1f, 0.25f),
                new ParameterDescriptor(ParamAttackMs, "attack_ms", "Attack", 1f, 1500f, 12f, "ms", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamReleaseMs, "release_ms", "Release", 15f, 3500f, 380f, "ms", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamFmDepth, "fm_depth", "FM Depth", 0f, 1f, 0.15f),
                new ParameterDescriptor(ParamLevel, "level", "Level", 0f, 1f, 0.58f),
            ])
    {
        Reset();
    }

    public static void SampleBankFrameForPreview(int bankIdx, float pos01, Span<float> dst)
    {
        float[][] bank = s_banks[Math.Clamp(bankIdx, 0, s_banks.Length - 1)];
        float frameF = Math.Clamp(pos01, 0f, 1f) * (FrameCount - 1);
        int f0 = (int)frameF;
        int f1 = Math.Min(FrameCount - 1, f0 + 1);
        float frac = frameF - f0;

        float[] t0 = bank[f0];
        float[] t1 = bank[f1];
        for (int i = 0; i < dst.Length; i++)
        {
            int idx = (i * TableSize / Math.Max(1, dst.Length)) & (TableSize - 1);
            dst[i] = t0[idx] + (t1[idx] - t0[idx]) * frac;
        }
    }

    public override void Reset()
    {
        base.Reset();
        Array.Clear(_voices);
        _voices[0].Active = true;
        _voices[0].FreqHz = GetParameter(ParamFreqHz);
        _nextVoiceIdx = 0;
        _prevGate = 0f;
        Volatile.Write(ref _livePos, GetParameter(ParamPosition));
        Volatile.Write(ref _liveBank, (int)MathF.Round(GetParameter(ParamBank)));
    }

    public override void Process(in ProcessContext ctx)
    {
        int bankIdx = Math.Clamp((int)MathF.Round(GetParameter(ParamBank)), 0, s_banks.Length - 1);
        float[][] bank = s_banks[bankIdx];
        float baseFreq = Math.Clamp(GetParameter(ParamFreqHz), 32f, 2000f);
        float basePos = Math.Clamp(GetParameter(ParamPosition), 0f, 1f);
        float detuneCents = Math.Clamp(GetParameter(ParamUnisonDetune), 0f, 40f);
        float subLevel = Math.Clamp(GetParameter(ParamSubLevel), 0f, 1f);
        float attackMs = Math.Clamp(GetParameter(ParamAttackMs), 1f, 1500f);
        float releaseMs = Math.Clamp(GetParameter(ParamReleaseMs), 15f, 3500f);
        float fmDepth = Math.Clamp(GetParameter(ParamFmDepth), 0f, 1f);
        float level = Math.Clamp(GetParameter(ParamLevel), 0f, 1f);

        float[]? pitchCv = ctx.IsInputConnected(InPitchCv) ? ctx.GetCvIn(InPitchCv).Values : null;
        float[]? gateIn = ctx.IsInputConnected(InGateTrig) ? ctx.GetCvIn(InGateTrig).Values : null;
        float[]? posCv = ctx.IsInputConnected(InPositionCv) ? ctx.GetCvIn(InPositionCv).Values : null;
        float[]? fmCv = ctx.IsInputConnected(InFmCv) ? ctx.GetCvIn(InFmCv).Values : null;
        float[]? ampCv = ctx.IsInputConnected(InAmpCv) ? ctx.GetCvIn(InAmpCv).Values : null;

        AudioBuffer output = ctx.GetAudioOut(OutAudio);
        float[] outL = output.Left;
        float[] outR = output.Right;

        bool gateConnected = gateIn is not null;
        float detRatioUp = MathF.Pow(2f, detuneCents / 1200f);
        float detRatioDn = 1f / detRatioUp;
        float atkAlpha = 1f - MathF.Exp(-1f / (attackMs * 0.001f * ctx.SampleRate));
        float relAlpha = 1f - MathF.Exp(-1f / (releaseMs * 0.001f * ctx.SampleRate));
        double invSr = 1.0 / ctx.SampleRate;
        bool useUnison = detuneCents > 0.2f;

        float lastPos = basePos;

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            float pitchHz = pitchCv is not null
                ? Math.Clamp(baseFreq * MathF.Pow(2f, Math.Clamp(pitchCv[i], -4f, 4f)), 20f, 12000f)
                : baseFreq;

            if (gateConnected)
            {
                float g = gateIn![i];
                bool gHigh = g >= 0.5f;
                bool gRise = gHigh && _prevGate < 0.5f;
                bool gFall = !gHigh && _prevGate >= 0.5f;
                _prevGate = g;

                if (gRise)
                {
                    int idx = _nextVoiceIdx;
                    _nextVoiceIdx = (_nextVoiceIdx + 1) % VoiceCount;
                    _voices[idx].FreqHz = pitchHz;
                    _voices[idx].GateHeld = true;
                    _voices[idx].Active = true;
                }
                else if (gHigh)
                {
                    int curIdx = (_nextVoiceIdx + VoiceCount - 1) % VoiceCount;
                    _voices[curIdx].FreqHz = pitchHz;
                }
                else if (gFall)
                {
                    for (int v = 0; v < VoiceCount; v++) _voices[v].GateHeld = false;
                }
            }
            else
            {
                _voices[0].Active = true;
                _voices[0].GateHeld = true;
                _voices[0].FreqHz = pitchHz;
                for (int v = 1; v < VoiceCount; v++)
                {
                    _voices[v].GateHeld = false;
                }
            }

            float pos = Math.Clamp(basePos + (posCv is not null ? posCv[i] * 0.5f : 0f), 0f, 1f);
            lastPos = pos;
            float frameF = pos * (FrameCount - 1);
            int f0 = (int)frameF;
            int f1 = Math.Min(FrameCount - 1, f0 + 1);
            float fFrac = frameF - f0;
            float[] tab0 = bank[f0];
            float[] tab1 = bank[f1];

            float pmOffset = fmCv is not null ? fmCv[i] * fmDepth * 0.45f : 0f;
            float extAmp = ampCv is not null ? Math.Clamp(ampCv[i], 0f, 2f) : 1f;

            float mixL = 0f;
            float mixR = 0f;

            for (int v = 0; v < VoiceCount; v++)
            {
                ref WtVoice voice = ref _voices[v];
                if (!voice.Active) continue;

                float targetEnv = voice.GateHeld ? 1f : 0f;
                voice.Env += (voice.GateHeld ? atkAlpha : relAlpha) * (targetEnv - voice.Env);
                if (!voice.GateHeld && voice.Env < 1e-4f)
                {
                    voice.Env = 0f;
                    voice.Active = false;
                    continue;
                }

                double inc = voice.FreqHz * invSr;
                voice.PhaseMain += inc;
                if (voice.PhaseMain >= 1.0) voice.PhaseMain -= Math.Floor(voice.PhaseMain);

                float mainSample = ReadMorphTable(tab0, tab1, fFrac, voice.PhaseMain + pmOffset);
                float subSample = 0f;
                if (subLevel > 0.001f)
                {
                    voice.PhaseSub += inc * 0.5;
                    if (voice.PhaseSub >= 1.0) voice.PhaseSub -= Math.Floor(voice.PhaseSub);
                    subSample = MathF.Sin((float)(voice.PhaseSub * 2.0 * Math.PI)) * subLevel;
                }

                float sL, sR;
                if (useUnison)
                {
                    voice.PhaseDetL += inc * detRatioDn;
                    voice.PhaseDetR += inc * detRatioUp;
                    if (voice.PhaseDetL >= 1.0) voice.PhaseDetL -= Math.Floor(voice.PhaseDetL);
                    if (voice.PhaseDetR >= 1.0) voice.PhaseDetR -= Math.Floor(voice.PhaseDetR);

                    float uL = ReadMorphTable(tab0, tab1, fFrac, voice.PhaseDetL + pmOffset);
                    float uR = ReadMorphTable(tab0, tab1, fFrac, voice.PhaseDetR + pmOffset);
                    sL = (mainSample * 0.55f + uL * 0.55f + subSample * 0.65f) * 0.72f;
                    sR = (mainSample * 0.55f + uR * 0.55f + subSample * 0.65f) * 0.72f;
                }
                else
                {
                    sL = (mainSample + subSample * 0.65f) * 0.85f;
                    sR = sL;
                }

                mixL += sL * voice.Env;
                mixR += sR * voice.Env;
            }

            float scale = level * extAmp * 0.65f;
            outL[i] = AudioConstants.SoftLimit(mixL * scale);
            outR[i] = AudioConstants.SoftLimit(mixR * scale);
        }

        Volatile.Write(ref _livePos, lastPos);
        Volatile.Write(ref _liveBank, bankIdx);
        UpdateAudioMeters(output);
    }

    private static float ReadMorphTable(float[] tab0, float[] tab1, float frameFrac, double phase)
    {
        double wrapped = phase - Math.Floor(phase);
        double pos = wrapped * TableSize;
        int i0 = (int)pos & (TableSize - 1);
        int i1 = (i0 + 1) & (TableSize - 1);
        float sFrac = (float)(pos - Math.Floor(pos));

        float v0 = tab0[i0] + (tab0[i1] - tab0[i0]) * sFrac;
        float v1 = tab1[i0] + (tab1[i1] - tab1[i0]) * sFrac;
        return v0 + (v1 - v0) * frameFrac;
    }

    private static float[][][] BuildAllWavetableBanks()
    {
        var banks = new float[BankLabels.Length][][];
        for (int b = 0; b < banks.Length; b++)
        {
            banks[b] = new float[FrameCount][];
            for (int f = 0; f < FrameCount; f++)
            {
                float t = f / (float)(FrameCount - 1);
                banks[b][f] = SynthesizeFrame((WavetableBank)b, t);
            }
        }
        return banks;
    }

    private static float[] SynthesizeFrame(WavetableBank bank, float t)
    {
        float[] table = new float[TableSize];
        const int maxHarmonics = 28;

        for (int h = 1; h <= maxHarmonics; h++)
        {
            float amp = bank switch
            {
                WavetableBank.AnalogMorph => ComputeAnalogHarmonic(h, t),
                WavetableBank.VocalFormants => ComputeFormantHarmonic(h, t),
                WavetableBank.PpgGlassBell => ComputePpgBellHarmonic(h, t),
                WavetableBank.AcidGrowl => ComputeAcidGrowlHarmonic(h, t),
                WavetableBank.DrawbarOrgan => ComputeOrganHarmonic(h, t),
                _ => ComputeMetallicHarmonic(h, t),
            };

            if (MathF.Abs(amp) < 1e-5f) continue;

            // Gentle Gibbs sigma attenuation near top harmonics
            float sigma = MathF.Sin(MathF.PI * h / (maxHarmonics + 1)) / (MathF.PI * h / (maxHarmonics + 1));
            amp *= sigma;

            double phaseStep = 2.0 * Math.PI * h / TableSize;
            for (int i = 0; i < TableSize; i++)
            {
                table[i] += amp * MathF.Sin((float)(i * phaseStep));
            }
        }

        // Normalize peak to 0.95
        float peak = 0f;
        for (int i = 0; i < TableSize; i++) peak = MathF.Max(peak, MathF.Abs(table[i]));
        if (peak > 1e-6f)
        {
            float inv = 0.95f / peak;
            for (int i = 0; i < TableSize; i++) table[i] *= inv;
        }
        return table;
    }

    private static float ComputeAnalogHarmonic(int h, float t)
    {
        // Morphs: Sine (0.0) -> Triangle (0.33) -> Saw (0.66) -> Narrow Pulse (1.0)
        float sineA = h == 1 ? 1f : 0f;
        float triA = (h & 1) == 1 ? (((h - 1) / 2 & 1) == 0 ? 1f : -1f) / (h * h) : 0f;
        float sawA = 1f / h;
        float pw = 0.5f - Math.Clamp((t - 0.66f) / 0.34f, 0f, 1f) * 0.36f;
        float pulseA = MathF.Sin(MathF.PI * h * pw) / h;

        if (t < 0.33f) return Lerp(sineA, triA, t / 0.33f);
        if (t < 0.66f) return Lerp(triA, sawA, (t - 0.33f) / 0.33f);
        return Lerp(sawA, pulseA, (t - 0.66f) / 0.34f);
    }

    private static float ComputeFormantHarmonic(int h, float t)
    {
        // Interpolate two resonant vocal formant harmonic peaks across A -> E -> I -> O -> U
        ReadOnlySpan<(float F1, float F2)> vowels =
        [
            (5.5f, 9.5f),   // A
            (3.8f, 14.5f),  // E
            (2.4f, 17.5f),  // I
            (4.0f, 7.2f),   // O
            (2.6f, 6.2f),   // U
        ];
        float vPos = t * (vowels.Length - 1);
        int i0 = Math.Clamp((int)vPos, 0, vowels.Length - 2);
        float frac = vPos - i0;
        float f1 = Lerp(vowels[i0].F1, vowels[i0 + 1].F1, frac);
        float f2 = Lerp(vowels[i0].F2, vowels[i0 + 1].F2, frac);

        float g1 = MathF.Exp(-0.5f * MathF.Pow((h - f1) / 1.45f, 2f));
        float g2 = 0.65f * MathF.Exp(-0.5f * MathF.Pow((h - f2) / 1.85f, 2f));
        float baseFund = h == 1 ? 0.55f : 0.12f / h;
        return baseFund + g1 + g2;
    }

    private static float ComputePpgBellHarmonic(int h, float t)
    {
        float bellCluster = MathF.Exp(-0.5f * MathF.Pow((h - (3f + t * 14f)) / 2.2f, 2f));
        float oddGlass = (h == 1 ? 0.9f : 0f) + (h == 3 ? 0.55f * (1f - t * 0.4f) : 0f) + (h == 7 ? 0.45f * t : 0f);
        return oddGlass + bellCluster * 0.65f / MathF.Sqrt(h);
    }

    private static float ComputeAcidGrowlHarmonic(int h, float t)
    {
        float resPeak = 2f + t * 16f;
        float boost = 1f + 2.8f * MathF.Exp(-0.5f * MathF.Pow((h - resPeak) / 1.6f, 2f));
        float parity = (h & 1) == 1 ? 1f : (0.35f + 0.65f * t);
        return (parity * boost) / MathF.Pow(h, 0.78f);
    }

    private static float ComputeOrganHarmonic(int h, float t)
    {
        // Classic Hammond drawbar harmonic ranks: 1, 2, 3, 4, 6, 8, 10, 12, 16
        return h switch
        {
            1 => 1.0f,
            2 => 0.45f + 0.55f * t,
            3 => 0.25f + 0.65f * t,
            4 => 0.10f + 0.75f * t,
            6 => Math.Clamp((t - 0.15f) * 1.1f, 0f, 0.70f),
            8 => Math.Clamp((t - 0.30f) * 1.1f, 0f, 0.65f),
            10 => Math.Clamp((t - 0.50f) * 1.1f, 0f, 0.50f),
            12 => Math.Clamp((t - 0.65f) * 1.2f, 0f, 0.45f),
            16 => Math.Clamp((t - 0.78f) * 1.4f, 0f, 0.40f),
            _ => 0f,
        };
    }

    private static float ComputeMetallicHarmonic(int h, float t)
    {
        float shimmer = MathF.Sin(h * (1.2f + t * 2.4f));
        return shimmer * (0.4f + 0.6f * t) / MathF.Pow(h, 0.62f - t * 0.22f);
    }

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;
}
