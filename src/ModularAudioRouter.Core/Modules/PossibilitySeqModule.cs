using System.Text.Json;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

/// <summary>
/// PossibilitySeq — a clock-driven 16-step gate sequencer whose steps can be undecided ("?").
/// Each step is "0" (rest), "1" (hit), or "?" (collapses per Loop/Latch/Dice mode using per-step odds
/// or a width-1 balanced shuffle-bag, seeded deterministically from Seed).
/// </summary>
public sealed class PossibilitySeqModule : ModuleBase
{
    public const int InClock = 0;
    public const int InReset = 1;
    public const int InReroll = 2;

    public const int OutGate = 0;

    public const int ParamSteps = 0;
    public const int ParamMode = 1;
    public const int ParamBalanced = 2;
    public const int ParamSeed = 3;

    private const string DefaultPattern = "1?101?101?101?10"; // 4 ? -> 16 possible bars

    private readonly string[] _stepStates = new string[PossibilityMath.MaxSteps];
    private readonly float[] _stepOdds = new float[PossibilityMath.MaxSteps];

    // Real-time DSP state (audio thread owned)
    private DeterministicPossibilityRng _rng;
    private int _appliedSeed = int.MinValue;
    private readonly int[] _memo = new int[PossibilityMath.MaxSteps]; // -1 = uncollapsed, 0 = rest, 1 = hit
    private readonly int[] _bag = new int[2];
    private int _idx = -1;
    private bool _fires;
    private bool _prevClock;
    private bool _prevReset;
    private bool _prevReroll;
    private int _manualRerollPending;

    // UI telemetry (Volatile)
    private int _liveStep = -1;
    private readonly int[] _liveResolved = new int[PossibilityMath.MaxSteps];

    public override string TypeId => "possibility_seq";
    public override string DisplayName => "Possibility Seq";
    public override ModuleCategory Category => ModuleCategory.Cv;

    public int LiveStep => Volatile.Read(ref _liveStep);
    public int GetLiveResolvedStep(int index) => Volatile.Read(ref _liveResolved[Math.Clamp(index, 0, PossibilityMath.MaxSteps - 1)]);

    public string GetStepState(int index) => Volatile.Read(ref _stepStates[Math.Clamp(index, 0, PossibilityMath.MaxSteps - 1)]);
    public void SetStepState(int index, string state) =>
        Volatile.Write(ref _stepStates[Math.Clamp(index, 0, PossibilityMath.MaxSteps - 1)], PossibilityMath.NormalizeBitState(state));

    public float GetStepOdds(int index) => Volatile.Read(ref _stepOdds[Math.Clamp(index, 0, PossibilityMath.MaxSteps - 1)]);
    public void SetStepOdds(int index, float odds) =>
        Volatile.Write(ref _stepOdds[Math.Clamp(index, 0, PossibilityMath.MaxSteps - 1)], Math.Clamp(odds, 0f, 1f));

    public void CycleStepState(int index) => SetStepState(index, PossibilityMath.NextBitState(GetStepState(index)));

    public void TriggerManualReroll() => Interlocked.Exchange(ref _manualRerollPending, 1);

    public string FormatPossibilitiesReadout()
    {
        Span<string> snap = new string[PossibilityMath.MaxSteps];
        for (int i = 0; i < PossibilityMath.MaxSteps; i++) snap[i] = GetStepState(i);
        int steps = Math.Clamp((int)MathF.Round(GetParameter(ParamSteps)), 1, PossibilityMath.MaxSteps);
        return PossibilityMath.FormatBitPossibilities(snap, steps);
    }

