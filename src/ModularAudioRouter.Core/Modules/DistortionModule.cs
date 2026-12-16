using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

public enum WaveshaperMode
{
    WarmTube = 0,
    AsymmetricTape = 1,
    HardFuzzClip = 2,
    BuchlaWavefolder = 3,
}

/// <summary>
/// Analog Saturation, Buchla-style Wavefolder, &amp; Lo-Fi Bitcrusher/Downsampler
/// with post-shaper TPT SVF Tone control and Drive/Crush CV modulation.
/// </summary>
public sealed class DistortionModule : ModuleBase
{
    public const int InAudio = 0;
    public const int InDriveCv = 1;
    public const int InCrushCv = 2;
    public const int OutAudio = 0;

    public const int ParamMode = 0;
    public const int ParamDrive = 1;
    public const int ParamToneHz = 2;
    public const int ParamBitDepth = 3;
    public const int ParamDownsample = 4;
    public const int ParamMix = 5;
    public const int ParamOutputDb = 6;

    private static readonly string[] ModeLabels = ["Warm Tube", "Asymmetric Tape", "Hard Fuzz Clip", "Buchla Wavefolder"];

    private TptSvfFilter _toneL;
    private TptSvfFilter _toneR;
    private ParameterSmoother _driveSmoother;
    private ParameterSmoother _mixSmoother;
    private ParameterSmoother _outGainSmoother;

    private float _holdL;
    private float _holdR;
    private double _downsampleAccum;
    private float _liveDrive = 3.5f;

    public override string TypeId => "distortion";
    public override string DisplayName => "Saturation & Bitcrusher";
    public override ModuleCategory Category => ModuleCategory.Effect;
    public override bool SupportsBypass => true;

    public float LiveDrive => Volatile.Read(ref _liveDrive);

