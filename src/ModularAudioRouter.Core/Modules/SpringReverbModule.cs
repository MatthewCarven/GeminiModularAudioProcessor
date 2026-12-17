using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

/// <summary>
/// Classic Vintage Surf &amp; Dub Analog Spring Reverb Tank with Slapback Pre-Delay,
/// 12-stage dispersive all-pass metallic "drip / boing" chirp cascade, and cross-coupled stereo spring resonators.
/// </summary>
public sealed class SpringReverbModule : ModuleBase
{
    public const int InAudio = 0;
    public const int InDwellCv = 1;
    public const int InMixCv = 2;
    public const int OutAudio = 0;

    public const int ParamDwell = 0;
    public const int ParamDrip = 1;
    public const int ParamToneHz = 2;
    public const int ParamSlapbackMs = 3;
    public const int ParamDrive = 4;
    public const int ParamMix = 5;

    private const int ChirpStages = 12;
    private const int SpringCount = 4;
    // Prime spring tank delay lengths (at 48 kHz: ~27 ms, 33 ms, 41 ms, 49 ms — authentic twin-coil Accutronics spacing)
    private static readonly int[] BaseSpringDelays48k = [1301, 1583, 1973, 2357];

    private readonly FractionalDelayLine _slapL;
    private readonly FractionalDelayLine _slapR;

    // 12-stage dispersive all-pass "boing / drip" network per channel
    private readonly double[] _chirpZL = new double[ChirpStages];
    private readonly double[] _chirpZR = new double[ChirpStages];

    // 4 cross-coupled spring resonator delay lines
    private readonly float[][] _springBuf = new float[SpringCount][];
    private readonly int[] _springIdx = new int[SpringCount];
    private readonly float[] _springLp = new float[SpringCount];
    private readonly float[] _springHpIn = new float[SpringCount];
    private readonly float[] _springHpOut = new float[SpringCount];

    private ParameterSmoother _mixSmoother;
    private ParameterSmoother _slapSmoother;

    public override string TypeId => "spring_reverb";
    public override string DisplayName => "Dub Spring Reverb";
    public override ModuleCategory Category => ModuleCategory.Effect;
    public override bool SupportsBypass => true;

