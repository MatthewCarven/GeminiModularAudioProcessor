using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

/// <summary>
/// Mid/Side Stereo Imager with Bass Mono Crossover, live 256-pt Lissajous Goniometer Vectorscope
/// telemetry, and real-time stereo Phase Correlation Meter (-1..+1).
/// </summary>
public sealed class StereoImagerModule : ModuleBase
{
    public const int ScopePoints = 256;

    public const int InAudio = 0;
    public const int InWidthCv = 1;
    public const int OutAudio = 0;

    public const int ParamWidth = 0;
    public const int ParamMidGainDb = 1;
    public const int ParamSideGainDb = 2;
    public const int ParamBassMonoHz = 3;
    public const int ParamBalance = 4;
    public const int ParamSwapLr = 5;

    private const double ButterworthRes = 1.0 - 0.7071067811865475;

    private TptSvfFilter _sideBassHp;
    private float _cachedBassMonoHz = -1f;
    private ParameterSmoother _widthSmoother;
    private ParameterSmoother _midGainSmoother;
    private ParameterSmoother _sideGainSmoother;

    // Phase correlation running statistics
    private double _corrNum;
    private double _corrLL;
    private double _corrRR;
    private float _liveCorrelation = 1.0f;
    private float _liveWidth = 1.0f;

    // Lock-free Lissajous scope ring
    private readonly float[] _scopeL = new float[ScopePoints];
    private readonly float[] _scopeR = new float[ScopePoints];
    private int _scopeWrite;

    public override string TypeId => "stereo_imager";
    public override string DisplayName => "Stereo Imager & Scope";
    public override ModuleCategory Category => ModuleCategory.Effect;
    public override bool SupportsBypass => true;

    public float LiveCorrelation => Volatile.Read(ref _liveCorrelation);
    public float LiveWidth => Volatile.Read(ref _liveWidth);

