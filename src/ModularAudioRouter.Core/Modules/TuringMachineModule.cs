using System.Text.Json;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

/// <summary>
/// Binary Shift-Register Generative Sequencer (Music Thing Modular Turing Machine style) + Classic Sample &amp; Hold.
/// Lock Knob behavior matches authentic hardware:
/// - 0.00 = Locked loop (frozen repeating melody)
/// - 0.01..0.49 = Slow organic bit mutation
/// - 0.50 = Pure 50/50 random shift-register chaos
/// - 0.51..1.00 = Slip / double-length inverted mirror loop (1.00 = deterministic 2x inverted cycle).
/// Pairs naturally with Scale Quantizer and ADSR / Plucked String / FM synths!
/// </summary>
public sealed class TuringMachineModule : ModuleBase
{
    public const int InClock = 0;
    public const int InLockCv = 1;
    public const int InRandomizeTrig = 2;
    public const int InSampleHoldSig = 3;

    public const int OutPitchCv = 0;
    public const int OutGate = 1;
    public const int OutAccentTrig = 2;
    public const int OutSampleHold = 3;
    public const int OutSubPulse = 4;

    public const int ParamLockProb = 0;
    public const int ParamLength = 1;
    public const int ParamRangeOct = 2;
    public const int ParamBipolar = 3;
    public const int ParamSlewMs = 4;
    public const int ParamSeed = 5;

    public const int MaxBits = 16;

    private uint _register = 0b1011_0100_1101_0010u; // Musical initial 16-bit seed pattern
    private uint _rngState = 0x5A3C91E7u;
    private float _prevClock;
    private float _prevRandTrig;
    private int _stepIndex;
    private float _targetPitchCv;
    private float _slewedPitchCv;
    private float _sampledHoldVal;
    private float _slewedShVal;
    private int _accentTrigRemaining;
    private int _gateHigh;
    private int _subPulseHigh;
    private int _manualRandomizePending;
    private int _manualInvertPending;

    public override string TypeId => "turing_machine";
    public override string DisplayName => "Turing Machine + S&H";
    public override ModuleCategory Category => ModuleCategory.Cv;

    public uint LiveRegister => Volatile.Read(ref _register);
    public int LiveStepIndex => Volatile.Read(ref _stepIndex);
    public float LivePitchCv => Volatile.Read(ref _slewedPitchCv);
    public float LiveSampleHold => Volatile.Read(ref _slewedShVal);

