using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

/// <summary>
/// Dual Audio-Rate Function Generator, Slew Limiter &amp; Attenuverter Mixer (Make Noise Maths / Buchla 281 style).
/// Each channel operates as a triggered AD envelope, self-cycling LFO/oscillator, or portamento/envelope-follower
/// slew limiter with Log/Linear/Exp curve shaping, EOR/EOC triggers, bipolar attenuverters, and Sum / Analog OR outputs.
/// Zero allocations and zero locks on the real-time audio thread.
/// </summary>
public sealed class DualFunctionGenModule : ModuleBase
{
    public const int InTrigA = 0;
    public const int InSignalA = 1;
    public const int InRateCvA = 2;
    public const int InTrigB = 3;
    public const int InSignalB = 4;
    public const int InRateCvB = 5;
    public const int InCycleCv = 6;

    public const int OutA = 0;
    public const int OutB = 1;
    public const int OutSum = 2;
    public const int OutOr = 3;
    public const int OutEorA = 4;
    public const int OutEocB = 5;

    public const int ParamARiseMs = 0;
    public const int ParamAFallMs = 1;
    public const int ParamAShape = 2;
    public const int ParamACycle = 3;
    public const int ParamAAtten = 4;
    public const int ParamBRiseMs = 5;
    public const int ParamBFallMs = 6;
    public const int ParamBShape = 7;
    public const int ParamBCycle = 8;
    public const int ParamBAtten = 9;

    public const int ScopeHistoryLength = 96;

    private ChannelState _chA;
    private ChannelState _chB;

    private int _manualTrigAPending;
    private int _manualTrigBPending;

    // Decimated rolling trace history for UI visualizer (lock-free ring)
    private readonly float[] _traceA = new float[ScopeHistoryLength];
    private readonly float[] _traceB = new float[ScopeHistoryLength];
    private readonly float[] _traceSum = new float[ScopeHistoryLength];
    private int _traceWriteIdx;
    private int _traceDecimCounter;
    private float _ledEorA;
    private float _ledEocB;

    public override string TypeId => "function_gen";
    public override string DisplayName => "Dual Function Gen (Maths)";
    public override ModuleCategory Category => ModuleCategory.Cv;

    public float LedEorA => Volatile.Read(ref _ledEorA);
    public float LedEocB => Volatile.Read(ref _ledEocB);
    public float LiveValueA => Volatile.Read(ref _chA.LiveOut);
    public float LiveValueB => Volatile.Read(ref _chB.LiveOut);

