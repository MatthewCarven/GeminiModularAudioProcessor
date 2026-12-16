using System.Text.Json;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

/// <summary>
/// Shared zero-allocation collapsing route register state machine used by both
/// PossibilitySelectorModule (1-to-4 Gate/CV) and PossibilityAudioRouterModule (1-to-4 Stereo Audio).
/// </summary>
public sealed class PossibilityRouteEngine
{
    public const string DefaultRoutePattern = "1?3?2?3?1?3?2?3?"; // 8 ? -> 65,536 possible bars

    private readonly int[] _stepMasks = new int[PossibilityMath.MaxSteps];
    private readonly int[] _memo = new int[PossibilityMath.MaxSteps]; // -1 = uncollapsed, 0..4 = resolved route
    private readonly int[] _bag = new int[PossibilityMath.RouteOutputCount];
    private readonly int[] _liveResolved = new int[PossibilityMath.MaxSteps];

    private DeterministicPossibilityRng _rng;
    private int _appliedSeed = int.MinValue;
    private int _idx = -1;
    private int _currentRoute;
    private bool _prevStep;
    private bool _prevReset;
    private bool _prevReroll;
    private int _manualRerollPending;

    private int _liveStep = -1;
    private int _liveRoute;

    public int LiveStep => Volatile.Read(ref _liveStep);
    public int LiveRoute => Volatile.Read(ref _liveRoute);
    public int GetLiveResolvedRoute(int index) => Volatile.Read(ref _liveResolved[Math.Clamp(index, 0, PossibilityMath.MaxSteps - 1)]);

    public int GetStepMask(int index) => Volatile.Read(ref _stepMasks[Math.Clamp(index, 0, PossibilityMath.MaxSteps - 1)]);
    public void SetStepMask(int index, int mask) =>
        Volatile.Write(ref _stepMasks[Math.Clamp(index, 0, PossibilityMath.MaxSteps - 1)], mask & PossibilityMath.FullRouteMask);

    public string GetStepState(int index) => PossibilityMath.FormatRouteMask(GetStepMask(index));
    public void SetStepState(int index, string state) => SetStepMask(index, PossibilityMath.ParseRouteMask(state));
    public void CycleStepState(int index) => SetStepState(index, PossibilityMath.NextRouteState(GetStepState(index)));

    public void TriggerManualReroll() => Interlocked.Exchange(ref _manualRerollPending, 1);

    public PossibilityRouteEngine()
    {
        LoadDefaultRoutes();
        Reset(seed: 1);
    }

    public void LoadDefaultRoutes()
    {
        for (int i = 0; i < PossibilityMath.MaxSteps; i++)
        {
            _stepMasks[i] = PossibilityMath.ParseRouteMask(DefaultRoutePattern[i].ToString());
        }
    }

    public string FormatPossibilitiesReadout(int activeSteps)
    {
        Span<int> snap = stackalloc int[PossibilityMath.MaxSteps];
        for (int i = 0; i < PossibilityMath.MaxSteps; i++) snap[i] = GetStepMask(i);
        return PossibilityMath.FormatRoutePossibilities(snap, activeSteps);
    }

    public void Reset(int seed)
    {
        _appliedSeed = seed;
        _rng = new DeterministicPossibilityRng(seed);
        ClearTakeMemo();
        _idx = -1;
        _currentRoute = 0;
        _prevStep = false;
        _prevReset = false;
        _prevReroll = false;
        Volatile.Write(ref _liveStep, -1);
        Volatile.Write(ref _liveRoute, 0);
    }

    public void BeginBlock(int seed)
    {
        if (seed != _appliedSeed)
        {
            Reset(seed);
        }

        if (Interlocked.Exchange(ref _manualRerollPending, 0) != 0)
        {
            ClearTakeMemo();
        }
    }

