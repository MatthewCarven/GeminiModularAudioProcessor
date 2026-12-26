using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

/// <summary>
/// Real-Time Audio-to-Clock &amp; Multi-Band Transient Beat Extractor.
/// Feeds any song, drum loop, or live Mic/System Input into 3 Cytomic TPT SVF bands (Kick &lt;150 Hz,
/// Snare 200-2500 Hz, Hi-Hat &gt;4500 Hz) with adaptive dual-envelope flux onset detection and a
/// median-filtered IOI + Phase-Locked Loop (PLL) tempo tracker, outputting locked Beat/Sub Clocks
/// and isolated Kick / Snare / Hat trigger pulses!
/// Zero allocations and zero locks on the real-time audio thread.
/// </summary>
public sealed class AudioToClockModule : ModuleBase
{
    public const int InAudio = 0;

    public const int OutBeatClock = 0;
    public const int OutSubClock = 1;
    public const int OutKickTrig = 2;
    public const int OutSnareTrig = 3;
    public const int OutHatTrig = 4;
    public const int OutOnsetEnv = 5;

    public const int ParamSensitivity = 0;
    public const int ParamKickThresh = 1;
    public const int ParamSnareThresh = 2;
    public const int ParamHatThresh = 3;
    public const int ParamSubMult = 4;
    public const int ParamMinRetrigMs = 5;

    public static readonly string[] SubMultLabels = ["x1 (Quarter)", "x2 (8th)", "x4 (16th)"];

    private const int IoiHistorySize = 8;

    private TptSvfFilter _lowSvf;
    private TptSvfFilter _midSvf;
    private TptSvfFilter _highSvf;

    private BandDetector _kickDet;
    private BandDetector _snareDet;
    private BandDetector _hatDet;
    private float _fullEnv;

    // Inter-onset interval (IOI) history + PLL phase-locked beat clock
    private readonly double[] _ioiHistory = new double[IoiHistorySize];
    private readonly double[] _ioiScratch = new double[IoiHistorySize];
    private int _ioiWriteIdx;
    private int _ioiCount;
    private long _sampleCounter;
    private long _lastBeatOnsetSample = -1;
    private double _trackedBpm = 120.0;
    private double _beatPhase; // 0..1 per quarter-note beat
    private int _isTempoLocked;

    private float _ledBeat;
    private float _ledKick;
    private float _ledSnare;
    private float _ledHat;
    private float _liveKickEnergy;
    private float _liveSnareEnergy;
    private float _liveHatEnergy;
    private float _liveTrackedBpm = 120f;

    public override string TypeId => "audio_to_clock";
    public override string DisplayName => "Audio-to-Clock & Triggers";
    public override ModuleCategory Category => ModuleCategory.Cv;

    public float LiveTrackedBpm => Volatile.Read(ref _liveTrackedBpm);
    public bool IsTempoLocked => Volatile.Read(ref _isTempoLocked) != 0;
    public float LedBeat => Volatile.Read(ref _ledBeat);
    public float LedKick => Volatile.Read(ref _ledKick);
    public float LedSnare => Volatile.Read(ref _ledSnare);
    public float LedHat => Volatile.Read(ref _ledHat);
    public float LiveKickEnergy => Volatile.Read(ref _liveKickEnergy);
    public float LiveSnareEnergy => Volatile.Read(ref _liveSnareEnergy);
    public float LiveHatEnergy => Volatile.Read(ref _liveHatEnergy);

