using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

/// <summary>
/// 4-Voice Polyphonic Karplus-Strong Waveguide Physical Modeling Plucked String / Acoustic Harp Synth.
/// Uses Cubic Hermite fractional delay lines with exact FIR low-pass phase-delay compensation
/// for musical tuning across 5+ octaves, pluck-position comb filtering, exact RT60 decay scaling,
/// and warm acoustic wood body resonance.
/// </summary>
public sealed class PluckedStringModule : ModuleBase
{
    public const int VoiceCount = 4;

    public const int InTrigger = 0;
    public const int InPitchCv = 1;
    public const int InVelocityCv = 2;
    public const int OutAudio = 0;

    public const int ParamTuneHz = 0;
    public const int ParamDecaySec = 1;
    public const int ParamDamping = 2;
    public const int ParamPluckPos = 3;
    public const int ParamHardness = 4;
    public const int ParamBodyRes = 5;
    public const int ParamStereoWidth = 6;
    public const int ParamLevel = 7;

    private sealed class StringVoice
    {
        public FractionalDelayLine DelayLine;
        public bool Active;
        public float FreqHz;
        public float DelaySamples;
        public float FeedbackGain;
        public float FirDamping;       // d in [0, 0.5] for y[n] = (1-d)*x[n] + d*x[n-1]
        public float PrevLoopSample;
        public float DcPrevIn;
        public float DcPrevOut;
        public float Pan;              // [-1, +1]
        public float LiveEnergy;
        public int SilentSamples;

        // Excitation burst state (filtered noise with pluck-position comb delay)
        public int BurstRemaining;
        public int BurstLength;
        public int CombDelaySamples;
        public float[] BurstScratch;
        public int BurstIndex;
        public float BurstLpState;
        public float BurstLpCoeff;
        public float Velocity;

        public StringVoice(int maxDelaySamples)
        {
            DelayLine = new FractionalDelayLine(maxDelaySamples);
            BurstScratch = new float[2048];
        }

        public void Resize(int maxDelaySamples)
        {
            DelayLine.Resize(maxDelaySamples);
            int neededScratch = Math.Max(2048, maxDelaySamples + 8);
            if (BurstScratch.Length < neededScratch)
            {
                BurstScratch = new float[neededScratch];
            }
        }

        public void Reset()
        {
            DelayLine.Clear();
            Active = false;
            PrevLoopSample = 0f;
            DcPrevIn = 0f;
            DcPrevOut = 0f;
            LiveEnergy = 0f;
            SilentSamples = 0;
            BurstRemaining = 0;
            BurstIndex = 0;
            BurstLpState = 0f;
        }
    }

    private readonly StringVoice[] _voices = new StringVoice[VoiceCount];
    private readonly float[] _liveVoiceLevels = new float[VoiceCount];
    private int _nextVoiceIndex;
    private bool _prevTrig;
    private int _manualPluckPending;
    private FastXorShiftRandom _rng;
    private TptSvfFilter _bodyResL;
    private TptSvfFilter _bodyResR;
    private float _livePitchHz = 261.63f;

    public override string TypeId => "plucked_string";
    public override string DisplayName => "Plucked String (K-S)";
    public override ModuleCategory Category => ModuleCategory.Input;

    public float LivePitchHz => Volatile.Read(ref _livePitchHz);