    public DualFunctionGenModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InTrigA, "A Trig In", PortKind.Cv, PortDirection.Input, "Rising edge (>0.5) triggers Function A Rise/Fall"),
                new PortDescriptor(InSignalA, "A Slew In", PortKind.Cv, PortDirection.Input, "Patch CV here to use Ch A as a Rise/Fall Slew Limiter / Portamento"),
                new PortDescriptor(InRateCvA, "A Both CV", PortKind.Cv, PortDirection.Input, "Modulates Ch A Rise & Fall times exponentially (negative = faster)"),
                new PortDescriptor(InTrigB, "B Trig In", PortKind.Cv, PortDirection.Input, "Rising edge (>0.5) triggers Function B Rise/Fall"),
                new PortDescriptor(InSignalB, "B Slew In", PortKind.Cv, PortDirection.Input, "Patch CV here to use Ch B as a Rise/Fall Slew Limiter / Portamento"),
                new PortDescriptor(InRateCvB, "B Both CV", PortKind.Cv, PortDirection.Input, "Modulates Ch B Rise & Fall times exponentially (negative = faster)"),
                new PortDescriptor(InCycleCv, "Cycle Gate CV", PortKind.Cv, PortDirection.Input, "Gate (>0.5) forces self-cycling mode on both channels"),
            ],
            [
                new PortDescriptor(OutA, "Out A", PortKind.Cv, PortDirection.Output, "Attenuverted Function A CV output"),
                new PortDescriptor(OutB, "Out B", PortKind.Cv, PortDirection.Output, "Attenuverted Function B CV output"),
                new PortDescriptor(OutSum, "Sum (A+B)", PortKind.Cv, PortDirection.Output, "Analog sum of attenuverted Ch A + Ch B"),
                new PortDescriptor(OutOr, "OR (Max)", PortKind.Cv, PortDirection.Output, "Analog OR (instantaneous maximum of Ch A and Ch B)"),
                new PortDescriptor(OutEorA, "EOR A", PortKind.Cv, PortDirection.Output, "End-of-Rise trigger/gate when Ch A reaches peak and starts falling"),
                new PortDescriptor(OutEocB, "EOC B", PortKind.Cv, PortDirection.Output, "End-of-Cycle 5 ms trigger pulse when Ch B finishes falling"),
            ],
            [
                new ParameterDescriptor(ParamARiseMs, "a_rise_ms", "A Rise", 1f, 5000f, 35f, "ms", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamAFallMs, "a_fall_ms", "A Fall", 1f, 5000f, 260f, "ms", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamAShape, "a_shape", "A Curve", -1f, 1f, 0.35f),
                new ParameterDescriptor(ParamACycle, "a_cycle", "A Cycle", 0f, 1f, 1f, "", ParameterScale.Bool),
                new ParameterDescriptor(ParamAAtten, "a_atten", "A Atten", -1f, 1f, 1f),
                new ParameterDescriptor(ParamBRiseMs, "b_rise_ms", "B Rise", 1f, 5000f, 160f, "ms", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamBFallMs, "b_fall_ms", "B Fall", 1f, 5000f, 580f, "ms", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamBShape, "b_shape", "B Curve", -1f, 1f, -0.25f),
                new ParameterDescriptor(ParamBCycle, "b_cycle", "B Cycle", 0f, 1f, 0f, "", ParameterScale.Bool),
                new ParameterDescriptor(ParamBAtten, "b_atten", "B Atten", -1f, 1f, 1f),
            ])
    {
        Reset();
    }

    public void TriggerManualA() => Interlocked.Exchange(ref _manualTrigAPending, 1);
    public void TriggerManualB() => Interlocked.Exchange(ref _manualTrigBPending, 1);

    public void CopyScopeTraces(Span<float> dstA, Span<float> dstB, Span<float> dstSum)
    {
        int n = Math.Min(ScopeHistoryLength, Math.Min(dstA.Length, Math.Min(dstB.Length, dstSum.Length)));
        int w = Volatile.Read(ref _traceWriteIdx);
        for (int i = 0; i < n; i++)
        {
            int idx = (w - n + i + ScopeHistoryLength * 2) % ScopeHistoryLength;
            dstA[i] = _traceA[idx];
            dstB[i] = _traceB[idx];
            dstSum[i] = _traceSum[idx];
        }
    }

    public override void Reset()
    {
        base.Reset();
        _chA = default;
        _chB = default;
        Array.Clear(_traceA);
        Array.Clear(_traceB);
        Array.Clear(_traceSum);
        _traceWriteIdx = 0;
        _traceDecimCounter = 0;
        Volatile.Write(ref _ledEorA, 0f);
        Volatile.Write(ref _ledEocB, 0f);
    }

    public override void Process(in ProcessContext ctx)
    {
        float aRiseBase = Math.Clamp(GetParameter(ParamARiseMs), 1f, 5000f);
        float aFallBase = Math.Clamp(GetParameter(ParamAFallMs), 1f, 5000f);
        float aShape = Math.Clamp(GetParameter(ParamAShape), -1f, 1f);
        bool aCycleParam = GetParameter(ParamACycle) >= 0.5f;
        float aAtten = Math.Clamp(GetParameter(ParamAAtten), -1f, 1f);

        float bRiseBase = Math.Clamp(GetParameter(ParamBRiseMs), 1f, 5000f);
        float bFallBase = Math.Clamp(GetParameter(ParamBFallMs), 1f, 5000f);
        float bShape = Math.Clamp(GetParameter(ParamBShape), -1f, 1f);
        bool bCycleParam = GetParameter(ParamBCycle) >= 0.5f;
        float bAtten = Math.Clamp(GetParameter(ParamBAtten), -1f, 1f);

        float[]? trigA = ctx.IsInputConnected(InTrigA) ? ctx.GetCvIn(InTrigA).Values : null;
        float[]? sigA = ctx.IsInputConnected(InSignalA) ? ctx.GetCvIn(InSignalA).Values : null;
        float[]? rateCvA = ctx.IsInputConnected(InRateCvA) ? ctx.GetCvIn(InRateCvA).Values : null;

        float[]? trigB = ctx.IsInputConnected(InTrigB) ? ctx.GetCvIn(InTrigB).Values : null;
        float[]? sigB = ctx.IsInputConnected(InSignalB) ? ctx.GetCvIn(InSignalB).Values : null;
        float[]? rateCvB = ctx.IsInputConnected(InRateCvB) ? ctx.GetCvIn(InRateCvB).Values : null;

        float[]? cycleCv = ctx.IsInputConnected(InCycleCv) ? ctx.GetCvIn(InCycleCv).Values : null;

        float[] outA = ctx.GetCvOut(OutA).Values;
        float[] outB = ctx.GetCvOut(OutB).Values;
        float[] outSum = ctx.GetCvOut(OutSum).Values;
        float[] outOr = ctx.GetCvOut(OutOr).Values;
        float[] outEorA = ctx.GetCvOut(OutEorA).Values;
        float[] outEocB = ctx.GetCvOut(OutEocB).Values;

        bool manualA = Interlocked.Exchange(ref _manualTrigAPending, 0) != 0;
        bool manualB = Interlocked.Exchange(ref _manualTrigBPending, 0) != 0;

        int pulseSamples = Math.Max(4, (int)(ctx.SampleRate * 0.005));
        int decimStep = Math.Max(1, ctx.SampleRate / 90); // ~1 sec trace window across 96 samples
        float invSr = 1f / ctx.SampleRate;

        float eorMax = 0f;
        float eocMax = 0f;

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            bool extCycle = cycleCv is not null && cycleCv[i] >= 0.5f;

            float rateScaleA = rateCvA is not null ? MathF.Pow(2f, Math.Clamp(rateCvA[i], -3f, 3f) * 2f) : 1f;
            float rateScaleB = rateCvB is not null ? MathF.Pow(2f, Math.Clamp(rateCvB[i], -3f, 3f) * 2f) : 1f;

            float rawA = StepChannel(
                ref _chA,
                trigSample: trigA is not null ? trigA[i] : 0f,
                manualTrig: i == 0 && manualA,
                hasSlewSignal: sigA is not null,
                slewTarget: sigA is not null ? sigA[i] : 0f,
                riseSec: Math.Clamp(aRiseBase * 0.001f * rateScaleA, 0.0005f, 15f),
                fallSec: Math.Clamp(aFallBase * 0.001f * rateScaleA, 0.0005f, 15f),
                shape: aShape,
                cycle: aCycleParam || extCycle,
                invSr: invSr,
                pulseSamples: pulseSamples,
                out float eorPulseA,
                out _);

            float rawB = StepChannel(
                ref _chB,
                trigSample: trigB is not null ? trigB[i] : 0f,
                manualTrig: i == 0 && manualB,
                hasSlewSignal: sigB is not null,
                slewTarget: sigB is not null ? sigB[i] : 0f,
                riseSec: Math.Clamp(bRiseBase * 0.001f * rateScaleB, 0.0005f, 15f),
                fallSec: Math.Clamp(bFallBase * 0.001f * rateScaleB, 0.0005f, 15f),
                shape: bShape,
                cycle: bCycleParam || extCycle,
                invSr: invSr,
                pulseSamples: pulseSamples,
                out _,
                out float eocPulseB);

            float va = rawA * aAtten;
            float vb = rawB * bAtten;
            float vSum = Math.Clamp(va + vb, -2f, 2f);
            float vOr = MathF.Max(va, vb);

            outA[i] = va;
            outB[i] = vb;
            outSum[i] = vSum;
            outOr[i] = vOr;
            outEorA[i] = eorPulseA;
            outEocB[i] = eocPulseB;

            if (eorPulseA > eorMax) eorMax = eorPulseA;
            if (eocPulseB > eocMax) eocMax = eocPulseB;

            if (++_traceDecimCounter >= decimStep)
            {
                _traceDecimCounter = 0;
                int w = _traceWriteIdx;
                _traceA[w] = va;
                _traceB[w] = vb;
                _traceSum[w] = vSum;
                Volatile.Write(ref _traceWriteIdx, (w + 1) % ScopeHistoryLength);
            }
        }

        Volatile.Write(ref _chA.LiveOut, outA[ctx.BlockSize - 1]);
        Volatile.Write(ref _chB.LiveOut, outB[ctx.BlockSize - 1]);
        Volatile.Write(ref _ledEorA, MathF.Max(eorMax, Volatile.Read(ref _ledEorA) * 0.72f));
        Volatile.Write(ref _ledEocB, MathF.Max(eocMax, Volatile.Read(ref _ledEocB) * 0.72f));
        UpdateCvMeter(ctx.GetCvOut(OutSum));
    }

    private static float StepChannel(
        ref ChannelState ch,
        float trigSample,
        bool manualTrig,
        bool hasSlewSignal,
        float slewTarget,
        float riseSec,
        float fallSec,
        float shape,
        bool cycle,
        float invSr,
        int pulseSamples,
        out float eorPulse,
        out float eocPulse)
    {
        bool risingEdge = (trigSample >= 0.5f && ch.PrevTrig < 0.5f) || manualTrig;
        ch.PrevTrig = trigSample;

        if (hasSlewSignal)
        {
            // Slew limiter / portamento / envelope follower mode!
            float diff = slewTarget - ch.Value;
            bool rising = diff > 0f;
            float timeSec = rising ? riseSec : fallSec;
            float linearRate = invSr / MathF.Max(0.0005f, timeSec);

            // Blend between linear constant-rate slew and exponential RC slew via shape (-1..+1)
            float expBlend = MathF.Abs(shape);
            float rcAlpha = 1f - MathF.Exp(-invSr / MathF.Max(0.0002f, timeSec * 0.35f));

            float stepLin = MathF.Sign(diff) * MathF.Min(MathF.Abs(diff), linearRate);
            float stepExp = diff * rcAlpha;
            float delta = stepLin * (1f - expBlend) + stepExp * expBlend;

            float prevDiffSign = ch.WasRising ? 1f : -1f;
            ch.Value += delta;

            bool nowRising = diff > 1e-4f;
            if (ch.WasRising && !nowRising)
            {
                ch.EorRemaining = pulseSamples;
            }
            if (!ch.WasRising && MathF.Abs(diff) < 1e-4f && prevDiffSign < 0f && ch.HadFall)
            {
                ch.EocRemaining = pulseSamples;
                ch.HadFall = false;
            }
            if (!nowRising && diff < -1e-4f) ch.HadFall = true;
            ch.WasRising = nowRising;

            eorPulse = ch.EorRemaining > 0 ? 1f : 0f;
            eocPulse = ch.EocRemaining > 0 ? 1f : 0f;
            if (ch.EorRemaining > 0) ch.EorRemaining--;
            if (ch.EocRemaining > 0) ch.EocRemaining--;
            return ch.Value;
        }

        // Triggered AD Envelope or Self-Cycling Function Generator mode
        if (risingEdge)
        {
            ch.Phase = FuncPhase.Rise;
        }
        else if (cycle && ch.Phase == FuncPhase.Idle)
        {
            ch.Phase = FuncPhase.Rise;
        }

        if (ch.Phase == FuncPhase.Rise)
        {
            float linInc = invSr / MathF.Max(0.0005f, riseSec);
            ch.LinearPos += linInc;
            if (ch.LinearPos >= 1f)
            {
                ch.LinearPos = 1f;
                ch.Phase = FuncPhase.Fall;
                ch.EorRemaining = pulseSamples;
            }
            ch.Value = ShapeCurve(ch.LinearPos, shape);
        }
        else if (ch.Phase == FuncPhase.Fall)
        {
            float linDec = invSr / MathF.Max(0.0005f, fallSec);
            ch.LinearPos -= linDec;
            if (ch.LinearPos <= 0f)
            {
                ch.LinearPos = 0f;
                ch.Phase = cycle ? FuncPhase.Rise : FuncPhase.Idle;
                ch.EocRemaining = pulseSamples;
            }
            ch.Value = ShapeCurve(ch.LinearPos, shape);
        }
        else
        {
            ch.Value = 0f;
        }

        eorPulse = ch.EorRemaining > 0 ? 1f : 0f;
        eocPulse = ch.EocRemaining > 0 ? 1f : 0f;
        if (ch.EorRemaining > 0) ch.EorRemaining--;
        if (ch.EocRemaining > 0) ch.EocRemaining--;
        return ch.Value;
    }

    /// <summary>
    /// Shapes linear 0..1 ramp: shape = -1 (Logarithmic/fast onset), 0 (Linear), +1 (Exponential/snappy pluck).
    /// </summary>
    private static float ShapeCurve(float x, float shape)
    {
        float t = Math.Clamp(x, 0f, 1f);
        if (MathF.Abs(shape) < 0.01f) return t;
        // Exponent ranges from 0.28 (log) through 1.0 (linear) to 3.6 (exp)
        float exp = MathF.Pow(3.6f, shape);
        return MathF.Pow(t, exp);
    }

    private enum FuncPhase : byte
    {
        Idle = 0,
        Rise = 1,
        Fall = 2,
    }

    private struct ChannelState
    {
        public FuncPhase Phase;
        public float LinearPos;
        public float Value;
        public float PrevTrig;
        public bool WasRising;
        public bool HadFall;
        public int EorRemaining;
        public int EocRemaining;
        public float LiveOut;
    }
}