    public PossibilitySeqModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InClock, "Clock In", PortKind.Cv, PortDirection.Input, "Rising edge (>0.5) advances one step"),
                new PortDescriptor(InReset, "Reset In", PortKind.Cv, PortDirection.Input, "Rising edge rewinds to step 1 without rerolling"),
                new PortDescriptor(InReroll, "Reroll In", PortKind.Cv, PortDirection.Input, "Rising edge draws a fresh take for undecided (?) steps"),
            ],
            [
                new PortDescriptor(OutGate, "Gate Out", PortKind.Cv, PortDirection.Output, "High while Clock is high and current step fires"),
            ],
            [
                new ParameterDescriptor(ParamSteps, "steps", "Steps", 1f, 16f, 16f),
                new ParameterDescriptor(ParamMode, "mode", "Mode", 0f, 2f, 0f, "", ParameterScale.Enum, PossibilityMath.ModeLabels),
                new ParameterDescriptor(ParamBalanced, "balanced", "Balanced Bag", 0f, 1f, 0f, "", ParameterScale.Bool),
                new ParameterDescriptor(ParamSeed, "seed", "Seed", 0f, 9999f, 1f),
            ])
    {
        LoadDefaultPattern();
        Reset();
    }

    public void LoadDefaultPattern()
    {
        for (int i = 0; i < PossibilityMath.MaxSteps; i++)
        {
            _stepStates[i] = DefaultPattern[i].ToString();
            _stepOdds[i] = 0.5f;
        }
    }

    public override void Reset()
    {
        base.Reset();
        _appliedSeed = int.MinValue;
        ResetInternalState(Math.Max(0, (int)MathF.Round(GetParameter(ParamSeed))));
    }

    private void ResetInternalState(int seed)
    {
        _appliedSeed = seed;
        _rng = new DeterministicPossibilityRng(seed);
        ClearTakeMemo();
        _idx = -1;
        _fires = false;
        _prevClock = false;
        _prevReset = false;
        _prevReroll = false;
        Volatile.Write(ref _liveStep, -1);
    }

    private void ClearTakeMemo()
    {
        Array.Fill(_memo, -1);
        _bag[0] = 0;
        _bag[1] = 0;
        for (int i = 0; i < PossibilityMath.MaxSteps; i++)
        {
            Volatile.Write(ref _liveResolved[i], -1);
        }
    }

    public override void Process(in ProcessContext ctx)
    {
        CvBuffer gateOut = ctx.GetCvOut(OutGate);
        int steps = Math.Clamp((int)MathF.Round(GetParameter(ParamSteps)), 1, PossibilityMath.MaxSteps);
        var mode = (PossibilityMode)Math.Clamp((int)MathF.Round(GetParameter(ParamMode)), 0, 2);
        bool balanced = GetParameter(ParamBalanced) >= 0.5f;
        int seed = Math.Max(0, (int)MathF.Round(GetParameter(ParamSeed)));

        if (seed != _appliedSeed)
        {
            ResetInternalState(seed);
        }

        if (Interlocked.Exchange(ref _manualRerollPending, 0) != 0)
        {
            ClearTakeMemo();
        }

        float[]? clockIn = ctx.IsInputConnected(InClock) ? ctx.GetCvIn(InClock).Values : null;
        float[]? resetIn = ctx.IsInputConnected(InReset) ? ctx.GetCvIn(InReset).Values : null;
        float[]? rerollIn = ctx.IsInputConnected(InReroll) ? ctx.GetCvIn(InReroll).Values : null;

        float[] dst = gateOut.Values;

        for (int n = 0; n < ctx.BlockSize; n++)
        {
            bool c = clockIn is not null && clockIn[n] >= 0.5f;
            bool r = resetIn is not null && resetIn[n] >= 0.5f;
            bool rr = rerollIn is not null && rerollIn[n] >= 0.5f;

            if (r && !_prevReset)
            {
                _idx = -1; // rewind without disturbing current take
            }
            _prevReset = r;

            if (rr && !_prevReroll)
            {
                ClearTakeMemo();
            }
            _prevReroll = rr;

            if (c && !_prevClock)
            {
                int nxt = (_idx + 1) % steps;
                if (mode == PossibilityMode.Loop && nxt == 0 && _idx != -1)
                {
                    ClearTakeMemo();
                }

                _idx = nxt;
                string state = GetStepState(_idx);
                if (state != "?")
                {
                    _fires = state == "1";
                    Volatile.Write(ref _liveResolved[_idx], _fires ? 1 : 0);
                }
                else if (mode == PossibilityMode.Dice)
                {
                    _fires = ResolveStepWithInternalRng(state, GetStepOdds(_idx), balanced);
                    Volatile.Write(ref _liveResolved[_idx], _fires ? 1 : 0);
                }
                else if (_memo[_idx] >= 0)
                {
                    _fires = _memo[_idx] == 1;
                }
                else
                {
                    _fires = ResolveStepWithInternalRng(state, GetStepOdds(_idx), balanced);
                    _memo[_idx] = _fires ? 1 : 0;
                    Volatile.Write(ref _liveResolved[_idx], _memo[_idx]);
                }
            }
            _prevClock = c;

            dst[n] = (c && _idx >= 0 && _fires) ? 1.0f : 0.0f;
        }

        Volatile.Write(ref _liveStep, _idx);
        UpdateCvMeter(gateOut);
    }

    private bool ResolveStepWithInternalRng(string state, float odds, bool balanced)
    {
        // Local inline version avoiding delegate closure allocation on the real-time audio thread!
        if (state == "1") return true;
        if (state == "0") return false;

        if (balanced && MathF.Abs(odds - 0.5f) < 1e-5f)
        {
            int restCount = _bag[0];
            int hitCount = _bag[1];
            int val;
            if (restCount < hitCount) val = 0;
            else if (hitCount < restCount) val = 1;
            else val = _rng.NextUnitDouble() < 0.5 ? 1 : 0;
            _bag[val]++;
            return val == 1;
        }

        return _rng.NextUnitDouble() < Math.Clamp(odds, 0f, 1f);
    }

    public override void WriteCustomState(Utf8JsonWriter writer)
    {
        writer.WriteStartArray("steps");
        for (int i = 0; i < PossibilityMath.MaxSteps; i++)
        {
            writer.WriteStartObject();
            writer.WriteString("state", GetStepState(i));
            writer.WriteNumber("p", GetStepOdds(i));
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
    }

    public override void ReadCustomState(JsonElement element)
    {
        if (!element.TryGetProperty("steps", out JsonElement arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        int i = 0;
        foreach (JsonElement item in arr.EnumerateArray())
        {
            if (i >= PossibilityMath.MaxSteps) break;
            if (item.TryGetProperty("state", out JsonElement s) && s.ValueKind == JsonValueKind.String)
            {
                SetStepState(i, s.GetString() ?? "0");
            }
            if (item.TryGetProperty("p", out JsonElement p) && p.TryGetSingle(out float fp))
            {
                SetStepOdds(i, fp);
            }
            i++;
        }
    }
}