    public AudioToClockModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InAudio, "Audio In", PortKind.Audio, PortDirection.Input, "Music, drum loop, or live mic/system audio to track"),
            ],
            [
                new PortDescriptor(OutBeatClock, "Beat Clock", PortKind.Cv, PortDirection.Output, "PLL phase-locked quarter-note beat clock pulse"),
                new PortDescriptor(OutSubClock, "Sub Clock", PortKind.Cv, PortDirection.Output, "Phase-locked x1 / x2 (8th) / x4 (16th) clock pulse"),
                new PortDescriptor(OutKickTrig, "Kick Trig", PortKind.Cv, PortDirection.Output, "Low-band (<150 Hz) kick/bass transient trigger (5 ms)"),
                new PortDescriptor(OutSnareTrig, "Snare Trig", PortKind.Cv, PortDirection.Output, "Mid-band (200-2500 Hz) snare/clap transient trigger (5 ms)"),
                new PortDescriptor(OutHatTrig, "Hat Trig", PortKind.Cv, PortDirection.Output, "High-band (>4.5 kHz) hi-hat/cymbal transient trigger (5 ms)"),
                new PortDescriptor(OutOnsetEnv, "Transient Env", PortKind.Cv, PortDirection.Output, "Punchy full-band onset envelope CV (0..1 V)"),
            ],
            [
                new ParameterDescriptor(ParamSensitivity, "sensitivity", "Sensitivity", 0.10f, 1.0f, 0.55f),
                new ParameterDescriptor(ParamKickThresh, "kick_thresh", "Kick Thresh", 0.05f, 1.0f, 0.30f),
                new ParameterDescriptor(ParamSnareThresh, "snare_thresh", "Snare Thresh", 0.05f, 1.0f, 0.32f),
                new ParameterDescriptor(ParamHatThresh, "hat_thresh", "Hat Thresh", 0.05f, 1.0f, 0.28f),
                new ParameterDescriptor(ParamSubMult, "sub_mult", "Sub Clock", 0f, 2f, 1f, "", ParameterScale.Enum, SubMultLabels),
                new ParameterDescriptor(ParamMinRetrigMs, "min_retrig_ms", "Min Retrig", 30f, 250f, 80f, "ms"),
            ])
    {
        Prepare(SampleRate, BlockSize);
        Reset();
    }

    public override void Prepare(int sampleRate, int blockSize)
    {
        base.Prepare(sampleRate, blockSize);
        _lowSvf.Configure(sampleRate, 145.0, 0.25);
        _midSvf.Configure(sampleRate, 950.0, 0.45);
        _highSvf.Configure(sampleRate, 4800.0, 0.25);
    }

    public override void Reset()
    {
        base.Reset();
        _lowSvf.Reset();
        _midSvf.Reset();
        _highSvf.Reset();
        _kickDet = default;
        _snareDet = default;
        _hatDet = default;
        _fullEnv = 0f;
        Array.Clear(_ioiHistory);
        _ioiWriteIdx = 0;
        _ioiCount = 0;
        _sampleCounter = 0;
        _lastBeatOnsetSample = -1;
        _trackedBpm = 120.0;
        _beatPhase = 0.0;
        Volatile.Write(ref _isTempoLocked, 0);
        Volatile.Write(ref _liveTrackedBpm, 120f);
        Volatile.Write(ref _ledBeat, 0f);
        Volatile.Write(ref _ledKick, 0f);
        Volatile.Write(ref _ledSnare, 0f);
        Volatile.Write(ref _ledHat, 0f);
        Volatile.Write(ref _liveKickEnergy, 0f);
        Volatile.Write(ref _liveSnareEnergy, 0f);
        Volatile.Write(ref _liveHatEnergy, 0f);
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer input = ctx.GetAudioIn(InAudio);
        float[] srcL = input.Left;
        float[] srcR = input.Right;

        float[] outBeat = ctx.GetCvOut(OutBeatClock).Values;
        float[] outSub = ctx.GetCvOut(OutSubClock).Values;
        float[] outKick = ctx.GetCvOut(OutKickTrig).Values;
        float[] outSnare = ctx.GetCvOut(OutSnareTrig).Values;
        float[] outHat = ctx.GetCvOut(OutHatTrig).Values;
        float[] outEnv = ctx.GetCvOut(OutOnsetEnv).Values;

        float sens = Math.Clamp(GetParameter(ParamSensitivity), 0.10f, 1.0f);
        float kickThresh = Math.Clamp(GetParameter(ParamKickThresh), 0.05f, 1.0f);
        float snareThresh = Math.Clamp(GetParameter(ParamSnareThresh), 0.05f, 1.0f);
        float hatThresh = Math.Clamp(GetParameter(ParamHatThresh), 0.05f, 1.0f);
        int subMultIdx = Math.Clamp((int)MathF.Round(GetParameter(ParamSubMult)), 0, 2);
        int subMult = subMultIdx switch { 0 => 1, 1 => 2, _ => 4 };
        float minRetrigMs = Math.Clamp(GetParameter(ParamMinRetrigMs), 30f, 250f);

        // Adaptive envelope coefficients
        float sr = ctx.SampleRate;
        float fastAtk = 1f - MathF.Exp(-1f / (0.0012f * sr));
        float fastRel = 1f - MathF.Exp(-1f / (0.014f * sr));
        float slowCoeff = 1f - MathF.Exp(-1f / (0.140f * sr));
        float fullRel = 1f - MathF.Exp(-1f / (0.065f * sr));

        int kickLockout = Math.Max(64, (int)(minRetrigMs * 0.001f * sr));
        int snareLockout = Math.Max(64, (int)(minRetrigMs * 0.85f * 0.001f * sr));
        int hatLockout = Math.Max(48, (int)(minRetrigMs * 0.50f * 0.001f * sr));
        int pulseSamples = Math.Max(4, (int)(0.005f * sr));

        // Sensitivity scales threshold inversely: high sensitivity -> lower absolute flux floor & smaller adaptive ratio
        float sensScale = MathF.Pow(1.8f, 0.55f - sens);
        float kickFloor = kickThresh * 0.22f * sensScale;
        float snareFloor = snareThresh * 0.18f * sensScale;
        float hatFloor = hatThresh * 0.14f * sensScale;
        float fluxRatio = 1.35f + (1.0f - sens) * 1.15f;

        double invSr = 1.0 / sr;
        float maxBeat = 0f, maxKick = 0f, maxSnare = 0f, maxHat = 0f;
        float maxKickE = 0f, maxSnareE = 0f, maxHatE = 0f;

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            float mono = 0.5f * (srcL[i] + srcR[i]);

            _lowSvf.ProcessSample(mono, out float lowLp, out _, out _, out _);
            _midSvf.ProcessSample(mono, out _, out float midBp, out _, out _);
            _highSvf.ProcessSample(mono, out _, out _, out float highHp, out _);

            bool kickFired = StepBand(ref _kickDet, MathF.Abs(lowLp), fastAtk, fastRel, slowCoeff, kickFloor, fluxRatio, kickLockout, pulseSamples, out float kTrig, out float kE);
            bool snareFired = StepBand(ref _snareDet, MathF.Abs(midBp), fastAtk, fastRel, slowCoeff, snareFloor, fluxRatio, snareLockout, pulseSamples, out float sTrig, out float sE);
            bool hatFired = StepBand(ref _hatDet, MathF.Abs(highHp), fastAtk, fastRel, slowCoeff, hatFloor, fluxRatio, hatLockout, pulseSamples, out float hTrig, out float hE);

            float absMono = MathF.Abs(mono);
            _fullEnv += (absMono > _fullEnv ? fastAtk : fullRel) * (absMono - _fullEnv);

            // Feed strong Kick or Snare hits into the IOI + PLL tempo tracker
            if (kickFired || snareFired)
            {
                RegisterBeatOnset(_sampleCounter, sr, strongDownbeat: kickFired);
            }

            // Advance PLL beat clock phase
            double beatsPerSec = _trackedBpm / 60.0;
            _beatPhase += beatsPerSec * invSr;
            if (_beatPhase >= 1.0)
            {
                _beatPhase -= Math.Floor(_beatPhase);
            }

            // Unlock indicator gently if no beat onsets for > 3.5 seconds
            if (_lastBeatOnsetSample >= 0 && (_sampleCounter - _lastBeatOnsetSample) > (long)(sr * 3.5))
            {
                Volatile.Write(ref _isTempoLocked, 0);
            }

            float beatPulse = _beatPhase < 0.25 ? 1f : 0f;
            double subPhase = (_beatPhase * subMult) % 1.0;
            float subPulse = subPhase < 0.35 ? 1f : 0f;

            outBeat[i] = beatPulse;
            outSub[i] = subPulse;
            outKick[i] = kTrig;
            outSnare[i] = sTrig;
            outHat[i] = hTrig;
            outEnv[i] = Math.Clamp(_fullEnv * 1.8f, 0f, 1f);

            if (beatPulse > maxBeat) maxBeat = beatPulse;
            if (kTrig > maxKick) maxKick = kTrig;
            if (sTrig > maxSnare) maxSnare = sTrig;
            if (hTrig > maxHat) maxHat = hTrig;
            if (kE > maxKickE) maxKickE = kE;
            if (sE > maxSnareE) maxSnareE = sE;
            if (hE > maxHatE) maxHatE = hE;

            _sampleCounter++;
        }

        Volatile.Write(ref _liveTrackedBpm, (float)_trackedBpm);
        Volatile.Write(ref _ledBeat, MathF.Max(maxBeat, Volatile.Read(ref _ledBeat) * 0.80f));
        Volatile.Write(ref _ledKick, MathF.Max(maxKick, Volatile.Read(ref _ledKick) * 0.72f));
        Volatile.Write(ref _ledSnare, MathF.Max(maxSnare, Volatile.Read(ref _ledSnare) * 0.72f));
        Volatile.Write(ref _ledHat, MathF.Max(maxHat, Volatile.Read(ref _ledHat) * 0.72f));
        Volatile.Write(ref _liveKickEnergy, MathF.Max(maxKickE, Volatile.Read(ref _liveKickEnergy) * 0.85f));
        Volatile.Write(ref _liveSnareEnergy, MathF.Max(maxSnareE, Volatile.Read(ref _liveSnareEnergy) * 0.85f));
        Volatile.Write(ref _liveHatEnergy, MathF.Max(maxHatE, Volatile.Read(ref _liveHatEnergy) * 0.85f));
        UpdateAudioMeters(input);
        UpdateCvMeter(ctx.GetCvOut(OutOnsetEnv));
    }

    private void RegisterBeatOnset(long currentSample, float sampleRate, bool strongDownbeat)
    {
        if (_lastBeatOnsetSample >= 0)
        {
            double deltaSec = (currentSample - _lastBeatOnsetSample) / (double)sampleRate;
            // Accept musical intervals between 0.16s and 1.6s and fold into preferred 75..175 BPM octave
            if (deltaSec >= 0.16 && deltaSec <= 1.60)
            {
                double rawBpm = 60.0 / deltaSec;
                while (rawBpm < 75.0) rawBpm *= 2.0;
                while (rawBpm > 175.0) rawBpm *= 0.5;

                _ioiHistory[_ioiWriteIdx] = rawBpm;
                _ioiWriteIdx = (_ioiWriteIdx + 1) % IoiHistorySize;
                if (_ioiCount < IoiHistorySize) _ioiCount++;

                if (_ioiCount >= 2)
                {
                    double medianBpm = ComputeMedianBpm();
                    // Smoothly converge tracked BPM toward median IOI
                    _trackedBpm += 0.35 * (medianBpm - _trackedBpm);
                    Volatile.Write(ref _isTempoLocked, 1);
                }
            }
        }

        _lastBeatOnsetSample = currentSample;

        // Gentle PLL phase alignment on strong kick downbeats: pull phase error toward 0 (wrapping at ±0.5)
        if (strongDownbeat)
        {
            double err = _beatPhase > 0.5 ? (_beatPhase - 1.0) : _beatPhase;
            if (Math.Abs(err) < 0.28)
            {
                _beatPhase -= err * 0.45;
                if (_beatPhase < 0.0) _beatPhase += 1.0;
                if (_beatPhase >= 1.0) _beatPhase -= 1.0;
            }
        }
    }

    private double ComputeMedianBpm()
    {
        int n = _ioiCount;
        for (int i = 0; i < n; i++) _ioiScratch[i] = _ioiHistory[i];

        // Insertion sort on <= 8 items (zero alloc)
        for (int i = 1; i < n; i++)
        {
            double key = _ioiScratch[i];
            int j = i - 1;
            while (j >= 0 && _ioiScratch[j] > key)
            {
                _ioiScratch[j + 1] = _ioiScratch[j];
                j--;
            }
            _ioiScratch[j + 1] = key;
        }

        return (n & 1) == 1
            ? _ioiScratch[n / 2]
            : 0.5 * (_ioiScratch[n / 2 - 1] + _ioiScratch[n / 2]);
    }

    private static bool StepBand(
        ref BandDetector det,
        float rectSample,
        float fastAtk,
        float fastRel,
        float slowCoeff,
        float absFloor,
        float fluxRatio,
        int lockoutSamples,
        int pulseSamples,
        out float trigOut,
        out float energyOut)
    {
        det.FastEnv += (rectSample > det.FastEnv ? fastAtk : fastRel) * (rectSample - det.FastEnv);
        det.SlowEnv += slowCoeff * (rectSample - det.SlowEnv);

        bool fired = false;
        if (det.LockoutRemaining > 0)
        {
            det.LockoutRemaining--;
        }
        else if (det.FastEnv > absFloor && det.FastEnv > det.SlowEnv * fluxRatio && det.FastEnv > det.PrevFastEnv)
        {
            det.PulseRemaining = pulseSamples;
            det.LockoutRemaining = lockoutSamples;
            fired = true;
        }

        det.PrevFastEnv = det.FastEnv;
        energyOut = Math.Clamp(det.FastEnv * 2.5f, 0f, 1f);

        if (det.PulseRemaining > 0)
        {
            trigOut = 1f;
            det.PulseRemaining--;
        }
        else
        {
            trigOut = 0f;
        }
        return fired;
    }

    private struct BandDetector
    {
        public float FastEnv;
        public float SlowEnv;
        public float PrevFastEnv;
        public int PulseRemaining;
        public int LockoutRemaining;
    }
}
