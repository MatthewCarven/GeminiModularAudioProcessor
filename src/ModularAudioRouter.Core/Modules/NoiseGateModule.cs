using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

public enum GateState
{
    Closed = 0,
    Hold = 1,
    Open = 2,
}

/// <summary>
/// Studio Noise Gate &amp; Downward Expander with Hysteresis, Hold timer, Sidechain Key Input,
/// Sidechain HPF (for vocal / drum cleanup before Vocoder or live Discord/VB-Cable routing),
/// and a Gate Open CV output for triggering synths or ducking from live voice/drums.
/// </summary>
public sealed class NoiseGateModule : ModuleBase
{
    public const int InAudio = 0;
    public const int InSidechain = 1;
    public const int OutAudio = 0;
    public const int OutGateCv = 1;

    public const int ParamThresholdDb = 0;
    public const int ParamHysteresisDb = 1;
    public const int ParamRangeDb = 2;
    public const int ParamAttackMs = 3;
    public const int ParamHoldMs = 4;
    public const int ParamReleaseMs = 5;
    public const int ParamKeyHpHz = 6;

    private TptSvfFilter _keyHp;
    private float _cachedHpHz = -1f;
    private double _detectorEnv;
    private double _gainLin = 1.0;
    private int _holdCounter;
    private bool _gateOpen;

    private int _liveState;
    private float _liveDetectorDb = -90f;
    private float _liveAttenuationDb;

    public override string TypeId => "noise_gate";
    public override string DisplayName => "Studio Noise Gate";
    public override ModuleCategory Category => ModuleCategory.Effect;
    public override bool SupportsBypass => true;

    public GateState LiveGateState => (GateState)Volatile.Read(ref _liveState);
    public float LiveDetectorDb => Volatile.Read(ref _liveDetectorDb);
    public float LiveAttenuationDb => Volatile.Read(ref _liveAttenuationDb);

