using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

public enum RingModMode
{
    RingModInternal = 0,
    RingModExternal = 1,
    BodeFreqShift = 2,
    BodeStereoDetune = 3,
}

/// <summary>
/// 4-Quadrant Analog Ring Modulator &amp; Bode-Style Single-Sideband (SSB) Hilbert Frequency Shifter.
/// Uses an 8+8-pole Olli Niemitalo IIR All-Pass Hilbert Phase-Difference Network (exact 90° quadrature
/// from 20 Hz to 20 kHz) for linear Hz frequency shifting, Eventide/Bode +/- stereo widening,
/// psychedelic barberpole feedback spirals, and internal/external carrier ring modulation.
/// </summary>
public sealed class RingModFreqShifterModule : ModuleBase
{
    public const int InAudio = 0;
    public const int InExtCarrier = 1;
    public const int InFreqCv = 2;
    public const int InMixCv = 3;
    public const int OutAudio = 0;

    public const int ParamMode = 0;
    public const int ParamFreqHz = 1;
    public const int ParamFineHz = 2;
    public const int ParamFeedback = 3;
    public const int ParamMix = 4;
    public const int ParamFreqCvDepth = 5;

    private static readonly string[] ModeLabels =
    [
        "Ring Mod (Internal)",
        "Ring Mod (Ext Carrier)",
        "Bode Freq Shift (SSB)",
        "Bode Stereo Detune (+/-)",
    ];

    // Olli Niemitalo 8+8-pole IIR all-pass Hilbert coefficients (c_k = a_k^2; exact -90 deg +/- 0.7 deg over 20 Hz - 20 kHz!)
    private static readonly double[] HilbertA2 =
    [
        0.6923878 * 0.6923878,
        0.9360654322959 * 0.9360654322959,
        0.9882295226860 * 0.9882295226860,
        0.9987488452737 * 0.9987488452737,
    ];
    private static readonly double[] HilbertB2 =
    [
        0.4021921162426 * 0.4021921162426,
        0.8561710882420 * 0.8561710882420,
        0.9722909545651 * 0.9722909545651,
        0.9952884791278 * 0.9952884791278,
    ];

    private struct AllPass2
    {
        public double X1, X2, Y1, Y2;

        public void Reset() => X1 = X2 = Y1 = Y2 = 0.0;

        // H(z) = (z^-2 - c) / (1 - c * z^-2)  =>  y[n] = c * (y[n-2] - x[n]) + x[n-2]
        public double Process(double x, double c)
        {
            double y = c * (Y2 - x) + X2;
            if (Math.Abs(y) < 1e-24) y = 0.0;
            X2 = X1; X1 = x;
            Y2 = Y1; Y1 = y;
            return y;
        }
    }

    private sealed class HilbertPair
    {
        private readonly AllPass2[] _branchA = new AllPass2[4];
        private readonly AllPass2[] _branchB = new AllPass2[4];
        private double _delayA;

        public void Reset()
        {
            for (int i = 0; i < 4; i++)
            {
                _branchA[i].Reset();
                _branchB[i].Reset();
            }
            _delayA = 0.0;
        }

        public void Process(double input, out double iOut, out double qOut)
        {
            // Branch A includes the 1-sample delay z^-1 and lags Branch B by exactly -90 deg (sin = cos(theta - pi/2))
            double a = _delayA;
            _delayA = input;
            for (int k = 0; k < 4; k++) a = _branchA[k].Process(a, HilbertA2[k]);

            double b = input;
            for (int k = 0; k < 4; k++) b = _branchB[k].Process(b, HilbertB2[k]);

            iOut = b; // In-phase:   cos(w0*t + phi)
            qOut = a; // Quadrature: sin(w0*t + phi) = cos(w0*t + phi - pi/2)
        }
    }

    private readonly HilbertPair _hilbertL = new();
    private readonly HilbertPair _hilbertR = new();
    private double _oscPhase;
    private float _fbL;
    private float _fbR;
    private ParameterSmoother _mixSmoother;
    private ParameterSmoother _freqSmoother;
    private float _liveFreqHz;

    public override string TypeId => "ring_mod";
    public override string DisplayName => "Ring Mod & Freq Shifter";
    public override ModuleCategory Category => ModuleCategory.Effect;
    public override bool SupportsBypass => true;

    public float LiveFreqHz => Volatile.Read(ref _liveFreqHz);

