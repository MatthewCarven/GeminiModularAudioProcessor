using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

/// <summary>
/// 4-Channel Polyrhythmic Euclidean Rhythm Generator (Bjorklund / maximally even distribution).
/// Generates 4 simultaneous geometric drum/melody trigger rings (independent Steps 1..16, Hits 0..16,
/// Rotation 0..15, and Probability per lane) plus collision-aware Accent CV out and live Density/Rotate CV in.
/// Zero allocations on the real-time audio thread.
/// </summary>
public sealed class EuclideanRhythmModule : ModuleBase
{
    public const int LaneCount = 4;
    public const int ParamsPerLane = 4; // Steps, Hits, Rotation, Prob

    public const int InClock = 0;
    public const int InReset = 1;
    public const int InDensityCv = 2;
    public const int InRotateCv = 3;

    public const int OutTrig1 = 0;
    public const int OutTrig2 = 1;
    public const int OutTrig3 = 2;
    public const int OutTrig4 = 3;
    public const int OutAccentCv = 4;

    public static int LaneStepsParam(int lane) => lane * ParamsPerLane + 0;
    public static int LaneHitsParam(int lane) => lane * ParamsPerLane + 1;
    public static int LaneRotateParam(int lane) => lane * ParamsPerLane + 2;
    public static int LaneProbParam(int lane) => lane * ParamsPerLane + 3;

    public static readonly string[] LaneNames = ["L1 Kick", "L2 Snare", "L3 Hat", "L4 Perc"];

    private readonly int[] _laneStepIndex = new int[LaneCount];
    private readonly int[] _trigRemainingSamples = new int[LaneCount];
    private readonly float[] _laneTrigAmp = new float[LaneCount];
    private readonly int[] _liveStepIndex = new int[LaneCount];
    private readonly float[] _liveLaneLed = new float[LaneCount];

    private bool _prevClockHigh;
    private bool _prevResetHigh;
    private float _currentAccentCv = 0.5f;
    private uint _rngState = 0x5EED_E0C1u;

    public override string TypeId => "euclidean_rhythm";
    public override string DisplayName => "Euclidean Rhythm Gen";
    public override ModuleCategory Category => ModuleCategory.Cv;

    public int GetLiveStep(int lane) => (uint)lane < LaneCount ? Volatile.Read(ref _liveStepIndex[lane]) : 0;
    public float GetLiveLaneLed(int lane) => (uint)lane < LaneCount ? Volatile.Read(ref _liveLaneLed[lane]) : 0f;

    public EuclideanRhythmModule(int id)
        : base(id, BuildInputPorts(), BuildOutputPorts(), BuildParameters())
    {
        Reset();
    }

    private static IReadOnlyList<PortDescriptor> BuildInputPorts() =>
    [
        new PortDescriptor(InClock, "Clock In", PortKind.Cv, PortDirection.Input, "Rising edge (>0.5) advances all 4 Euclidean rings"),
        new PortDescriptor(InReset, "Reset In", PortKind.Cv, PortDirection.Input, "Rising edge resets all 4 rings to step 0"),
        new PortDescriptor(InDensityCv, "Density CV", PortKind.Cv, PortDirection.Input, "Adds/subtracts hits across all rings for live builds"),
        new PortDescriptor(InRotateCv, "Rotate CV", PortKind.Cv, PortDirection.Input, "Rotates polyrhythmic phase offsets dynamically"),
    ];

    private static IReadOnlyList<PortDescriptor> BuildOutputPorts() =>
    [
        new PortDescriptor(OutTrig1, "Lane 1 Trig", PortKind.Cv, PortDirection.Output, "Euclidean ring 1 trigger (ideal for Kick)"),
        new PortDescriptor(OutTrig2, "Lane 2 Trig", PortKind.Cv, PortDirection.Output, "Euclidean ring 2 trigger (ideal for Snare)"),
        new PortDescriptor(OutTrig3, "Lane 3 Trig", PortKind.Cv, PortDirection.Output, "Euclidean ring 3 trigger (ideal for Hi-Hat)"),
        new PortDescriptor(OutTrig4, "Lane 4 Trig", PortKind.Cv, PortDirection.Output, "Euclidean ring 4 trigger (ideal for Clap / Harp)"),
        new PortDescriptor(OutAccentCv, "Accent CV", PortKind.Cv, PortDirection.Output, "Collision-weighted rhythmic accent / velocity [0.3..1.0]"),
    ];