    public SpringReverbModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InAudio, "Audio In", PortKind.Audio, PortDirection.Input, "Stereo audio sent into spring reverb tank"),
                new PortDescriptor(InDwellCv, "Dwell / Decay CV", PortKind.Cv, PortDirection.Input, "Modulates spring reverb tank decay / splashiness"),
                new PortDescriptor(InMixCv, "Mix CV", PortKind.Cv, PortDirection.Input, "Modulates wet/dry reverb blend"),
            ],
            [
                new PortDescriptor(OutAudio, "Audio Out", PortKind.Audio, PortDirection.Output, "Surf / Dub stereo spring reverb output"),
            ],
            [
                new ParameterDescriptor(ParamDwell, "dwell", "Dwell / Decay", 0.10f, 0.94f, 0.68f),
                new ParameterDescriptor(ParamDrip, "drip", "Spring Drip (Boing)", 0.0f, 1.0f, 0.65f),
                new ParameterDescriptor(ParamToneHz, "tone_hz", "Tank Tone", 900.0f, 7500.0f, 3400.0f, "Hz", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamSlapbackMs, "slapback_ms", "Slapback / Pre-Delay", 0.0f, 140.0f, 18.0f, "ms"),
                new ParameterDescriptor(ParamDrive, "drive", "Tank Drive", 0.0f, 1.0f, 0.25f),
                new ParameterDescriptor(ParamMix, "mix", "Wet/Dry Mix", 0.0f, 1.0f, 0.38f),
            ])
    {
        int slapCap = (int)Math.Ceiling(SampleRate * 0.16);
        _slapL = new FractionalDelayLine(slapCap);
        _slapR = new FractionalDelayLine(slapCap);
        for (int s = 0; s < SpringCount; s++)
        {
            _springBuf[s] = [];
        }
        Prepare(SampleRate, BlockSize);
        Reset();
    }

    public override void Prepare(int sampleRate, int blockSize)
    {
        base.Prepare(sampleRate, blockSize);
        int slapCap = (int)Math.Ceiling(sampleRate * 0.16);
        _slapL.Resize(slapCap);
        _slapR.Resize(slapCap);

        double ratio = sampleRate / 48000.0;
        for (int s = 0; s < SpringCount; s++)
        {
            int len = Math.Max(64, (int)Math.Round(BaseSpringDelays48k[s] * ratio));
            if (_springBuf[s].Length != len)
            {
                _springBuf[s] = new float[len];
                _springIdx[s] = 0;
            }
        }

        _mixSmoother.Prepare(sampleRate, 10f);
        _slapSmoother.Prepare(sampleRate, 15f);
    }

    public override void Reset()
    {
        base.Reset();
        _slapL.Clear();
        _slapR.Clear();
        Array.Clear(_chirpZL);
        Array.Clear(_chirpZR);
        for (int s = 0; s < SpringCount; s++)
        {
            Array.Clear(_springBuf[s]);
            _springIdx[s] = 0;
            _springLp[s] = 0f;
            _springHpIn[s] = 0f;
            _springHpOut[s] = 0f;
        }
        _mixSmoother.Reset(GetParameter(ParamMix));
        _slapSmoother.Reset(GetParameter(ParamSlapbackMs));
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer input = ctx.GetAudioIn(InAudio);
        AudioBuffer output = ctx.GetAudioOut(OutAudio);

        float baseDwell = Math.Clamp(GetParameter(ParamDwell), 0.10f, 0.94f);
        float drip = Math.Clamp(GetParameter(ParamDrip), 0f, 1f);
        float toneHz = Math.Clamp(GetParameter(ParamToneHz), 900f, 7500f);
        float slapTargetMs = Math.Clamp(GetParameter(ParamSlapbackMs), 0f, 140f);
        float drive = Math.Clamp(GetParameter(ParamDrive), 0f, 1f);
        float baseMix = Math.Clamp(GetParameter(ParamMix), 0f, 1f);

        float[]? dwellCv = ctx.IsInputConnected(InDwellCv) ? ctx.GetCvIn(InDwellCv).Values : null;
        float[]? mixCv = ctx.IsInputConnected(InMixCv) ? ctx.GetCvIn(InMixCv).Values : null;

        float[] srcL = input.Left, srcR = input.Right;
        float[] dstL = output.Left, dstR = output.Right;

        // 1st-order all-pass dispersion coefficient tuned around ~1.9 kHz creates classic spring "boing" dispersion
        double chirpHz = 1400.0 + drip * 1100.0;
        double tChirp = Math.Tan(Math.PI * chirpHz / ctx.SampleRate);
        double aChirp = ((tChirp - 1.0) / (tChirp + 1.0)) * (0.25 + 0.68 * drip);

        float lpCoeff = 1.0f - MathF.Exp(-2.0f * MathF.PI * toneHz / ctx.SampleRate);
        // Classic 190 Hz spring-coil low cut keeps dub bass clean and gives authentic vintage spring body
        float hpR = 1.0f - (2.0f * MathF.PI * 190.0f / ctx.SampleRate);
        float msToSamples = ctx.SampleRate * 0.001f;
        float maxSlap = _slapL.MaxDelaySamples;

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            float inL = srcL[i];
            float inR = srcR[i];

            float slapMs = _slapSmoother.Next(slapTargetMs);
            float preL = slapMs > 0.25f ? _slapL.Read(Math.Clamp(slapMs * msToSamples, 1f, maxSlap)) : inL;
            float preR = slapMs > 0.25f ? _slapR.Read(Math.Clamp(slapMs * msToSamples, 1f, maxSlap)) : inR;
            _slapL.Write(inL);
            _slapR.Write(inR);

            // Optional warm dub tank overdrive
            float tankInL = drive > 0.01f ? MathF.Tanh(preL * (1f + drive * 2.5f)) : preL;
            float tankInR = drive > 0.01f ? MathF.Tanh(preR * (1f + drive * 2.5f)) : preR;

            // 12-stage dispersive all-pass spring chirp cascade (creates transient "drip/boing"!)
            double cL = tankInL;
            double cR = tankInR;
            for (int k = 0; k < ChirpStages; k++)
            {
                double yL = aChirp * cL + _chirpZL[k];
                _chirpZL[k] = cL - aChirp * yL;
                if (Math.Abs(_chirpZL[k]) < 1e-24) _chirpZL[k] = 0.0;
                cL = yL;

                double yR = aChirp * cR + _chirpZR[k];
                _chirpZR[k] = cR - aChirp * yR;
                if (Math.Abs(_chirpZR[k]) < 1e-24) _chirpZR[k] = 0.0;
                cR = yR;
            }

            float excL = tankInL * (1f - drip * 0.65f) + (float)cL * (drip * 0.85f + 0.25f);
            float excR = tankInR * (1f - drip * 0.65f) + (float)cR * (drip * 0.85f + 0.25f);

            float fb = Math.Clamp(baseDwell + (dwellCv is not null ? dwellCv[i] * 0.35f : 0f), 0.08f, 0.94f);

            // Read 4 cross-coupled spring coils with Hadamard-style Householder reflection matrix
            float r0 = _springBuf[0][_springIdx[0]];
            float r1 = _springBuf[1][_springIdx[1]];
            float r2 = _springBuf[2][_springIdx[2]];
            float r3 = _springBuf[3][_springIdx[3]];

            float avg = 0.5f * (r0 + r1 + r2 + r3);
            float f0 = (avg - r0) * fb;
            float f1 = (avg - r1) * fb;
            float f2 = (avg - r2) * fb;
            float f3 = (avg - r3) * fb;

            Span<float> nextIn = [excL * 0.45f + f0, excR * 0.45f + f1, excL * 0.42f - f2, excR * 0.42f - f3];
            for (int s = 0; s < SpringCount; s++)
            {
                float x = nextIn[s];
                // Band-limit inside the coil (190 Hz HPF + Tone LPF)
                float hp = x - _springHpIn[s] + hpR * _springHpOut[s];
                _springHpIn[s] = x;
                _springHpOut[s] = hp;
                _springLp[s] += lpCoeff * (hp - _springLp[s]);
                if (MathF.Abs(_springLp[s]) < 1e-20f) _springLp[s] = 0f;

                _springBuf[s][_springIdx[s]] = AudioConstants.SoftLimit(_springLp[s], 1.25f);
                _springIdx[s]++;
                if (_springIdx[s] >= _springBuf[s].Length) _springIdx[s] = 0;
            }

            float wetL = (r0 + r2 - r1 * 0.35f) * 0.95f;
            float wetR = (r1 + r3 - r0 * 0.35f) * 0.95f;

            float mix = _mixSmoother.Next(Math.Clamp(baseMix + (mixCv is not null ? mixCv[i] * 0.5f : 0f), 0f, 1f));
            float dry = 1.0f - mix;
            dstL[i] = AudioConstants.SoftLimit(inL * dry + wetL * mix, 0.98f);
            dstR[i] = AudioConstants.SoftLimit(inR * dry + wetR * mix, 0.98f);
        }

        UpdateAudioMeters(output);
    }
}