    /// <summary>
    /// Advances one sample of stepper/reset/reroll edge logic and returns the active route (0 = rest, 1..4 = Out 1..4).
    /// Zero allocations on the audio thread.
    /// </summary>
    public int StepSample(
        bool stepHigh,
        bool resetHigh,
        bool rerollHigh,
        int activeSteps,
        PossibilityMode mode,
        bool balanced,
        ReadOnlySpan<float> weights)
    {
        if (resetHigh && !_prevReset)
        {
            _idx = -1; // rewind without disturbing current take
        }
        _prevReset = resetHigh;

        if (rerollHigh && !_prevReroll)
        {
            ClearTakeMemo();
        }
        _prevReroll = rerollHigh;

        if (stepHigh && !_prevStep)
        {
            int nxt = (_idx + 1) % activeSteps;
            if (mode == PossibilityMode.Loop && nxt == 0 && _idx != -1)
            {
                ClearTakeMemo();
            }

            _idx = nxt;
            int mask = GetStepMask(_idx);
            int candCount = PossibilityMath.CountRouteCandidates(mask);

            if (candCount == 0)
            {
                _currentRoute = 0;
                Volatile.Write(ref _liveResolved[_idx], 0);
            }
            else if (candCount == 1)
            {
                _currentRoute = System.Numerics.BitOperations.TrailingZeroCount((uint)mask) + 1;
                Volatile.Write(ref _liveResolved[_idx], _currentRoute);
            }
            else if (mode == PossibilityMode.Dice)
            {
                _currentRoute = ResolveMaskInline(mask, weights, balanced);
                Volatile.Write(ref _liveResolved[_idx], _currentRoute);
            }
            else if (_memo[_idx] >= 0)
            {
                _currentRoute = _memo[_idx];
            }
            else
            {
                _currentRoute = ResolveMaskInline(mask, weights, balanced);
                _memo[_idx] = _currentRoute;
                Volatile.Write(ref _liveResolved[_idx], _currentRoute);
            }
        }
        _prevStep = stepHigh;

        return _idx >= 0 ? _currentRoute : 0;
    }

    public void PublishTelemetry()
    {
        Volatile.Write(ref _liveStep, _idx);
        Volatile.Write(ref _liveRoute, _idx >= 0 ? _currentRoute : 0);
    }

    private void ClearTakeMemo()
    {
        Array.Fill(_memo, -1);
        Array.Clear(_bag);
        for (int i = 0; i < PossibilityMath.MaxSteps; i++)
        {
            Volatile.Write(ref _liveResolved[i], -1);
        }
    }

    private int ResolveMaskInline(int mask, ReadOnlySpan<float> weights, bool balanced)
    {
        Span<int> cands = stackalloc int[PossibilityMath.RouteOutputCount];
        int candCount = 0;
        for (int k = 0; k < PossibilityMath.RouteOutputCount; k++)
        {
            if ((mask & (1 << k)) != 0)
            {
                cands[candCount++] = k + 1;
            }
        }

        if (candCount == 0) return 0;
        if (candCount == 1) return cands[0];

        Span<double> w = stackalloc double[PossibilityMath.RouteOutputCount];
        double total = 0.0;
        for (int i = 0; i < candCount; i++)
        {
            double wk = Math.Max(0.0, weights[cands[i] - 1]);
            w[i] = wk;
            total += wk;
        }

        if (total <= 0.0)
        {
            for (int i = 0; i < candCount; i++) w[i] = 1.0;
            total = candCount;
        }

        bool fair = true;
        for (int i = 1; i < candCount; i++)
        {
            if (Math.Abs(w[i] - w[0]) > 1e-6)
            {
                fair = false;
                break;
            }
        }

        if (balanced && fair)
        {
            int lo = int.MaxValue;
            for (int i = 0; i < candCount; i++)
            {
                int b = _bag[cands[i] - 1];
                if (b < lo) lo = b;
            }

            Span<int> eligible = stackalloc int[PossibilityMath.RouteOutputCount];
            int eligibleCount = 0;
            for (int i = 0; i < candCount; i++)
            {
                int cand = cands[i];
                if (_bag[cand - 1] == lo)
                {
                    eligible[eligibleCount++] = cand;
                }
            }

            int pick = eligibleCount == 1
                ? eligible[0]
                : eligible[Math.Min(eligibleCount - 1, (int)(_rng.NextUnitDouble() * eligibleCount))];
            _bag[pick - 1]++;
            return pick;
        }

        double u = _rng.NextUnitDouble() * total;
        double acc = 0.0;
        for (int i = 0; i < candCount; i++)
        {
            acc += w[i];
            if (u < acc) return cands[i];
        }

        return cands[candCount - 1];
    }

