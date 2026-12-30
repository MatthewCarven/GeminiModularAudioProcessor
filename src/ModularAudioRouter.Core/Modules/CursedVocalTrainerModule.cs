using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

public enum CursedVocalMode
{
    CleanDaf = 0,
    DualStereoGhost = 1,
    PitchReflexTrap = 2,
    FullCursedChaos = 3,
}

public enum CursedVocalPreset
{
    Warmup = 0,
    LaggyMonitor = 1,
    SpeechJammer = 2,
    CursedBoss = 3,
}

/// <summary>
/// Cursed Vocal Trainer (Delayed Auditory Feedback / "SpeechJammer" &amp; Pitch-Reflex Desensitizer).
/// Helps singers and speakers overcome involuntary vocal freeze/stumble reflexes caused by
/// delayed or detuned headphone/stage-monitor feedback, via progressive exposure training,
/// organic delay drift, real-time dual-head Hann pitch-reflex detune, monitor coloration,
/// singing-streak Immunity CV tracking, and a built-in ear-safety soft ceiling.
/// </summary>
public sealed class CursedVocalTrainerModule : ModuleBase
{
    public const int InAudio = 0;
    public const int InDelayCv = 1;
    public const int InCurseCv = 2;
    public const int InDetuneCv = 3;

    public const int OutAudio = 0;
    public const int OutGhostOnly = 1;
    public const int OutVoiceEnvCv = 2;
    public const int OutImmunityCv = 3;

    public const int ParamMode = 0;
    public const int ParamDelayMs = 1;
    public const int ParamExposureMix = 2;
    public const int ParamCurseDrift = 3;
    public const int ParamDetuneCents = 4;
    public const int ParamFeedback = 5;
    public const int ParamAutoRampSec = 6;
    public const int ParamToneTilt = 7;
    public const int ParamSafetyCeilingDb = 8;

    public const int TimelineBins = 48;

    public static readonly string[] ModeLabels =
    [
        "Clean DAF (SpeechJammer)",
        "Dual Stereo Ghost",
        "Pitch-Reflex Trap",
        "Full Cursed Chaos",
    ];

    private const float MaxDelaySeconds = 0.95f;
    private const float PitchWindowMs = 46f;
    private const float MinPitchDelaySamples = 4f;
    private const float ImmunityFullStreakSeconds = 15.0f;

    // Main DAF delay lines (up to ~950 ms per channel for staggered stereo + CV + LFO drift)
    private readonly FractionalDelayLine _dafDelayL;
    private readonly FractionalDelayLine _dafDelayR;

    // Dual-head Hann pitch-reflex shifter applied to the delayed ghost voice
    private readonly FractionalDelayLine _pitchBufL;
    private readonly FractionalDelayLine _pitchBufR;
    private double _pitchPhaseL;
    private double _pitchPhaseR;

    // Safety HPF on feedback path + monitor/telephone coloration filters
    private BiquadFilter _fbHpfL, _fbHpfR;
    private BiquadFilter _toneHpL, _toneHpR;
    private BiquadFilter _toneLpL, _toneLpR;

    // Smoothers
    private ParameterSmoother _delayMsSmoother;
    private ParameterSmoother _mixSmoother;
    private ParameterSmoother _detuneSmoother;
    private ParameterSmoother _toneSmoother;

    // Organic dual-sine drift LFOs (delay drift + pitch-reflex oscillation)
    private double _driftPhaseA;
    private double _driftPhaseB;
    private double _reflexPhase;

    // Singing activity detector & vocal immunity streak tracker
    private float _voiceEnv;
    private float _ghostEnv;
    private float _hangoverSec;
    private float _streakSec;

    // Real-time Dry vs. Ghost collision timeline for UI widget (lock-free snapshot ring)
    private readonly float[] _dryTimeline = new float[TimelineBins];
    private readonly float[] _ghostTimeline = new float[TimelineBins];
    private int _timelineWriteIdx;
    private int _timelineSampleAccum;
    private float _timelineDryPeak;
    private float _timelineGhostPeak;

    // Thread-safe live UI telemetry
    private float _liveDelayMs = 180f;
    private float _liveDetuneCents;
    private float _liveExposureMix = 0.75f;
    private float _liveStreakSec;
    private float _liveImmunity;
    private int _liveIsSinging;

