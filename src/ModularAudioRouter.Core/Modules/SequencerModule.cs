using System.Text.Json;
using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

public enum SequencerDirection
{
    Forward = 0,
    Reverse = 1,
    PingPong = 2,
    Random = 3,
}

/// <summary>
/// 2-to-16 Step CV &amp; Gate Sequencer.
/// Drives Oscillator Pitch CV, EQ Spread/Band Gain CV, ADSR Gates, or any CV target in lockstep with a Clock.
/// </summary>
public sealed class SequencerModule : ModuleBase
{
    public const int MaxSteps = 16;

    public const int InClock = 0;
    public const int InReset = 1;
    public const int InDirectionCv = 2;

    public const int OutPitchCv = 0;
    public const int OutGate = 1;
    public const int OutAccentCv = 2;
    public const int OutEndOfCycle = 3;

    public const int ParamStepCount = 0;
    public const int ParamDirection = 1;
    public const int ParamRangeOctaves = 2;
    public const int ParamGlideMs = 3;
    public const int ParamGateLength = 4;

    private static readonly string[] DirectionLabels = ["Forward", "Reverse", "Ping-Pong", "Random"];

    // Lock-free per-step arrays (UI writes via Volatile, audio thread reads via Volatile)
    private readonly float[] _stepValues = new float[MaxSteps];   // normalized [-1, +1] -> scaled by RangeOctaves
    private readonly int[] _stepGates = new int[MaxSteps];        // 1 = active note, 0 = rest
    private readonly int[] _stepAccents = new int[MaxSteps];      // 1 = accent (1.0), 0 = normal (0.55)

    private int _currentStep;
    private int _pingPongDelta = 1;
    private bool _hasSteppedSinceReset;
    private float _prevClockIn;
    private float _prevResetIn;
    private int _samplesSinceLastClock;
    private int _estimatedStepPeriodSamples = 12000;
    private int _gateRemainingSamples;
    private int _eocRemainingSamples;
    private ParameterSmoother _pitchGlide;
    private FastXorShiftRandom _rng;

    public override string TypeId => "sequencer";
    public override string DisplayName => "Step Sequencer";
    public override ModuleCategory Category => ModuleCategory.Cv;

    public int CurrentStep => Volatile.Read(ref _currentStep);

    public float GetStepValue(int step) => Volatile.Read(ref _stepValues[Math.Clamp(step, 0, MaxSteps - 1)]);
    public void SetStepValue(int step, float value) => Volatile.Write(ref _stepValues[Math.Clamp(step, 0, MaxSteps - 1)], Math.Clamp(value, -1f, 1f));

    public bool GetStepGate(int step) => Volatile.Read(ref _stepGates[Math.Clamp(step, 0, MaxSteps - 1)]) != 0;
    public void SetStepGate(int step, bool active) => Volatile.Write(ref _stepGates[Math.Clamp(step, 0, MaxSteps - 1)], active ? 1 : 0);

    public bool GetStepAccent(int step) => Volatile.Read(ref _stepAccents[Math.Clamp(step, 0, MaxSteps - 1)]) != 0;
    public void SetStepAccent(int step, bool accent) => Volatile.Write(ref _stepAccents[Math.Clamp(step, 0, MaxSteps - 1)], accent ? 1 : 0);

