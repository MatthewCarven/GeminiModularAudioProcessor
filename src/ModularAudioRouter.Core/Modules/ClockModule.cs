using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

/// <summary>
/// Master musical clock with BPM CV modulation, MPC-style swing, pulse width,
/// multi-rate clock dividers (x1, /2, /4, x2), and phase-synced reset trigger output.
/// Standard trigger/gate convention: >= 0.5f is High (1.0f), < 0.5f is Low (0.0f).
/// </summary>
public sealed class ClockModule : ModuleBase
{
    public const int InBpmCv = 0;
    public const int InResetCv = 1;

    public const int OutClockX1 = 0;
    public const int OutClockDiv2 = 1;
    public const int OutClockDiv4 = 2;
    public const int OutClockX2 = 3;
    public const int OutResetTrig = 4;

    public const int ParamBpm = 0;
    public const int ParamSwing = 1;
    public const int ParamPulseWidth = 2;
    public const int ParamRun = 3;
    public const int ParamBpmCvDepth = 4;

    private double _stepPhase;      // 0..1 per 16th/quarter beat pulse (x1)
    private long _tickCount;        // total x1 ticks since reset
    private float _prevResetIn;
    private int _manualResetPending;
    private int _resetPulseRemainingSamples;

    private float _outX1Led;
    private float _outDiv2Led;
    private float _outDiv4Led;
    private float _outX2Led;

    public override string TypeId => "clock";
    public override string DisplayName => "Master Clock";
    public override ModuleCategory Category => ModuleCategory.Cv;

    public float LedX1 => Volatile.Read(ref _outX1Led);
    public float LedDiv2 => Volatile.Read(ref _outDiv2Led);
    public float LedDiv4 => Volatile.Read(ref _outDiv4Led);
    public float LedX2 => Volatile.Read(ref _outX2Led);