    private static IReadOnlyList<ParameterDescriptor> BuildParameters()
    {
        // Musical groove out of the box: 4/4 Kick (4,16,0), Syncopated Snare (3,16,4), Driving Hat (11,16,0), Poly Perc (5,12,2)
        int[] defSteps = [16, 16, 16, 12];
        int[] defHits = [4, 3, 11, 5];
        int[] defRot = [0, 4, 0, 2];

        var list = new List<ParameterDescriptor>(LaneCount * ParamsPerLane);
        for (int l = 0; l < LaneCount; l++)
        {
            int n = l + 1;
            list.Add(new ParameterDescriptor(LaneStepsParam(l), $"l{n}_steps", $"L{n} Steps", 1f, 16f, defSteps[l]));
            list.Add(new ParameterDescriptor(LaneHitsParam(l), $"l{n}_hits", $"L{n} Hits", 0f, 16f, defHits[l]));
            list.Add(new ParameterDescriptor(LaneRotateParam(l), $"l{n}_rot", $"L{n} Rotate", 0f, 15f, defRot[l]));
            list.Add(new ParameterDescriptor(LaneProbParam(l), $"l{n}_prob", $"L{n} Prob", 0f, 1f, 1.0f));
        }
        return list;
    }

    /// <summary>
    /// Maximally even Bjorklund / Euclidean rhythm predicate in O(1) time with zero allocations.
    /// When rotation == 0 and hits > 0, step 0 is always a downbeat hit.
    /// </summary>
    public static bool IsEuclideanHit(int step, int steps, int hits, int rotation)
    {
        int n = Math.Clamp(steps, 1, 16);
        int k = Math.Clamp(hits, 0, n);
        if (k <= 0) return false;
        if (k >= n) return true;

        int rot = ((rotation % n) + n) % n;
        int shifted = ((step - rot) % n + n) % n;
        return ((shifted * k) % n) < k;
    }

    public void ApplyGroovePreset(int presetIndex)
    {
        switch (presetIndex)
        {
            case 0: // 4/4 House
                SetLane(0, 16, 4, 0); SetLane(1, 16, 2, 4); SetLane(2, 16, 12, 2); SetLane(3, 16, 3, 6);
                break;
            case 1: // Cuban Tresillo & Cinquillo
                SetLane(0, 8, 3, 0); SetLane(1, 8, 2, 2); SetLane(2, 16, 11, 0); SetLane(3, 8, 5, 0);
                break;
            case 2: // Afro 5/12 Polyrhythm
                SetLane(0, 12, 4, 0); SetLane(1, 12, 3, 3); SetLane(2, 12, 7, 0); SetLane(3, 16, 5, 2);
                break;
            case 3: // Broken Techno / IDM (Odd step lengths!)
                SetLane(0, 16, 5, 0); SetLane(1, 15, 4, 4); SetLane(2, 13, 9, 1); SetLane(3, 11, 5, 3);
                break;
            default: // Musical Randomize
                var r = Random.Shared;
                int[] stepChoices = [8, 12, 16, 16, 15, 13];
                for (int l = 0; l < LaneCount; l++)
                {
                    int st = l == 0 ? 16 : stepChoices[r.Next(stepChoices.Length)];
                    int ht = l == 0 ? r.Next(3, 7) : l == 2 ? r.Next(6, st) : r.Next(2, Math.Max(3, st / 2));
                    SetLane(l, st, ht, r.Next(0, st));
                }
                break;
        }
    }

    private void SetLane(int lane, int steps, int hits, int rotate)
    {
        SetParameter(LaneStepsParam(lane), steps);
        SetParameter(LaneHitsParam(lane), hits);
        SetParameter(LaneRotateParam(lane), rotate);
    }

    public override void Reset()
    {
        base.Reset();
        for (int l = 0; l < LaneCount; l++)
        {
            _laneStepIndex[l] = -1; // First clock rising edge lands cleanly on step 0!
            _trigRemainingSamples[l] = 0;
            _laneTrigAmp[l] = 0f;
            Volatile.Write(ref _liveStepIndex[l], 0);
            Volatile.Write(ref _liveLaneLed[l], 0f);
        }
        _prevClockHigh = false;
        _prevResetHigh = false;
        _currentAccentCv = 0.5f;
    }