    public NoiseGateModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InAudio, "Audio In", PortKind.Audio, PortDirection.Input, "Stereo audio to clean / gate"),
                new PortDescriptor(InSidechain, "Key / Sidechain In", PortKind.Audio, PortDirection.Input, "Optional external audio detector key (rhythmic trance gate!)"),
            ],
            [
                new PortDescriptor(OutAudio, "Audio Out", PortKind.Audio, PortDirection.Output, "Gated stereo audio output"),
                new PortDescriptor(OutGateCv, "Gate Open CV", PortKind.Cv, PortDirection.Output, "High (+1.0 V) while gate is open, 0.0 V when closed"),
            ],
            [
                new ParameterDescriptor(ParamThresholdDb, "threshold_db", "Threshold", -72.0f, 0.0f, -36.0f, "dB"),
                new ParameterDescriptor(ParamHysteresisDb, "hysteresis_db", "Hysteresis", 0.0f, 12.0f, 4.0f, "dB"),
                new ParameterDescriptor(ParamRangeDb, "range_db", "Floor / Range", -80.0f, 0.0f, -60.0f, "dB"),
                new ParameterDescriptor(ParamAttackMs, "attack_ms", "Attack", 0.2f, 50.0f, 2.0f, "ms", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamHoldMs, "hold_ms", "Hold", 0.0f, 500.0f, 65.0f, "ms"),
                new ParameterDescriptor(ParamReleaseMs, "release_ms", "Release", 10.0f, 1000.0f, 140.0f, "ms", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamKeyHpHz, "key_hp_hz", "Key Low-Cut", 20.0f, 600.0f, 80.0f, "Hz", ParameterScale.Logarithmic),
            ])
    {
        Prepare(SampleRate, BlockSize);
        Reset();
    }

    public override void Reset()
    {
        base.Reset();
        _keyHp.Reset();
        _cachedHpHz = -1f;
        _detectorEnv = 0.0;
        _gainLin = 0.0;
        _holdCounter = 0;
        _gateOpen = false;
        Volatile.Write(ref _liveState, (int)GateState.Closed);
        Volatile.Write(ref _liveDetectorDb, -90f);
        Volatile.Write(ref _liveAttenuationDb, 0f);
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer input = ctx.GetAudioIn(InAudio);
        AudioBuffer keyBuf = ctx.IsInputConnected(InSidechain) ? ctx.GetAudioIn(InSidechain) : input;
        AudioBuffer output = ctx.GetAudioOut(OutAudio);
        float[] gateCvOut = ctx.GetCvOut(OutGateCv).Values;

        float openThreshDb = Math.Clamp(GetParameter(ParamThresholdDb), -72f, 0f);
        float hystDb = Math.Clamp(GetParameter(ParamHysteresisDb), 0f, 12f);
        float closeThreshDb = openThreshDb - hystDb;
        float floorLin = GetParameter(ParamRangeDb) <= -79.5f
            ? 0.0f
            : AudioConstants.DbToLinear(Math.Clamp(GetParameter(ParamRangeDb), -80f, 0f));

        float attackMs = Math.Clamp(GetParameter(ParamAttackMs), 0.2f, 50f);
        float holdMs = Math.Clamp(GetParameter(ParamHoldMs), 0f, 500f);
        float releaseMs = Math.Clamp(GetParameter(ParamReleaseMs), 10f, 1000f);
        float hpHz = Math.Clamp(GetParameter(ParamKeyHpHz), 20f, 600f);

        bool hpActive = hpHz > 21f;
        if (hpActive && MathF.Abs(hpHz - _cachedHpHz) > 0.25f)
        {
            _keyHp.Configure(ctx.SampleRate, hpHz, 0.29289322);
            _cachedHpHz = hpHz;
        }

        int holdSamples = (int)MathF.Round(holdMs * 0.001f * ctx.SampleRate);
        double detAttack = 1.0 - Math.Exp(-1.0 / (0.0015 * ctx.SampleRate));
        double detRelease = 1.0 - Math.Exp(-1.0 / (0.040 * ctx.SampleRate));
        double gainAttack = 1.0 - Math.Exp(-1.0 / (attackMs * 0.001 * ctx.SampleRate));
        double gainRelease = 1.0 - Math.Exp(-1.0 / (releaseMs * 0.001 * ctx.SampleRate));

        float[] srcL = input.Left, srcR = input.Right;
        float[] keyL = keyBuf.Left, keyR = keyBuf.Right;
        float[] dstL = output.Left, dstR = output.Right;

        double maxDet = 0.0;
        GateState lastState = GateState.Closed;

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            float keyMono = 0.5f * (keyL[i] + keyR[i]);
            if (hpActive)
            {
                _keyHp.ProcessSample(keyMono, out _, out _, out keyMono, out _);
            }

            double rect = Math.Abs(keyMono);
            _detectorEnv += (rect > _detectorEnv ? detAttack : detRelease) * (rect - _detectorEnv);
            if (_detectorEnv > maxDet) maxDet = _detectorEnv;

            float detDb = _detectorEnv > 1e-6 ? (float)(20.0 * Math.Log10(_detectorEnv)) : -120f;

            if (_gateOpen)
            {
                if (detDb >= closeThreshDb)
                {
                    _holdCounter = holdSamples;
                    lastState = GateState.Open;
                }
                else if (_holdCounter > 0)
                {
                    _holdCounter--;
                    lastState = GateState.Hold;
                }
                else
                {
                    _gateOpen = false;
                    lastState = GateState.Closed;
                }
            }
            else
            {
                if (detDb >= openThreshDb)
                {
                    _gateOpen = true;
                    _holdCounter = holdSamples;
                    lastState = GateState.Open;
                }
                else
                {
                    lastState = GateState.Closed;
                }
            }

            double targetGain = _gateOpen ? 1.0 : floorLin;
            _gainLin += (targetGain > _gainLin ? gainAttack : gainRelease) * (targetGain - _gainLin);

            float g = (float)_gainLin;
            dstL[i] = srcL[i] * g;
            dstR[i] = srcR[i] * g;
            gateCvOut[i] = _gateOpen ? 1.0f : 0.0f;
        }

        Volatile.Write(ref _liveState, (int)lastState);
        Volatile.Write(ref _liveDetectorDb, maxDet > 1e-6 ? (float)(20.0 * Math.Log10(maxDet)) : -90f);
        float attenDb = _gainLin < 0.999 ? (float)(-20.0 * Math.Log10(Math.Max(1e-4, _gainLin))) : 0f;
        Volatile.Write(ref _liveAttenuationDb, attenDb);
        UpdateAudioMeters(output);
    }
}
