using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

/// <summary>
/// Analog Reel-to-Reel Tape Machine with Wow &amp; Flutter, Magnetic Bias Saturation, Head Bump,
/// Oxide HF Roll-Off, Vintage Tape Hiss, and Momentum-Driven <c>Tape Stop CV</c> that cuts power
/// to the capstan motor so the heavy NAB reels smoothly wind down to a dead 0 Hz halt and spin back up!
/// </summary>
public sealed class TapeMachineModule : ModuleBase
{
    public const int InAudio = 0;
    public const int InTapeStopCv = 1;
    public const int InWowCv = 2;
    public const int OutAudio = 0;
    public const int OutSpeedCv = 1;

    public const int ParamDrive = 0;
    public const int ParamWow = 1;
    public const int ParamFlutter = 2;
    public const int ParamHeadBumpDb = 3;
    public const int ParamToneHz = 4;
    public const int ParamHiss = 5;
    public const int ParamStopTimeMs = 6;
    public const int ParamStartTimeMs = 7;
    public const int ParamTapeStopLatch = 8;

    private const float MaxTapeBufferSec = 5.0f;
    private const float BaseWowDelayMs = 14.0f;

    private readonly FractionalDelayLine _tapeL;
    private readonly FractionalDelayLine _tapeR;

    // Analog warmth filters (Head Bump + Magnetic Speed-Dependent Oxide LPF)
    private BiquadFilter _headBumpL, _headBumpR;
    private TptSvfFilter _oxideLpL, _oxideLpR;
    private PinkNoiseFilter _hissPinkL, _hissPinkR;
    private FastXorShiftRandom _rng;
    private float _cachedBumpDb = float.NaN;

    // Wow & Flutter modulation oscillators
    private double _wowPhase;
    private double _flutterPhase;
    private double _driftPhase;

    // Rotational flywheel motor & seamless catch-up crossfade state
    private double _motorSpeed = 1.0;        // 1.0 = full 15 ips, 0.0 = dead stop
    private double _tapeDelaySamples;        // Current read head distance behind live write head
    private double _reelAngleRad;            // Visual spool rotation angle [0..2*pi)
    private bool _catchingUp;
    private double _catchUpAlpha;            // 0 -> 1 smooth crossfade back to low-latency live head
    private double _catchUpOldDelay;

    private volatile bool _manualStopHeld;
    private float _liveMotorSpeed = 1.0f;
    private float _liveReelAngle;
    private int _livePowerCut;

    public override string TypeId => "tape_machine";
    public override string DisplayName => "Reel-to-Reel Tape Deck";
    public override ModuleCategory Category => ModuleCategory.Effect;
    public override bool SupportsBypass => true;

    public bool ManualStopHeld
    {
        get => _manualStopHeld;
        set => _manualStopHeld = value;
    }

    public float LiveMotorSpeed => Volatile.Read(ref _liveMotorSpeed);
    public float LiveReelAngle => Volatile.Read(ref _liveReelAngle);
    public bool LivePowerCut => Volatile.Read(ref _livePowerCut) != 0;