    public TuringMachineModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InClock, "Clock In", PortKind.Cv, PortDirection.Input, "Rising edge (>0.5) shifts register & samples S&H"),
                new PortDescriptor(InLockCv, "Lock/Mutate CV", PortKind.Cv, PortDirection.Input, "Modulates Lock/Mutate probability (-1..+1)"),
                new PortDescriptor(InRandomizeTrig, "Randomize Trig", PortKind.Cv, PortDirection.Input, "Rising edge re-seeds all 16 shift-register bits"),
                new PortDescriptor(InSampleHoldSig, "S&H Signal In", PortKind.Cv, PortDirection.Input, "External CV/audio sampled on Clock In (defaults to internal noise)"),
            ],
            [
                new PortDescriptor(OutPitchCv, "Stepped CV", PortKind.Cv, PortDirection.Output, "8-bit DAC stepped melody CV (patch into Scale Quantizer!)"),
                new PortDescriptor(OutGate, "Pulse Gate", PortKind.Cv, PortDirection.Output, "Rhythmic gate derived from LSB bit of the shift register"),
                new PortDescriptor(OutAccentTrig, "Accent Trig", PortKind.Cv, PortDirection.Output, "5 ms accent trigger when top two register bits are high"),
                new PortDescriptor(OutSampleHold, "S&H Out", PortKind.Cv, PortDirection.Output, "Classic Sample & Hold output (with optional Slew glide)"),
                new PortDescriptor(OutSubPulse, "Bit-3 Gate", PortKind.Cv, PortDirection.Output, "Secondary rhythmic gate tapped from bit 3 of the register"),
            ],
            [
                new ParameterDescriptor(ParamLockProb, "lock_prob", "Mutate / Lock", 0f, 1f, 0.12f),
                new ParameterDescriptor(ParamLength, "length", "Loop Length", 2f, 16f, 8f, "steps"),
                new ParameterDescriptor(ParamRangeOct, "range_oct", "CV Range", 0.25f, 4.0f, 2.0f, "V"),
                new ParameterDescriptor(ParamBipolar, "bipolar", "Bipolar CV", 0f, 1f, 0f, "", ParameterScale.Bool),
                new ParameterDescriptor(ParamSlewMs, "slew_ms", "Glide / Slew", 0f, 300f, 0f, "ms"),
                new ParameterDescriptor(ParamSeed, "seed", "Seed", 1f, 99f, 7f),
            ])
    {
        RecomputeDacFromRegister();
    }

    public void ToggleBit(int bitIndex)
    {
        if ((uint)bitIndex >= MaxBits) return;
        uint cur, next;
        do
        {
            cur = Volatile.Read(ref _register);
            next = (cur ^ (1u << bitIndex)) & 0xFFFFu;
        } while (Interlocked.CompareExchange(ref _register, next, cur) != cur);
    }

    public void TriggerRandomize() => Interlocked.Exchange(ref _manualRandomizePending, 1);
    public void TriggerInvertBits() => Interlocked.Exchange(ref _manualInvertPending, 1);

    public override void Reset()
    {
        base.Reset();
        _prevClock = 0f;
        _prevRandTrig = 0f;
        _stepIndex = 0;
        _accentTrigRemaining = 0;
        _gateHigh = 0;
        _subPulseHigh = 0;
        uint seedVal = (uint)Math.Max(1, (int)MathF.Round(GetParameter(ParamSeed)));
        _rngState = 0x9E3779B9u ^ (seedVal * 2654435761u);
        RecomputeDacFromRegister();
        _slewedPitchCv = _targetPitchCv;
        _slewedShVal = _sampledHoldVal;
    }

    public override void Process(in ProcessContext ctx)
    {
        float lockProbBase = Math.Clamp(GetParameter(ParamLockProb), 0f, 1f);
        int loopLen = Math.Clamp((int)MathF.Round(GetParameter(ParamLength)), 2, MaxBits);
        float rangeV = Math.Clamp(GetParameter(ParamRangeOct), 0.25f, 4.0f);
        bool bipolar = GetParameter(ParamBipolar) >= 0.5f;
        float slewMs = Math.Clamp(GetParameter(ParamSlewMs), 0f, 300f);

        float[]? clockIn = ctx.IsInputConnected(InClock) ? ctx.GetCvIn(InClock).Values : null;
        float[]? lockCv = ctx.IsInputConnected(InLockCv) ? ctx.GetCvIn(InLockCv).Values : null;
        float[]? randTrig = ctx.IsInputConnected(InRandomizeTrig) ? ctx.GetCvIn(InRandomizeTrig).Values : null;
        float[]? shSig = ctx.IsInputConnected(InSampleHoldSig) ? ctx.GetCvIn(InSampleHoldSig).Values : null;

        float[] outPitch = ctx.GetCvOut(OutPitchCv).Values;
        float[] outGate = ctx.GetCvOut(OutGate).Values;
        float[] outAccent = ctx.GetCvOut(OutAccentTrig).Values;
        float[] outSh = ctx.GetCvOut(OutSampleHold).Values;
        float[] outSub = ctx.GetCvOut(OutSubPulse).Values;

        if (Interlocked.Exchange(ref _manualRandomizePending, 0) != 0)
        {
            RandomizeRegister();
            RecomputeDacFromRegister();
        }
        if (Interlocked.Exchange(ref _manualInvertPending, 0) != 0)
        {
            uint inv = (~Volatile.Read(ref _register)) & 0xFFFFu;
            Volatile.Write(ref _register, inv);
            RecomputeDacFromRegister();
        }

        int pulseSamples = Math.Max(4, (int)(ctx.SampleRate * 0.005));
        float slewAlpha = slewMs <= 0.1f
            ? 1f
            : 1f - MathF.Exp(-1f / (slewMs * 0.001f * ctx.SampleRate));

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            // External randomize trigger
            if (randTrig is not null)
            {
                float rt = randTrig[i];
                if (rt >= 0.5f && _prevRandTrig < 0.5f)
                {
                    RandomizeRegister();
                }
                _prevRandTrig = rt;
            }

            // Clock rising edge -> advance shift register & latch Sample & Hold!
            bool clockHigh = clockIn is not null && clockIn[i] >= 0.5f;
            bool clockRise = clockHigh && _prevClock < 0.5f;
            _prevClock = clockIn is not null ? clockIn[i] : 0f;

            if (clockRise)
            {
                float effProb = Math.Clamp(lockProbBase + (lockCv is not null ? lockCv[i] * 0.5f : 0f), 0f, 1f);
                AdvanceRegister(loopLen, effProb);
                RecomputeDacFromRegister();

                uint reg = Volatile.Read(ref _register);
                _gateHigh = (reg & 1u) != 0 ? 1 : 0;
                _subPulseHigh = ((reg >> 3) & 1u) != 0 ? 1 : 0;
                if ((reg & 0b11u) == 0b11u)
                {
                    _accentTrigRemaining = pulseSamples;
                }

                // Sample & Hold: sample external signal or internal uniform noise [-1..+1] / [0..1]
                if (shSig is not null)
                {
                    _sampledHoldVal = shSig[i];
                }
                else
                {
                    float u = NextRandom01();
                    _sampledHoldVal = bipolar ? (u * 2f - 1f) * (rangeV * 0.5f) : u * rangeV;
                }

                int nextStep = (_stepIndex + 1) % loopLen;
                Volatile.Write(ref _stepIndex, nextStep);
            }

            // Compute scaled DAC output
            float scaledTarget = bipolar
                ? (_targetPitchCv - 0.5f) * rangeV
                : _targetPitchCv * rangeV;

            _slewedPitchCv += slewAlpha * (scaledTarget - _slewedPitchCv);
            _slewedShVal += slewAlpha * (_sampledHoldVal - _slewedShVal);

            outPitch[i] = _slewedPitchCv;
            outGate[i] = (clockHigh && _gateHigh != 0) ? 1f : 0f;
            outSub[i] = (clockHigh && _subPulseHigh != 0) ? 1f : 0f;
            outSh[i] = _slewedShVal;

            if (_accentTrigRemaining > 0)
            {
                outAccent[i] = 1f;
                _accentTrigRemaining--;
            }
            else
            {
                outAccent[i] = 0f;
            }
        }

        UpdateCvMeter(ctx.GetCvOut(OutPitchCv));
    }

    public override void WriteCustomState(Utf8JsonWriter writer)
    {
        writer.WriteNumber("register", Volatile.Read(ref _register));
    }

    public override void ReadCustomState(JsonElement element)
    {
        if (element.TryGetProperty("register", out JsonElement r) && r.TryGetUInt32(out uint val))
        {
            Volatile.Write(ref _register, val & 0xFFFFu);
            RecomputeDacFromRegister();
        }
    }

    private void AdvanceRegister(int loopLen, float flipProbability)
    {
        uint reg = Volatile.Read(ref _register);
        int feedbackBitPos = Math.Clamp(loopLen - 1, 1, MaxBits - 1);
        uint bit = (reg >> feedbackBitPos) & 1u;

        // Hardware Turing Machine behavior:
        // flipProbability = 0.0 -> never flip (locked loop of length loopLen)
        // flipProbability = 0.5 -> 50% coin toss (maximum entropy)
        // flipProbability = 1.0 -> always flip (deterministic 2x-length inverted mirror loop!)
        if (flipProbability >= 0.999f || (flipProbability > 0.001f && NextRandom01() < flipProbability))
        {
            bit ^= 1u;
        }

        uint shifted = ((reg << 1) | bit) & 0xFFFFu;
        Volatile.Write(ref _register, shifted);
    }

    private void RandomizeRegister()
    {
        uint r = NextRandomUInt() & 0xFFFFu;
        if (r == 0u) r = 0xA55Au;
        Volatile.Write(ref _register, r);
    }

    private void RecomputeDacFromRegister()
    {
        uint dacByte = Volatile.Read(ref _register) & 0xFFu;
        _targetPitchCv = dacByte / 255.0f;
    }

    private uint NextRandomUInt()
    {
        uint x = _rngState;
        if (x == 0) x = 0x6D2B79F5u;
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        _rngState = x;
        return x;
    }

    private float NextRandom01() => (NextRandomUInt() & 0x00FF_FFFFu) / 16777216.0f;
}
