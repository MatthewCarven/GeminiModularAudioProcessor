using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

/// <summary>
/// Studio Vocal Channel Strip designed for live microphones &amp; vocal recordings:
/// 1) Subsonic Rumble / Plosive HPF ->
/// 2) Relative Split-Band De-Esser (tames harsh S/Sh/T sibilance without dulling vowels) ->
/// 3) Warm Optical LA-2A-inspired Dual-Stage Release Leveler (with automatic loudness makeup) ->
/// 4) Vocal Warmth (220 Hz) + Presence (3.2 kHz) EQ + Condenser Air Harmonic Exciter (> 6 kHz).
/// </summary>
public sealed class VocalStripModule : ModuleBase
{
    public const int InAudio = 0;
    public const int InCompCv = 1;
    public const int InAirCv = 2;

    public const int OutAudio = 0;
    public const int OutCompGrCv = 1;

    public const int ParamHpfHz = 0;
    public const int ParamDeEssAmount = 1;
    public const int ParamDeEssFreqHz = 2;
    public const int ParamOptoComp = 3;
    public const int ParamWarmthDb = 4;
    public const int ParamPresenceDb = 5;
    public const int ParamAirExciter = 6;
    public const int ParamOutputDb = 7;

    // Stage 1: Rumble / Plosive HPF
    private BiquadFilter _hpfL, _hpfR;
    // Stage 2: Split-band De-Esser detector & phase-exact 1-pole high-band attenuator
    private TptSvfFilter _sibDetL, _sibDetR;
    private float _sibLpL, _sibLpR;
    private float _sibEnv;
    private float _broadEnv;
    private float _deEssGain = 1f;
    // Stage 3: Optical LA-2A-style leveler (smooth attack + dual-stage fast/slow optical release)
    private float _optoEnvFast;
    private float _optoEnvSlow;
    private float _optoGain = 1f;
    // Stage 4: Tone EQ + Air Harmonic Exciter
    private BiquadFilter _warmShelfL, _warmShelfR;
    private BiquadFilter _presPeakL, _presPeakR;
    private BiquadFilter _airHpL, _airHpR;

    private ParameterSmoother _outGainSmoother;
    private ParameterSmoother _airSmoother;

    private float _cachedHpfHz = -1f;
    private float _cachedDeEssHz = -1f;
    private float _cachedWarmthDb = -999f;
    private float _cachedPresenceDb = -999f;

    private float _liveDeEssGrDb;
    private float _liveOptoGrDb;

    public override string TypeId => "vocal_strip";
    public override string DisplayName => "Vocal Channel Strip";
    public override ModuleCategory Category => ModuleCategory.Effect;
    public override bool SupportsBypass => true;

    public float LiveDeEssGrDb => Volatile.Read(ref _liveDeEssGrDb);
    public float LiveOptoGrDb => Volatile.Read(ref _liveOptoGrDb);