    public override void Process(in ProcessContext ctx)
    {
        float[]? clockIn = ctx.IsInputConnected(InClock) ? ctx.GetCvIn(InClock).Values : null;
        float[]? resetIn = ctx.IsInputConnected(InReset) ? ctx.GetCvIn(InReset).Values : null;
        float[]? densityIn = ctx.IsInputConnected(InDensityCv) ? ctx.GetCvIn(InDensityCv).Values : null;
        float[]? rotateIn = ctx.IsInputConnected(InRotateCv) ? ctx.GetCvIn(InRotateCv).Values : null;

        float[] out0 = ctx.GetCvOut(OutTrig1).Values;
        float[] out1 = ctx.GetCvOut(OutTrig2).Values;
        float[] out2 = ctx.GetCvOut(OutTrig3).Values;
        float[] out3 = ctx.GetCvOut(OutTrig4).Values;
        float[] outAcc = ctx.GetCvOut(OutAccentCv).Values;

        Span<int> stepsArr = stackalloc int[LaneCount];
        Span<int> hitsArr = stackalloc int[LaneCount];
        Span<int> rotArr = stackalloc int[LaneCount];
        Span<float> probArr = stackalloc float[LaneCount];

        for (int l = 0; l < LaneCount; l++)
        {
            stepsArr[l] = Math.Clamp((int)MathF.Round(GetParameter(LaneStepsParam(l))), 1, 16);
            hitsArr[l] = Math.Clamp((int)MathF.Round(GetParameter(LaneHitsParam(l))), 0, 16);
            rotArr[l] = Math.Clamp((int)MathF.Round(GetParameter(LaneRotateParam(l))), 0, 15);
            probArr[l] = Math.Clamp(GetParameter(LaneProbParam(l)), 0f, 1f);
        }

        int trigLen = Math.Max(8, (int)(ctx.SampleRate * 0.006)); // 6 ms crisp trigger

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            // Check Reset rising edge
            if (resetIn is not null)
            {
                bool rstHigh = resetIn[i] >= 0.5f;
                if (rstHigh && !_prevResetHigh)
                {
                    for (int l = 0; l < LaneCount; l++) _laneStepIndex[l] = -1;
                }
                _prevResetHigh = rstHigh;
            }
            else
            {
                _prevResetHigh = false;
            }

            // Check Clock rising edge
            if (clockIn is not null)
            {
                bool clkHigh = clockIn[i] >= 0.5f;
                if (clkHigh && !_prevClockHigh)
                {
                    int densityOffset = densityIn is not null ? (int)MathF.Round(densityIn[i] * 6f) : 0;
                    int rotOffset = rotateIn is not null ? (int)MathF.Round(rotateIn[i] * 8f) : 0;
                    int simultaneousHits = 0;

                    for (int l = 0; l < LaneCount; l++)
                    {
                        int n = stepsArr[l];
                        int nextStep = (_laneStepIndex[l] + 1) % n;
                        _laneStepIndex[l] = nextStep;
                        Volatile.Write(ref _liveStepIndex[l], nextStep);

                        int effHits = Math.Clamp(hitsArr[l] + densityOffset, 0, n);
                        int effRot = rotArr[l] + rotOffset;

                        if (IsEuclideanHit(nextStep, n, effHits, effRot))
                        {
                            float p = probArr[l];
                            if (p >= 0.999f || NextRandom01() <= p)
                            {
                                _trigRemainingSamples[l] = trigLen;
                                _laneTrigAmp[l] = nextStep == 0 ? 1.0f : 0.85f;
                                Volatile.Write(ref _liveLaneLed[l], 1.0f);
                                simultaneousHits++;
                            }
                        }
                    }

                    _currentAccentCv = simultaneousHits switch
                    {
                        >= 3 => 1.0f,
                        2 => 0.80f,
                        1 => 0.58f,
                        _ => 0.30f,
                    };
                }
                _prevClockHigh = clkHigh;
            }
            else
            {
                _prevClockHigh = false;
            }

            out0[i] = EmitLaneSample(0);
            out1[i] = EmitLaneSample(1);
            out2[i] = EmitLaneSample(2);
            out3[i] = EmitLaneSample(3);
            outAcc[i] = _currentAccentCv;
        }

        for (int l = 0; l < LaneCount; l++)
        {
            Volatile.Write(ref _liveLaneLed[l], Volatile.Read(ref _liveLaneLed[l]) * 0.86f);
        }

        UpdateCvMeter(ctx.GetCvOut(OutAccentCv));
    }

    private float EmitLaneSample(int lane)
    {
        if (_trigRemainingSamples[lane] > 0)
        {
            _trigRemainingSamples[lane]--;
            return _laneTrigAmp[lane];
        }
        return 0f;
    }

    private float NextRandom01()
    {
        uint x = _rngState;
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        _rngState = x;
        return (x & 0x00FFFFFF) / 16777216f;
    }
}