    public void WriteJson(Utf8JsonWriter writer)
    {
        writer.WriteStartArray("routes");
        for (int i = 0; i < PossibilityMath.MaxSteps; i++)
        {
            writer.WriteStringValue(GetStepState(i));
        }
        writer.WriteEndArray();
    }

    public void ReadJson(JsonElement element)
    {
        if (!element.TryGetProperty("routes", out JsonElement arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        int i = 0;
        foreach (JsonElement item in arr.EnumerateArray())
        {
            if (i >= PossibilityMath.MaxSteps) break;
            if (item.ValueKind == JsonValueKind.String)
            {
                SetStepState(i, item.GetString() ?? "0");
            }
            i++;
        }
    }
}

/// <summary>
/// PossibilitySelector — a clocked 1-to-4 gate/CV router whose routes can be undecided ("?" or subsets like "13").
/// Supports both Sequencer reading (Clock patched) and Distributor reading (Clock unpatched -> In steps the register).
/// </summary>
public sealed class PossibilitySelectorModule : ModuleBase
{
    public const int InGate = 0;
    public const int InClock = 1;
    public const int InReset = 2;
    public const int InReroll = 3;

    public const int Out1 = 0;
    public const int Out2 = 1;
    public const int Out3 = 2;
    public const int Out4 = 3;

    public const int ParamSteps = 0;
    public const int ParamMode = 1;
    public const int ParamBalanced = 2;
    public const int ParamSeed = 3;
    public const int ParamWeight1 = 4;
    public const int ParamWeight2 = 5;
    public const int ParamWeight3 = 6;
    public const int ParamWeight4 = 7;

    public PossibilityRouteEngine RouteEngine { get; } = new();

    public override string TypeId => "possibility_selector";
    public override string DisplayName => "Possibility Selector";
    public override ModuleCategory Category => ModuleCategory.Cv;

    public PossibilitySelectorModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InGate, "Gate In", PortKind.Cv, PortDirection.Input, "Gate to route (if Clock unpatched, its own rising edges step the register)"),
                new PortDescriptor(InClock, "Clock In", PortKind.Cv, PortDirection.Input, "Optional step clock; if Gate In is unpatched, Clock itself is routed"),
                new PortDescriptor(InReset, "Reset In", PortKind.Cv, PortDirection.Input, "Rising edge rewinds to step 1 without rerolling"),
                new PortDescriptor(InReroll, "Reroll In", PortKind.Cv, PortDirection.Input, "Rising edge draws a fresh take for all open steps"),
            ],
            [
                new PortDescriptor(Out1, "Out 1", PortKind.Cv, PortDirection.Output, "Routed gate output 1"),
                new PortDescriptor(Out2, "Out 2", PortKind.Cv, PortDirection.Output, "Routed gate output 2"),
                new PortDescriptor(Out3, "Out 3", PortKind.Cv, PortDirection.Output, "Routed gate output 3"),
                new PortDescriptor(Out4, "Out 4", PortKind.Cv, PortDirection.Output, "Routed gate output 4"),
            ],
            [
                new ParameterDescriptor(ParamSteps, "steps", "Steps", 1f, 16f, 16f),
                new ParameterDescriptor(ParamMode, "mode", "Mode", 0f, 2f, 0f, "", ParameterScale.Enum, PossibilityMath.ModeLabels),
                new ParameterDescriptor(ParamBalanced, "balanced", "Balanced Bag", 0f, 1f, 0f, "", ParameterScale.Bool),
                new ParameterDescriptor(ParamSeed, "seed", "Seed", 0f, 9999f, 1f),
                new ParameterDescriptor(ParamWeight1, "weight1", "Weight 1", 0f, 1f, 1f),
                new ParameterDescriptor(ParamWeight2, "weight2", "Weight 2", 0f, 1f, 1f),
                new ParameterDescriptor(ParamWeight3, "weight3", "Weight 3", 0f, 1f, 1f),
                new ParameterDescriptor(ParamWeight4, "weight4", "Weight 4", 0f, 1f, 1f),
            ])
    {
        Reset();
    }

    public override void Reset()
    {
        base.Reset();
        RouteEngine.Reset(Math.Max(0, (int)MathF.Round(GetParameter(ParamSeed))));
    }

    public override void Process(in ProcessContext ctx)
    {
        int steps = Math.Clamp((int)MathF.Round(GetParameter(ParamSteps)), 1, PossibilityMath.MaxSteps);
        var mode = (PossibilityMode)Math.Clamp((int)MathF.Round(GetParameter(ParamMode)), 0, 2);
        bool balanced = GetParameter(ParamBalanced) >= 0.5f;
        int seed = Math.Max(0, (int)MathF.Round(GetParameter(ParamSeed)));

        RouteEngine.BeginBlock(seed);

        Span<float> weights = stackalloc float[PossibilityMath.RouteOutputCount];
        weights[0] = GetParameter(ParamWeight1);
        weights[1] = GetParameter(ParamWeight2);
        weights[2] = GetParameter(ParamWeight3);
        weights[3] = GetParameter(ParamWeight4);

        bool hasIn = ctx.IsInputConnected(InGate);
        bool hasClock = ctx.IsInputConnected(InClock);
        float[]? gateIn = hasIn ? ctx.GetCvIn(InGate).Values : null;
        float[]? clockIn = hasClock ? ctx.GetCvIn(InClock).Values : null;
        float[]? resetIn = ctx.IsInputConnected(InReset) ? ctx.GetCvIn(InReset).Values : null;
        float[]? rerollIn = ctx.IsInputConnected(InReroll) ? ctx.GetCvIn(InReroll).Values : null;

        // Exact pysynthrack two-contract rule:
        // stepper = clock if patched else in; sig = in if patched else clock.
        float[]? stepper = clockIn ?? gateIn;
        float[]? sig = gateIn ?? clockIn;

        float[] o1 = ctx.GetCvOut(Out1).Values;
        float[] o2 = ctx.GetCvOut(Out2).Values;
        float[] o3 = ctx.GetCvOut(Out3).Values;
        float[] o4 = ctx.GetCvOut(Out4).Values;

        for (int n = 0; n < ctx.BlockSize; n++)
        {
            bool stepHigh = stepper is not null && stepper[n] >= 0.5f;
            bool resetHigh = resetIn is not null && resetIn[n] >= 0.5f;
            bool rerollHigh = rerollIn is not null && rerollIn[n] >= 0.5f;

            int activeRoute = RouteEngine.StepSample(stepHigh, resetHigh, rerollHigh, steps, mode, balanced, weights);
            bool sigHigh = sig is not null && sig[n] >= 0.5f;

            o1[n] = (sigHigh && activeRoute == 1) ? 1.0f : 0.0f;
            o2[n] = (sigHigh && activeRoute == 2) ? 1.0f : 0.0f;
            o3[n] = (sigHigh && activeRoute == 3) ? 1.0f : 0.0f;
            o4[n] = (sigHigh && activeRoute == 4) ? 1.0f : 0.0f;
        }

        RouteEngine.PublishTelemetry();
        UpdateCvMeter(ctx.GetCvOut(Math.Clamp(RouteEngine.LiveRoute - 1, 0, 3)));
    }

    public override void WriteCustomState(Utf8JsonWriter writer) => RouteEngine.WriteJson(writer);
    public override void ReadCustomState(JsonElement element) => RouteEngine.ReadJson(element);
}
