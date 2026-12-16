using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

/// <summary>
/// Analog TR-808/909-inspired Hand Clap Synthesizer.
/// Generates 3 crisp staggered micro-slap bursts followed by a diffused stereo resonant bandpass noise tail.
/// </summary>
public sealed class ClapModule : ModuleBase
{
    public const int InTrigger = 0;
    public const int InAccentCv = 1;
    public const int InSpreadCv = 2;
    public const int OutAudio = 0;

    public const int ParamToneHz = 0;
    public const int ParamResonance = 1;
    public const int ParamSpreadMs = 2;
    public const int ParamDecayMs = 3;
    public const int ParamStereoWidth = 4;
    public const int ParamLevel = 5;

    private int _samplesSinceHit = int.MaxValue;
    private float _latchedAccent = 1f;
    private bool _prevTrig;
    private int _manualHitPending;
    private FastXorShiftRandom _rngL;
    private FastXorShiftRandom _rngR;
    private TptSvfFilter _bpL;
    private TptSvfFilter _bpR;

    public override string TypeId => "clap_drum";
    public override string DisplayName => "Hand Clap";
    public override ModuleCategory Category => ModuleCategory.Input;

    public ClapModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InTrigger, "Trig/Gate In", PortKind.Cv, PortDirection.Input, "Rising edge (>0.5) fires hand clap"),
                new PortDescriptor(InAccentCv, "Accent CV", PortKind.Cv, PortDirection.Input, "Optional hit velocity/accent multiplier"),
                new PortDescriptor(InSpreadCv, "Spread CV", PortKind.Cv, PortDirection.Input, "Modulates multi-clap micro-burst spacing"),
            ],
            [
                new PortDescriptor(OutAudio, "Audio Out", PortKind.Audio, PortDirection.Output, "Stereo diffused hand clap output"),
            ],
            [
                new ParameterDescriptor(ParamToneHz, "tone_hz", "Tone", 600f, 2800f, 1250f, "Hz", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamResonance, "resonance", "Resonance", 0.1f, 0.85f, 0.45f),
                new ParameterDescriptor(ParamSpreadMs, "spread_ms", "Burst Spread", 4f, 28f, 11f, "ms"),
                new ParameterDescriptor(ParamDecayMs, "decay_ms", "Tail Decay", 60f, 700f, 210f, "ms", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamStereoWidth, "stereo_width", "Stereo Width", 0f, 1f, 0.65f),
                new ParameterDescriptor(ParamLevel, "level", "Level", 0f, 1f, 0.80f),
            ])
    {
        _rngL = new FastXorShiftRandom((uint)(0x9E3779B1u ^ (id * 2654435761u)));
        _rngR = new FastXorShiftRandom((uint)(0x243F6A88u ^ (id * 1664525u)));
        Reset();
    }

    public void TriggerManualHit() => Interlocked.Exchange(ref _manualHitPending, 1);

    public override void Reset()
    {
        base.Reset();
        _samplesSinceHit = int.MaxValue;
        _prevTrig = false;
        _bpL.Reset();
        _bpR.Reset();
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer output = ctx.GetAudioOut(OutAudio);
        float toneHz = GetParameter(ParamToneHz);
        float res = GetParameter(ParamResonance);
        float spreadMs = GetParameter(ParamSpreadMs);
        float decayMs = GetParameter(ParamDecayMs);
        float width = GetParameter(ParamStereoWidth);
        float level = GetParameter(ParamLevel);

        float[]? trigIn = ctx.IsInputConnected(InTrigger) ? ctx.GetCvIn(InTrigger).Values : null;
        float[]? accIn = ctx.IsInputConnected(InAccentCv) ? ctx.GetCvIn(InAccentCv).Values : null;
        float[]? spreadCv = ctx.IsInputConnected(InSpreadCv) ? ctx.GetCvIn(InSpreadCv).Values : null;

        double sr = ctx.SampleRate;
        _bpL.Configure(sr, toneHz, res);
        _bpR.Configure(sr, Math.Clamp(toneHz * 1.03, 500.0, sr * 0.42), res);

        bool manHit = Interlocked.Exchange(ref _manualHitPending, 0) != 0;
        float[] outL = output.Left;
        float[] outR = output.Right;
        int maxActiveSamples = (int)(sr * (decayMs + 120.0) * 0.001);

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            bool trigHigh = trigIn is not null && trigIn[i] >= 0.5f;
            bool fire = (trigHigh && !_prevTrig) || (i == 0 && manHit);
            _prevTrig = trigHigh;

            if (fire)
            {
                _samplesSinceHit = 0;
                _latchedAccent = accIn is not null ? Math.Clamp(accIn[i], 0.2f, 2f) : 1.0f;
            }

            if (_samplesSinceHit > maxActiveSamples)
            {
                outL[i] = 0f;
                outR[i] = 0f;
                continue;
            }

            double effSpreadMs = Math.Clamp(spreadMs + (spreadCv is not null ? spreadCv[i] * 10.0 : 0.0), 3.0, 35.0);
            double tMs = _samplesSinceHit * 1000.0 / sr;
            _samplesSinceHit++;

            // 3 tight slap bursts at t=0, spread, 2*spread + diffused tail starting at 3*spread
            double burst0 = tMs < effSpreadMs ? Math.Exp(-tMs / Math.Max(2.0, effSpreadMs * 0.45)) : 0.0;
            double burst1 = (tMs >= effSpreadMs && tMs < 2.0 * effSpreadMs)
                ? Math.Exp(-(tMs - effSpreadMs) / Math.Max(2.0, effSpreadMs * 0.45))
                : 0.0;
            double burst2 = (tMs >= 2.0 * effSpreadMs && tMs < 3.0 * effSpreadMs)
                ? Math.Exp(-(tMs - 2.0 * effSpreadMs) / Math.Max(2.0, effSpreadMs * 0.45))
                : 0.0;
            double tail = tMs >= 3.0 * effSpreadMs
                ? 0.85 * Math.Exp(-(tMs - 3.0 * effSpreadMs) / Math.Max(15.0, decayMs * 0.25))
                : 0.0;

            float env = (float)Math.Max(Math.Max(burst0, burst1), Math.Max(burst2, tail));

            float nL = _rngL.NextBipolar();
            float nR = nL * (1f - width) + _rngR.NextBipolar() * width;

            _bpL.ProcessSample(nL, out _, out float bpL, out _, out _);
            _bpR.ProcessSample(nR, out _, out float bpR, out _, out _);

            float gain = env * _latchedAccent * level * 1.6f;
            outL[i] = MathF.Tanh(bpL * gain);
            outR[i] = MathF.Tanh(bpR * gain);
        }

        UpdateAudioMeters(output);
    }
}