    public VocalStripModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InAudio, "Vocal In", PortKind.Audio, PortDirection.Input, "Live microphone or vocal track input"),
                new PortDescriptor(InCompCv, "Comp CV", PortKind.Cv, PortDirection.Input, "Modulates Optical Compression depth"),
                new PortDescriptor(InAirCv, "Air Sheen CV", PortKind.Cv, PortDirection.Input, "Modulates high-frequency Air Exciter sparkle"),
            ],
            [
                new PortDescriptor(OutAudio, "Studio Vocal Out", PortKind.Audio, PortDirection.Output, "Polished broadcast/studio vocal output"),
                new PortDescriptor(OutCompGrCv, "Opto GR CV", PortKind.Cv, PortDirection.Output, "Live optical gain reduction amount [0..1]"),
            ],
            [
                new ParameterDescriptor(ParamHpfHz, "hpf_hz", "Rumble HPF", 20f, 250f, 85f, "Hz", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamDeEssAmount, "de_ess", "De-Esser", 0f, 1f, 0.45f),
                new ParameterDescriptor(ParamDeEssFreqHz, "de_ess_hz", "Sibilance Freq", 4000f, 10000f, 6800f, "Hz", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamOptoComp, "opto_comp", "Opto Comp", 0f, 1f, 0.45f),
                new ParameterDescriptor(ParamWarmthDb, "warmth_db", "Vocal Warmth", -6f, 6f, 1.5f, "dB"),
                new ParameterDescriptor(ParamPresenceDb, "presence_db", "Presence (3k)", -6f, 8f, 2.0f, "dB"),
                new ParameterDescriptor(ParamAirExciter, "air_exciter", "Air Exciter", 0f, 1f, 0.30f),
                new ParameterDescriptor(ParamOutputDb, "output_db", "Output Gain", -18f, 18f, 0f, "dB"),
            ])
    {
        Prepare(SampleRate, BlockSize);
        Reset();
    }

    public override void Prepare(int sampleRate, int blockSize)
    {
        base.Prepare(sampleRate, blockSize);
        _outGainSmoother.Prepare(sampleRate, 10f);
        _airSmoother.Prepare(sampleRate, 12f);
        _airHpL.Configure(BiquadFilterType.HighPass, sampleRate, 6200.0, 0.7071);
        _airHpR.Configure(BiquadFilterType.HighPass, sampleRate, 6200.0, 0.7071);
        InvalidateCaches();
    }

    public override void Reset()
    {
        base.Reset();
        _hpfL.ResetState(); _hpfR.ResetState();
        _sibDetL.Reset(); _sibDetR.Reset();
        _sibLpL = 0f; _sibLpR = 0f;
        _warmShelfL.ResetState(); _warmShelfR.ResetState();
        _presPeakL.ResetState(); _presPeakR.ResetState();
        _airHpL.ResetState(); _airHpR.ResetState();

        _sibEnv = 0f;
        _broadEnv = 0f;
        _deEssGain = 1f;
        _optoEnvFast = 0f;
        _optoEnvSlow = 0f;
        _optoGain = 1f;

        _outGainSmoother.Reset(AudioConstants.DbToLinear(GetParameter(ParamOutputDb)));
        _airSmoother.Reset(GetParameter(ParamAirExciter));
        InvalidateCaches();

        Volatile.Write(ref _liveDeEssGrDb, 0f);
        Volatile.Write(ref _liveOptoGrDb, 0f);
    }

    private void InvalidateCaches()
    {
        _cachedHpfHz = -1f;
        _cachedDeEssHz = -1f;
        _cachedWarmthDb = -999f;
        _cachedPresenceDb = -999f;
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer input = ctx.GetAudioIn(InAudio);
        AudioBuffer output = ctx.GetAudioOut(OutAudio);
        CvBuffer grCvOut = ctx.GetCvOut(OutCompGrCv);

        float hpfHz = Math.Clamp(GetParameter(ParamHpfHz), 20f, 250f);
        float deEssAmt = Math.Clamp(GetParameter(ParamDeEssAmount), 0f, 1f);
        float deEssHz = Math.Clamp(GetParameter(ParamDeEssFreqHz), 4000f, 10000f);
        float baseOpto = Math.Clamp(GetParameter(ParamOptoComp), 0f, 1f);
        float warmthDb = Math.Clamp(GetParameter(ParamWarmthDb), -6f, 6f);
        float presenceDb = Math.Clamp(GetParameter(ParamPresenceDb), -6f, 8f);
        float baseAir = Math.Clamp(GetParameter(ParamAirExciter), 0f, 1f);
        float outGainTarget = AudioConstants.DbToLinear(Math.Clamp(GetParameter(ParamOutputDb), -18f, 18f));

        if (MathF.Abs(hpfHz - _cachedHpfHz) > 0.25f)
        {
            _hpfL.Configure(BiquadFilterType.HighPass, ctx.SampleRate, hpfHz, 0.7071);
            _hpfR.Configure(BiquadFilterType.HighPass, ctx.SampleRate, hpfHz, 0.7071);
            _cachedHpfHz = hpfHz;
        }

        if (MathF.Abs(deEssHz - _cachedDeEssHz) > 2f)
        {
            // Bandpass detector centered at sibilance peak
            _sibDetL.Configure(ctx.SampleRate, deEssHz, 0.55);
            _sibDetR.Configure(ctx.SampleRate, deEssHz, 0.55);
            _cachedDeEssHz = deEssHz;
        }

        if (MathF.Abs(warmthDb - _cachedWarmthDb) > 0.02f)
        {
            _warmShelfL.Configure(BiquadFilterType.LowShelf, ctx.SampleRate, 220.0, 0.7071, warmthDb);
            _warmShelfR.Configure(BiquadFilterType.LowShelf, ctx.SampleRate, 220.0, 0.7071, warmthDb);
            _cachedWarmthDb = warmthDb;
        }

        if (MathF.Abs(presenceDb - _cachedPresenceDb) > 0.02f)
        {
            _presPeakL.Configure(BiquadFilterType.Peaking, ctx.SampleRate, 3200.0, 1.0, presenceDb);
            _presPeakR.Configure(BiquadFilterType.Peaking, ctx.SampleRate, 3200.0, 1.0, presenceDb);
            _cachedPresenceDb = presenceDb;
        }

        float[]? compCv = ctx.IsInputConnected(InCompCv) ? ctx.GetCvIn(InCompCv).Values : null;
        float[]? airCv = ctx.IsInputConnected(InAirCv) ? ctx.GetCvIn(InAirCv).Values : null;

        float[] srcL = input.Left;
        float[] srcR = input.Right;
        float[] dstL = output.Left;
        float[] dstR = output.Right;
        float[] grDst = grCvOut.Values;

        // Envelope & split-band coefficients
        float sibSplitHz = Math.Clamp(deEssHz * 0.68f, 2600f, 7000f);
        float sibSplitAlpha = 1f - MathF.Exp(-2f * MathF.PI * sibSplitHz / ctx.SampleRate);
        float sibAtk = 1f - MathF.Exp(-1f / (0.0012f * ctx.SampleRate));
        float sibRel = 1f - MathF.Exp(-1f / (0.035f * ctx.SampleRate));
        float deEssSlewAtk = 1f - MathF.Exp(-1f / (0.0015f * ctx.SampleRate));
        float deEssSlewRel = 1f - MathF.Exp(-1f / (0.045f * ctx.SampleRate));

        // Classic LA-2A optical T4B cell: smooth ~10 ms attack + dual-stage (65 ms fast + 380 ms slow) release
        float optoAtk = 1f - MathF.Exp(-1f / (0.010f * ctx.SampleRate));
        float optoRelFast = 1f - MathF.Exp(-1f / (0.065f * ctx.SampleRate));
        float optoRelSlow = 1f - MathF.Exp(-1f / (0.380f * ctx.SampleRate));

        float maxDeEssGrDb = 0f;
        float maxOptoGrDb = 0f;

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            // 1) Subsonic Rumble / Plosive HPF
            float l = _hpfL.ProcessSample(srcL[i]);
            float r = _hpfR.ProcessSample(srcR[i]);

            // 2) Relative Split-Band De-Esser (only ducks high band when sibilance dominates broadband vocal!)
            if (deEssAmt > 0.005f)
            {
                _sibDetL.ProcessSample(l, out _, out float bpL, out _, out _);
                _sibDetR.ProcessSample(r, out _, out float bpR, out _, out _);
                float sibAbs = MathF.Max(MathF.Abs(bpL), MathF.Abs(bpR));
                float broadAbs = MathF.Max(MathF.Abs(l), MathF.Abs(r));

                _sibEnv += (sibAbs > _sibEnv ? sibAtk : sibRel) * (sibAbs - _sibEnv);
                _broadEnv += (broadAbs > _broadEnv ? sibAtk : sibRel) * (broadAbs - _broadEnv);

                // Sibilance threshold scales down with deEssAmt; also requires sibilance ratio to beat vowels
                float sibThresh = AudioConstants.DbToLinear(-8f - deEssAmt * 26f);
                float ratio = _sibEnv / MathF.Max(1e-5f, _broadEnv);
                float excess = _sibEnv - sibThresh;
                float targetDeEssGain = 1f;

                if (excess > 0f && ratio > 0.28f)
                {
                    float overDb = AudioConstants.LinearToDb(_sibEnv / MathF.Max(1e-6f, sibThresh));
                    float ratioWeight = Math.Clamp((ratio - 0.28f) * 2.5f, 0f, 1f);
                    float grDb = Math.Clamp(overDb * (0.45f + 0.55f * deEssAmt) * ratioWeight, 0f, 14f);
                    targetDeEssGain = AudioConstants.DbToLinear(-grDb);
                }

                float dAlpha = targetDeEssGain < _deEssGain ? deEssSlewAtk : deEssSlewRel;
                _deEssGain += dAlpha * (targetDeEssGain - _deEssGain);

                // Phase-exact complementary 1-pole split (low + high == input identically when gain == 1.0)
                _sibLpL += sibSplitAlpha * (l - _sibLpL);
                _sibLpR += sibSplitAlpha * (r - _sibLpR);
                float highL = l - _sibLpL;
                float highR = r - _sibLpR;
                l = _sibLpL + highL * _deEssGain;
                r = _sibLpR + highR * _deEssGain;

                float curDeEssDb = -AudioConstants.LinearToDb(MathF.Max(0.05f, _deEssGain));
                if (curDeEssDb > maxDeEssGrDb) maxDeEssGrDb = curDeEssDb;
            }
            else
            {
                _deEssGain = 1f;
            }

            // 3) Warm Optical LA-2A-Inspired Leveler
            float optoAmt = Math.Clamp(baseOpto + (compCv is not null ? compCv[i] * 0.5f : 0f), 0f, 1f);
            float det = 0.5f * (MathF.Abs(l) + MathF.Abs(r));
            _optoEnvFast += (det > _optoEnvFast ? optoAtk : optoRelFast) * (det - _optoEnvFast);
            _optoEnvSlow += (det > _optoEnvSlow ? optoAtk : optoRelSlow) * (det - _optoEnvSlow);
            float optoEnv = MathF.Max(_optoEnvFast, _optoEnvSlow * 0.85f);

            float optoGrDb = 0f;
            if (optoAmt > 0.005f)
            {
                float threshDb = -4f - optoAmt * 28f; // -4 dB down to -32 dB
                float envDb = AudioConstants.LinearToDb(MathF.Max(1e-6f, optoEnv));
                const float kneeDb = 8f;
                float diff = envDb - threshDb;
                float ratio = 2.0f + optoAmt * 4.5f; // smooth 2:1 to 6.5:1 optical curve

                if (diff > -kneeDb * 0.5f)
                {
                    float over = diff < kneeDb * 0.5f
                        ? (diff + kneeDb * 0.5f) * (diff + kneeDb * 0.5f) / (2f * kneeDb)
                        : diff;
                    optoGrDb = over * (1f - 1f / ratio);
                }

                float targetGain = AudioConstants.DbToLinear(-optoGrDb);
                _optoGain += 0.25f * (targetGain - _optoGain);

                // Automatic loudness-matched makeup gain so vocal stays front-and-center
                float autoMakeup = AudioConstants.DbToLinear(optoAmt * 7.5f);
                l *= _optoGain * autoMakeup;
                r *= _optoGain * autoMakeup;

                if (optoGrDb > maxOptoGrDb) maxOptoGrDb = optoGrDb;
            }
            else
            {
                _optoGain = 1f;
            }

            // 4) Vocal Warmth (220 Hz) + Presence (3.2 kHz) EQ
            if (MathF.Abs(warmthDb) > 0.02f)
            {
                l = _warmShelfL.ProcessSample(l);
                r = _warmShelfR.ProcessSample(r);
            }
            if (MathF.Abs(presenceDb) > 0.02f)
            {
                l = _presPeakL.ProcessSample(l);
                r = _presPeakR.ProcessSample(r);
            }

            // 5) Condenser Air Harmonic Exciter (asymmetric even-harmonic sheen above 6.2 kHz)
            float air = _airSmoother.Next(Math.Clamp(baseAir + (airCv is not null ? airCv[i] * 0.5f : 0f), 0f, 1f));
            if (air > 0.005f)
            {
                float hiL = _airHpL.ProcessSample(l);
                float hiR = _airHpR.ProcessSample(r);
                // Asymmetric soft harmonic generator (produces warm 2nd harmonic sheen)
                float excL = MathF.Tanh((hiL + 0.12f * hiL * hiL) * 2.2f) - hiL * 0.5f;
                float excR = MathF.Tanh((hiR + 0.12f * hiR * hiR) * 2.2f) - hiR * 0.5f;
                float airMix = air * 0.42f;
                l += excL * airMix;
                r += excR * airMix;
            }

            float outGain = _outGainSmoother.Next(outGainTarget);
            dstL[i] = l * outGain;
            dstR[i] = r * outGain;
            grDst[i] = Math.Clamp(optoGrDb / 20f, 0f, 1f);
        }

        Volatile.Write(ref _liveDeEssGrDb, maxDeEssGrDb);
        Volatile.Write(ref _liveOptoGrDb, maxOptoGrDb);
        UpdateAudioMeters(output);
    }
}
