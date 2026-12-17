using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

/// <summary>
/// 4-Voice Polyphonic 2-Operator DX7-Style Phase-Modulation (FM) Bell, Electric Piano &amp; Metallic Synth.
/// Features true phase modulation (rock-solid tuning at any FM Index), dual Amplitude &amp; Timbre Index
/// envelopes with Gate Sustain, Modulator Self-Feedback, and glassy Stereo Shimmer.
/// </summary>
public sealed class FmVoiceModule : ModuleBase
{
    public const int VoiceCount = 4;

    public const int InPitchCv = 0;
    public const int InGateTrig = 1;
    public const int InIndexCv = 2;
    public const int OutAudio = 0;

    public const int ParamFreqHz = 0;
    public const int ParamModRatio = 1;
    public const int ParamFmIndex = 2;
    public const int ParamIndexDecayMs = 3;
    public const int ParamFeedback = 4;
    public const int ParamAmpDecayMs = 5;
    public const int ParamSustain = 6;
    public const int ParamStereoShimmer = 7;
    public const int ParamLevel = 8;

    private struct FmVoice
    {
        public bool Active;
        public bool GateHeld;
        public double CarrierPhaseL;
        public double CarrierPhaseR;
        public double ModPhase;
        public float PrevModOut;
        public double PitchHz;
        public double AmpEnv;
        public double IndexEnv;
        public bool Attacking;
        public float Velocity;
    }

    private readonly FmVoice[] _voices = new FmVoice[VoiceCount];
    private int _nextVoiceIndex;
    private int _heldVoiceIndex = -1;
    private bool _prevGate;
    private int _manualHitPending;
    private float _livePitchHz = 261.63f;
    private float _liveIndexEnv;
    private float _liveAmpEnv;

    public override string TypeId => "fm_voice";
    public override string DisplayName => "2-Op FM Bell / EP";
    public override ModuleCategory Category => ModuleCategory.Input;

    public float LivePitchHz => Volatile.Read(ref _livePitchHz);
    public float LiveIndexEnv => Volatile.Read(ref _liveIndexEnv);
    public float LiveAmpEnv => Volatile.Read(ref _liveAmpEnv);