    public DistortionModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InAudio, "Audio In", PortKind.Audio, PortDirection.Input, "Stereo audio input"),
                new PortDescriptor(InDriveCv, "Drive CV", PortKind.Cv, PortDirection.Input, "Modulates saturation/wavefolder drive"),
                new PortDescriptor(InCrushCv, "Crush CV", PortKind.Cv, PortDirection.Input, "Modulates lo-fi bit-depth & downsample crunch"),
            ],
            [
                new PortDescriptor(OutAudio, "Audio Out", PortKind.Audio, PortDirection.Output, "Saturated / crushed stereo output"),
            ],
            [
                new ParameterDescriptor(ParamMode, "mode", "Shaper", 0f, 3f, 0f, "", ParameterScale.Enum, ModeLabels),
                new ParameterDescriptor(ParamDrive, "drive", "Drive", 1f, 24f, 3.5f, "x", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamToneHz, "tone_hz", "Tone LP", 600f, 18000f, 8500f, "Hz", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamBitDepth, "bit_depth", "Bit Depth", 2f, 16f, 16f, "bit"),
                new ParameterDescriptor(ParamDownsample, "downsample", "Downsample", 1f, 32f, 1f, "x", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamMix, "mix", "Wet/Dry Mix", 0f, 1f, 0.75f),
                new ParameterDescriptor(ParamOutputDb, "output_db", "Output Level", -24f, 12f, 0f, "dB"),
            ])
    {
        Prepare(SampleRate, BlockSize);
        Reset();
    }

    public override void Prepare(int sampleRate, int blockSize)
    {
        base.Prepare(sampleRate, blockSize);
        _driveSmoother.Prepare(sampleRate, 8f);
        _mixSmoother.Prepare(sampleRate, 8f);
        _outGainSmoother.Prepare(sampleRate, 8f);
    }

    public override void Reset()
    {
        base.Reset();
        _toneL.Reset();
        _toneR.Reset();
        _holdL = _holdR = 0f;
        _downsampleAccum = 0.0;
        _driveSmoother.Reset(GetParameter(ParamDrive));
        _mixSmoother.Reset(GetParameter(ParamMix));
        _outGainSmoother.Reset(AudioConstants.DbToLinear(GetParameter(ParamOutputDb)));
        Volatile.Write(ref _liveDrive, GetParameter(ParamDrive));
    }

    public static float ApplyWaveshaper(WaveshaperMode mode, float input, float drive)
    {
        float x = input * Math.Clamp(drive, 1f, 32f);
        return mode switch
        {
            WaveshaperMode.WarmTube => MathF.Tanh(x),
            WaveshaperMode.AsymmetricTape => x >= 0f
                ? MathF.Tanh(x * 1.15f)
                : MathF.Tanh(x * 0.85f) * 0.95f,
            WaveshaperMode.HardFuzzClip => Math.Clamp(x, -1f, 1f),
            WaveshaperMode.BuchlaWavefolder => MathF.Sin(x * (MathF.PI * 0.5f)),
            _ => MathF.Tanh(x),
        };
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer input = ctx.GetAudioIn(InAudio);
        AudioBuffer output = ctx.GetAudioOut(OutAudio);

        var mode = (WaveshaperMode)Math.Clamp((int)MathF.Round(GetParameter(ParamMode)), 0, 3);
        float baseDrive = GetParameter(ParamDrive);
        float toneHz = GetParameter(ParamToneHz);
        float baseBits = GetParameter(ParamBitDepth);
        float baseDown = GetParameter(ParamDownsample);
        float baseMix = GetParameter(ParamMix);
        float outGainTarget = AudioConstants.DbToLinear(GetParameter(ParamOutputDb));

        float[]? driveCv = ctx.IsInputConnected(InDriveCv) ? ctx.GetCvIn(InDriveCv).Values : null;
        float[]? crushCv = ctx.IsInputConnected(InCrushCv) ? ctx.GetCvIn(InCrushCv).Values : null;

        _toneL.Configure(ctx.SampleRate, toneHz, 0.15);
        _toneR.Configure(ctx.SampleRate, toneHz, 0.15);

        float[] srcL = input.Left;
        float[] srcR = input.Right;
        float[] dstL = output.Left;
        float[] dstR = output.Right;
        float lastDrive = baseDrive;

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            float drv = _driveSmoother.Next(baseDrive);
            if (driveCv is not null)
            {
                drv = Math.Clamp(drv * MathF.Pow(2f, Math.Clamp(driveCv[i] * 2f, -3f, 3f)), 1f, 32f);
            }
            lastDrive = drv;

            float crushMod = crushCv is not null ? Math.Clamp(crushCv[i], -1f, 1f) : 0f;
            float effBits = Math.Clamp(baseBits - crushMod * 8f, 2f, 16f);
            float effDown = Math.Clamp(baseDown + MathF.Max(0f, crushMod) * 16f, 1f, 32f);

            // 1. Waveshaper stage
            float wL = ApplyWaveshaper(mode, srcL[i], drv);
            float wR = ApplyWaveshaper(mode, srcR[i], drv);

            // 2. Sample-rate decimation (Sample & Hold)
            if (effDown > 1.05f)
            {
                _downsampleAccum += 1.0;
                if (_downsampleAccum >= effDown)
                {
                    _downsampleAccum -= effDown;
                    _holdL = wL;
                    _holdR = wR;
                }
                wL = _holdL;
                wR = _holdR;
            }
            else
            {
                _holdL = wL;
                _holdR = wR;
                _downsampleAccum = 0.0;
            }

            // 3. Bit-depth quantization
            if (effBits < 15.8f)
            {
                float levels = MathF.Pow(2f, effBits - 1f);
                wL = MathF.Round(wL * levels) / levels;
                wR = MathF.Round(wR * levels) / levels;
            }

            // 4. Post-distortion tone lowpass
            if (toneHz < 17500f)
            {
                _toneL.ProcessSample(wL, out wL, out _, out _, out _);
                _toneR.ProcessSample(wR, out wR, out _, out _, out _);
            }

            float outGain = _outGainSmoother.Next(outGainTarget);
            float mix = _mixSmoother.Next(baseMix);
            float dry = 1f - mix;

            dstL[i] = srcL[i] * dry + (wL * outGain) * mix;
            dstR[i] = srcR[i] * dry + (wR * outGain) * mix;
        }

        Volatile.Write(ref _liveDrive, lastDrive);
        UpdateAudioMeters(output);
    }
}