    public override string TypeId => "cursed_vocal_trainer";
    public override string DisplayName => "Cursed Vocal Trainer (DAF)";
    public override ModuleCategory Category => ModuleCategory.Effect;
    public override bool SupportsBypass => true;

    public float LiveDelayMs => Volatile.Read(ref _liveDelayMs);
    public float LiveDetuneCents => Volatile.Read(ref _liveDetuneCents);
    public float LiveExposureMix => Volatile.Read(ref _liveExposureMix);
    public float LiveStreakSeconds => Volatile.Read(ref _liveStreakSec);
    public float LiveImmunity => Volatile.Read(ref _liveImmunity);
    public bool LiveIsSinging => Volatile.Read(ref _liveIsSinging) != 0;

    public CursedVocalTrainerModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InAudio, "Vocal In", PortKind.Audio, PortDirection.Input, "Live microphone or vocal signal (use closed-back headphones)"),
                new PortDescriptor(InDelayCv, "Delay CV", PortKind.Cv, PortDirection.Input, "Modulates DAF delay time (+/-100 ms per volt)"),
                new PortDescriptor(InCurseCv, "Curse / Mix CV", PortKind.Cv, PortDirection.Input, "Modulates Exposure Mix & drift intensity (great with Limiter GR Env CV)"),
                new PortDescriptor(InDetuneCv, "Detune CV", PortKind.Cv, PortDirection.Input, "Modulates pitch-reflex detune (+/-100 cents per volt)"),
            ],
            [
                new PortDescriptor(OutAudio, "Headphone Out", PortKind.Audio, PortDirection.Output, "Ear-safe dry/wet DAF vocal training output for headphones"),
                new PortDescriptor(OutGhostOnly, "Ghost Only Out", PortKind.Audio, PortDirection.Output, "100% wet delayed/detuned ghost voice for external FX routing"),
                new PortDescriptor(OutVoiceEnvCv, "Singing Env CV", PortKind.Cv, PortDirection.Output, "Smooth vocal activity envelope [0..1]"),
                new PortDescriptor(OutImmunityCv, "Immunity CV", PortKind.Cv, PortDirection.Output, "Continuous singing streak immunity progress [0..1]"),
            ],
            [
                new ParameterDescriptor(ParamMode, "mode", "Curse Mode", 0f, ModeLabels.Length - 1, 0f, "", ParameterScale.Enum, ModeLabels),
                new ParameterDescriptor(ParamDelayMs, "delay_ms", "DAF Delay", 10f, 380f, 180f, "ms"),
                new ParameterDescriptor(ParamExposureMix, "exposure_mix", "Exposure Mix", 0f, 1f, 0.75f),
                new ParameterDescriptor(ParamCurseDrift, "curse_drift", "Delay Drift", 0f, 1f, 0.20f),
                new ParameterDescriptor(ParamDetuneCents, "detune_cents", "Pitch Reflex", -120f, 120f, 0f, "ct"),
                new ParameterDescriptor(ParamFeedback, "feedback", "Ghost Repeats", 0f, 0.55f, 0f),
                new ParameterDescriptor(ParamAutoRampSec, "auto_ramp_sec", "Exposure Ramp", 0f, 60f, 0f, "s"),
                new ParameterDescriptor(ParamToneTilt, "tone_tilt", "Monitor Tone", 0f, 1f, 0f),
                new ParameterDescriptor(ParamSafetyCeilingDb, "safety_db", "Ear Safety", -12f, -0.5f, -1.5f, "dB"),
            ])
    {
        int dafCap = (int)Math.Ceiling(SampleRate * MaxDelaySeconds);
        int pitchCap = (int)Math.Ceiling(SampleRate * (PitchWindowMs * 0.001 + 0.03));
        _dafDelayL = new FractionalDelayLine(dafCap);
        _dafDelayR = new FractionalDelayLine(dafCap);
        _pitchBufL = new FractionalDelayLine(pitchCap);
        _pitchBufR = new FractionalDelayLine(pitchCap);
        Prepare(SampleRate, BlockSize);
        Reset();
    }

    public void ApplyPreset(CursedVocalPreset preset)
    {
        switch (preset)
        {
            case CursedVocalPreset.Warmup:
                SetParameter(ParamMode, (float)CursedVocalMode.CleanDaf);
                SetParameter(ParamDelayMs, 165f);
                SetParameter(ParamExposureMix, 0.38f);
                SetParameter(ParamCurseDrift, 0.0f);
                SetParameter(ParamDetuneCents, 0f);
                SetParameter(ParamFeedback, 0.0f);
                SetParameter(ParamAutoRampSec, 20f);
                SetParameter(ParamToneTilt, 0.15f);
                break;

            case CursedVocalPreset.LaggyMonitor:
                SetParameter(ParamMode, (float)CursedVocalMode.CleanDaf);
                SetParameter(ParamDelayMs, 38f);
                SetParameter(ParamExposureMix, 0.65f);
                SetParameter(ParamCurseDrift, 0.08f);
                SetParameter(ParamDetuneCents, 0f);
                SetParameter(ParamFeedback, 0.12f);
                SetParameter(ParamAutoRampSec, 0f);
                SetParameter(ParamToneTilt, 0.65f);
                break;

            case CursedVocalPreset.SpeechJammer:
                SetParameter(ParamMode, (float)CursedVocalMode.CleanDaf);
                SetParameter(ParamDelayMs, 185f);
                SetParameter(ParamExposureMix, 1.0f);
                SetParameter(ParamCurseDrift, 0.25f);
                SetParameter(ParamDetuneCents, 0f);
                SetParameter(ParamFeedback, 0.0f);
                SetParameter(ParamAutoRampSec, 0f);
                SetParameter(ParamToneTilt, 0.0f);
                break;

            case CursedVocalPreset.CursedBoss:
                SetParameter(ParamMode, (float)CursedVocalMode.FullCursedChaos);
                SetParameter(ParamDelayMs, 190f);
                SetParameter(ParamExposureMix, 0.92f);
                SetParameter(ParamCurseDrift, 0.72f);
                SetParameter(ParamDetuneCents, 42f);
                SetParameter(ParamFeedback, 0.28f);
                SetParameter(ParamAutoRampSec, 0f);
                SetParameter(ParamToneTilt, 0.45f);
                break;
        }
    }

    public void ResetStreak()
    {
        _streakSec = 0f;
        _hangoverSec = 0f;
        Volatile.Write(ref _liveStreakSec, 0f);
        Volatile.Write(ref _liveImmunity, 0f);
    }

    public void CopyTimeline(Span<float> dryDest, Span<float> ghostDest)
    {
        int n = Math.Min(TimelineBins, Math.Min(dryDest.Length, ghostDest.Length));
        int head = Volatile.Read(ref _timelineWriteIdx);
        for (int i = 0; i < n; i++)
        {
            int idx = (head + i) % TimelineBins;
            dryDest[i] = Volatile.Read(ref _dryTimeline[idx]);
            ghostDest[i] = Volatile.Read(ref _ghostTimeline[idx]);
        }
    }

    public override void Prepare(int sampleRate, int blockSize)
    {
        base.Prepare(sampleRate, blockSize);
        int dafCap = (int)Math.Ceiling(sampleRate * MaxDelaySeconds);
        int pitchCap = (int)Math.Ceiling(sampleRate * (PitchWindowMs * 0.001 + 0.03));
        _dafDelayL.Resize(dafCap);
        _dafDelayR.Resize(dafCap);
        _pitchBufL.Resize(pitchCap);
        _pitchBufR.Resize(pitchCap);

        _delayMsSmoother.Prepare(sampleRate, 24f);
        _mixSmoother.Prepare(sampleRate, 15f);
        _detuneSmoother.Prepare(sampleRate, 16f);
        _toneSmoother.Prepare(sampleRate, 15f);

        // Feedback safety HPF (100 Hz) prevents low-frequency DC/rumble buildup
        _fbHpfL.Configure(BiquadFilterType.HighPass, sampleRate, 100.0, 0.7071);
        _fbHpfR.Configure(BiquadFilterType.HighPass, sampleRate, 100.0, 0.7071);

        // Stage-monitor / nasal Discord echo coloration filters (360 Hz .. 3400 Hz)
        _toneHpL.Configure(BiquadFilterType.HighPass, sampleRate, 360.0, 0.85);
        _toneHpR.Configure(BiquadFilterType.HighPass, sampleRate, 360.0, 0.85);
        _toneLpL.Configure(BiquadFilterType.LowPass, sampleRate, 3400.0, 0.90);
        _toneLpR.Configure(BiquadFilterType.LowPass, sampleRate, 3400.0, 0.90);
    }

    public override void Reset()
    {
        base.Reset();
        _dafDelayL.Clear();
        _dafDelayR.Clear();
        _pitchBufL.Clear();
        _pitchBufR.Clear();
        _pitchPhaseL = 0.0;
        _pitchPhaseR = 0.0;

        _fbHpfL.ResetState(); _fbHpfR.ResetState();
        _toneHpL.ResetState(); _toneHpR.ResetState();
        _toneLpL.ResetState(); _toneLpR.ResetState();

        _delayMsSmoother.Reset(GetParameter(ParamDelayMs));
        _mixSmoother.Reset(GetParameter(ParamExposureMix));
        _detuneSmoother.Reset(GetParameter(ParamDetuneCents));
        _toneSmoother.Reset(GetParameter(ParamToneTilt));

        _driftPhaseA = 0.0;
        _driftPhaseB = 0.37;
        _reflexPhase = 0.0;

        _voiceEnv = 0f;
        _ghostEnv = 0f;
        _hangoverSec = 0f;
        _streakSec = 0f;

        Array.Clear(_dryTimeline);
        Array.Clear(_ghostTimeline);
        Volatile.Write(ref _timelineWriteIdx, 0);
        _timelineSampleAccum = 0;
        _timelineDryPeak = 0f;
        _timelineGhostPeak = 0f;

        Volatile.Write(ref _liveDelayMs, GetParameter(ParamDelayMs));
        Volatile.Write(ref _liveDetuneCents, GetParameter(ParamDetuneCents));
        Volatile.Write(ref _liveExposureMix, GetParameter(ParamExposureMix));
        Volatile.Write(ref _liveStreakSec, 0f);
        Volatile.Write(ref _liveImmunity, 0f);
        Volatile.Write(ref _liveIsSinging, 0);
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer input = ctx.GetAudioIn(InAudio);
        AudioBuffer outMix = ctx.GetAudioOut(OutAudio);
        AudioBuffer outGhost = ctx.GetAudioOut(OutGhostOnly);
        CvBuffer voiceEnvOut = ctx.GetCvOut(OutVoiceEnvCv);
        CvBuffer immunityOut = ctx.GetCvOut(OutImmunityCv);

        var mode = (CursedVocalMode)Math.Clamp((int)MathF.Round(GetParameter(ParamMode)), 0, ModeLabels.Length - 1);
        float baseDelayMs = Math.Clamp(GetParameter(ParamDelayMs), 10f, 380f);
        float baseExposure = Math.Clamp(GetParameter(ParamExposureMix), 0f, 1f);
        float baseDrift = Math.Clamp(GetParameter(ParamCurseDrift), 0f, 1f);
        float baseDetuneCents = Math.Clamp(GetParameter(ParamDetuneCents), -120f, 120f);
        float feedback = Math.Clamp(GetParameter(ParamFeedback), 0f, 0.55f);
        float autoRampSec = Math.Clamp(GetParameter(ParamAutoRampSec), 0f, 60f);
        float toneTiltTarget = Math.Clamp(GetParameter(ParamToneTilt), 0f, 1f);
        float safetyCeilingLin = AudioConstants.DbToLinear(Math.Clamp(GetParameter(ParamSafetyCeilingDb), -12f, -0.5f));

        float[]? delayCv = ctx.IsInputConnected(InDelayCv) ? ctx.GetCvIn(InDelayCv).Values : null;
        float[]? curseCv = ctx.IsInputConnected(InCurseCv) ? ctx.GetCvIn(InCurseCv).Values : null;
        float[]? detuneCv = ctx.IsInputConnected(InDetuneCv) ? ctx.GetCvIn(InDetuneCv).Values : null;

        float[] srcL = input.Left;
        float[] srcR = input.Right;
        float[] mixL = outMix.Left;
        float[] mixR = outMix.Right;
        float[] ghostDstL = outGhost.Left;
        float[] ghostDstR = outGhost.Right;
        float[] envDst = voiceEnvOut.Values;
        float[] immDst = immunityOut.Values;

        float sr = ctx.SampleRate;
        float invSr = 1f / sr;
        float msToSamples = sr * 0.001f;
        float maxDafSamples = _dafDelayL.MaxDelaySamples - 4f;
        float pitchWinSamples = Math.Clamp(PitchWindowMs * msToSamples, 64f, _pitchBufL.MaxDelaySamples - MinPitchDelaySamples - 4f);

        // Smooth envelope follower coefficients for singing activity detection
        float envAtk = 1f - MathF.Exp(-1f / (0.012f * sr));
        float envRel = 1f - MathF.Exp(-1f / (0.140f * sr));

        // Incommensurate slow LFO rates for unpredictable organic drift
        double driftIncA = 0.27 / sr;
        double driftIncB = 0.61 / sr;
        double reflexInc = (mode == CursedVocalMode.FullCursedChaos ? 0.52 : 0.34) / sr;

        int timelineBinSamples = Math.Max(64, (int)(sr * 0.025f)); // 25 ms per bin (~1.2 s visible window)

        bool dualStereo = mode is CursedVocalMode.DualStereoGhost or CursedVocalMode.FullCursedChaos;
        bool oscillatePitch = mode is CursedVocalMode.PitchReflexTrap or CursedVocalMode.FullCursedChaos;

        float lastDelayMs = baseDelayMs;
        float lastDetuneCents = baseDetuneCents;
        float lastMix = baseExposure;

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            float inL = srcL[i];
            float inR = srcR[i];
            float inAbs = MathF.Max(MathF.Abs(inL), MathF.Abs(inR));

            // 1) Track vocal activity & continuous singing streak (Immunity CV)
            _voiceEnv += (inAbs > _voiceEnv ? envAtk : envRel) * (inAbs - _voiceEnv);
            bool voiceAboveThresh = _voiceEnv > 0.022f;
            if (voiceAboveThresh)
            {
                _hangoverSec = 0.45f; // Allow quick syllable gaps & short breaths without resetting streak
                _streakSec = MathF.Min(120f, _streakSec + invSr);
            }
            else if (_hangoverSec > 0f)
            {
                _hangoverSec -= invSr;
                _streakSec = MathF.Min(120f, _streakSec + invSr * 0.35f);
            }
            else
            {
                // Stopped singing -> streak decays smoothly
                _streakSec = MathF.Max(0f, _streakSec - invSr * 2.5f);
            }

            float immunity = Math.Clamp(_streakSec / ImmunityFullStreakSeconds, 0f, 1f);
            float envNorm = Math.Clamp(_voiceEnv * 2.2f, 0f, 1f);

            // 2) Advance organic drift & pitch-reflex LFOs
            _driftPhaseA += driftIncA;
            if (_driftPhaseA >= 1.0) _driftPhaseA -= 1.0;
            _driftPhaseB += driftIncB;
            if (_driftPhaseB >= 1.0) _driftPhaseB -= 1.0;
            _reflexPhase += reflexInc;
            if (_reflexPhase >= 1.0) _reflexPhase -= 1.0;

            float curseCvVal = curseCv is not null ? curseCv[i] : 0f;
            float effDrift = Math.Clamp(baseDrift + curseCvVal * 0.35f, 0f, 1f);
            float lfoDrift = (float)(0.65 * Math.Sin(2.0 * Math.PI * _driftPhaseA) +
                                     0.35 * Math.Sin(2.0 * Math.PI * _driftPhaseB));
            float driftMs = lfoDrift * effDrift * 34f; // Up to +/- 34 ms organic wander

            float targetDelayMs = baseDelayMs + (delayCv is not null ? delayCv[i] * 100f : 0f) + driftMs;
            targetDelayMs = Math.Clamp(targetDelayMs, 8f, 520f);
            float smoothDelayMs = _delayMsSmoother.Next(targetDelayMs);
            lastDelayMs = smoothDelayMs;

            float delaySamplesL = Math.Clamp(smoothDelayMs * msToSamples, 2f, maxDafSamples);
            // In Dual Stereo Ghost / Chaos modes, stagger Right ear by 1.37x (incommensurate rhythmic trap)
            float delaySamplesR = dualStereo
                ? Math.Clamp(smoothDelayMs * 1.37f * msToSamples, 2f, maxDafSamples)
                : delaySamplesL;

            // 3) Read delayed ghost voice from DAF ring buffer
            float rawGhostL = _dafDelayL.Read(delaySamplesL);
            float rawGhostR = _dafDelayR.Read(delaySamplesR);

            // Write dry input + strictly bounded, HPF'd ghost feedback (safe from runaway oscillation)
            if (feedback > 1e-4f)
            {
                float fbL = _fbHpfL.ProcessSample(rawGhostL) * feedback;
                float fbR = _fbHpfR.ProcessSample(rawGhostR) * feedback;
                // In Dual Stereo / Chaos modes, cross-feed L<->R slightly for disorienting ping-pong echo
                float writeL = dualStereo ? inL + 0.7f * fbR + 0.3f * fbL : inL + fbL;
                float writeR = dualStereo ? inR + 0.7f * fbL + 0.3f * fbR : inR + fbR;
                _dafDelayL.Write(AudioConstants.SoftLimit(writeL, 0.92f));
                _dafDelayR.Write(AudioConstants.SoftLimit(writeR, 0.92f));
            }
            else
            {
                _dafDelayL.Write(inL);
                _dafDelayR.Write(inR);
            }

            // 4) Pitch-Reflex Detune on the Ghost Voice (dual-head Hann window shifter)
            float detuneTarget = baseDetuneCents + (detuneCv is not null ? detuneCv[i] * 100f : 0f);
            if (oscillatePitch)
            {
                // Even if user leaves Detune knob near 0 in Pitch-Reflex Trap / Chaos mode,
                // apply an alternating +/-38 cent reflex wave (or scale by user's knob magnitude).
                float amp = MathF.Max(MathF.Abs(detuneTarget), 38f);
                detuneTarget = amp * (float)Math.Sin(2.0 * Math.PI * _reflexPhase);
            }
            detuneTarget = Math.Clamp(detuneTarget, -180f, 180f);
            float smoothDetune = _detuneSmoother.Next(detuneTarget);
            lastDetuneCents = smoothDetune;

            float ghostL = rawGhostL;
            float ghostR = rawGhostR;

            if (MathF.Abs(smoothDetune) >= 0.4f)
            {
                double ratioL = Math.Pow(2.0, smoothDetune / 1200.0);
                // In Chaos mode, slightly opposite detune in L vs R creates uncanny stereo chorus beat
                double ratioR = mode == CursedVocalMode.FullCursedChaos
                    ? Math.Pow(2.0, -smoothDetune * 0.65 / 1200.0)
                    : ratioL;

                double pLA = _pitchPhaseL;
                double pLB = pLA + 0.5;
                if (pLB >= 1.0) pLB -= 1.0;
                float sL = (float)Math.Sin(Math.PI * pLA);
                float wLA = sL * sL;
                float wLB = 1f - wLA;
                float dLA = Math.Clamp(MinPitchDelaySamples + (float)(pLA * pitchWinSamples), 1f, _pitchBufL.MaxDelaySamples);
                float dLB = Math.Clamp(MinPitchDelaySamples + (float)(pLB * pitchWinSamples), 1f, _pitchBufL.MaxDelaySamples);
                ghostL = _pitchBufL.Read(dLA) * wLA + _pitchBufL.Read(dLB) * wLB;

                if (mode == CursedVocalMode.FullCursedChaos)
                {
                    double pRA = _pitchPhaseR;
                    double pRB = pRA + 0.5;
                    if (pRB >= 1.0) pRB -= 1.0;
                    float sR = (float)Math.Sin(Math.PI * pRA);
                    float wRA = sR * sR;
                    float wRB = 1f - wRA;
                    float dRA = Math.Clamp(MinPitchDelaySamples + (float)(pRA * pitchWinSamples), 1f, _pitchBufR.MaxDelaySamples);
                    float dRB = Math.Clamp(MinPitchDelaySamples + (float)(pRB * pitchWinSamples), 1f, _pitchBufR.MaxDelaySamples);
                    ghostR = _pitchBufR.Read(dRA) * wRA + _pitchBufR.Read(dRB) * wRB;
                }
                else
                {
                    ghostR = _pitchBufR.Read(dLA) * wLA + _pitchBufR.Read(dLB) * wLB;
                }

                _pitchBufL.Write(rawGhostL);
                _pitchBufR.Write(rawGhostR);

                _pitchPhaseL += (1.0 - ratioL) / pitchWinSamples;
                _pitchPhaseL -= Math.Floor(_pitchPhaseL);
                if (mode == CursedVocalMode.FullCursedChaos)
                {
                    _pitchPhaseR += (1.0 - ratioR) / pitchWinSamples;
                    _pitchPhaseR -= Math.Floor(_pitchPhaseR);
                }
                else
                {
                    _pitchPhaseR = _pitchPhaseL;
                }
            }
            else
            {
                // Keep pitch ring buffers primed so engaging detune mid-phrase is seamless
                _pitchBufL.Write(rawGhostL);
                _pitchBufR.Write(rawGhostR);
            }

            // 5) Optional Stage-Monitor / Nasal Discord Echo Tone Coloration
            float tone = _toneSmoother.Next(toneTiltTarget);
            if (tone > 0.005f)
            {
                float bpL = _toneLpL.ProcessSample(_toneHpL.ProcessSample(ghostL)) * 1.18f;
                float bpR = _toneLpR.ProcessSample(_toneHpR.ProcessSample(ghostR)) * 1.18f;
                ghostL = ghostL * (1f - tone) + bpL * tone;
                ghostR = ghostR * (1f - tone) + bpR * tone;
            }

            // 6) Progressive Exposure Auto-Ramp + Curse CV modulation
            float rampScale = autoRampSec > 0.1f
                ? Math.Clamp(0.15f + 0.85f * (_streakSec / autoRampSec), 0.15f, 1f)
                : 1f;
            float targetMix = Math.Clamp(baseExposure * rampScale + curseCvVal * 0.55f, 0f, 1f);
            float mix = _mixSmoother.Next(targetMix);
            lastMix = mix;

            // Blend Dry voice & Delayed Ghost voice, then apply ear-safety ceiling
            float outL = inL * (1f - mix) + ghostL * mix;
            float outR = inR * (1f - mix) + ghostR * mix;

            // Ear-safe soft limiter scaled to user's Safety Ceiling (prevents sudden shout discomfort)
            float safeL = safetyCeilingLin * AudioConstants.SoftLimit(outL / MathF.Max(0.05f, safetyCeilingLin), 0.96f);
            float safeR = safetyCeilingLin * AudioConstants.SoftLimit(outR / MathF.Max(0.05f, safetyCeilingLin), 0.96f);
            float safeGhostL = safetyCeilingLin * AudioConstants.SoftLimit(ghostL / MathF.Max(0.05f, safetyCeilingLin), 0.96f);
            float safeGhostR = safetyCeilingLin * AudioConstants.SoftLimit(ghostR / MathF.Max(0.05f, safetyCeilingLin), 0.96f);

            mixL[i] = safeL;
            mixR[i] = safeR;
            ghostDstL[i] = safeGhostL;
            ghostDstR[i] = safeGhostR;
            envDst[i] = envNorm;
            immDst[i] = immunity;

            // Update Dry vs. Ghost collision timeline ring
            float gAbs = MathF.Max(MathF.Abs(ghostL), MathF.Abs(ghostR));
            _ghostEnv += (gAbs > _ghostEnv ? envAtk : envRel) * (gAbs - _ghostEnv);
            if (inAbs > _timelineDryPeak) _timelineDryPeak = inAbs;
            if (gAbs > _timelineGhostPeak) _timelineGhostPeak = gAbs;
            if (++_timelineSampleAccum >= timelineBinSamples)
            {
                int wIdx = Volatile.Read(ref _timelineWriteIdx);
                Volatile.Write(ref _dryTimeline[wIdx], Math.Clamp(_timelineDryPeak * 1.4f, 0f, 1f));
                Volatile.Write(ref _ghostTimeline[wIdx], Math.Clamp(_timelineGhostPeak * 1.4f, 0f, 1f));
                Volatile.Write(ref _timelineWriteIdx, (wIdx + 1) % TimelineBins);
                _timelineSampleAccum = 0;
                _timelineDryPeak = 0f;
                _timelineGhostPeak = 0f;
            }
        }

        Volatile.Write(ref _liveDelayMs, lastDelayMs);
        Volatile.Write(ref _liveDetuneCents, lastDetuneCents);
        Volatile.Write(ref _liveExposureMix, lastMix);
        Volatile.Write(ref _liveStreakSec, _streakSec);
        Volatile.Write(ref _liveImmunity, Math.Clamp(_streakSec / ImmunityFullStreakSeconds, 0f, 1f));
        Volatile.Write(ref _liveIsSinging, (_voiceEnv > 0.022f || _hangoverSec > 0f) ? 1 : 0);

        UpdateAudioMeters(outMix);
        UpdateCvMeter(immunityOut);
    }
}
