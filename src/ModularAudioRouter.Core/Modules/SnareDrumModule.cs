using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

/// <summary>
/// Analog 808/909-inspired Snare Drum Synthesizer.
/// Combines a dual-modal resonant drum shell (fundamental + 1.62x overtone with pitch drop)
/// and SVF-filtered snare wire noise.
/// </summary>
public sealed class SnareDrumModule : ModuleBase
{
    public const int InTrigger = 0;
    public const int InAccentCv = 1;
    public const int InToneCv = 2;
    public const int OutAudio = 0;

    public const int ParamToneHz = 0;
    public const int ParamSnappy = 1;
    public const int ParamDecayMs = 2;
    public const int ParamWireBrightHz = 3;
    public const int ParamDrive = 4;
    public const int ParamLevel = 5;

    private double _phase1;
    private double _phase2;
    private double _bodyEnv;
    private double _pitchEnv;
    private double _noiseEnv;
    private float _latchedAccent = 1f;
    private bool _prevTrig;
    private int _manualHitPending;
    private FastXorShiftRandom _rng;
    private TptSvfFilter _wireFilter;

    public override string TypeId => "snare_drum";
    public override string DisplayName => "Snare Drum";
    public override ModuleCategory Category => ModuleCategory.Input;

    public SnareDrumModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InTrigger, "Trig/Gate In", PortKind.Cv, PortDirection.Input, "Rising edge (>0.5) fires snare"),
                new PortDescriptor(InAccentCv, "Accent CV", PortKind.Cv, PortDirection.Input, "Optional hit velocity/accent multiplier"),
                new PortDescriptor(InToneCv, "Tone CV", PortKind.Cv, PortDirection.Input, "Modulates snare shell tuning (+/- 1 oct)"),
            ],
            [
                new PortDescriptor(OutAudio, "Audio Out", PortKind.Audio, PortDirection.Output, "Stereo dual-mono snare output"),
            ],
            [
                new ParameterDescriptor(ParamToneHz, "tone_hz", "Shell Tone", 110f, 340f, 185f, "Hz", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamSnappy, "snappy", "Snappy Wires", 0f, 1f, 0.72f),
                new ParameterDescriptor(ParamDecayMs, "decay_ms", "Wire Decay", 40f, 650f, 180f, "ms", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamWireBrightHz, "wire_bright_hz", "Wire Cutoff", 900f, 7500f, 2400f, "Hz", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamDrive, "drive", "Drive", 1f, 5f, 1.5f, "x"),
                new ParameterDescriptor(ParamLevel, "level", "Level", 0f, 1f, 0.80f),
            ])
    {
        _rng = new FastXorShiftRandom((uint)(0xCC9E2D51u ^ (id * 2246822519u)));
        Reset();
    }

    public void TriggerManualHit() => Interlocked.Exchange(ref _manualHitPending, 1);

    public override void Reset()
    {
        base.Reset();
        _phase1 = _phase2 = 0.0;
        _bodyEnv = _pitchEnv = _noiseEnv = 0.0;
        _prevTrig = false;
        _wireFilter.Reset();
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer output = ctx.GetAudioOut(OutAudio);
        float baseTone = GetParameter(ParamToneHz);
        float snappy = GetParameter(ParamSnappy);
        float decayMs = GetParameter(ParamDecayMs);
        float wireHz = GetParameter(ParamWireBrightHz);
        float drive = GetParameter(ParamDrive);
        float level = GetParameter(ParamLevel);

        float[]? trigIn = ctx.IsInputConnected(InTrigger) ? ctx.GetCvIn(InTrigger).Values : null;
        float[]? accIn = ctx.IsInputConnected(InAccentCv) ? ctx.GetCvIn(InAccentCv).Values : null;
        float[]? toneCv = ctx.IsInputConnected(InToneCv) ? ctx.GetCvIn(InToneCv).Values : null;

        double sr = ctx.SampleRate;
        double invSr = 1.0 / sr;
        double bodyDecayMul = Math.Exp(-6.0 / Math.Max(1.0, sr * Math.Clamp(decayMs * 0.55, 35.0, 240.0) * 0.001));
        double pitchDecayMul = Math.Exp(-6.0 / Math.Max(1.0, sr * 0.018));
        double noiseDecayMul = Math.Exp(-6.0 / Math.Max(1.0, sr * decayMs * 0.001));
        _wireFilter.Configure(sr, wireHz, 0.25);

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
                _phase1 = 0.0;
                _phase2 = 0.0;
                _bodyEnv = 1.0;
                _pitchEnv = 1.0;
                _noiseEnv = 1.0;
                _latchedAccent = accIn is not null ? Math.Clamp(accIn[i], 0.2f, 2f) : 1.0f;
            }

            if (_bodyEnv < 1e-6 && _noiseEnv < 1e-6)
            {
                outL[i] = 0f;
                outR[i] = 0f;
                continue;
            }

            double tone = baseTone;
            if (toneCv is not null)
            {
                tone *= Math.Pow(2.0, Math.Clamp(toneCv[i], -2.0, 2.0));
            }

            double f1 = Math.Clamp(tone * (1.0 + 0.85 * _pitchEnv), 60.0, sr * 0.35);
            double f2 = Math.Clamp(f1 * 1.618, 90.0, sr * 0.42);

            float body = (float)((Math.Sin(2.0 * Math.PI * _phase1) * 0.72 + Math.Sin(2.0 * Math.PI * _phase2) * 0.28) * _bodyEnv);
            _phase1 += f1 * invSr; if (_phase1 >= 1.0) _phase1 -= Math.Floor(_phase1);
            _phase2 += f2 * invSr; if (_phase2 >= 1.0) _phase2 -= Math.Floor(_phase2);

            _wireFilter.ProcessSample(_rng.NextBipolar(), out _, out float bp, out float hp, out _);
            float wires = (hp * 0.65f + bp * 0.55f) * (float)_noiseEnv * snappy * 1.25f;

            float raw = (body * (1.0f - snappy * 0.35f) + wires) * _latchedAccent;
            float shaped = drive > 1.01f ? MathF.Tanh(raw * drive) / MathF.Tanh(drive) : raw;
            float s = shaped * level;

            outL[i] = s;
            outR[i] = s;

            _bodyEnv *= bodyDecayMul;
            _pitchEnv *= pitchDecayMul;
            _noiseEnv *= noiseDecayMul;
        }

        UpdateAudioMeters(output);
    }
}