    public ClockModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InBpmCv, "BPM CV", PortKind.Cv, PortDirection.Input, "Modulates tempo in BPM"),
                new PortDescriptor(InResetCv, "Reset In", PortKind.Cv, PortDirection.Input, "Rising edge (>0.5) resets clock phase & dividers"),
            ],
            [
                new PortDescriptor(OutClockX1, "Clock x1", PortKind.Cv, PortDirection.Output, "Primary step clock pulse (with swing)"),
                new PortDescriptor(OutClockDiv2, "Clock /2", PortKind.Cv, PortDirection.Output, "Half-rate divided clock pulse"),
                new PortDescriptor(OutClockDiv4, "Clock /4", PortKind.Cv, PortDirection.Output, "Quarter-rate divided clock pulse"),
                new PortDescriptor(OutClockX2, "Clock x2", PortKind.Cv, PortDirection.Output, "Double-rate clock pulse"),
                new PortDescriptor(OutResetTrig, "Reset Out", PortKind.Cv, PortDirection.Output, "5 ms reset pulse when Reset is triggered"),
            ],
            [
                new ParameterDescriptor(ParamBpm, "bpm", "Tempo", 30f, 300f, 120f, "BPM"),
                new ParameterDescriptor(ParamSwing, "swing", "Swing", 0f, 0.70f, 0f),
                new ParameterDescriptor(ParamPulseWidth, "pulse_width", "Pulse Width", 0.05f, 0.90f, 0.50f),
                new ParameterDescriptor(ParamRun, "run", "Run", 0f, 1f, 1f, "", ParameterScale.Bool),
                new ParameterDescriptor(ParamBpmCvDepth, "bpm_cv_depth", "BPM CV Depth", -120f, 120f, 30f, "BPM"),
            ])
    { }

    public void TriggerManualReset()
    {
        Interlocked.Exchange(ref _manualResetPending, 1);
    }

    public override void Reset()
    {
        base.Reset();
        _stepPhase = 0.0;
        _tickCount = 0;
        _prevResetIn = 0f;
        _resetPulseRemainingSamples = 0;
        Volatile.Write(ref _outX1Led, 0f);
        Volatile.Write(ref _outDiv2Led, 0f);
        Volatile.Write(ref _outDiv4Led, 0f);
        Volatile.Write(ref _outX2Led, 0f);
    }

    public override void Process(in ProcessContext ctx)
    {
        CvBuffer outX1 = ctx.GetCvOut(OutClockX1);
        CvBuffer outDiv2 = ctx.GetCvOut(OutClockDiv2);
        CvBuffer outDiv4 = ctx.GetCvOut(OutClockDiv4);
        CvBuffer outX2 = ctx.GetCvOut(OutClockX2);
        CvBuffer outReset = ctx.GetCvOut(OutResetTrig);

        bool running = GetParameter(ParamRun) >= 0.5f;
        float baseBpm = GetParameter(ParamBpm);
        float swing = Math.Clamp(GetParameter(ParamSwing), 0f, 0.70f);
        float pw = Math.Clamp(GetParameter(ParamPulseWidth), 0.05f, 0.90f);
        float bpmCvDepth = GetParameter(ParamBpmCvDepth);

        float[]? bpmCv = ctx.IsInputConnected(InBpmCv) ? ctx.GetCvIn(InBpmCv).Values : null;
        float[]? resetCv = ctx.IsInputConnected(InResetCv) ? ctx.GetCvIn(InResetCv).Values : null;

        // 16th-note musical step clock: 4 steps per quarter-note beat => steps/sec = (BPM / 60) * 2 (8th-note default musical pulse)
        // Using 2 pulses per beat (8th notes at 120 BPM = 4 Hz) feels immediate and musical for 8/16-step sequencers!
        double invSr = 1.0 / ctx.SampleRate;
        int resetPulseSamples = Math.Max(4, (int)(ctx.SampleRate * 0.005)); // 5 ms trigger pulse

        if (Interlocked.Exchange(ref _manualResetPending, 0) != 0)
        {
            _stepPhase = 0.0;
            _tickCount = 0;
            _resetPulseRemainingSamples = resetPulseSamples;
        }

        float[] dX1 = outX1.Values;
        float[] dDiv2 = outDiv2.Values;
        float[] dDiv4 = outDiv4.Values;
        float[] dX2 = outX2.Values;
        float[] dRst = outReset.Values;

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            if (resetCv is not null)
            {
                float rIn = resetCv[i];
                if (rIn >= 0.5f && _prevResetIn < 0.5f)
                {
                    _stepPhase = 0.0;
                    _tickCount = 0;
                    _resetPulseRemainingSamples = resetPulseSamples;
                }
                _prevResetIn = rIn;
            }

            if (_resetPulseRemainingSamples > 0)
            {
                dRst[i] = 1.0f;
                _resetPulseRemainingSamples--;
            }
            else
            {
                dRst[i] = 0.0f;
            }

            if (!running)
            {
                dX1[i] = 0f;
                dDiv2[i] = 0f;
                dDiv4[i] = 0f;
                dX2[i] = 0f;
                continue;
            }

            double bpm = baseBpm + (bpmCv is not null ? bpmCv[i] * bpmCvDepth : 0.0);
            bpm = Math.Clamp(bpm, 15.0, 480.0);

            // Base pair period = 2 steps. With swing s in [0, 0.70]:
            // Even step lasts (1 + 0.5*s) nominal steps, odd step lasts (1 - 0.5*s) nominal steps -> pair average stays exact BPM!
            double nominalStepsPerSec = (bpm / 60.0) * 2.0; // 8th-note steps
            bool isOddStep = (_tickCount & 1) == 1;
            double swingScale = isOddStep ? (1.0 - 0.5 * swing) : (1.0 + 0.5 * swing);
            double stepRateHz = nominalStepsPerSec / Math.Max(0.25, swingScale);

            double p = _stepPhase;
            dX1[i] = p < pw ? 1.0f : 0.0f;

            // /2 clock: spans 2 steps
            double pDiv2 = ((_tickCount & 1) + p) * 0.5;
            dDiv2[i] = pDiv2 < pw ? 1.0f : 0.0f;

            // /4 clock: spans 4 steps
            double pDiv4 = ((_tickCount & 3) + p) * 0.25;
            dDiv4[i] = pDiv4 < pw ? 1.0f : 0.0f;

            // x2 clock: 2 pulses per step
            double pX2 = (p * 2.0) % 1.0;
            dX2[i] = pX2 < pw ? 1.0f : 0.0f;

            _stepPhase += stepRateHz * invSr;
            if (_stepPhase >= 1.0)
            {
                _stepPhase -= 1.0;
                _tickCount++;
            }
        }

        int last = ctx.BlockSize - 1;
        Volatile.Write(ref _outX1Led, dX1[last]);
        Volatile.Write(ref _outDiv2Led, dDiv2[last]);
        Volatile.Write(ref _outDiv4Led, dDiv4[last]);
        Volatile.Write(ref _outX2Led, dX2[last]);
        UpdateCvMeter(outX1);
    }
}
