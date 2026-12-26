using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

public enum ComparatorMode
{
    AboveThreshold = 0,
    InsideWindow = 1,
    OutsideWindow = 2,
}

public enum Logic3Mode
{
    Or = 0,
    Nand = 1,
    Nor = 2,
}

/// <summary>
/// Eurorack CV Logic, Analog Window Comparator &amp; Mutable Instruments Branches-style Bernoulli Coin-Flip Gate.
/// - Boolean Gate Logic: simultaneous AND, XOR, and selectable OR/NAND/NOR on Gate A &amp; B
/// - Analog Window Comparator: converts any continuous LFO/Envelope/Audio CV into crisp rhythmic gates
/// - Bernoulli Gate Router: probabilistically splits incoming triggers between Out A and Out B (with Toggle mode &amp; Prob CV).
/// Zero allocations and zero locks on the real-time audio thread.
/// </summary>
public sealed class CvLogicBernoulliModule : ModuleBase
{
    public const int InGateA = 0;
    public const int InGateB = 1;
    public const int InCompareCv = 2;
    public const int InCoinTrig = 3;
    public const int InProbCv = 4;

    public const int OutAnd = 0;
    public const int OutXor = 1;
    public const int OutLogic3 = 2;
    public const int OutCompare = 3;
    public const int OutCoinA = 4;
    public const int OutCoinB = 5;

    public const int ParamCompCenter = 0;
    public const int ParamCompWidth = 1;
    public const int ParamCompMode = 2;
    public const int ParamCoinProb = 3;
    public const int ParamCoinToggle = 4;
    public const int ParamLogic3Mode = 5;

    public static readonly string[] CompModeLabels = ["Above Threshold", "Inside Window", "Outside Window"];
    public static readonly string[] Logic3Labels = ["OR", "NAND", "NOR"];

    private float _prevCoinTrig;
    private bool _coinRoutedToB;
    private uint _rngState = 0xBADC0FFEu;

    private float _ledAnd, _ledXor, _ledLogic3, _ledComp, _ledCoinA, _ledCoinB;
    private float _liveCompareSignal;

    public override string TypeId => "cv_logic";
    public override string DisplayName => "CV Logic & Bernoulli Gate";
    public override ModuleCategory Category => ModuleCategory.Cv;

    public float LedAnd => Volatile.Read(ref _ledAnd);
    public float LedXor => Volatile.Read(ref _ledXor);
    public float LedLogic3 => Volatile.Read(ref _ledLogic3);
    public float LedComp => Volatile.Read(ref _ledComp);
    public float LedCoinA => Volatile.Read(ref _ledCoinA);
    public float LedCoinB => Volatile.Read(ref _ledCoinB);
    public float LiveCompareSignal => Volatile.Read(ref _liveCompareSignal);

