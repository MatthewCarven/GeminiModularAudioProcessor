using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

/// <summary>
/// Analog 808/909-inspired Kick Drum Synthesizer.
/// Phase-resetting sine body with exponential pitch drop, punchy beater click transient, and warm saturation.
/// </summary>
public sealed class KickDrumModule : ModuleBase
{
    public const int InTrigger = 0;
    public const int InAccentCv = 1;
    public const int InPitchCv = 2;
    public const int OutAudio = 0;

    public const int ParamTuneHz = 0;
    public const int ParamDecayMs = 1;
    public const int ParamPitchSweep = 2;
    public const int ParamPitchDecayMs = 3;
    public const int ParamClick = 4;
    public const int ParamDrive = 5;
    public const int ParamLevel = 6;

    private double _phase;
    private double _ampEnv;
    private double _pitchEnv;
    private double _clickEnv;
    private float _latchedAccent = 1f;
    private bool _prevTrig;
    private int _manualHitPending;
    private FastXorShiftRandom _rng;
    private TptSvfFilter _clickFilter;

    public override string TypeId => "kick_drum";
    public override string DisplayName => "Kick Drum";
    public override ModuleCategory Category => ModuleCategory.Input;

    public KickDrumModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InTrigger, "Trig/Gate In", PortKind.Cv, PortDirection.Input, "Rising edge (>0.5) fires kick drum"),
                new PortDescriptor(InAccentCv, "Accent CV", PortKind.Cv, PortDirection.Input, "Optional hit punch/velocity multiplier"),
                new PortDescriptor(InPitchCv, "Pitch CV", PortKind.Cv, PortDirection.Input, "1V/Oct kick tuning (for pitched 808 basslines!)"),
            ],
            [
                new PortDescriptor(OutAudio, "Audio Out", PortKind.Audio, PortDirection.Output, "Stereo dual-mono kick output"),
            ],
            [
                new ParameterDescriptor(ParamTuneHz, "tune_hz", "Tune", 30f, 120f, 52f, "Hz", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamDecayMs, "decay_ms", "Body Decay", 40f, 1200f, 260f, "ms", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamPitchSweep, "pitch_sweep", "Pitch Sweep", 0f, 1f, 0.72f),
                new ParameterDescriptor(ParamPitchDecayMs, "pitch_decay_ms", "Sweep Decay", 5f, 120f, 28f, "ms", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamClick, "click", "Beater Click", 0f, 1f, 0.35f),
                new ParameterDescriptor(ParamDrive, "drive", "Drive", 1f, 6f, 1.8f, "x"),
                new ParameterDescriptor(ParamLevel, "level", "Level", 0f, 1f, 0.85f),
            ])
    {
        _rng = new FastXorShiftRandom((uint)(0x1B873593u ^ (id * 1103515245u)));
        Reset();
    }

    public void TriggerManualHit() => Interlocked.Exchange(ref _manualHitPending, 1);

    public override void Reset()
    {
        base.Reset();
        _phase = 0.0;
        _ampEnv = 0.0;
        _pitchEnv = 0.0;
        _clickEnv = 0.0;
        _prevTrig = false;
        _clickFilter.Reset();
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer output = ctx.GetAudioOut(OutAudio);
        float baseTune = GetParameter(ParamTuneHz);
        float decayMs = GetParameter(ParamDecayMs);
        float pitchSweep = GetParameter(ParamPitchSweep);
        float pitchDecayMs = GetParameter(ParamPitchDecayMs);
        float clickAmt = GetParameter(ParamClick);
        float drive = GetParameter(ParamDrive);
        float level = GetParameter(ParamLevel);

        float[]? trigIn = ctx.IsInputConnected(InTrigger) ? ctx.GetCvIn(InTrigger).Values : null;
        float[]? accIn = ctx.IsInputConnected(InAccentCv) ? ctx.GetCvIn(InAccentCv).Values : null;
        float[]? pitchCv = ctx.IsInputConnected(InPitchCv) ? ctx.GetCvIn(InPitchCv).Values : null;

        double sr = ctx.SampleRate;
        double invSr = 1.0 / sr;
        double ampDecayMul = Math.Exp(-6.0 / Math.Max(1.0, sr * decayMs * 0.001));
        double pitchDecayMul = Math.Exp(-6.0 / Math.Max(1.0, sr * pitchDecayMs * 0.001));
        double clickDecayMul = Math.Exp(-6.0 / Math.Max(1.0, sr * 0.0045)); // 4.5 ms crisp beater transient
        _clickFilter.Configure(sr, 2600.0, 0.25);

        bool manualHit = Interlocked.Exchange(ref _manualHitPending, 0) != 0;
        float[] outL = output.Left;
        float[] outR = output.Right;

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            bool trigHigh = trigIn is not null && trigIn[i] >= 0.5f;
            bool fire = (trigHigh && !_prevTrig) || (i == 0 && manualHit);
            _prevTrig = trigHigh;

            if (fire)
            {
                _phase = 0.0; // Phase-lock every kick hit for identical punchy sub transient
                _ampEnv = 1.0;
                _pitchEnv = 1.0;
                _clickEnv = 1.0;
                _latchedAccent = accIn is not null ? Math.Clamp(accIn[i], 0.2f, 2f) : 1.0f;
            }

            if (_ampEnv < 1e-6 && _clickEnv < 1e-6)
            {
                outL[i] = 0f;
                outR[i] = 0f;
                continue;
            }

            double tune = baseTune;
            if (pitchCv is not null)
            {
                tune *= Math.Pow(2.0, Math.Clamp(pitchCv[i], -3.0, 3.0));
            }

            double instFreq = Math.Clamp(tune * (1.0 + pitchSweep * 6.5 * _pitchEnv), 20.0, sr * 0.40);
            float body = (float)(Math.Sin(2.0 * Math.PI * _phase) * _ampEnv);
            _phase += instFreq * invSr;
            if (_phase >= 1.0) _phase -= Math.Floor(_phase);

            float clickSample = 0f;
            if (_clickEnv > 1e-5 && clickAmt > 0f)
            {
                _clickFilter.ProcessSample(_rng.NextBipolar(), out _, out float bp, out float hp, out _);
                clickSample = (bp * 0.6f + hp * 0.4f) * (float)_clickEnv * clickAmt * 1.4f;
            }

            float raw = (body + clickSample) * _latchedAccent;
            float shaped = drive > 1.01f ? MathF.Tanh(raw * drive) / MathF.Tanh(drive) : raw;
            float s = shaped * level;

            outL[i] = s;
            outR[i] = s;

            _ampEnv *= ampDecayMul;
            _pitchEnv *= pitchDecayMul;
            _clickEnv *= clickDecayMul;
        }

        UpdateAudioMeters(output);
    }
}
