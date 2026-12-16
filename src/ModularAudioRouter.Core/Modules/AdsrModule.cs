using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

public enum AdsrStage
{
    Idle = 0,
    Attack = 1,
    Decay = 2,
    Sustain = 3,
    Release = 4,
}

/// <summary>
/// Audio-rate ADSR Envelope Generator with adjustable linear/exponential curve shaping,
/// Gate + Retrigger + Velocity CV inputs, and live stage telemetry for visual curve tracking.
/// </summary>
public sealed class AdsrModule : ModuleBase
{
    public const int InGate = 0;
    public const int InRetrig = 1;
    public const int InVelocityCv = 2;

    public const int OutEnv = 0;
    public const int OutInvEnv = 1;

    public const int ParamAttackMs = 0;
    public const int ParamDecayMs = 1;
    public const int ParamSustain = 2;
    public const int ParamReleaseMs = 3;
    public const int ParamCurve = 4;

    private AdsrStage _stage = AdsrStage.Idle;
    private double _stageProgress; // 0..1 within Attack/Decay/Release
    private double _stageStartLevel;
    private double _currentLevel;
    private float _latchedVelocity = 1.0f;
    private float _prevGate;
    private float _prevRetrig;
    private volatile bool _manualGateHeld;

    private int _liveStage;
    private float _liveLevel;

    public override string TypeId => "adsr";
    public override string DisplayName => "ADSR Envelope";
    public override ModuleCategory Category => ModuleCategory.Cv;

    public AdsrStage LiveStage => (AdsrStage)Volatile.Read(ref _liveStage);
    public float LiveLevel => Volatile.Read(ref _liveLevel);

    public bool ManualGateHeld
    {
        get => _manualGateHeld;
        set => _manualGateHeld = value;
    }