    public CvLogicBernoulliModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InGateA, "Gate A In", PortKind.Cv, PortDirection.Input, "Boolean input A (>0.5 High); also fallback trigger for Bernoulli if Coin In unpatched"),
                new PortDescriptor(InGateB, "Gate B In", PortKind.Cv, PortDirection.Input, "Boolean input B (>0.5 High)"),
                new PortDescriptor(InCompareCv, "Compare In", PortKind.Cv, PortDirection.Input, "Analog CV or Audio for Threshold / Window Comparator"),
                new PortDescriptor(InCoinTrig, "Coin Trig In", PortKind.Cv, PortDirection.Input, "Gate/Trigger to flip probabilistically to Coin Out A or B"),
                new PortDescriptor(InProbCv, "Prob B CV", PortKind.Cv, PortDirection.Input, "Modulates Bernoulli Branch B probability (-1..+1)"),
            ],
            [
                new PortDescriptor(OutAnd, "Logic AND", PortKind.Cv, PortDirection.Output, "1.0 V when both Gate A and Gate B are High"),
                new PortDescriptor(OutXor, "Logic XOR", PortKind.Cv, PortDirection.Output, "1.0 V when Gate A and Gate B differ (polyrhythmic ring logic)"),
                new PortDescriptor(OutLogic3, "OR / NAND / NOR", PortKind.Cv, PortDirection.Output, "Selectable OR, NAND, or NOR gate logic"),
                new PortDescriptor(OutCompare, "Compare Gate", PortKind.Cv, PortDirection.Output, "1.0 V when Compare In satisfies Threshold / Window condition"),
                new PortDescriptor(OutCoinA, "Coin Out A", PortKind.Cv, PortDirection.Output, "Bernoulli Branch A gate output"),
                new PortDescriptor(OutCoinB, "Coin Out B", PortKind.Cv, PortDirection.Output, "Bernoulli Branch B gate output"),
            ],
            [
                new ParameterDescriptor(ParamCompCenter, "comp_center", "Comp Level", -1f, 1f, 0.25f, "V"),
                new ParameterDescriptor(ParamCompWidth, "comp_width", "Window Size", 0.02f, 1.0f, 0.30f, "V"),
                new ParameterDescriptor(ParamCompMode, "comp_mode", "Comp Mode", 0f, 2f, 1f, "", ParameterScale.Enum, CompModeLabels),
                new ParameterDescriptor(ParamCoinProb, "coin_prob", "Bernoulli A<->B", 0f, 1f, 0.50f),
                new ParameterDescriptor(ParamCoinToggle, "coin_toggle", "Toggle Latch", 0f, 1f, 0f, "", ParameterScale.Bool),
                new ParameterDescriptor(ParamLogic3Mode, "logic3_mode", "3rd Logic Op", 0f, 2f, 0f, "", ParameterScale.Enum, Logic3Labels),
            ])
    {
        Reset();
    }

    public override void Reset()
    {
        base.Reset();
        _prevCoinTrig = 0f;
        _coinRoutedToB = false;
        _rngState = 0xBADC0FFEu ^ ((uint)Id * 2654435761u);
        Volatile.Write(ref _ledAnd, 0f);
        Volatile.Write(ref _ledXor, 0f);
        Volatile.Write(ref _ledLogic3, 0f);
        Volatile.Write(ref _ledComp, 0f);
        Volatile.Write(ref _ledCoinA, 0f);
        Volatile.Write(ref _ledCoinB, 0f);
        Volatile.Write(ref _liveCompareSignal, 0f);
    }

    public override void Process(in ProcessContext ctx)
    {
        float compCenter = Math.Clamp(GetParameter(ParamCompCenter), -1f, 1f);
        float compHalfW = Math.Clamp(GetParameter(ParamCompWidth), 0.02f, 1.0f) * 0.5f;
        var compMode = (ComparatorMode)Math.Clamp((int)MathF.Round(GetParameter(ParamCompMode)), 0, 2);
        float coinProbBase = Math.Clamp(GetParameter(ParamCoinProb), 0f, 1f);
        bool coinToggle = GetParameter(ParamCoinToggle) >= 0.5f;
        var logic3Mode = (Logic3Mode)Math.Clamp((int)MathF.Round(GetParameter(ParamLogic3Mode)), 0, 2);

        float[]? gateA = ctx.IsInputConnected(InGateA) ? ctx.GetCvIn(InGateA).Values : null;
        float[]? gateB = ctx.IsInputConnected(InGateB) ? ctx.GetCvIn(InGateB).Values : null;
        float[]? compIn = ctx.IsInputConnected(InCompareCv) ? ctx.GetCvIn(InCompareCv).Values : null;
        float[]? coinIn = ctx.IsInputConnected(InCoinTrig) ? ctx.GetCvIn(InCoinTrig).Values : null;
        float[]? probCv = ctx.IsInputConnected(InProbCv) ? ctx.GetCvIn(InProbCv).Values : null;

        float[] outAnd = ctx.GetCvOut(OutAnd).Values;
        float[] outXor = ctx.GetCvOut(OutXor).Values;
        float[] outL3 = ctx.GetCvOut(OutLogic3).Values;
        float[] outComp = ctx.GetCvOut(OutCompare).Values;
        float[] outCoinA = ctx.GetCvOut(OutCoinA).Values;
        float[] outCoinB = ctx.GetCvOut(OutCoinB).Values;

        float mAnd = 0f, mXor = 0f, mL3 = 0f, mComp = 0f, mA = 0f, mB = 0f;
        float lastCompSig = 0f;

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            bool a = gateA is not null && gateA[i] >= 0.5f;
            bool b = gateB is not null && gateB[i] >= 0.5f;

            float vAnd = (a && b) ? 1f : 0f;
            float vXor = (a ^ b) ? 1f : 0f;
            float vL3 = logic3Mode switch
            {
                Logic3Mode.Nand => !(a && b) ? 1f : 0f,
                Logic3Mode.Nor => !(a || b) ? 1f : 0f,
                _ => (a || b) ? 1f : 0f,
            };

            // Analog Threshold / Window Comparator
            float cSig = compIn is not null ? compIn[i] : 0f;
            lastCompSig = cSig;
            bool compHigh = compMode switch
            {
                ComparatorMode.AboveThreshold => cSig >= compCenter,
                ComparatorMode.InsideWindow => MathF.Abs(cSig - compCenter) <= compHalfW,
                _ => MathF.Abs(cSig - compCenter) > compHalfW,
            };
            float vComp = compHigh ? 1f : 0f;

            // Bernoulli Gate (falls back cleanly to Gate A or Compare Out when Coin Trig In is unpatched!)
            float trigSig = coinIn is not null
                ? coinIn[i]
                : (gateA is not null ? gateA[i] : vComp);
            bool trigHigh = trigSig >= 0.5f;
            bool trigRise = trigHigh && _prevCoinTrig < 0.5f;
            _prevCoinTrig = trigSig;

            if (trigRise)
            {
                float pB = Math.Clamp(coinProbBase + (probCv is not null ? probCv[i] * 0.5f : 0f), 0f, 1f);
                bool flipHit = pB >= 0.999f || (pB > 0.001f && NextRandom01() < pB);
                if (coinToggle)
                {
                    if (flipHit) _coinRoutedToB = !_coinRoutedToB;
                }
                else
                {
                    _coinRoutedToB = flipHit;
                }
            }

            float vCoinA = (trigHigh && !_coinRoutedToB) ? 1f : 0f;
            float vCoinB = (trigHigh && _coinRoutedToB) ? 1f : 0f;

            outAnd[i] = vAnd;
            outXor[i] = vXor;
            outL3[i] = vL3;
            outComp[i] = vComp;
            outCoinA[i] = vCoinA;
            outCoinB[i] = vCoinB;

            if (vAnd > mAnd) mAnd = vAnd;
            if (vXor > mXor) mXor = vXor;
            if (vL3 > mL3) mL3 = vL3;
            if (vComp > mComp) mComp = vComp;
            if (vCoinA > mA) mA = vCoinA;
            if (vCoinB > mB) mB = vCoinB;
        }

        Volatile.Write(ref _liveCompareSignal, lastCompSig);
        Volatile.Write(ref _ledAnd, MathF.Max(mAnd, Volatile.Read(ref _ledAnd) * 0.72f));
        Volatile.Write(ref _ledXor, MathF.Max(mXor, Volatile.Read(ref _ledXor) * 0.72f));
        Volatile.Write(ref _ledLogic3, MathF.Max(mL3, Volatile.Read(ref _ledLogic3) * 0.72f));
        Volatile.Write(ref _ledComp, MathF.Max(mComp, Volatile.Read(ref _ledComp) * 0.72f));
        Volatile.Write(ref _ledCoinA, MathF.Max(mA, Volatile.Read(ref _ledCoinA) * 0.72f));
        Volatile.Write(ref _ledCoinB, MathF.Max(mB, Volatile.Read(ref _ledCoinB) * 0.72f));
        UpdateCvMeter(ctx.GetCvOut(OutCompare));
    }

    private float NextRandom01()
    {
        uint x = _rngState;
        if (x == 0) x = 0x12345678u;
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        _rngState = x;
        return (x & 0x00FF_FFFFu) / 16777216.0f;
    }
}