    public SequencerModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InClock, "Clock In", PortKind.Cv, PortDirection.Input, "Rising edge (>0.5) advances to the next step"),
                new PortDescriptor(InReset, "Reset In", PortKind.Cv, PortDirection.Input, "Rising edge (>0.5) resets to Step 1"),
                new PortDescriptor(InDirectionCv, "Dir CV", PortKind.Cv, PortDirection.Input, "<-0.25 Reverse, >0.25 Random step override"),
            ],
            [
                new PortDescriptor(OutPitchCv, "Pitch CV Out", PortKind.Cv, PortDirection.Output, "Current step voltage scaled by Range (octaves)"),
                new PortDescriptor(OutGate, "Gate Out", PortKind.Cv, PortDirection.Output, "1.0 on active steps, 0.0 on rests"),
                new PortDescriptor(OutAccentCv, "Accent CV", PortKind.Cv, PortDirection.Output, "1.0 on accented steps, 0.55 on normal steps"),
                new PortDescriptor(OutEndOfCycle, "EOC Trig", PortKind.Cv, PortDirection.Output, "5 ms pulse each time the sequence wraps"),
            ],
            [
                new ParameterDescriptor(ParamStepCount, "step_count", "Steps", 2f, 16f, 8f),
                new ParameterDescriptor(ParamDirection, "direction", "Direction", 0f, 3f, 0f, "", ParameterScale.Enum, DirectionLabels),
                new ParameterDescriptor(ParamRangeOctaves, "range_octaves", "CV Range", 0.5f, 3f, 1f, "oct"),
                new ParameterDescriptor(ParamGlideMs, "glide_ms", "Glide / Slew", 0f, 300f, 0f, "ms"),
                new ParameterDescriptor(ParamGateLength, "gate_length", "Gate Length", 0.05f, 0.95f, 0.55f),
            ])
    {
        _rng = new FastXorShiftRandom((uint)(0x7F4A7C15u ^ (id * 2246822519u)));
        LoadMusicalDefaultPattern();
        Prepare(SampleRate, BlockSize);
        Reset();
    }

    public void LoadMusicalDefaultPattern()
    {
        // Classic 8-step pentatonic arpeggio motif (repeats nicely across 16 steps)
        float[] pattern = [0.0f, 0.25f, 0.42f, 0.58f, 1.0f, 0.58f, 0.42f, 0.25f, 0.0f, -0.17f, 0.0f, 0.25f, 0.58f, 0.42f, 0.25f, 0.0f];
        for (int i = 0; i < MaxSteps; i++)
        {
            _stepValues[i] = pattern[i];
            _stepGates[i] = 1;
            _stepAccents[i] = (i % 4 == 0) ? 1 : 0;
        }
    }

    public void RandomizePattern()
    {
        for (int i = 0; i < MaxSteps; i++)
        {
            float v = _rng.NextBipolar();
            // Snap gently to rough semitone increments so it immediately sounds musical even unquantized
            float snapped = MathF.Round(v * 12f) / 12f;
            SetStepValue(i, snapped);
            SetStepGate(i, _rng.NextBipolar() > -0.55f); // ~77% active steps
            SetStepAccent(i, _rng.NextBipolar() > 0.5f);
        }
    }

    public void ClearPattern()
    {
        for (int i = 0; i < MaxSteps; i++)
        {
            SetStepValue(i, 0f);
            SetStepGate(i, true);
            SetStepAccent(i, false);
        }
    }

    public override void Prepare(int sampleRate, int blockSize)
    {
        base.Prepare(sampleRate, blockSize);
        _pitchGlide.Prepare(sampleRate, GetParameter(ParamGlideMs));
    }

    public override void Reset()
    {
        base.Reset();
        Volatile.Write(ref _currentStep, 0);
        _pingPongDelta = 1;
        _hasSteppedSinceReset = false;
        _prevClockIn = 0f;
        _prevResetIn = 0f;
        _samplesSinceLastClock = 0;
        _estimatedStepPeriodSamples = Math.Max(64, SampleRate / 4);
        _gateRemainingSamples = 0;
        _eocRemainingSamples = 0;
        _pitchGlide.Reset(GetStepValue(0) * GetParameter(ParamRangeOctaves));
    }

    public override void Process(in ProcessContext ctx)
    {
        CvBuffer pitchOut = ctx.GetCvOut(OutPitchCv);
        CvBuffer gateOut = ctx.GetCvOut(OutGate);
        CvBuffer accentOut = ctx.GetCvOut(OutAccentCv);
        CvBuffer eocOut = ctx.GetCvOut(OutEndOfCycle);

        int stepCount = Math.Clamp((int)MathF.Round(GetParameter(ParamStepCount)), 2, MaxSteps);
        var baseDir = (SequencerDirection)Math.Clamp((int)MathF.Round(GetParameter(ParamDirection)), 0, 3);
        float range = GetParameter(ParamRangeOctaves);
        float glideMs = GetParameter(ParamGlideMs);
        float gateLen = Math.Clamp(GetParameter(ParamGateLength), 0.05f, 0.95f);

        _pitchGlide.Prepare(ctx.SampleRate, glideMs);

        float[]? clockIn = ctx.IsInputConnected(InClock) ? ctx.GetCvIn(InClock).Values : null;
        float[]? resetIn = ctx.IsInputConnected(InReset) ? ctx.GetCvIn(InReset).Values : null;
        float[]? dirCv = ctx.IsInputConnected(InDirectionCv) ? ctx.GetCvIn(InDirectionCv).Values : null;

        int eocPulseSamples = Math.Max(4, (int)(ctx.SampleRate * 0.005));

        float[] pDst = pitchOut.Values;
        float[] gDst = gateOut.Values;
        float[] aDst = accentOut.Values;
        float[] eDst = eocOut.Values;

        int step = Math.Clamp(Volatile.Read(ref _currentStep), 0, stepCount - 1);

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            _samplesSinceLastClock++;

            if (resetIn is not null)
            {
                float r = resetIn[i];
                if (r >= 0.5f && _prevResetIn < 0.5f)
                {
                    step = baseDir == SequencerDirection.Reverse ? stepCount - 1 : 0;
                    _pingPongDelta = 1;
                    _hasSteppedSinceReset = false;
                    _gateRemainingSamples = 0;
                }
                _prevResetIn = r;
            }

            if (clockIn is not null)
            {
                float c = clockIn[i];
                if (c >= 0.5f && _prevClockIn < 0.5f)
                {
                    if (_hasSteppedSinceReset && _samplesSinceLastClock >= 32 && _samplesSinceLastClock <= ctx.SampleRate * 4)
                    {
                        _estimatedStepPeriodSamples = _samplesSinceLastClock;
                    }
                    _samplesSinceLastClock = 0;

                    SequencerDirection dir = baseDir;
                    if (dirCv is not null)
                    {
                        float dcv = dirCv[i];
                        if (dcv < -0.25f) dir = SequencerDirection.Reverse;
                        else if (dcv > 0.25f) dir = SequencerDirection.Random;
                    }

                    if (!_hasSteppedSinceReset)
                    {
                        _hasSteppedSinceReset = true;
                        step = dir == SequencerDirection.Reverse ? stepCount - 1 : 0;
                    }
                    else
                    {
                        step = AdvanceStep(step, stepCount, dir, out bool wrapped);
                        if (wrapped)
                        {
                            _eocRemainingSamples = eocPulseSamples;
                        }
                    }

                    if (GetStepGate(step))
                    {
                        _gateRemainingSamples = Math.Max(8, (int)(_estimatedStepPeriodSamples * gateLen));
                    }
                    else
                    {
                        _gateRemainingSamples = 0;
                    }
                }
                _prevClockIn = c;
            }

            float targetPitch = GetStepValue(step) * range;
            pDst[i] = glideMs > 0.5f ? _pitchGlide.Next(targetPitch) : targetPitch;
            if (glideMs <= 0.5f)
            {
                _pitchGlide.Reset(targetPitch);
            }

            if (_gateRemainingSamples > 0)
            {
                gDst[i] = 1.0f;
                _gateRemainingSamples--;
            }
            else
            {
                gDst[i] = 0.0f;
            }

            aDst[i] = GetStepAccent(step) ? 1.0f : 0.55f;

            if (_eocRemainingSamples > 0)
            {
                eDst[i] = 1.0f;
                _eocRemainingSamples--;
            }
            else
            {
                eDst[i] = 0.0f;
            }
        }

        Volatile.Write(ref _currentStep, step);
        UpdateCvMeter(pitchOut);
    }

    private int AdvanceStep(int current, int stepCount, SequencerDirection dir, out bool wrapped)
    {
        wrapped = false;
        switch (dir)
        {
            case SequencerDirection.Forward:
            {
                int next = current + 1;
                if (next >= stepCount)
                {
                    wrapped = true;
                    return 0;
                }
                return next;
            }

            case SequencerDirection.Reverse:
            {
                int next = current - 1;
                if (next < 0)
                {
                    wrapped = true;
                    return stepCount - 1;
                }
                return next;
            }

            case SequencerDirection.PingPong:
            {
                int next = current + _pingPongDelta;
                if (next >= stepCount)
                {
                    _pingPongDelta = -1;
                    next = Math.Max(0, stepCount - 2);
                }
                else if (next < 0)
                {
                    _pingPongDelta = 1;
                    wrapped = true;
                    next = Math.Min(stepCount - 1, 1);
                }
                return next;
            }

            case SequencerDirection.Random:
            {
                float r = (_rng.NextBipolar() * 0.5f + 0.5f);
                return Math.Clamp((int)(r * stepCount), 0, stepCount - 1);
            }

            default:
                return (current + 1) % stepCount;
        }
    }

    public override void WriteCustomState(Utf8JsonWriter writer)
    {
        writer.WriteStartArray("steps");
        for (int i = 0; i < MaxSteps; i++)
        {
            writer.WriteStartObject();
            writer.WriteNumber("v", GetStepValue(i));
            writer.WriteBoolean("g", GetStepGate(i));
            writer.WriteBoolean("a", GetStepAccent(i));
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
            if (i >= MaxSteps) break;
            if (item.TryGetProperty("v", out JsonElement v) && v.TryGetSingle(out float fv))
            {
                SetStepValue(i, fv);
            }
            if (item.TryGetProperty("g", out JsonElement g) && (g.ValueKind == JsonValueKind.True || g.ValueKind == JsonValueKind.False))
            {
                SetStepGate(i, g.GetBoolean());
            }
            if (item.TryGetProperty("a", out JsonElement a) && (a.ValueKind == JsonValueKind.True || a.ValueKind == JsonValueKind.False))
            {
                SetStepAccent(i, a.GetBoolean());
            }
            i++;
        }
    }
}
