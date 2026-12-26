using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

public enum ModalMaterialPreset
{
    SympatheticStrings = 0,
    MarimbaWood = 1,
    GlassBell = 2,
    MetallicPlate = 3,
    SitarPipe = 4,
}

/// <summary>
/// 4-Voice Polyphonic Physical-Modeling Modal Resonator (Mutable Instruments Rings style).
/// Excites 12 coupled damped resonant modes per voice (48 modal resonators total) from EITHER
/// live external Audio In (mic, drums, noise, voice, songs!) OR an internal mallet/plectrum exciter
/// triggered by Strum Trig In. Supports 5 physical materials, continuous Structure inharmonicity morph,
/// strike Position comb-shaping, Brightness tilt, and stereo voice spread.
/// Zero allocations and zero locks on the real-time audio thread.
/// </summary>
public sealed class ModalResonatorModule : ModuleBase
{
    public const int VoiceCount = 4;
    public const int ModeCount = 12;

    public const int InExciteAudio = 0;
    public const int InStrumTrig = 1;
    public const int InPitchCv = 2;
    public const int InStructureCv = 3;
    public const int InBrightnessCv = 4;
    public const int InDampingCv = 5;

    public const int OutAudio = 0;

    public const int ParamMaterial = 0;
    public const int ParamTuneHz = 1;
    public const int ParamStructure = 2;
    public const int ParamBrightness = 3;
    public const int ParamDamping = 4;
    public const int ParamPosition = 5;
    public const int ParamStereoWidth = 6;
    public const int ParamLevel = 7;

    public static readonly string[] MaterialLabels =
    [
        "Sympathetic Strings",
        "Marimba / Wood Bar",
        "Glass / Crystal Bell",
        "Metallic Plate / Gong",
        "Sitar / Bowed Pipe",
    ];

    // Base 12 partial frequency ratios per physical material
    private static readonly float[][] MaterialRatios =
    [
        // Sympathetic Strings (rich integer harmonics + subtle chorus shimmer)
        [1.00f, 2.00f, 3.00f, 4.00f, 5.00f, 6.00f, 7.00f, 8.00f, 9.00f, 10.00f, 11.00f, 12.00f],
        // Marimba / Wood Bar (Euler-Bernoulli bar eigenmodes)
        [1.00f, 2.756f, 3.98f, 5.404f, 6.95f, 8.933f, 10.72f, 12.60f, 14.50f, 16.20f, 18.40f, 20.10f],
        // Glass / Crystal Bell (classic bell overtone series)
        [1.00f, 1.50f, 2.00f, 2.40f, 3.00f, 3.58f, 4.21f, 5.40f, 6.52f, 7.81f, 9.14f, 11.20f],
        // Metallic Plate / Gong (dense inharmonic Chladni eigenmodes)
        [1.00f, 1.414f, 1.732f, 2.236f, 2.646f, 3.162f, 3.605f, 4.123f, 4.899f, 5.568f, 6.481f, 7.616f],
        // Sitar / Bowed Pipe (strong odd & jawari-bright upper overtones)
        [1.00f, 1.998f, 3.004f, 4.012f, 5.025f, 6.040f, 7.065f, 8.095f, 9.130f, 10.17f, 11.22f, 12.28f],
    ];

    private sealed class ModalVoice
    {
        public readonly float[] Y1 = new float[ModeCount];
        public readonly float[] Y2 = new float[ModeCount];
        public readonly float[] A1 = new float[ModeCount];
        public readonly float[] A2 = new float[ModeCount];
        public readonly float[] Gain = new float[ModeCount];
        public float FreqHz = 220f;
        public float Pan;
        public float ExciteEnv;
        public float ExciteFilter;
        public bool Active;
    }

    private readonly ModalVoice[] _voices = new ModalVoice[VoiceCount];
    private readonly float[] _liveModeLevels = new float[ModeCount];
    private int _nextVoiceIndex;
    private float _prevTrig;
    private int _manualStrikePending;
    private uint _rngState = 0x71A2B3C4u;

    public override string TypeId => "modal_resonator";
    public override string DisplayName => "Modal Resonator (Rings)";
    public override ModuleCategory Category => ModuleCategory.Input;
    public override bool SupportsBypass => true;