    public StereoImagerModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InAudio, "Audio In", PortKind.Audio, PortDirection.Input, "Stereo audio input for Mid/Side imaging"),
                new PortDescriptor(InWidthCv, "Width CV", PortKind.Cv, PortDirection.Input, "Modulates stereo width (+/- 100%)"),
            ],
            [
                new PortDescriptor(OutAudio, "Audio Out", PortKind.Audio, PortDirection.Output, "Imaged stereo output"),
            ],
            [
                new ParameterDescriptor(ParamWidth, "width", "Stereo Width", 0.0f, 2.0f, 1.0f, "x"),
                new ParameterDescriptor(ParamMidGainDb, "mid_gain_db", "Mid Gain", -18.0f, 12.0f, 0.0f, "dB"),
                new ParameterDescriptor(ParamSideGainDb, "side_gain_db", "Side Gain", -18.0f, 12.0f, 0.0f, "dB"),
                new ParameterDescriptor(ParamBassMonoHz, "bass_mono_hz", "Bass Mono Below", 20.0f, 400.0f, 110.0f, "Hz", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamBalance, "balance", "L/R Balance", -1.0f, 1.0f, 0.0f),
                new ParameterDescriptor(ParamSwapLr, "swap_lr", "Swap L / R", 0.0f, 1.0f, 0.0f, "", ParameterScale.Bool),
            ])
    {
        Prepare(SampleRate, BlockSize);
        Reset();
    }

    public void CopyScopeSnapshot(Span<float> destL, Span<float> destR)
    {
        int count = Math.Min(ScopePoints, Math.Min(destL.Length, destR.Length));
        int head = Volatile.Read(ref _scopeWrite);
        int start = (head - count) & (ScopePoints - 1);
        for (int i = 0; i < count; i++)
        {
            int idx = (start + i) & (ScopePoints - 1);
            destL[i] = _scopeL[idx];
            destR[i] = _scopeR[idx];
        }
    }

    public override void Prepare(int sampleRate, int blockSize)
    {
        base.Prepare(sampleRate, blockSize);
        _widthSmoother.Prepare(sampleRate, 10f);
        _midGainSmoother.Prepare(sampleRate, 10f);
        _sideGainSmoother.Prepare(sampleRate, 10f);
        _cachedBassMonoHz = -1f;
    }

    public override void Reset()
    {
        base.Reset();
        _sideBassHp.Reset();
        _cachedBassMonoHz = -1f;
        _widthSmoother.Reset(GetParameter(ParamWidth));
        _midGainSmoother.Reset(AudioConstants.DbToLinear(GetParameter(ParamMidGainDb)));
        _sideGainSmoother.Reset(AudioConstants.DbToLinear(GetParameter(ParamSideGainDb)));
        _corrNum = _corrLL = _corrRR = 0.0;
        Array.Clear(_scopeL);
        Array.Clear(_scopeR);
        Volatile.Write(ref _scopeWrite, 0);
        Volatile.Write(ref _liveCorrelation, 1.0f);
        Volatile.Write(ref _liveWidth, GetParameter(ParamWidth));
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer input = ctx.GetAudioIn(InAudio);
        AudioBuffer output = ctx.GetAudioOut(OutAudio);

        float baseWidth = Math.Clamp(GetParameter(ParamWidth), 0f, 2f);
        float midTarget = AudioConstants.DbToLinear(GetParameter(ParamMidGainDb));
        float sideTarget = AudioConstants.DbToLinear(GetParameter(ParamSideGainDb));
        float bassMonoHz = Math.Clamp(GetParameter(ParamBassMonoHz), 20f, 400f);
        float balance = Math.Clamp(GetParameter(ParamBalance), -1f, 1f);
        bool swapLr = GetParameter(ParamSwapLr) >= 0.5f;

        bool bassMonoActive = bassMonoHz > 21.0f;
        if (bassMonoActive && MathF.Abs(bassMonoHz - _cachedBassMonoHz) > 0.25f)
        {
            _sideBassHp.Configure(ctx.SampleRate, bassMonoHz, ButterworthRes);
            _cachedBassMonoHz = bassMonoHz;
        }

        float[]? widthCv = ctx.IsInputConnected(InWidthCv) ? ctx.GetCvIn(InWidthCv).Values : null;
        float[] srcL = input.Left;
        float[] srcR = input.Right;
        float[] dstL = output.Left;
        float[] dstR = output.Right;

        // Constant-power balance attenuation
        float balL = balance > 0f ? 1.0f - balance : 1.0f;
        float balR = balance < 0f ? 1.0f + balance : 1.0f;

        // ~150 ms exponential decay for smooth correlation meter
        double corrDecay = Math.Exp(-1.0 / (0.150 * ctx.SampleRate));
        double corrAlpha = 1.0 - corrDecay;

        int sw = Volatile.Read(ref _scopeWrite);
        float lastWidth = baseWidth;

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            float inL = swapLr ? srcR[i] : srcL[i];
            float inR = swapLr ? srcL[i] : srcR[i];

            float mid = 0.5f * (inL + inR);
            float side = 0.5f * (inL - inR);

            // Tighten sub-bass to pure mono by high-passing the Side channel below bassMonoHz
            if (bassMonoActive)
            {
                _sideBassHp.ProcessSample(side, out _, out _, out side, out _);
            }

            float targetW = Math.Clamp(baseWidth + (widthCv is not null ? widthCv[i] : 0f), 0f, 2.2f);
            float w = _widthSmoother.Next(targetW);
            lastWidth = w;

            float mOut = mid * _midGainSmoother.Next(midTarget);
            float sOut = side * _sideGainSmoother.Next(sideTarget) * w;

            float outL = (mOut + sOut) * balL;
            float outR = (mOut - sOut) * balR;
            dstL[i] = outL;
            dstR[i] = outR;

            // Update correlation statistics
            _corrNum = _corrNum * corrDecay + (double)outL * outR * corrAlpha;
            _corrLL = _corrLL * corrDecay + (double)outL * outL * corrAlpha;
            _corrRR = _corrRR * corrDecay + (double)outR * outR * corrAlpha;

            // Downsample 2:1 into the 256-pt vectorscope ring (~10.6 ms visible trail)
            if ((i & 1) == 0)
            {
                _scopeL[sw] = outL;
                _scopeR[sw] = outR;
                sw = (sw + 1) & (ScopePoints - 1);
            }
        }

        Volatile.Write(ref _scopeWrite, sw);
        Volatile.Write(ref _liveWidth, lastWidth);

        double denom = Math.Sqrt(_corrLL * _corrRR);
        float corr = denom > 1e-10 ? (float)Math.Clamp(_corrNum / denom, -1.0, 1.0) : 1.0f;
        Volatile.Write(ref _liveCorrelation, corr);

        UpdateAudioMeters(output);
    }
}