    public RingModFreqShifterModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InAudio, "Audio In", PortKind.Audio, PortDirection.Input, "Stereo audio signal to ring-modulate or frequency-shift"),
                new PortDescriptor(InExtCarrier, "Ext Carrier In", PortKind.Audio, PortDirection.Input, "External audio carrier for Ring Mod (Ext Carrier) mode"),
                new PortDescriptor(InFreqCv, "Freq / Shift CV", PortKind.Cv, PortDirection.Input, "Modulates carrier frequency or Bode Hz shift"),
                new PortDescriptor(InMixCv, "Mix CV", PortKind.Cv, PortDirection.Input, "Modulates wet/dry blend"),
            ],
            [
                new PortDescriptor(OutAudio, "Audio Out", PortKind.Audio, PortDirection.Output, "Ring-modulated or frequency-shifted stereo output"),
            ],
            [
                new ParameterDescriptor(ParamMode, "mode", "Mode", 0f, 3f, 2f, "", ParameterScale.Enum, ModeLabels),
                new ParameterDescriptor(ParamFreqHz, "freq_hz", "Freq / Shift", -1000.0f, 1000.0f, 120.0f, "Hz"),
                new ParameterDescriptor(ParamFineHz, "fine_hz", "Fine Shift", -15.0f, 15.0f, 0.0f, "Hz"),
                new ParameterDescriptor(ParamFeedback, "feedback", "Spiral Feedback", -0.82f, 0.82f, 0.0f),
                new ParameterDescriptor(ParamMix, "mix", "Wet/Dry Mix", 0.0f, 1.0f, 0.80f),
                new ParameterDescriptor(ParamFreqCvDepth, "freq_cv_depth", "Freq CV Depth", -1000.0f, 1000.0f, 250.0f, "Hz"),
            ])
    {
        Prepare(SampleRate, BlockSize);
        Reset();
    }

    public override void Prepare(int sampleRate, int blockSize)
    {
        base.Prepare(sampleRate, blockSize);
        _mixSmoother.Prepare(sampleRate, 10f);
        _freqSmoother.Prepare(sampleRate, 8f);
    }

    public override void Reset()
    {
        base.Reset();
        _hilbertL.Reset();
        _hilbertR.Reset();
        _oscPhase = 0.0;
        _fbL = 0f;
        _fbR = 0f;
        _mixSmoother.Reset(GetParameter(ParamMix));
        float f = GetParameter(ParamFreqHz) + GetParameter(ParamFineHz);
        _freqSmoother.Reset(f);
        Volatile.Write(ref _liveFreqHz, f);
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer input = ctx.GetAudioIn(InAudio);
        AudioBuffer extCarrier = ctx.GetAudioIn(InExtCarrier);
        AudioBuffer output = ctx.GetAudioOut(OutAudio);

        var mode = (RingModMode)Math.Clamp((int)MathF.Round(GetParameter(ParamMode)), 0, 3);
        float baseFreq = GetParameter(ParamFreqHz) + GetParameter(ParamFineHz);
        float feedback = Math.Clamp(GetParameter(ParamFeedback), -0.82f, 0.82f);
        float baseMix = Math.Clamp(GetParameter(ParamMix), 0f, 1f);
        float cvDepth = GetParameter(ParamFreqCvDepth);

        float[]? freqCv = ctx.IsInputConnected(InFreqCv) ? ctx.GetCvIn(InFreqCv).Values : null;
        float[]? mixCv = ctx.IsInputConnected(InMixCv) ? ctx.GetCvIn(InMixCv).Values : null;

        float[] srcL = input.Left, srcR = input.Right;
        float[] carL = extCarrier.Left, carR = extCarrier.Right;
        float[] dstL = output.Left, dstR = output.Right;

        double invSr = 1.0 / ctx.SampleRate;
        const double twoPi = 2.0 * Math.PI;
        float lastFreq = baseFreq;

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            float targetF = Math.Clamp(baseFreq + (freqCv is not null ? freqCv[i] * cvDepth : 0f), -4000f, 4000f);
            float f = _freqSmoother.Next(targetF);
            lastFreq = f;

            float inL = srcL[i];
            float inR = srcR[i];
            double angle = _oscPhase * twoPi;
            double cosP = Math.Cos(angle);
            double sinP = Math.Sin(angle);

            float wetL;
            float wetR;

            switch (mode)
            {
                case RingModMode.RingModInternal:
                    wetL = (float)(inL * cosP);
                    wetR = (float)(inR * cosP);
                    _fbL = _fbR = 0f;
                    break;

                case RingModMode.RingModExternal:
                    wetL = inL * carL[i] * 1.4f;
                    wetR = inR * carR[i] * 1.4f;
                    _fbL = _fbR = 0f;
                    break;

                case RingModMode.BodeFreqShift:
                {
                    float feedL = AudioConstants.SoftLimit(inL + _fbL * feedback, 1.35f);
                    float feedR = AudioConstants.SoftLimit(inR + _fbR * feedback, 1.35f);
                    _hilbertL.Process(feedL, out double iL, out double qL);
                    _hilbertR.Process(feedR, out double iR, out double qR);
                    // I = cos(w0*t), Q = sin(w0*t) => I*cos(w*t) - Q*sin(w*t) = cos((w0 + w)*t) (SSB shift by +f Hz!)
                    wetL = (float)(iL * cosP - qL * sinP);
                    wetR = (float)(iR * cosP - qR * sinP);
                    _fbL = wetL;
                    _fbR = wetR;
                    break;
                }

                case RingModMode.BodeStereoDetune:
                default:
                {
                    float feedL = AudioConstants.SoftLimit(inL + _fbL * feedback, 1.35f);
                    float feedR = AudioConstants.SoftLimit(inR + _fbR * feedback, 1.35f);
                    _hilbertL.Process(feedL, out double iL, out double qL);
                    _hilbertR.Process(feedR, out double iR, out double qR);
                    // Left shifts UP (+f Hz), Right shifts DOWN (-f Hz) for lush comb-free stereo widening
                    wetL = (float)(iL * cosP - qL * sinP);
                    wetR = (float)(iR * cosP + qR * sinP);
                    _fbL = wetL;
                    _fbR = wetR;
                    break;
                }
            }

            _oscPhase += f * invSr;
            _oscPhase -= Math.Floor(_oscPhase);

            float targetMix = Math.Clamp(baseMix + (mixCv is not null ? mixCv[i] * 0.5f : 0f), 0f, 1f);
            float mix = _mixSmoother.Next(targetMix);
            float dry = 1.0f - mix;
            dstL[i] = AudioConstants.SoftLimit(inL * dry + wetL * mix, 0.98f);
            dstR[i] = AudioConstants.SoftLimit(inR * dry + wetR * mix, 0.98f);
        }

        Volatile.Write(ref _liveFreqHz, lastFreq);
        UpdateAudioMeters(output);
    }
}