    public PluckedStringModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InTrigger, "Trig / Gate In", PortKind.Cv, PortDirection.Input, "Rising edge (>0.5 V) plucks the next polyphonic string voice"),
                new PortDescriptor(InPitchCv, "Pitch CV (1V/Oct)", PortKind.Cv, PortDirection.Input, "1V/Oct musical pitch relative to Base Pitch"),
                new PortDescriptor(InVelocityCv, "Velocity / Bright CV", PortKind.Cv, PortDirection.Input, "Modulates pluck loudness and pick brightness"),
            ],
            [
                new PortDescriptor(OutAudio, "Audio Out", PortKind.Audio, PortDirection.Output, "Stereo physical-modeled harp / plucked string output"),
            ],
            [
                new ParameterDescriptor(ParamTuneHz, "tune_hz", "Base Pitch", 55.0f, 880.0f, 261.63f, "Hz", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamDecaySec, "decay_sec", "Decay (RT60)", 0.20f, 8.0f, 2.4f, "s", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamDamping, "damping", "String Damping", 0.0f, 1.0f, 0.36f),
                new ParameterDescriptor(ParamPluckPos, "pluck_pos", "Pluck Position", 0.05f, 0.50f, 0.22f),
                new ParameterDescriptor(ParamHardness, "hardness", "Pick Hardness", 0.0f, 1.0f, 0.65f),
                new ParameterDescriptor(ParamBodyRes, "body_res", "Body Resonance", 0.0f, 1.0f, 0.30f),
                new ParameterDescriptor(ParamStereoWidth, "stereo_width", "Stereo Spread", 0.0f, 1.0f, 0.65f),
                new ParameterDescriptor(ParamLevel, "level", "Level", 0.0f, 1.0f, 0.78f),
            ])
    {
        _rng = new FastXorShiftRandom((uint)(0x6C078965u ^ (id * 1664525u)));
        int maxDelay = (int)Math.Ceiling(SampleRate / 28.0) + 16;
        for (int v = 0; v < VoiceCount; v++)
        {
            _voices[v] = new StringVoice(maxDelay);
        }

        Prepare(SampleRate, BlockSize);
        Reset();
    }

    public void TriggerManualPluck() => Interlocked.Exchange(ref _manualPluckPending, 1);

    public void CopyVoiceLevels(Span<float> dest)
    {
        int n = Math.Min(dest.Length, VoiceCount);
        for (int v = 0; v < n; v++)
        {
            dest[v] = Volatile.Read(ref _liveVoiceLevels[v]);
        }
    }

    public override void Prepare(int sampleRate, int blockSize)
    {
        base.Prepare(sampleRate, blockSize);
        int maxDelay = (int)Math.Ceiling(sampleRate / 28.0) + 16;
        for (int v = 0; v < VoiceCount; v++)
        {
            _voices[v].Resize(maxDelay);
        }

        _bodyResL.Configure(sampleRate, 215.0, 0.72);
        _bodyResR.Configure(sampleRate, 248.0, 0.70);
    }

    public override void Reset()
    {
        base.Reset();
        for (int v = 0; v < VoiceCount; v++)
        {
            _voices[v].Reset();
            Volatile.Write(ref _liveVoiceLevels[v], 0f);
        }

        _nextVoiceIndex = 0;
        _prevTrig = false;
        _bodyResL.Reset();
        _bodyResR.Reset();
        Volatile.Write(ref _livePitchHz, GetParameter(ParamTuneHz));
    }

    private void PluckVoice(
        int sampleRate,
        float freqHz,
        float decaySec,
        float damping,
        float pluckPos,
        float hardness,
        float velocity)
    {
        StringVoice voice = _voices[_nextVoiceIndex];
        int voiceSlot = _nextVoiceIndex;
        _nextVoiceIndex = (_nextVoiceIndex + 1) % VoiceCount;

        float clampedFreq = Math.Clamp(freqHz, 32.0f, sampleRate * 0.22f);
        // 2-point linear-phase FIR loop filter y[n] = (1-d)*x[n] + d*x[n-1] has exact group delay = d samples
        float firD = Math.Clamp(damping * 0.5f, 0.0f, 0.5f);
        float rawPeriod = sampleRate / clampedFreq;
        float exactDelay = Math.Clamp(rawPeriod - firD, 2.0f, voice.DelayLine.MaxDelaySamples - 2.0f);

        // Exact RT60 (-60 dB = 10^-3) per-period feedback gain so high and low notes decay identically in seconds
        double periodsForRt60 = Math.Max(1.0, decaySec * clampedFreq);
        float fbGain = (float)Math.Clamp(Math.Pow(10.0, -3.0 / periodsForRt60), 0.75, 0.9997);

        voice.DelayLine.Clear();
        voice.Active = true;
        voice.FreqHz = clampedFreq;
        voice.DelaySamples = exactDelay;
        voice.FeedbackGain = fbGain;
        voice.FirDamping = firD;
        voice.PrevLoopSample = 0f;
        voice.DcPrevIn = 0f;
        voice.DcPrevOut = 0f;
        voice.SilentSamples = 0;
        voice.Velocity = Math.Clamp(velocity, 0.15f, 1.5f);

        // Spread voices smoothly left-to-right across the harp soundboard
        float[] voicePans = [-0.75f, 0.75f, -0.30f, 0.30f];
        voice.Pan = voicePans[voiceSlot % voicePans.Length];

        // Excitation burst length = 1 string period; filtered by pick hardness & pluck-position comb
        int periodInt = Math.Clamp((int)MathF.Round(rawPeriod), 8, voice.BurstScratch.Length - 1);
        voice.BurstLength = periodInt;
        voice.BurstRemaining = periodInt;
        voice.BurstIndex = 0;
        voice.CombDelaySamples = Math.Clamp((int)MathF.Round(pluckPos * periodInt), 1, Math.Max(1, periodInt - 1));
        voice.BurstLpState = 0f;

        float effHardness = Math.Clamp(hardness * (0.65f + 0.35f * voice.Velocity), 0.05f, 1.0f);
        float excCutoffHz = 600.0f * MathF.Pow(24.0f, effHardness); // 600 Hz (soft thumb) -> 14.4 kHz (bright pick)
        voice.BurstLpCoeff = 1.0f - MathF.Exp(-2.0f * MathF.PI * Math.Min(excCutoffHz, sampleRate * 0.44f) / sampleRate);

        Volatile.Write(ref _livePitchHz, clampedFreq);
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer output = ctx.GetAudioOut(OutAudio);
        float baseTune = GetParameter(ParamTuneHz);
        float decaySec = Math.Clamp(GetParameter(ParamDecaySec), 0.2f, 8.0f);
        float damping = Math.Clamp(GetParameter(ParamDamping), 0.0f, 1.0f);
        float pluckPos = Math.Clamp(GetParameter(ParamPluckPos), 0.05f, 0.50f);
        float hardness = Math.Clamp(GetParameter(ParamHardness), 0.0f, 1.0f);
        float bodyRes = Math.Clamp(GetParameter(ParamBodyRes), 0.0f, 1.0f);
        float stereoWidth = Math.Clamp(GetParameter(ParamStereoWidth), 0.0f, 1.0f);
        float level = Math.Clamp(GetParameter(ParamLevel), 0.0f, 1.0f);

        float[]? trigIn = ctx.IsInputConnected(InTrigger) ? ctx.GetCvIn(InTrigger).Values : null;
        float[]? pitchCv = ctx.IsInputConnected(InPitchCv) ? ctx.GetCvIn(InPitchCv).Values : null;
        float[]? velCv = ctx.IsInputConnected(InVelocityCv) ? ctx.GetCvIn(InVelocityCv).Values : null;

        bool manualPluck = Interlocked.Exchange(ref _manualPluckPending, 0) != 0;
        float[] outL = output.Left;
        float[] outR = output.Right;

        // Gentle DC blocker pole (~20 Hz) keeps waveguide loop centered
        float dcR = 1.0f - (2.0f * MathF.PI * 18.0f / ctx.SampleRate);

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            bool trigHigh = trigIn is not null && trigIn[i] >= 0.5f;
            bool fire = (trigHigh && !_prevTrig) || (i == 0 && manualPluck);
            _prevTrig = trigHigh;

            if (fire)
            {
                float pitchMul = pitchCv is not null ? MathF.Pow(2.0f, Math.Clamp(pitchCv[i], -4f, 4f)) : 1.0f;
                float vel = velCv is not null ? Math.Clamp(velCv[i], 0.2f, 1.5f) : 1.0f;
                PluckVoice(ctx.SampleRate, baseTune * pitchMul, decaySec, damping, pluckPos, hardness, vel);
            }

            float mixL = 0f;
            float mixR = 0f;

            for (int v = 0; v < VoiceCount; v++)
            {
                StringVoice voice = _voices[v];
                if (!voice.Active) continue;

                // Read waveguide return sample
                float delayed = voice.DelayLine.Read(voice.DelaySamples);

                // Linear-phase 2-point string damping filter
                float filtered = (1.0f - voice.FirDamping) * delayed + voice.FirDamping * voice.PrevLoopSample;
                voice.PrevLoopSample = delayed;

                // DC blocker inside feedback path
                float dcOut = filtered - voice.DcPrevIn + dcR * voice.DcPrevOut;
                voice.DcPrevIn = filtered;
                voice.DcPrevOut = dcOut;

                // Excitation noise burst (low-passed with loudness compensation + pluck-position comb subtraction)
                float exc = 0f;
                if (voice.BurstRemaining > 0)
                {
                    float white = _rng.NextBipolar();
                    voice.BurstLpState += voice.BurstLpCoeff * (white - voice.BurstLpState);
                    float rawExc = voice.BurstLpState;
                    int bi = voice.BurstIndex;
                    voice.BurstScratch[bi] = rawExc;
                    float combDelayed = bi >= voice.CombDelaySamples ? voice.BurstScratch[bi - voice.CombDelaySamples] : 0f;
                    // Raised-cosine burst taper removes harsh click; 1/sqrt(lpCoeff) keeps soft thumb plucks as full as hard picks
                    float env = MathF.Sin(MathF.PI * (bi + 0.5f) / voice.BurstLength);
                    float lpComp = Math.Min(3.5f, 1.35f / MathF.Sqrt(Math.Max(0.06f, voice.BurstLpCoeff)));
                    exc = AudioConstants.SoftLimit((rawExc - combDelayed) * env * voice.Velocity * lpComp, 0.95f);
                    voice.BurstIndex = bi + 1;
                    voice.BurstRemaining--;
                }

                float nextSample = dcOut * voice.FeedbackGain + exc;
                if (MathF.Abs(nextSample) > 1.8f)
                {
                    nextSample = AudioConstants.SoftLimitCeiling(nextSample, 3.0f, 1.8f);
                }

                voice.DelayLine.Write(nextSample);

                // Stereo placement across soundboard
                float pan = voice.Pan * stereoWidth;
                float angle = (pan + 1.0f) * 0.25f * MathF.PI;
                mixL += nextSample * MathF.Cos(angle) * 1.15f;
                mixR += nextSample * MathF.Sin(angle) * 1.15f;

                float absS = MathF.Abs(nextSample);
                voice.LiveEnergy = MathF.Max(absS, voice.LiveEnergy * 0.9992f);
                if (voice.BurstRemaining == 0 && absS < 1e-5f)
                {
                    voice.SilentSamples++;
                    if (voice.SilentSamples > 2048)
                    {
                        voice.Active = false;
                        voice.LiveEnergy = 0f;
                    }
                }
                else
                {
                    voice.SilentSamples = 0;
                }
            }

            // Optional warm acoustic wooden soundboard body resonance
            if (bodyRes > 0.005f)
            {
                _bodyResL.ProcessSample(mixL, out _, out float bpL, out _, out _);
                _bodyResR.ProcessSample(mixR, out _, out float bpR, out _, out _);
                mixL += bpL * bodyRes * 0.22f;
                mixR += bpR * bodyRes * 0.22f;
            }

            outL[i] = AudioConstants.SoftLimit(mixL * level, 0.96f);
            outR[i] = AudioConstants.SoftLimit(mixR * level, 0.96f);
        }

        for (int v = 0; v < VoiceCount; v++)
        {
            Volatile.Write(ref _liveVoiceLevels[v], Math.Clamp(_voices[v].LiveEnergy * 1.5f, 0f, 1f));
        }

        UpdateAudioMeters(output);
    }
}
