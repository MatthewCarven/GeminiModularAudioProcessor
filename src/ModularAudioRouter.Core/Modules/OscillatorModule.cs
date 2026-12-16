using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

public enum OscillatorWaveform
{
    Sine = 0,
    Triangle = 1,
    Saw = 2,
    Square = 3,
    WhiteNoise = 4,
    PinkNoise = 5,
}

public sealed class OscillatorModule : ModuleBase
{
    public const int InPitchCv = 0;
    public const int InFmCv = 1;
    public const int InAmpCv = 2;
    public const int OutAudio = 0;

    public const int ParamWaveform = 0;
    public const int ParamFreqHz = 1;
    public const int ParamFineCents = 2;
    public const int ParamPitchCvDepth = 3;
    public const int ParamFmDepthHz = 4;
    public const int ParamLevel = 5;
    public const int ParamAmpCvMode = 6;

    private static readonly string[] WaveformLabels = ["Sine", "Triangle", "Saw", "Square", "White Noise", "Pink Noise"];
    private static readonly string[] AmpCvLabels = ["Off", "VCA Multiply"];

    private double _phase;
    private ParameterSmoother _freqSmoother;
    private ParameterSmoother _levelSmoother;
    private FastXorShiftRandom _rng;
    private PinkNoiseFilter _pink;

    public override string TypeId => "oscillator";
    public override string DisplayName => "Oscillator & Noise";
    public override ModuleCategory Category => ModuleCategory.Input;

    public OscillatorModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InPitchCv, "Pitch CV", PortKind.Cv, PortDirection.Input, "1V/Oct pitch control (+1.0 = +1 octave)"),
                new PortDescriptor(InFmCv, "FM CV", PortKind.Cv, PortDirection.Input, "Linear frequency modulation in Hz"),
                new PortDescriptor(InAmpCv, "Amp CV", PortKind.Cv, PortDirection.Input, "Amplitude / VCA modulation"),
            ],
            [
                new PortDescriptor(OutAudio, "Audio Out", PortKind.Audio, PortDirection.Output, "Stereo dual-mono oscillator or noise output"),
            ],
            [
                new ParameterDescriptor(ParamWaveform, "waveform", "Waveform", 0f, 5f, 0f, "", ParameterScale.Enum, WaveformLabels),
                new ParameterDescriptor(ParamFreqHz, "freq_hz", "Frequency", 20f, 8000f, 220f, "Hz", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamFineCents, "fine_cents", "Fine Tune", -100f, 100f, 0f, "ct"),
                new ParameterDescriptor(ParamPitchCvDepth, "pitch_cv_depth", "Pitch CV Depth", -4f, 4f, 1f, "oct"),
                new ParameterDescriptor(ParamFmDepthHz, "fm_depth_hz", "FM Depth", 0f, 1000f, 0f, "Hz"),
                new ParameterDescriptor(ParamLevel, "level", "Level", 0f, 1f, 0.35f),
                new ParameterDescriptor(ParamAmpCvMode, "amp_cv_mode", "Amp CV", 0f, 1f, 1f, "", ParameterScale.Enum, AmpCvLabels),
            ])
    {
        _rng = new FastXorShiftRandom((uint)(0xA341316Cu ^ (id * 2654435761u)));
        Prepare(SampleRate, BlockSize);
        Reset();
    }

    public override void Prepare(int sampleRate, int blockSize)
    {
        base.Prepare(sampleRate, blockSize);
        _freqSmoother.Prepare(sampleRate, 6f);
        _levelSmoother.Prepare(sampleRate, 8f);
    }

    public override void Reset()
    {
        base.Reset();
        _phase = 0.0;
        _pink.Reset();
        _freqSmoother.Reset(GetParameter(ParamFreqHz));
        _levelSmoother.Reset(GetParameter(ParamLevel));
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer audioOut = ctx.GetAudioOut(OutAudio);
        var waveform = (OscillatorWaveform)Math.Clamp((int)MathF.Round(GetParameter(ParamWaveform)), 0, 5);
        float baseFreqTarget = GetParameter(ParamFreqHz);
        float fineCents = GetParameter(ParamFineCents);
        float pitchDepth = GetParameter(ParamPitchCvDepth);
        float fmDepth = GetParameter(ParamFmDepthHz);
        float levelTarget = GetParameter(ParamLevel);
        bool useAmpCv = ctx.IsInputConnected(InAmpCv) && GetParameter(ParamAmpCvMode) >= 0.5f;

        bool hasPitchCv = ctx.IsInputConnected(InPitchCv);
        bool hasFmCv = ctx.IsInputConnected(InFmCv);

        float[]? pitchCv = hasPitchCv ? ctx.GetCvIn(InPitchCv).Values : null;
        float[]? fmCv = hasFmCv ? ctx.GetCvIn(InFmCv).Values : null;
        float[]? ampCv = useAmpCv ? ctx.GetCvIn(InAmpCv).Values : null;

        float[] outL = audioOut.Left;
        float[] outR = audioOut.Right;
        double sr = ctx.SampleRate;
        double maxFreq = sr * 0.45;
        double invSr = 1.0 / sr;
        double fineMul = Math.Pow(2.0, fineCents / 1200.0);

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            double baseFreq = _freqSmoother.Next(baseFreqTarget) * fineMul;
            float level = _levelSmoother.Next(levelTarget);

            float raw;
            if (waveform == OscillatorWaveform.WhiteNoise)
            {
                raw = _rng.NextBipolar();
            }
            else if (waveform == OscillatorWaveform.PinkNoise)
            {
                raw = _pink.Process(_rng.NextBipolar());
            }
            else
            {
                double freq = baseFreq;
                if (pitchCv is not null && pitchDepth != 0f)
                {
                    double oct = Math.Clamp(pitchCv[i] * pitchDepth, -8.0, 8.0);
                    freq *= Math.Pow(2.0, oct);
                }

                if (fmCv is not null && fmDepth != 0f)
                {
                    freq += fmCv[i] * fmDepth;
                }

                freq = Math.Clamp(freq, 1.0, maxFreq);
                double dt = freq * invSr;

                raw = waveform switch
                {
                    OscillatorWaveform.Sine => (float)Math.Sin(2.0 * Math.PI * _phase),
                    OscillatorWaveform.Triangle => PolyBlep.Triangle(_phase),
                    OscillatorWaveform.Saw => PolyBlep.Saw(_phase, dt),
                    OscillatorWaveform.Square => PolyBlep.Square(_phase, dt),
                    _ => 0f,
                };

                _phase += dt;
                if (_phase >= 1.0)
                {
                    _phase -= Math.Floor(_phase);
                }
            }

            float amp = level;
            if (ampCv is not null)
            {
                amp *= Math.Clamp(ampCv[i], -2f, 2f);
            }

            float sample = raw * amp;
            outL[i] = sample;
            outR[i] = sample;
        }

        UpdateAudioMeters(audioOut);
    }
}