    public TapeMachineModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InAudio, "Audio In", PortKind.Audio, PortDirection.Input, "Stereo audio fed onto magnetic tape"),
                new PortDescriptor(InTapeStopCv, "Tape Stop CV", PortKind.Cv, PortDirection.Input, "When >= 0.5 V, cuts motor power so the deck winds down with momentum!"),
                new PortDescriptor(InWowCv, "Wow / Pitch CV", PortKind.Cv, PortDirection.Input, "External tape capstan speed wobble / warble CV"),
            ],
            [
                new PortDescriptor(OutAudio, "Audio Out", PortKind.Audio, PortDirection.Output, "Warm reel-to-reel tape output"),
                new PortDescriptor(OutSpeedCv, "Motor Speed CV", PortKind.Cv, PortDirection.Output, "Live reel motor speed CV (1.0 V = full 15 ips, 0.0 V = stopped)"),
            ],
            [
                new ParameterDescriptor(ParamDrive, "drive", "Tape Saturation", 0.0f, 1.0f, 0.35f),
                new ParameterDescriptor(ParamWow, "wow", "Wow (Slow Drift)", 0.0f, 1.0f, 0.25f),
                new ParameterDescriptor(ParamFlutter, "flutter", "Flutter (Fast)", 0.0f, 1.0f, 0.18f),
                new ParameterDescriptor(ParamHeadBumpDb, "head_bump_db", "Head Bump (75Hz)", 0.0f, 6.0f, 2.2f, "dB"),
                new ParameterDescriptor(ParamToneHz, "tone_hz", "Oxide HF Tone", 2500.0f, 18000.0f, 12500.0f, "Hz", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamHiss, "hiss", "Tape Hiss", 0.0f, 1.0f, 0.08f),
                new ParameterDescriptor(ParamStopTimeMs, "stop_time_ms", "Brake Wind-Down", 80.0f, 3500.0f, 900.0f, "ms", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamStartTimeMs, "start_time_ms", "Motor Spin-Up", 60.0f, 2000.0f, 480.0f, "ms", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamTapeStopLatch, "tape_stop", "Power Cut (Latch)", 0.0f, 1.0f, 0.0f, "", ParameterScale.Bool),
            ])
    {
        _rng = new FastXorShiftRandom((uint)(0x7A9E5709u ^ (id * 2654435761u)));
        int cap = (int)Math.Ceiling(SampleRate * MaxTapeBufferSec);
        _tapeL = new FractionalDelayLine(cap);
        _tapeR = new FractionalDelayLine(cap);
        Prepare(SampleRate, BlockSize);
        Reset();
    }

    public override void Prepare(int sampleRate, int blockSize)
    {
        base.Prepare(sampleRate, blockSize);
        int cap = (int)Math.Ceiling(sampleRate * MaxTapeBufferSec);
        _tapeL.Resize(cap);
        _tapeR.Resize(cap);
        _cachedBumpDb = float.NaN;
    }

    public override void Reset()
    {
        base.Reset();
        _tapeL.Clear();
        _tapeR.Clear();
        _headBumpL.ResetState(); _headBumpR.ResetState();
        _oxideLpL.Reset(); _oxideLpR.Reset();
        _hissPinkL.Reset(); _hissPinkR.Reset();
        _cachedBumpDb = float.NaN;
        _wowPhase = 0.0;
        _flutterPhase = 0.0;
        _driftPhase = 0.0;
        _motorSpeed = 1.0;
        _tapeDelaySamples = BaseWowDelayMs * 0.001 * SampleRate;
        _reelAngleRad = 0.0;
        _catchingUp = false;
        _catchUpAlpha = 0.0;
        Volatile.Write(ref _liveMotorSpeed, 1.0f);
        Volatile.Write(ref _liveReelAngle, 0f);
        Volatile.Write(ref _livePowerCut, 0);
    }

    private static float ApplyMagneticSaturation(float x, float drive)
    {
        if (drive <= 0.005f) return x;
        float preGain = 1.0f + drive * 3.2f;
        float bias = drive * 0.14f;
        float sat = (MathF.Tanh(x * preGain + bias) - MathF.Tanh(bias)) / MathF.Tanh(preGain);
        return x * (1f - drive * 0.35f) + sat * (drive * 0.35f + 0.65f);
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer input = ctx.GetAudioIn(InAudio);
        AudioBuffer output = ctx.GetAudioOut(OutAudio);
        float[] speedCvOut = ctx.GetCvOut(OutSpeedCv).Values;

        float drive = Math.Clamp(GetParameter(ParamDrive), 0f, 1f);
        float wowAmt = Math.Clamp(GetParameter(ParamWow), 0f, 1f);
        float flutterAmt = Math.Clamp(GetParameter(ParamFlutter), 0f, 1f);
        float bumpDb = Math.Clamp(GetParameter(ParamHeadBumpDb), 0f, 6f);
        float toneHz = Math.Clamp(GetParameter(ParamToneHz), 2500f, 18000f);
        float hissAmt = Math.Clamp(GetParameter(ParamHiss), 0f, 1f);
        float stopTimeSec = Math.Clamp(GetParameter(ParamStopTimeMs), 80f, 3500f) * 0.001f;
        float startTimeSec = Math.Clamp(GetParameter(ParamStartTimeMs), 60f, 2000f) * 0.001f;
        bool latchStop = GetParameter(ParamTapeStopLatch) >= 0.5f;
        bool manualHold = _manualStopHeld;

        if (float.IsNaN(_cachedBumpDb) || MathF.Abs(bumpDb - _cachedBumpDb) > 0.05f)
        {
            _headBumpL.Configure(BiquadFilterType.Peaking, ctx.SampleRate, 76.0, 0.95, bumpDb);
            _headBumpR.Configure(BiquadFilterType.Peaking, ctx.SampleRate, 76.0, 0.95, bumpDb);
            _cachedBumpDb = bumpDb;
        }

        float[]? stopCv = ctx.IsInputConnected(InTapeStopCv) ? ctx.GetCvIn(InTapeStopCv).Values : null;
        float[]? wowCv = ctx.IsInputConnected(InWowCv) ? ctx.GetCvIn(InWowCv).Values : null;

        float[] srcL = input.Left, srcR = input.Right;
        float[] dstL = output.Left, dstR = output.Right;

        double sr = ctx.SampleRate;
        double invSr = 1.0 / sr;
        double baseDelaySamples = BaseWowDelayMs * 0.001 * sr;
        double maxDelaySamples = _tapeL.MaxDelaySamples - 16.0;
        double catchUpStep = 1.0 / Math.Max(1.0, sr * 0.12); // 120 ms click-free return to live low-latency head
        const double twoPi = 2.0 * Math.PI;
        bool lastPowerCut = false;

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            bool powerCut = latchStop || manualHold || (stopCv is not null && stopCv[i] >= 0.5f);
            lastPowerCut = powerCut;

            // 1. Write saturated + head-bumped audio continuously onto moving magnetic tape loop
            float recL = _headBumpL.ProcessSample(ApplyMagneticSaturation(srcL[i], drive));
            float recR = _headBumpR.ProcessSample(ApplyMagneticSaturation(srcR[i], drive));
            if (hissAmt > 0.001f)
            {
                float hissGain = hissAmt * 0.018f;
                recL += _hissPinkL.Process(_rng.NextBipolar()) * hissGain;
                recR += _hissPinkR.Process(_rng.NextBipolar()) * hissGain;
            }

            // 2. Flywheel Rotational Momentum Physics for Tape Stop & Motor Spin-Up!
            double prevSpeed = _motorSpeed;
            if (powerCut)
            {
                // Cancel any active catch-up crossfade if power cuts again mid-recovery
                if (_catchingUp)
                {
                    _tapeDelaySamples = _catchUpOldDelay + (baseDelaySamples - _catchUpOldDelay) * _catchUpAlpha;
                    _catchingUp = false;
                }

                // Heavy reel inertia curve: starts smoothly, bearing drag decelerates all the way to 0.0 dead stop
                double decelRate = invSr / stopTimeSec * (0.45 + 1.15 * _motorSpeed);
                _motorSpeed = Math.Max(0.0, _motorSpeed - decelRate);
            }
            else
            {
                if (prevSpeed <= 0.001 && _tapeDelaySamples > baseDelaySamples + 128.0)
                {
                    // Starting fresh from a dead silent stop: anchor read head right near live tape so spin-up plays fresh audio cleanly!
                    _tapeDelaySamples = baseDelaySamples;
                }

                // Electric capstan torque spins heavy reels smoothly back up to 1.0 (15 ips)
                double accelRate = invSr / startTimeSec * (0.55 + 1.05 * (1.0 - _motorSpeed));
                _motorSpeed = Math.Min(1.0, _motorSpeed + accelRate);

                // Once fully back at nominal speed, silently crossfade back to low-latency live head if delayed during stop
                if (_motorSpeed >= 0.998 && !_catchingUp && _tapeDelaySamples > baseDelaySamples + 32.0)
                {
                    _catchingUp = true;
                    _catchUpAlpha = 0.0;
                    _catchUpOldDelay = _tapeDelaySamples;
                }
            }

            // 3. Advance tape read-head delay at rate (1 - motorSpeed)
            if (_motorSpeed > 0.0001)
            {
                _tapeDelaySamples += (1.0 - _motorSpeed);
            }
            // Keep safely inside 5-second tape buffer
            if (_tapeDelaySamples > maxDelaySamples)
            {
                _tapeDelaySamples = maxDelaySamples;
            }
            else if (_tapeDelaySamples < 4.0)
            {
                _tapeDelaySamples = 4.0;
            }

            // 4. Add analog Wow (0.72 Hz + slow drift), Flutter (6.8 Hz), and external Wow CV
            double wowMod = Math.Sin(_wowPhase * twoPi) * 0.72 + Math.Sin(_driftPhase * twoPi) * 0.28;
            double flutterMod = Math.Sin(_flutterPhase * twoPi);
            double cvMod = wowCv is not null ? Math.Clamp(wowCv[i], -1f, 1f) * 3.5 : 0.0;
            double modDelayMs = (wowMod * wowAmt * 2.6 + flutterMod * flutterAmt * 0.42 + cvMod) * _motorSpeed;
            double modDelaySamples = modDelayMs * 0.001 * sr;

            // 5. Read stereo repro heads (with smooth catch-up crossfade after spin-up completes)
            float playL, playR;
            if (_catchingUp)
            {
                double dOld = Math.Clamp(_catchUpOldDelay + modDelaySamples, 2.0, maxDelaySamples);
                double dNew = Math.Clamp(baseDelaySamples + modDelaySamples, 2.0, maxDelaySamples);
                float oldL = _tapeL.Read((float)dOld);
                float oldR = _tapeR.Read((float)dOld);
                float newL = _tapeL.Read((float)dNew);
                float newR = _tapeR.Read((float)dNew);
                // Equal-power Hann crossfade
                float a = (float)(0.5 * (1.0 - Math.Cos(_catchUpAlpha * Math.PI)));
                playL = oldL * (1f - a) + newL * a;
                playR = oldR * (1f - a) + newR * a;

                _catchUpAlpha += catchUpStep;
                if (_catchUpAlpha >= 1.0)
                {
                    _catchingUp = false;
                    _tapeDelaySamples = baseDelaySamples;
                }
            }
            else
            {
                double readDelay = Math.Clamp(_tapeDelaySamples + modDelaySamples, 2.0, maxDelaySamples);
                playL = _tapeL.Read((float)readDelay);
                playR = _tapeR.Read((float)readDelay);
            }

            _tapeL.Write(recL);
            _tapeR.Write(recR);

            // 6. Velocity-dependent magnetic head HF roll-off & smooth stop-to-silence flux fade
            if ((i & 15) == 0)
            {
                double headCutoff = Math.Clamp(toneHz * (0.08 + 0.92 * _motorSpeed), 180.0, sr * 0.44);
                _oxideLpL.Configure(sr, headCutoff, 0.29289322);
                _oxideLpR.Configure(sr, headCutoff, 0.29289322);
            }
            _oxideLpL.ProcessSample(playL, out float filtL, out _, out _, out _);
            _oxideLpR.ProcessSample(playR, out float filtR, out _, out _, out _);

            // Magnetic repro head voltage drops to 0 V as tape velocity approaches 0 ips (no DC pop at halt!)
            float fluxGain = (float)Math.Clamp(_motorSpeed / 0.075, 0.0, 1.0);
            dstL[i] = AudioConstants.SoftLimit(filtL * fluxGain, 0.98f);
            dstR[i] = AudioConstants.SoftLimit(filtR * fluxGain, 0.98f);
            speedCvOut[i] = (float)_motorSpeed;

            // Advance LFOs & physical reel angular position (proportional to live motorSpeed!)
            _wowPhase += 0.72 * _motorSpeed * invSr;
            if (_wowPhase >= 1.0) _wowPhase -= 1.0;
            _driftPhase += 0.19 * _motorSpeed * invSr;
            if (_driftPhase >= 1.0) _driftPhase -= 1.0;
            _flutterPhase += 6.8 * _motorSpeed * invSr;
            if (_flutterPhase >= 1.0) _flutterPhase -= 1.0;

            _reelAngleRad += 4.6 * _motorSpeed * invSr; // ~0.73 rev/sec at full 15 ips!
            if (_reelAngleRad >= twoPi) _reelAngleRad -= twoPi;
        }

        Volatile.Write(ref _liveMotorSpeed, (float)_motorSpeed);
        Volatile.Write(ref _liveReelAngle, (float)_reelAngleRad);
        Volatile.Write(ref _livePowerCut, lastPowerCut ? 1 : 0);
        UpdateAudioMeters(output);
    }
}
