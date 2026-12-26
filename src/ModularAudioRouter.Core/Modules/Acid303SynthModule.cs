using System.Text.Json;
using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

/// <summary>
/// Roland TB-303 Inspired Monophonic Acid Bassline Synthesizer.
/// Combines a PolyBLEP Saw / Asymmetric 303 Square VCO, an authentic 18 dB/oct Diode Ladder
/// Resonant Filter with nonlinear tanh drive, genuine Accent ("wow" filter + VCA punch) and
/// 60 ms RC Slide portamento circuits, plus a built-in clickable 16-step Acid Pattern Sequencer
/// (or live External CV/Gate control!). Zero allocations on the audio thread.
/// </summary>
public sealed class Acid303SynthModule : ModuleBase
{
    public const int StepCount = 16;

    public const int InClock = 0;
    public const int InPitchCv = 1;
    public const int InGateIn = 2;
    public const int InAccentIn = 3;
    public const int InSlideIn = 4;
    public const int InCutoffCv = 5;

    public const int OutAudio = 0;
    public const int OutEnvCv = 1;

    public const int ParamWaveform = 0;
    public const int ParamTuneHz = 1;
    public const int ParamCutoffHz = 2;
    public const int ParamResonance = 3;
    public const int ParamEnvMod = 4;
    public const int ParamDecayMs = 5;
    public const int ParamAccent = 6;
    public const int ParamOverdrive = 7;
    public const int ParamUseInternalSeq = 8;
    public const int ParamLevel = 9;

    public static readonly string[] WaveLabels = ["303 Saw", "303 Square"];

    // Built-in 16-step classic acid pattern (semitone, gate, accent, slide)
    private readonly int[] _stepSemitones = [0, 0, 12, 0, 3, 0, 7, 10, 0, 0, 12, 7, 5, 3, 0, -2];
    private readonly bool[] _stepGates = [true, false, true, true, true, false, true, true, true, false, true, true, true, true, false, true];
    private readonly bool[] _stepAccents = [true, false, false, false, true, false, false, true, false, false, true, false, false, false, false, true];
    private readonly bool[] _stepSlides = [false, false, true, false, false, false, true, false, false, false, true, true, false, false, false, false];

    private double _oscPhase;
    private float _currentPitchCv;
    private float _slewedPitchCv;
    private float _filterEnv;
    private float _accentEnv;
    private float _ampEnv;

    // 4-stage cascaded diode ladder state (18-24 dB/oct acid squelch)
    private double _s1, _s2, _s3, _s4;

    private float _prevClock;
    private float _prevGate;
    private int _currentStep;
    private int _seqGateRemaining;
    private bool _activeSlide;
    private bool _activeAccent;
    private uint _rngState = 0x303A_C1D1u;

    private int _liveStep = -1;
    private float _liveCutoffNorm;
    private int _randomizePending;

    public override string TypeId => "acid_303";
    public override string DisplayName => "TB-303 Acid Bassline";
    public override ModuleCategory Category => ModuleCategory.Input;

    public int LiveCurrentStep => Volatile.Read(ref _liveStep);
    public float LiveCutoffNorm => Volatile.Read(ref _liveCutoffNorm);

