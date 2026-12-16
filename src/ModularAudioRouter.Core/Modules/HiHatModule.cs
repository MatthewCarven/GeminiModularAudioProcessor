using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

/// <summary>
/// Analog TR-808 Metallic Hi-Hat Synthesizer with separate Closed &amp; Open triggers
/// and authentic Closed-chokes-Open behavior.
/// Uses the classic 6-oscillator inharmonic square bank + white noise through cascaded BP/HP SVF stages.
/// </summary>
public sealed class HiHatModule : ModuleBase
{
    public const int InClosedTrig = 0;
    public const int InOpenTrig = 1;
    public const int InDecayCv = 2;
    public const int OutAudio = 0;

    public const int ParamClosedDecayMs = 0;
    public const int ParamOpenDecayMs = 1;
    public const int ParamMetalToneHz = 2;
    public const int ParamBrightnessHz = 3;
    public const int ParamNoiseMix = 4;
    public const int ParamLevel = 5;

    // Classic Roland TR-808 6-oscillator metallic ratios
    private static readonly double[] MetalRatios = [1.0, 1.4471, 1.6170, 1.9265, 2.5028, 2.6637];

    private readonly double[] _phases = new double[6];
    private double _closedEnv;
    private double _openEnv;
    private bool _prevClosed;
    private bool _prevOpen;
    private int _manualClosedPending;
    private int _manualOpenPending;
    private FastXorShiftRandom _rng;
    private TptSvfFilter _bpFilter;
    private TptSvfFilter _hpFilter;

    public override string TypeId => "hihat_drum";
    public override string DisplayName => "Hi-Hat (808 Metal)";
    public override ModuleCategory Category => ModuleCategory.Input;

    public HiHatModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InClosedTrig, "Closed Trig", PortKind.Cv, PortDirection.Input, "Rising edge (>0.5) fires Closed Hat (and chokes Open Hat)"),
                new PortDescriptor(InOpenTrig, "Open Trig", PortKind.Cv, PortDirection.Input, "Rising edge (>0.5) fires Open Hat"),
                new PortDescriptor(InDecayCv, "Decay CV", PortKind.Cv, PortDirection.Input, "Modulates decay length (+/- 1 oct)"),
            ],
            [
                new PortDescriptor(OutAudio, "Audio Out", PortKind.Audio, PortDirection.Output, "Stereo dual-mono hi-hat output"),
            ],
            [
                new ParameterDescriptor(ParamClosedDecayMs, "closed_decay_ms", "Closed Decay", 15f, 180f, 52f, "ms", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamOpenDecayMs, "open_decay_ms", "Open Decay", 120f, 1400f, 360f, "ms", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamMetalToneHz, "metal_tone_hz", "Metal Pitch", 160f, 600f, 265f, "Hz", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamBrightnessHz, "brightness_hz", "HP Brightness", 3000f, 13000f, 7200f, "Hz", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamNoiseMix, "noise_mix", "Noise Air", 0f, 1f, 0.35f),
                new ParameterDescriptor(ParamLevel, "level", "Level", 0f, 1f, 0.65f),
            ])
    {
        _rng = new FastXorShiftRandom((uint)(0x85EBCA6Bu ^ (id * 3266489917u)));
        Reset();
    }

    public void TriggerManualClosed() => Interlocked.Exchange(ref _manualClosedPending, 1);
    public void TriggerManualOpen() => Interlocked.Exchange(ref _manualOpenPending, 1);

    public override void Reset()
    {
        base.Reset();
        Array.Clear(_phases);
        _closedEnv = 0.0;
        _openEnv = 0.0;
        _prevClosed = false;
        _prevOpen = false;
        _bpFilter.Reset();
        _hpFilter.Reset();
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer output = ctx.GetAudioOut(OutAudio);
        float closedMs = GetParameter(ParamClosedDecayMs);
        float openMs = GetParameter(ParamOpenDecayMs);
        float metalHz = GetParameter(ParamMetalToneHz);
        float brightHz = GetParameter(ParamBrightnessHz);
        float noiseMix = GetParameter(ParamNoiseMix);
        float level = GetParameter(ParamLevel);

        float[]? closedIn = ctx.IsInputConnected(InClosedTrig) ? ctx.GetCvIn(InClosedTrig).Values : null;
        float[]? openIn = ctx.IsInputConnected(InOpenTrig) ? ctx.GetCvIn(InOpenTrig).Values : null;
        float[]? decayCv = ctx.IsInputConnected(InDecayCv) ? ctx.GetCvIn(InDecayCv).Values : null;

        double sr = ctx.SampleRate;
        double invSr = 1.0 / sr;
        _bpFilter.Configure(sr, Math.Clamp(brightHz * 1.15, 2500.0, sr * 0.44), 0.45);
        _hpFilter.Configure(sr, Math.Clamp(brightHz, 2000.0, sr * 0.44), 0.15);

        bool manClosed = Interlocked.Exchange(ref _manualClosedPending, 0) != 0;
        bool manOpen = Interlocked.Exchange(ref _manualOpenPending, 0) != 0;

        float[] outL = output.Left;
        float[] outR = output.Right;

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            bool cHigh = closedIn is not null && closedIn[i] >= 0.5f;
            bool oHigh = openIn is not null && openIn[i] >= 0.5f;

            bool fireClosed = (cHigh && !_prevClosed) || (i == 0 && manClosed);
            bool fireOpen = (oHigh && !_prevOpen) || (i == 0 && manOpen);
            _prevClosed = cHigh;
            _prevOpen = oHigh;

            if (fireOpen)
            {
                _openEnv = 1.0;
            }
            if (fireClosed)
            {
                _closedEnv = 1.0;
                _openEnv *= 0.15; // Authentic closed hat chokes open hat!
            }

            double env = Math.Max(_closedEnv, _openEnv);
            if (env < 1e-6)
            {
                outL[i] = 0f;
                outR[i] = 0f;
                continue;
            }

            double metalSum = 0.0;
            for (int k = 0; k < 6; k++)
            {
                double f = Math.Clamp(metalHz * MetalRatios[k], 80.0, sr * 0.45);
                metalSum += _phases[k] < 0.5 ? 1.0 : -1.0;
                _phases[k] += f * invSr;
                if (_phases[k] >= 1.0) _phases[k] -= Math.Floor(_phases[k]);
            }

            float rawMetal = (float)(metalSum * (1.0 / 6.0));
            float src = rawMetal * (1f - noiseMix * 0.5f) + _rng.NextBipolar() * noiseMix;

            _bpFilter.ProcessSample(src, out _, out float bp, out _, out _);
            _hpFilter.ProcessSample(bp * 0.7f + src * 0.3f, out _, out _, out float hp, out _);

            float s = hp * (float)env * level * 1.35f;
            outL[i] = s;
            outR[i] = s;

            double decayMulFactor = decayCv is not null ? Math.Pow(2.0, Math.Clamp(decayCv[i], -2.0, 2.0)) : 1.0;
            double cMul = Math.Exp(-6.0 / Math.Max(1.0, sr * closedMs * decayMulFactor * 0.001));
            double oMul = Math.Exp(-6.0 / Math.Max(1.0, sr * openMs * decayMulFactor * 0.001));
            _closedEnv *= cMul;
            _openEnv *= oMul;
        }

        UpdateAudioMeters(output);
    }
}