    public ModalResonatorModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InExciteAudio, "Excite Audio", PortKind.Audio, PortDirection.Input, "Optional external audio (mic, drums, synth, noise) to excite the modal body"),
                new PortDescriptor(InStrumTrig, "Strum Trig", PortKind.Cv, PortDirection.Input, "Rising edge (>0.5) strikes the internal mallet exciter (4-voice polyphonic)"),
                new PortDescriptor(InPitchCv, "Pitch CV", PortKind.Cv, PortDirection.Input, "1V/Oct fundamental tuning CV"),
                new PortDescriptor(InStructureCv, "Structure CV", PortKind.Cv, PortDirection.Input, "Modulates harmonic/inharmonic partial stretch"),
                new PortDescriptor(InBrightnessCv, "Bright CV", PortKind.Cv, PortDirection.Input, "Modulates high-overtone brightness"),
                new PortDescriptor(InDampingCv, "Damping CV", PortKind.Cv, PortDirection.Input, "Modulates modal decay time"),
            ],
            [
                new PortDescriptor(OutAudio, "Audio Out", PortKind.Audio, PortDirection.Output, "Stereo physical-modeled modal resonator output"),
            ],
            [
                new ParameterDescriptor(ParamMaterial, "material", "Material", 0f, MaterialLabels.Length - 1, 2f, "", ParameterScale.Enum, MaterialLabels),
                new ParameterDescriptor(ParamTuneHz, "tune_hz", "Base Tune", 40f, 1200f, 220f, "Hz", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamStructure, "structure", "Structure", 0f, 1f, 0.35f),
                new ParameterDescriptor(ParamBrightness, "brightness", "Brightness", 0.05f, 1f, 0.62f),
                new ParameterDescriptor(ParamDamping, "damping", "Decay", 0.08f, 6.0f, 1.85f, "s", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamPosition, "position", "Strike Pos", 0.05f, 0.95f, 0.28f),
                new ParameterDescriptor(ParamStereoWidth, "stereo_width", "Stereo Spread", 0f, 1f, 0.72f),
                new ParameterDescriptor(ParamLevel, "level", "Output Level", 0f, 1.5f, 0.85f),
            ])
    {
        float[] pans = [-0.65f, 0.65f, -0.32f, 0.32f];
        for (int v = 0; v < VoiceCount; v++)
        {
            _voices[v] = new ModalVoice { Pan = pans[v] };
        }
        Prepare(SampleRate, BlockSize);
        Reset();
    }

    public void TriggerManualStrike() => Interlocked.Exchange(ref _manualStrikePending, 1);

    public void CopyLiveModeLevels(Span<float> destination)
    {
        int n = Math.Min(ModeCount, destination.Length);
        for (int i = 0; i < n; i++)
        {
            destination[i] = Volatile.Read(ref _liveModeLevels[i]);
        }
    }

    public override void Prepare(int sampleRate, int blockSize)
    {
        base.Prepare(sampleRate, blockSize);
        ConfigureVoiceModes(_voices[0], 220f, 2, 0.35f, 0.62f, 1.85f, 0.28f, sampleRate);
    }

    public override void Reset()
    {
        base.Reset();
        for (int v = 0; v < VoiceCount; v++)
        {
            Array.Clear(_voices[v].Y1);
            Array.Clear(_voices[v].Y2);
            _voices[v].ExciteEnv = 0f;
            _voices[v].ExciteFilter = 0f;
            _voices[v].Active = v == 0;
        }
        Array.Clear(_liveModeLevels);
        _nextVoiceIndex = 0;
        _prevTrig = 0f;
    }

    public override void Process(in ProcessContext ctx)
    {
        int materialIdx = Math.Clamp((int)MathF.Round(GetParameter(ParamMaterial)), 0, MaterialLabels.Length - 1);
        float baseTune = Math.Clamp(GetParameter(ParamTuneHz), 40f, 1200f);
        float structBase = Math.Clamp(GetParameter(ParamStructure), 0f, 1f);
        float brightBase = Math.Clamp(GetParameter(ParamBrightness), 0.05f, 1f);
        float dampBase = Math.Clamp(GetParameter(ParamDamping), 0.08f, 6.0f);
        float strikePos = Math.Clamp(GetParameter(ParamPosition), 0.05f, 0.95f);
        float stereoWidth = Math.Clamp(GetParameter(ParamStereoWidth), 0f, 1f);
        float level = Math.Clamp(GetParameter(ParamLevel), 0f, 1.5f);

        bool hasExtAudio = ctx.IsInputConnected(InExciteAudio);
        AudioBuffer? extAudio = hasExtAudio ? ctx.GetAudioIn(InExciteAudio) : null;
        float[]? trigIn = ctx.IsInputConnected(InStrumTrig) ? ctx.GetCvIn(InStrumTrig).Values : null;
        float[]? pitchCv = ctx.IsInputConnected(InPitchCv) ? ctx.GetCvIn(InPitchCv).Values : null;
        float[]? structCv = ctx.IsInputConnected(InStructureCv) ? ctx.GetCvIn(InStructureCv).Values : null;
        float[]? brightCv = ctx.IsInputConnected(InBrightnessCv) ? ctx.GetCvIn(InBrightnessCv).Values : null;
        float[]? dampCv = ctx.IsInputConnected(InDampingCv) ? ctx.GetCvIn(InDampingCv).Values : null;

        AudioBuffer output = ctx.GetAudioOut(OutAudio);
        float[] outL = output.Left;
        float[] outR = output.Right;

        bool manualStrike = Interlocked.Exchange(ref _manualStrikePending, 0) != 0;

        // Block-rate CV modulation snapshots for smooth coefficient updates
        float structMod = Math.Clamp(structBase + (structCv is not null ? structCv[0] * 0.5f : 0f), 0f, 1f);
        float brightMod = Math.Clamp(brightBase + (brightCv is not null ? brightCv[0] * 0.5f : 0f), 0.05f, 1f);
        float dampMod = Math.Clamp(dampBase * MathF.Pow(2f, dampCv is not null ? dampCv[0] * 1.5f : 0f), 0.06f, 8.0f);

        // If external audio excites the body directly without strum triggers, keep Voice 0 live-tuned!
        float livePitch0 = pitchCv is not null
            ? Math.Clamp(baseTune * MathF.Pow(2f, Math.Clamp(pitchCv[0], -4f, 4f)), 28f, 3500f)
            : baseTune;
        if (hasExtAudio && trigIn is null)
        {
            _voices[0].Active = true;
            _voices[0].FreqHz = livePitch0;
        }

        // Refresh active voice modal coefficients once per block (smooth & CPU-friendly!)
        for (int v = 0; v < VoiceCount; v++)
        {
            if (_voices[v].Active)
            {
                ConfigureVoiceModes(_voices[v], _voices[v].FreqHz, materialIdx, structMod, brightMod, dampMod, strikePos, ctx.SampleRate);
            }
        }

        float malletDecay = MathF.Exp(-1f / (0.0045f * ctx.SampleRate)); // ~4.5 ms percussive mallet burst
        float malletLpAlpha = Math.Clamp(0.08f + brightMod * 0.65f, 0.05f, 0.85f);

        Span<float> modePeakScratch = stackalloc float[ModeCount];
        modePeakScratch.Clear();

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            bool trigRise = (i == 0 && manualStrike);
            if (trigIn is not null)
            {
                float t = trigIn[i];
                if (t >= 0.5f && _prevTrig < 0.5f) trigRise = true;
                _prevTrig = t;
            }

            if (trigRise)
            {
                float pitchHz = pitchCv is not null
                    ? Math.Clamp(baseTune * MathF.Pow(2f, Math.Clamp(pitchCv[i], -4f, 4f)), 28f, 3500f)
                    : baseTune;

                ModalVoice v = _voices[_nextVoiceIndex];
                _nextVoiceIndex = (_nextVoiceIndex + 1) % VoiceCount;
                v.FreqHz = pitchHz;
                v.Active = true;
                v.ExciteEnv = 1.0f;
                ConfigureVoiceModes(v, pitchHz, materialIdx, structMod, brightMod, dampMod, strikePos, ctx.SampleRate);
            }

            float extSample = hasExtAudio ? 0.5f * (extAudio!.Left[i] + extAudio.Right[i]) * 0.45f : 0f;
            float sumL = 0f;
            float sumR = 0f;

            for (int vIdx = 0; vIdx < VoiceCount; vIdx++)
            {
                ModalVoice v = _voices[vIdx];
                if (!v.Active) continue;

                float excite = (vIdx == 0 || trigIn is not null) ? extSample * (vIdx == 0 ? 1f : 0.25f) : 0f;
                if (v.ExciteEnv > 1e-4f)
                {
                    float noise = NextNoise();
                    v.ExciteFilter += malletLpAlpha * (noise - v.ExciteFilter);
                    excite += v.ExciteFilter * v.ExciteEnv * 0.42f;
                    v.ExciteEnv *= malletDecay;
                }

                float voiceSum = 0f;
                float[] y1 = v.Y1;
                float[] y2 = v.Y2;
                float[] a1 = v.A1;
                float[] a2 = v.A2;
                float[] g = v.Gain;

                for (int m = 0; m < ModeCount; m++)
                {
                    float y0 = excite * g[m] - a1[m] * y1[m] - a2[m] * y2[m];
                    if (MathF.Abs(y0) < 1e-22f) y0 = 0f;
                    y2[m] = y1[m];
                    y1[m] = y0;
                    voiceSum += y0;

                    float am = MathF.Abs(y0);
                    if (am > modePeakScratch[m]) modePeakScratch[m] = am;
                }

                float pan = v.Pan * stereoWidth;
                float gL = MathF.Sqrt(0.5f * (1f - pan));
                float gR = MathF.Sqrt(0.5f * (1f + pan));
                sumL += voiceSum * gL;
                sumR += voiceSum * gR;
            }

            outL[i] = AudioConstants.SoftLimit(sumL * level);
            outR[i] = AudioConstants.SoftLimit(sumR * level);
        }

        for (int m = 0; m < ModeCount; m++)
        {
            float prev = Volatile.Read(ref _liveModeLevels[m]);
            Volatile.Write(ref _liveModeLevels[m], MathF.Max(Math.Clamp(modePeakScratch[m] * 2.4f, 0f, 1f), prev * 0.86f));
        }

        UpdateAudioMeters(output);
    }

    private static void ConfigureVoiceModes(
        ModalVoice v,
        float fundamentalHz,
        int materialIdx,
        float structure,
        float brightness,
        float decaySec,
        float strikePos,
        int sampleRate)
    {
        float[] baseRatios = MaterialRatios[materialIdx];
        float nyquistLimit = sampleRate * 0.44f;

        // Structure stretches or compresses overtone spacing (0 = slightly flat/woody, 0.35 = natural, 1 = glassy/inharmonic)
        float stretch = 0.72f + structure * 0.80f;
        float inharm = (structure - 0.35f) * 0.032f;

        for (int m = 0; m < ModeCount; m++)
        {
            float rBase = baseRatios[m];
            float ratio = m == 0
                ? 1.0f
                : MathF.Pow(rBase, stretch) * MathF.Sqrt(MathF.Max(0.25f, 1f + inharm * m * m));

            float freq = fundamentalHz * ratio;
            if (freq >= nyquistLimit || freq < 20f)
            {
                v.A1[m] = 0f;
                v.A2[m] = 0f;
                v.Gain[m] = 0f;
                continue;
            }

            // Higher partials naturally decay faster than fundamental (damping scales RT60 per mode)
            float modeDecaySec = decaySec / (1f + m * (0.55f - brightness * 0.32f));
            float radius = MathF.Exp(-3.0f / MathF.Max(12f, modeDecaySec * sampleRate));
            radius = Math.Clamp(radius, 0.80f, 0.99992f);

            float omega = 2f * MathF.PI * freq / sampleRate;
            v.A1[m] = -2f * radius * MathF.Cos(omega);
            v.A2[m] = radius * radius;

            // Strike position comb filter sin((m+1) * pi * pos) + brightness spectral rolloff
            float posWeight = MathF.Abs(MathF.Sin((m + 1) * MathF.PI * strikePos));
            float brightRoll = MathF.Pow(1f / (m + 1f), 1.35f - brightness * 1.05f);
            float modeNorm = (1f - radius) * 2.8f + 0.012f;
            v.Gain[m] = (0.20f + 0.80f * posWeight) * brightRoll * modeNorm * 0.95f;
        }
    }

    private float NextNoise()
    {
        uint x = _rngState;
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        _rngState = x;
        return ((x & 0x00FF_FFFFu) / 8388608.0f) - 1.0f;
    }
}