    public Acid303SynthModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InClock, "Clock In", PortKind.Cv, PortDirection.Input, "Advances built-in 16-step Acid Pattern on rising edge (>0.5)"),
                new PortDescriptor(InPitchCv, "Pitch CV", PortKind.Cv, PortDirection.Input, "1V/Oct external pitch (transposes internal pattern, or plays directly when Seq is Off)"),
                new PortDescriptor(InGateIn, "Gate In", PortKind.Cv, PortDirection.Input, "External note gate (when Internal Seq is Off)"),
                new PortDescriptor(InAccentIn, "Accent CV", PortKind.Cv, PortDirection.Input, "External accent gate (>0.5 boosts filter wow & VCA punch)"),
                new PortDescriptor(InSlideIn, "Slide CV", PortKind.Cv, PortDirection.Input, "External slide gate (>0.5 engages 60 ms RC portamento glide)"),
                new PortDescriptor(InCutoffCv, "Cutoff CV", PortKind.Cv, PortDirection.Input, "Modulates diode ladder filter cutoff exponentially"),
            ],
            [
                new PortDescriptor(OutAudio, "Audio Out", PortKind.Audio, PortDirection.Output, "Squelchy TB-303 acid bassline stereo output"),
                new PortDescriptor(OutEnvCv, "Filter Env CV", PortKind.Cv, PortDirection.Output, "303 filter decay envelope CV out"),
            ],
            [
                new ParameterDescriptor(ParamWaveform, "waveform", "Wave", 0f, 1f, 0f, "", ParameterScale.Enum, WaveLabels),
                new ParameterDescriptor(ParamTuneHz, "tune_hz", "Tune", 27.5f, 220f, 55.0f, "Hz", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamCutoffHz, "cutoff_hz", "Cutoff", 60f, 5200f, 380f, "Hz", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamResonance, "resonance", "Resonance", 0f, 0.96f, 0.72f),
                new ParameterDescriptor(ParamEnvMod, "env_mod", "Env Mod", 0f, 1f, 0.70f),
                new ParameterDescriptor(ParamDecayMs, "decay_ms", "Decay", 45f, 1400f, 260f, "ms", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamAccent, "accent", "Accent", 0f, 1f, 0.65f),
                new ParameterDescriptor(ParamOverdrive, "overdrive", "Acid Drive", 0f, 1f, 0.35f),
                new ParameterDescriptor(ParamUseInternalSeq, "internal_seq", "16-Step Pattern", 0f, 1f, 1f, "", ParameterScale.Bool),
                new ParameterDescriptor(ParamLevel, "level", "Level", 0f, 1.2f, 0.78f),
            ])
    {
        Reset();
    }

    public int GetStepSemitone(int s) => (uint)s < StepCount ? Volatile.Read(ref _stepSemitones[s]) : 0;
    public void SetStepSemitone(int s, int semi) { if ((uint)s < StepCount) Volatile.Write(ref _stepSemitones[s], Math.Clamp(semi, -12, 24)); }
    public bool GetStepGate(int s) => (uint)s < StepCount && Volatile.Read(ref _stepGates[s]);
    public void SetStepGate(int s, bool v) { if ((uint)s < StepCount) Volatile.Write(ref _stepGates[s], v); }
    public bool GetStepAccent(int s) => (uint)s < StepCount && Volatile.Read(ref _stepAccents[s]);
    public void SetStepAccent(int s, bool v) { if ((uint)s < StepCount) Volatile.Write(ref _stepAccents[s], v); }
    public bool GetStepSlide(int s) => (uint)s < StepCount && Volatile.Read(ref _stepSlides[s]);
    public void SetStepSlide(int s, bool v) { if ((uint)s < StepCount) Volatile.Write(ref _stepSlides[s], v); }

    public void TriggerRandomizePattern() => Interlocked.Exchange(ref _randomizePending, 1);

    public override void Reset()
    {
        base.Reset();
        _oscPhase = 0.0;
        _currentPitchCv = 0f;
        _slewedPitchCv = 0f;
        _filterEnv = 0f;
        _accentEnv = 0f;
        _ampEnv = 0f;
        _s1 = _s2 = _s3 = _s4 = 0.0;
        _prevClock = 0f;
        _prevGate = 0f;
        _currentStep = 0;
        _seqGateRemaining = 0;
        _activeSlide = false;
        _activeAccent = false;
        Volatile.Write(ref _liveStep, -1);
        Volatile.Write(ref _liveCutoffNorm, 0.25f);
    }

    public override void Process(in ProcessContext ctx)
    {
        if (Interlocked.Exchange(ref _randomizePending, 0) != 0)
        {
            RandomizeAcidPattern();
        }

        bool isSquare = GetParameter(ParamWaveform) >= 0.5f;
        float tuneHz = Math.Clamp(GetParameter(ParamTuneHz), 27.5f, 220f);
        float baseCutoff = Math.Clamp(GetParameter(ParamCutoffHz), 60f, 5200f);
        float resonance = Math.Clamp(GetParameter(ParamResonance), 0f, 0.96f);
        float envMod = Math.Clamp(GetParameter(ParamEnvMod), 0f, 1f);
        float decayMs = Math.Clamp(GetParameter(ParamDecayMs), 45f, 1400f);
        float accentAmt = Math.Clamp(GetParameter(ParamAccent), 0f, 1f);
        float drive = Math.Clamp(GetParameter(ParamOverdrive), 0f, 1f);
        bool internalSeq = GetParameter(ParamUseInternalSeq) >= 0.5f;
        float level = Math.Clamp(GetParameter(ParamLevel), 0f, 1.2f);

        float[]? clockIn = ctx.IsInputConnected(InClock) ? ctx.GetCvIn(InClock).Values : null;
        float[]? pitchIn = ctx.IsInputConnected(InPitchCv) ? ctx.GetCvIn(InPitchCv).Values : null;
        float[]? gateIn = ctx.IsInputConnected(InGateIn) ? ctx.GetCvIn(InGateIn).Values : null;
        float[]? accIn = ctx.IsInputConnected(InAccentIn) ? ctx.GetCvIn(InAccentIn).Values : null;
        float[]? slideIn = ctx.IsInputConnected(InSlideIn) ? ctx.GetCvIn(InSlideIn).Values : null;
        float[]? cutoffCv = ctx.IsInputConnected(InCutoffCv) ? ctx.GetCvIn(InCutoffCv).Values : null;

        AudioBuffer output = ctx.GetAudioOut(OutAudio);
        float[] outL = output.Left;
        float[] outR = output.Right;
        float[] outEnv = ctx.GetCvOut(OutEnvCv).Values;

        double invSr = 1.0 / ctx.SampleRate;
        float slideAlpha = 1f - MathF.Exp(-1f / (0.060f * ctx.SampleRate)); // Authentic ~60 ms 303 RC slide!
        float normDecayCoeff = MathF.Exp(-1f / (decayMs * 0.001f * ctx.SampleRate));
        float accDecayCoeff = MathF.Exp(-1f / (0.165f * ctx.SampleRate)); // Authentic snappy accent "wow" decay
        float ampAtk = 1f - MathF.Exp(-1f / (0.0025f * ctx.SampleRate));
        float ampRel = 1f - MathF.Exp(-1f / (0.032f * ctx.SampleRate));
        int defaultStepGateSamples = Math.Max(64, (int)(0.110f * ctx.SampleRate));

        float preGain = 1.0f + drive * 3.8f;
        float lastCutoffNorm = 0.25f;

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            float extPitch = pitchIn is not null ? pitchIn[i] : 0f;
            bool gateOpen;

            if (internalSeq && clockIn is not null)
            {
                float c = clockIn[i];
                bool cRise = c >= 0.5f && _prevClock < 0.5f;
                _prevClock = c;

                if (cRise)
                {
                    int st = _currentStep;
                    _currentStep = (_currentStep + 1) % StepCount;
                    Volatile.Write(ref _liveStep, st);

                    bool stepGate = Volatile.Read(ref _stepGates[st]);
                    bool stepAcc = Volatile.Read(ref _stepAccents[st]) || (accIn is not null && accIn[i] >= 0.5f);
                    bool stepSlide = Volatile.Read(ref _stepSlides[st]) || (slideIn is not null && slideIn[i] >= 0.5f);

                    if (stepGate)
                    {
                        float stepSemi = Volatile.Read(ref _stepSemitones[st]);
                        _currentPitchCv = extPitch + stepSemi / 12.0f;
                        bool prevWasSlide = _activeSlide;
                        _activeSlide = stepSlide;
                        _activeAccent = stepAcc;
                        _seqGateRemaining = stepSlide ? (int)(defaultStepGateSamples * 2.2f) : defaultStepGateSamples;

                        if (!prevWasSlide)
                        {
                            _filterEnv = 1.0f;
                            if (stepAcc) _accentEnv = 1.0f;
                        }
                    }
                    else
                    {
                        _activeSlide = false;
                        _seqGateRemaining = 0;
                    }
                }

                gateOpen = _seqGateRemaining > 0;
                if (_seqGateRemaining > 0) _seqGateRemaining--;
            }
            else
            {
                // External CV/Gate mode (or continuous audition if Gate unpatched)
                float g = gateIn is not null ? gateIn[i] : 1f;
                bool gHigh = g >= 0.5f;
                bool gRise = gateIn is not null && gHigh && _prevGate < 0.5f;
                _prevGate = g;

                _currentPitchCv = extPitch;
                _activeSlide = slideIn is not null && slideIn[i] >= 0.5f;
                if (gRise)
                {
                    _activeAccent = accIn is not null && accIn[i] >= 0.5f;
                    _filterEnv = 1.0f;
                    if (_activeAccent) _accentEnv = 1.0f;
                }
                gateOpen = gHigh;
            }

            // Pitch slew (instant unless Slide is engaged!)
            if (_activeSlide)
            {
                _slewedPitchCv += slideAlpha * (_currentPitchCv - _slewedPitchCv);
            }
            else
            {
                _slewedPitchCv = _currentPitchCv;
            }

            // Envelopes
            float fDecay = _activeAccent ? accDecayCoeff : normDecayCoeff;
            _filterEnv *= fDecay;
            _accentEnv *= accDecayCoeff;
            float ampTarget = gateOpen ? (1.0f + (_activeAccent ? accentAmt * 0.45f : 0f)) : 0f;
            _ampEnv += (gateOpen ? ampAtk : ampRel) * (ampTarget - _ampEnv);

            // PolyBLEP Saw / Asymmetric 303 Square VCO
            double freq = Math.Clamp(tuneHz * Math.Pow(2.0, Math.Clamp(_slewedPitchCv, -3.0, 5.0)), 18.0, 8000.0);
            double dt = freq * invSr;
            _oscPhase += dt;
            if (_oscPhase >= 1.0) _oscPhase -= 1.0;

            float saw = PolyBlep.Saw(_oscPhase, dt);
            float osc;
            if (isSquare)
            {
                // Classic 303 square is derived by waveshaping the saw into an asymmetric pulse!
                double shifted = _oscPhase + 0.44;
                if (shifted >= 1.0) shifted -= 1.0;
                float pulse = (_oscPhase < 0.44 ? 1f : -1f)
                              + (float)PolyBlep.Residual(_oscPhase, dt)
                              - (float)PolyBlep.Residual(shifted, dt);
                osc = pulse * 0.85f + saw * 0.15f;
            }
            else
            {
                osc = saw;
            }

            // 18-24 dB/oct Diode Ladder Resonant Filter
            float cvOct = cutoffCv is not null ? cutoffCv[i] * 3.0f : 0f;
            float envOct = (_filterEnv * envMod * 4.2f) + (_accentEnv * accentAmt * 2.8f);
            double effCutoff = Math.Clamp(baseCutoff * Math.Pow(2.0, cvOct + envOct), 35.0, ctx.SampleRate * 0.42);
            lastCutoffNorm = Math.Clamp((float)(Math.Log2(effCutoff / 60.0) / 7.5), 0f, 1f);

            double fc = Math.Tan(Math.PI * effCutoff * invSr);
            double gStage = fc / (1.0 + fc);
            double effRes = Math.Clamp(resonance + _accentEnv * accentAmt * 0.12, 0.0, 0.985);
            double fbK = effRes * 3.85; // High-squelch diode ladder feedback (just below self-oscillation)

            double x = Math.Tanh((osc - fbK * _s4) * (1.0 + drive * 0.65));
            _s1 += gStage * (x - _s1);
            _s2 += gStage * (_s1 - _s2);
            _s3 += gStage * (_s2 - _s3);
            _s4 += gStage * (_s3 - _s4);

            // Blend 3-pole (18 dB/oct) & 4-pole for authentic TB-303 diode-ladder bite
            float filtered = (float)(_s3 * 0.60 + _s4 * 0.40);
            float driven = MathF.Tanh(filtered * preGain) * _ampEnv * level * 0.82f;

            outL[i] = driven;
            outR[i] = driven;
            outEnv[i] = Math.Clamp(_filterEnv, 0f, 1f);
        }

        Volatile.Write(ref _liveCutoffNorm, lastCutoffNorm);
        UpdateAudioMeters(output);
        UpdateCvMeter(ctx.GetCvOut(OutEnvCv));
    }

    public override void WriteCustomState(Utf8JsonWriter writer)
    {
        writer.WriteStartArray("steps");
        for (int i = 0; i < StepCount; i++)
        {
            writer.WriteStartObject();
            writer.WriteNumber("n", Volatile.Read(ref _stepSemitones[i]));
            writer.WriteBoolean("g", Volatile.Read(ref _stepGates[i]));
            writer.WriteBoolean("a", Volatile.Read(ref _stepAccents[i]));
            writer.WriteBoolean("s", Volatile.Read(ref _stepSlides[i]));
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
    }

    public override void ReadCustomState(JsonElement element)
    {
        if (!element.TryGetProperty("steps", out JsonElement arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        int idx = 0;
        foreach (JsonElement item in arr.EnumerateArray())
        {
            if (idx >= StepCount) break;
            if (item.TryGetProperty("n", out JsonElement nEl) && nEl.TryGetInt32(out int n)) SetStepSemitone(idx, n);
            if (item.TryGetProperty("g", out JsonElement gEl) && gEl.ValueKind is JsonValueKind.True or JsonValueKind.False) SetStepGate(idx, gEl.GetBoolean());
            if (item.TryGetProperty("a", out JsonElement aEl) && aEl.ValueKind is JsonValueKind.True or JsonValueKind.False) SetStepAccent(idx, aEl.GetBoolean());
            if (item.TryGetProperty("s", out JsonElement sEl) && sEl.ValueKind is JsonValueKind.True or JsonValueKind.False) SetStepSlide(idx, sEl.GetBoolean());
            idx++;
        }
    }

    private void RandomizeAcidPattern()
    {
        // Classic acid minor pentatonic + octave jumps
        ReadOnlySpan<int> acidPool = [0, 0, 0, 3, 5, 7, 10, 12, 12, 15, -2];
        for (int i = 0; i < StepCount; i++)
        {
            SetStepSemitone(i, acidPool[(int)(NextRng() % (uint)acidPool.Length)]);
            SetStepGate(i, i == 0 || (NextRng() % 100u) < 72u);
            SetStepAccent(i, (NextRng() % 100u) < 28u);
            SetStepSlide(i, (NextRng() % 100u) < 22u);
        }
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