    public FmVoiceModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InPitchCv, "Pitch CV (1V/Oct)", PortKind.Cv, PortDirection.Input, "1V/Oct musical pitch relative to Base Pitch"),
                new PortDescriptor(InGateTrig, "Trig / Gate In", PortKind.Cv, PortDirection.Input, "Rising edge fires FM note; held gate sustains EP/bell tail"),
                new PortDescriptor(InIndexCv, "FM Index CV", PortKind.Cv, PortDirection.Input, "Modulates harmonic brightness / FM modulation index"),
            ],
            [
                new PortDescriptor(OutAudio, "Audio Out", PortKind.Audio, PortDirection.Output, "Stereo 2-Op DX7 FM Bell / Electric Piano output"),
            ],
            [
                new ParameterDescriptor(ParamFreqHz, "freq_hz", "Base Pitch", 32.7f, 1046.5f, 261.63f, "Hz", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamModRatio, "mod_ratio", "Mod Ratio", 0.25f, 12.0f, 3.50f, "x", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamFmIndex, "fm_index", "FM Index", 0.0f, 10.0f, 3.4f),
                new ParameterDescriptor(ParamIndexDecayMs, "index_decay_ms", "Timbre Decay", 15.0f, 3500.0f, 450.0f, "ms", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamFeedback, "mod_feedback", "Op Feedback", 0.0f, 1.5f, 0.12f),
                new ParameterDescriptor(ParamAmpDecayMs, "amp_decay_ms", "Amp Decay", 40.0f, 5000.0f, 1250.0f, "ms", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamSustain, "sustain", "Gate Sustain", 0.0f, 1.0f, 0.25f),
                new ParameterDescriptor(ParamStereoShimmer, "stereo_shimmer", "Stereo Shimmer", 0.0f, 1.0f, 0.40f),
                new ParameterDescriptor(ParamLevel, "level", "Level", 0.0f, 1.0f, 0.72f),
            ])
    {
        Prepare(SampleRate, BlockSize);
        Reset();
    }

    public void TriggerManualHit() => Interlocked.Exchange(ref _manualHitPending, 1);

    public override void Reset()
    {
        base.Reset();
        Array.Clear(_voices);
        _nextVoiceIndex = 0;
        _heldVoiceIndex = -1;
        _prevGate = false;
        Volatile.Write(ref _livePitchHz, GetParameter(ParamFreqHz));
        Volatile.Write(ref _liveIndexEnv, 0f);
        Volatile.Write(ref _liveAmpEnv, 0f);
    }

    private void TriggerVoice(double pitchHz, bool gateHeld)
    {
        int slot = _nextVoiceIndex;
        _nextVoiceIndex = (_nextVoiceIndex + 1) % VoiceCount;

        // Release previous held voice cleanly if a new legato/retrigger arrives
        if (_heldVoiceIndex >= 0 && _heldVoiceIndex < VoiceCount)
        {
            _voices[_heldVoiceIndex].GateHeld = false;
        }

        _voices[slot] = new FmVoice
        {
            Active = true,
            GateHeld = gateHeld,
            CarrierPhaseL = 0.0,
            CarrierPhaseR = 0.0,
            ModPhase = 0.0,
            PrevModOut = 0f,
            PitchHz = Math.Clamp(pitchHz, 20.0, SampleRate * 0.42),
            AmpEnv = 0.0,
            IndexEnv = 1.0,
            Attacking = true,
            Velocity = 1.0f,
        };

        _heldVoiceIndex = gateHeld ? slot : -1;
        Volatile.Write(ref _livePitchHz, (float)_voices[slot].PitchHz);
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer output = ctx.GetAudioOut(OutAudio);
        float baseFreq = GetParameter(ParamFreqHz);
        float modRatio = Math.Clamp(GetParameter(ParamModRatio), 0.25f, 12.0f);
        float baseIndex = Math.Clamp(GetParameter(ParamFmIndex), 0.0f, 10.0f);
        float indexDecayMs = Math.Clamp(GetParameter(ParamIndexDecayMs), 15.0f, 3500.0f);
        float feedback = Math.Clamp(GetParameter(ParamFeedback), 0.0f, 1.5f);
        float ampDecayMs = Math.Clamp(GetParameter(ParamAmpDecayMs), 40.0f, 5000.0f);
        float sustain = Math.Clamp(GetParameter(ParamSustain), 0.0f, 1.0f);
        float shimmer = Math.Clamp(GetParameter(ParamStereoShimmer), 0.0f, 1.0f);
        float level = Math.Clamp(GetParameter(ParamLevel), 0.0f, 1.0f);

        float[]? pitchCv = ctx.IsInputConnected(InPitchCv) ? ctx.GetCvIn(InPitchCv).Values : null;
        float[]? gateIn = ctx.IsInputConnected(InGateTrig) ? ctx.GetCvIn(InGateTrig).Values : null;
        float[]? indexCv = ctx.IsInputConnected(InIndexCv) ? ctx.GetCvIn(InIndexCv).Values : null;

        bool manualHit = Interlocked.Exchange(ref _manualHitPending, 0) != 0;
        float[] outL = output.Left;
        float[] outR = output.Right;

        double sr = ctx.SampleRate;
        double invSr = 1.0 / sr;
        const double twoPi = 2.0 * Math.PI;

        // Crisp 2.5 ms anti-click strike attack + smooth exponential decay coefficients
        double attackStep = 1.0 / Math.Max(1.0, sr * 0.0025);
        double indexDecayMul = Math.Exp(-6.0 / Math.Max(1.0, sr * indexDecayMs * 0.001));
        double ampDecayMul = Math.Exp(-6.0 / Math.Max(1.0, sr * ampDecayMs * 0.001));
        double releaseMul = Math.Exp(-6.0 / Math.Max(1.0, sr * Math.Max(60.0, ampDecayMs * 0.45) * 0.001));

        // Subtle right-channel carrier detune for glassy stereo DX7 chorus shimmer (~0..6 cents)
        double shimmerDetuneR = Math.Pow(2.0, (shimmer * 6.0) / 1200.0);

        float maxAmpEnv = 0f;
        float maxIndexEnv = 0f;

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            bool gateHigh = gateIn is not null && gateIn[i] >= 0.5f;
            bool risingEdge = gateHigh && !_prevGate;
            bool fallingEdge = !gateHigh && _prevGate;
            _prevGate = gateHigh;

            double currentPitch = baseFreq * (pitchCv is not null ? Math.Pow(2.0, Math.Clamp(pitchCv[i], -4.0, 4.0)) : 1.0);

            if (risingEdge || (i == 0 && manualHit))
            {
                TriggerVoice(currentPitch, gateHeld: risingEdge);
            }
            else if (fallingEdge && _heldVoiceIndex >= 0 && _heldVoiceIndex < VoiceCount)
            {
                _voices[_heldVoiceIndex].GateHeld = false;
                _heldVoiceIndex = -1;
            }
            else if (gateHigh && _heldVoiceIndex >= 0 && _heldVoiceIndex < VoiceCount && pitchCv is not null)
            {
                // Allow pitch bends / vibrato / glide on currently held key!
                _voices[_heldVoiceIndex].PitchHz = Math.Clamp(currentPitch, 20.0, sr * 0.42);
            }

            float cvIndexOffset = indexCv is not null ? indexCv[i] * 4.0f : 0f;
            float sumL = 0f;
            float sumR = 0f;

            for (int v = 0; v < VoiceCount; v++)
            {
                ref FmVoice voice = ref _voices[v];
                if (!voice.Active) continue;

                // 1. Update fast strike attack & exponential decay/sustain envelopes
                if (voice.Attacking)
                {
                    voice.AmpEnv += attackStep;
                    if (voice.AmpEnv >= 1.0)
                    {
                        voice.AmpEnv = 1.0;
                        voice.Attacking = false;
                    }
                }
                else if (voice.GateHeld && sustain > 0.001f)
                {
                    voice.AmpEnv = sustain + (voice.AmpEnv - sustain) * ampDecayMul;
                }
                else
                {
                    voice.AmpEnv *= voice.GateHeld ? ampDecayMul : releaseMul;
                }

                voice.IndexEnv *= indexDecayMul;

                if (!voice.Attacking && !voice.GateHeld && voice.AmpEnv < 1e-5)
                {
                    voice.Active = false;
                    voice.AmpEnv = 0.0;
                    continue;
                }

                // 2. Modulator operator with DX7-style self-feedback
                double modFreq = Math.Clamp(voice.PitchHz * modRatio, 10.0, sr * 0.44);
                double modOut = Math.Sin(voice.ModPhase * twoPi + feedback * voice.PrevModOut);
                // 2-sample average on feedback stabilizes high-feedback DX7 saw-like grit (authentic Yamaha trick!)
                voice.PrevModOut = (float)(0.5 * (voice.PrevModOut + modOut));

                // 3. Phase-modulated stereo carrier pair
                double effIndex = Math.Clamp(baseIndex * voice.IndexEnv + cvIndexOffset, 0.0, 12.0);
                double pm = effIndex * modOut;
                float cL = (float)Math.Sin(voice.CarrierPhaseL * twoPi + pm);
                float cR = shimmer > 0.01f
                    ? (float)Math.Sin(voice.CarrierPhaseR * twoPi + pm * (1.0 - 0.12 * shimmer))
                    : cL;

                float envGain = (float)(voice.AmpEnv * voice.Velocity);
                sumL += cL * envGain;
                sumR += cR * envGain;

                // Advance operator phases
                double carIncL = voice.PitchHz * invSr;
                double carIncR = voice.PitchHz * shimmerDetuneR * invSr;
                voice.CarrierPhaseL += carIncL;
                if (voice.CarrierPhaseL >= 1.0) voice.CarrierPhaseL -= Math.Floor(voice.CarrierPhaseL);
                voice.CarrierPhaseR += carIncR;
                if (voice.CarrierPhaseR >= 1.0) voice.CarrierPhaseR -= Math.Floor(voice.CarrierPhaseR);
                voice.ModPhase += modFreq * invSr;
                if (voice.ModPhase >= 1.0) voice.ModPhase -= Math.Floor(voice.ModPhase);

                if (voice.AmpEnv > maxAmpEnv) maxAmpEnv = (float)voice.AmpEnv;
                if (voice.IndexEnv > maxIndexEnv) maxIndexEnv = (float)voice.IndexEnv;
            }

            float master = level * 0.62f;
            outL[i] = AudioConstants.SoftLimit(sumL * master, 0.96f);
            outR[i] = AudioConstants.SoftLimit(sumR * master, 0.96f);
        }

        Volatile.Write(ref _liveAmpEnv, maxAmpEnv);
        Volatile.Write(ref _liveIndexEnv, maxIndexEnv);
        UpdateAudioMeters(output);
    }
}