    public AdsrModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InGate, "Gate In", PortKind.Cv, PortDirection.Input, "Rising edge (>0.5) triggers Attack; falling edge triggers Release"),
                new PortDescriptor(InRetrig, "Retrig In", PortKind.Cv, PortDirection.Input, "Rising edge restarts Attack even while Gate stays high"),
                new PortDescriptor(InVelocityCv, "Velocity CV", PortKind.Cv, PortDirection.Input, "Optional peak amplitude scaling (defaults to 1.0)"),
            ],
            [
                new PortDescriptor(OutEnv, "Env Out", PortKind.Cv, PortDirection.Output, "Unipolar [0, 1] ADSR envelope CV"),
                new PortDescriptor(OutInvEnv, "Inv Env Out", PortKind.Cv, PortDirection.Output, "Inverted envelope CV (1 - Env)"),
            ],
            [
                new ParameterDescriptor(ParamAttackMs, "attack_ms", "Attack", 1f, 5000f, 15f, "ms", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamDecayMs, "decay_ms", "Decay", 1f, 5000f, 180f, "ms", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamSustain, "sustain", "Sustain", 0f, 1f, 0.55f),
                new ParameterDescriptor(ParamReleaseMs, "release_ms", "Release", 1f, 8000f, 350f, "ms", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamCurve, "curve", "Exp Curve", 0f, 1f, 0.55f),
            ])
    { }

    public override void Reset()
    {
        base.Reset();
        _stage = AdsrStage.Idle;
        _stageProgress = 0.0;
        _stageStartLevel = 0.0;
        _currentLevel = 0.0;
        _latchedVelocity = 1.0f;
        _prevGate = 0f;
        _prevRetrig = 0f;
        Volatile.Write(ref _liveStage, (int)AdsrStage.Idle);
        Volatile.Write(ref _liveLevel, 0f);
    }

    public override void Process(in ProcessContext ctx)
    {
        CvBuffer envOut = ctx.GetCvOut(OutEnv);
        CvBuffer invOut = ctx.GetCvOut(OutInvEnv);

        double attackSamples = Math.Max(1.0, ctx.SampleRate * (GetParameter(ParamAttackMs) * 0.001));
        double decaySamples = Math.Max(1.0, ctx.SampleRate * (GetParameter(ParamDecayMs) * 0.001));
        double sustain = Math.Clamp(GetParameter(ParamSustain), 0f, 1f);
        double releaseSamples = Math.Max(1.0, ctx.SampleRate * (GetParameter(ParamReleaseMs) * 0.001));
        double curve = Math.Clamp(GetParameter(ParamCurve), 0f, 1f);

        float[]? gateIn = ctx.IsInputConnected(InGate) ? ctx.GetCvIn(InGate).Values : null;
        float[]? retrigIn = ctx.IsInputConnected(InRetrig) ? ctx.GetCvIn(InRetrig).Values : null;
        float[]? velIn = ctx.IsInputConnected(InVelocityCv) ? ctx.GetCvIn(InVelocityCv).Values : null;

        bool manualHeld = _manualGateHeld;
        float[] dst = envOut.Values;
        float[] inv = invOut.Values;

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            float gateSignal = manualHeld ? 1.0f : (gateIn is not null ? gateIn[i] : 0f);
            bool gateRising = gateSignal >= 0.5f && _prevGate < 0.5f;
            bool gateFalling = gateSignal < 0.5f && _prevGate >= 0.5f;
            _prevGate = gateSignal;

            bool retrigRising = false;
            if (retrigIn is not null)
            {
                float r = retrigIn[i];
                retrigRising = r >= 0.5f && _prevRetrig < 0.5f;
                _prevRetrig = r;
            }

            if (gateRising || retrigRising)
            {
                _latchedVelocity = velIn is not null ? Math.Clamp(velIn[i], 0f, 2f) : 1.0f;
                _stage = AdsrStage.Attack;
                _stageStartLevel = _currentLevel;
                _stageProgress = 0.0;
            }
            else if (gateFalling && _stage != AdsrStage.Idle && _stage != AdsrStage.Release)
            {
                _stage = AdsrStage.Release;
                _stageStartLevel = _currentLevel;
                _stageProgress = 0.0;
            }

            switch (_stage)
            {
                case AdsrStage.Idle:
                    _currentLevel = 0.0;
                    break;

                case AdsrStage.Attack:
                {
                    _stageProgress += 1.0 / attackSamples;
                    if (_stageProgress >= 1.0)
                    {
                        _currentLevel = 1.0;
                        _stage = AdsrStage.Decay;
                        _stageStartLevel = 1.0;
                        _stageProgress = 0.0;
                    }
                    else
                    {
                        // Concave fast-rising attack curve (analog RC charge feel)
                        double shaped = ShapeAttack(_stageProgress, curve);
                        _currentLevel = _stageStartLevel + (1.0 - _stageStartLevel) * shaped;
                    }
                    break;
                }

                case AdsrStage.Decay:
                {
                    _stageProgress += 1.0 / decaySamples;
                    if (_stageProgress >= 1.0)
                    {
                        _currentLevel = sustain;
                        _stage = AdsrStage.Sustain;
                        _stageProgress = 0.0;
                    }
                    else
                    {
                        double shaped = ShapeDecay(_stageProgress, curve);
                        _currentLevel = sustain + (_stageStartLevel - sustain) * shaped;
                    }
                    break;
                }

                case AdsrStage.Sustain:
                    _currentLevel = sustain;
                    break;

                case AdsrStage.Release:
                {
                    _stageProgress += 1.0 / releaseSamples;
                    if (_stageProgress >= 1.0)
                    {
                        _currentLevel = 0.0;
                        _stage = AdsrStage.Idle;
                        _stageProgress = 0.0;
                    }
                    else
                    {
                        double shaped = ShapeDecay(_stageProgress, curve);
                        _currentLevel = _stageStartLevel * shaped;
                    }
                    break;
                }
            }

            float v = (float)(_currentLevel * _latchedVelocity);
            dst[i] = v;
            inv[i] = Math.Clamp(1.0f - v, 0f, 1f);
        }

        Volatile.Write(ref _liveStage, (int)_stage);
        Volatile.Write(ref _liveLevel, (float)_currentLevel);
        UpdateCvMeter(envOut);
    }

    /// <summary>Returns shaped attack progression in [0, 1] (0 -> 1).</summary>
    public static double ShapeAttack(double t, double curve)
    {
        t = Math.Clamp(t, 0.0, 1.0);
        double linear = t;
        double exp = 1.0 - Math.Pow(1.0 - t, 2.2);
        return linear + (exp - linear) * curve;
    }

    /// <summary>Returns remaining decay/release multiplier in [1, 0] (1 -> 0).</summary>
    public static double ShapeDecay(double t, double curve)
    {
        t = Math.Clamp(t, 0.0, 1.0);
        double linear = 1.0 - t;
        double exp = Math.Pow(1.0 - t, 3.0);
        return linear + (exp - linear) * curve;
    }
}
