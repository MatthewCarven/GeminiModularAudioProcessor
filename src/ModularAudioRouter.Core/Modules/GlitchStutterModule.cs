using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

public enum GlitchMode
{
    BeatRepeat = 0,
    ReverseChop = 1,
    TapeBrake = 2,
    PitchStaircase = 3,
    GatedChop = 4,
}

/// <summary>
/// Live Beat-Repeat, Reverse-Chop, Vinyl Tape-Brake &amp; Ratcheting Glitch Stutter Performance FX.
/// Continuously buffers stereo audio and locks clock-synced micro-slices (1/2 down to 1/64 beat)
/// via manual Hold/Latch buttons, Stutter Gate CV, or probabilistic Auto-Chance on incoming Clock beats.
/// Zero allocations and zero locks on the real-time audio thread.
/// </summary>
public sealed class GlitchStutterModule : ModuleBase
{
    public const int InAudio = 0;
    public const int InClock = 1;
    public const int InStutterGate = 2;
    public const int InDivisionCv = 3;

    public const int OutAudio = 0;
    public const int OutActiveGate = 1;

    public const int ParamMode = 0;
    public const int ParamDivision = 1;
    public const int ParamBpm = 2;
    public const int ParamAutoChance = 3;
    public const int ParamPitchStep = 4;
    public const int ParamGateDuty = 5;
    public const int ParamFilterSweep = 6;
    public const int ParamMix = 7;

    public static readonly string[] ModeLabels =
    [
        "Beat Repeat",
        "Reverse Chop",
        "Tape Brake",
        "Pitch Staircase",
        "Gated Chop",
    ];

    public static readonly string[] DivisionLabels = ["1/2", "1/4", "1/8", "1/16", "1/32", "1/64"];
    // Beats per slice relative to 1 quarter note
    private static readonly float[] DivisionBeats = [2.0f, 1.0f, 0.5f, 0.25f, 0.125f, 0.0625f];

    private const int MaxBufferSeconds = 4;

    private float[] _ringL = [];
    private float[] _ringR = [];
    private int _ringMask;
    private int _writePos;

    private bool _stuttering;
    private bool _autoActive;
    private int _autoRemainingSamples;
    private int _sliceStartWritePos;
    private int _sliceLengthSamples;
    private double _playOffset;
    private double _playSpeed = 1.0;
    private int _repeatCount;
    private float _wetFade; // click-free 3 ms wet/dry transition

    private float _prevClock;
    private int _samplesSinceClock;
    private float _trackedBpm = 120f;
    private TptSvfFilter _sweepFilterL;
    private TptSvfFilter _sweepFilterR;

    private int _manualHold;
    private int _manualLatch;
    private uint _rngState = 0x6117_C400u;

    private int _liveIsStuttering;
    private float _livePlayProgress;
    private int _liveRepeatCount;

    public override string TypeId => "glitch_stutter";
    public override string DisplayName => "Beat-Repeat / Glitch FX";
    public override ModuleCategory Category => ModuleCategory.Effect;
    public override bool SupportsBypass => true;

    public bool IsStuttering => Volatile.Read(ref _liveIsStuttering) != 0;
    public float LivePlayProgress => Volatile.Read(ref _livePlayProgress);
    public int LiveRepeatCount => Volatile.Read(ref _liveRepeatCount);
    public bool IsManualLatched => Volatile.Read(ref _manualLatch) != 0;

    public GlitchStutterModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InAudio, "Audio In", PortKind.Audio, PortDirection.Input, "Stereo audio to stutter, reverse-chop, or tape-brake"),
                new PortDescriptor(InClock, "Clock In", PortKind.Cv, PortDirection.Input, "Syncs stutter slice lengths and triggers Auto-Chance glitches"),
                new PortDescriptor(InStutterGate, "Stutter Gate", PortKind.Cv, PortDirection.Input, "Gate (>0.5) engages micro-loop glitch while held"),
                new PortDescriptor(InDivisionCv, "Slice Div CV", PortKind.Cv, PortDirection.Input, "Sweeps stutter slice division (1/2 .. 1/64) dynamically"),
            ],
            [
                new PortDescriptor(OutAudio, "Audio Out", PortKind.Audio, PortDirection.Output, "Glitched stereo performance output"),
                new PortDescriptor(OutActiveGate, "Glitch Active", PortKind.Cv, PortDirection.Output, "1.0 V while stutter/glitch is actively engaged"),
            ],
            [
                new ParameterDescriptor(ParamMode, "mode", "Glitch Mode", 0f, ModeLabels.Length - 1, 0f, "", ParameterScale.Enum, ModeLabels),
                new ParameterDescriptor(ParamDivision, "division", "Slice Div", 0f, DivisionLabels.Length - 1, 3f, "", ParameterScale.Enum, DivisionLabels),
                new ParameterDescriptor(ParamBpm, "bpm", "Tempo", 60f, 200f, 120f, "BPM"),
                new ParameterDescriptor(ParamAutoChance, "chance", "Auto Chance", 0f, 1f, 0.0f),
                new ParameterDescriptor(ParamPitchStep, "pitch_step", "Pitch / Brake", -12f, 12f, 2f, "st"),
                new ParameterDescriptor(ParamGateDuty, "gate_duty", "Slice Gate", 0.15f, 1.0f, 0.88f),
                new ParameterDescriptor(ParamFilterSweep, "filter_sweep", "Filter Sweep", 0f, 1f, 0.25f),
                new ParameterDescriptor(ParamMix, "mix", "Dry/Wet Mix", 0f, 1f, 1.0f),
            ])
    {
        Prepare(SampleRate, BlockSize);
        Reset();
    }

    public void SetManualHold(bool held) => Volatile.Write(ref _manualHold, held ? 1 : 0);
    public void ToggleManualLatch()
    {
        int cur = Volatile.Read(ref _manualLatch);
        Volatile.Write(ref _manualLatch, cur == 0 ? 1 : 0);
    }

    public override void Prepare(int sampleRate, int blockSize)
    {
        base.Prepare(sampleRate, blockSize);
        int needed = Math.Max(4096, sampleRate * MaxBufferSeconds);
        int size = 1;
        while (size < needed) size <<= 1;
        if (_ringL.Length != size)
        {
            _ringL = new float[size];
            _ringR = new float[size];
            _ringMask = size - 1;
            _writePos = 0;
        }
        _sweepFilterL.Configure(sampleRate, 12000.0, 0.35);
        _sweepFilterR.Configure(sampleRate, 12000.0, 0.35);
    }

    public override void Reset()
    {
        base.Reset();
        Array.Clear(_ringL);
        Array.Clear(_ringR);
        _writePos = 0;
        _stuttering = false;
        _autoActive = false;
        _autoRemainingSamples = 0;
        _playOffset = 0.0;
        _playSpeed = 1.0;
        _repeatCount = 0;
        _wetFade = 0f;
        _prevClock = 0f;
        _samplesSinceClock = 0;
        _trackedBpm = GetParameter(ParamBpm);
        _sweepFilterL.Reset();
        _sweepFilterR.Reset();
        Volatile.Write(ref _manualHold, 0);
        Volatile.Write(ref _manualLatch, 0);
        Volatile.Write(ref _liveIsStuttering, 0);
        Volatile.Write(ref _livePlayProgress, 0f);
        Volatile.Write(ref _liveRepeatCount, 0);
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer input = ctx.GetAudioIn(InAudio);
        AudioBuffer output = ctx.GetAudioOut(OutAudio);
        float[] outActive = ctx.GetCvOut(OutActiveGate).Values;

        float[]? clockIn = ctx.IsInputConnected(InClock) ? ctx.GetCvIn(InClock).Values : null;
        float[]? gateIn = ctx.IsInputConnected(InStutterGate) ? ctx.GetCvIn(InStutterGate).Values : null;
        float[]? divCv = ctx.IsInputConnected(InDivisionCv) ? ctx.GetCvIn(InDivisionCv).Values : null;

        var mode = (GlitchMode)Math.Clamp((int)MathF.Round(GetParameter(ParamMode)), 0, ModeLabels.Length - 1);
        int baseDiv = Math.Clamp((int)MathF.Round(GetParameter(ParamDivision)), 0, DivisionLabels.Length - 1);
        float paramBpm = Math.Clamp(GetParameter(ParamBpm), 60f, 200f);
        float chance = Math.Clamp(GetParameter(ParamAutoChance), 0f, 1f);
        float pitchStep = Math.Clamp(GetParameter(ParamPitchStep), -12f, 12f);
        float gateDuty = Math.Clamp(GetParameter(ParamGateDuty), 0.15f, 1.0f);
        float filterSweep = Math.Clamp(GetParameter(ParamFilterSweep), 0f, 1f);
        float mix = Math.Clamp(GetParameter(ParamMix), 0f, 1f);

        bool manualOn = Volatile.Read(ref _manualHold) != 0 || Volatile.Read(ref _manualLatch) != 0;
        float fadeStep = 1f / MathF.Max(16f, 0.003f * ctx.SampleRate);
        int crossfadeSamples = Math.Max(16, (int)(0.0025f * ctx.SampleRate));

        float[] srcL = input.Left, srcR = input.Right;
        float[] dstL = output.Left, dstR = output.Right;

        // Configure resonant repeat filter once per block
        if (filterSweep > 0.01f && _stuttering)
        {
            double cut = Math.Clamp(16000.0 * Math.Pow(0.68, Math.Min(8, _repeatCount) * filterSweep), 260.0, ctx.SampleRate * 0.44);
            _sweepFilterL.Configure(ctx.SampleRate, cut, 0.35 + filterSweep * 0.42);
            _sweepFilterR.Configure(ctx.SampleRate, cut, 0.35 + filterSweep * 0.42);
        }

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            float inL = srcL[i];
            float inR = srcR[i];

            // Record into rolling ring buffer continuously when not frozen inside a capture slice
            _ringL[_writePos] = inL;
            _ringR[_writePos] = inR;

            // Track clock BPM & roll Auto-Chance on clock edges
            if (clockIn is not null)
            {
                _samplesSinceClock++;
                float c = clockIn[i];
                if (c >= 0.5f && _prevClock < 0.5f)
                {
                    if (_samplesSinceClock > 64 && _samplesSinceClock < ctx.SampleRate * 3)
                    {
                        float est = Math.Clamp(30.0f * ctx.SampleRate / _samplesSinceClock, 60f, 220f);
                        _trackedBpm = _trackedBpm * 0.6f + est * 0.4f;
                    }
                    _samplesSinceClock = 0;

                    if (chance > 0.01f && !_autoActive && NextRandom01() < chance)
                    {
                        _autoActive = true;
                        float beatSamples = (60f / _trackedBpm) * ctx.SampleRate;
                        _autoRemainingSamples = (int)(beatSamples * (0.5f + NextRandom01() * 1.0f));
                    }
                }
                _prevClock = c;
            }
            else
            {
                _trackedBpm = paramBpm;
            }

            if (_autoActive)
            {
                _autoRemainingSamples--;
                if (_autoRemainingSamples <= 0) _autoActive = false;
            }

            bool extGate = gateIn is not null && gateIn[i] >= 0.5f;
            bool wantStutter = manualOn || extGate || _autoActive;

            int divIdx = baseDiv;
            if (divCv is not null)
            {
                divIdx = Math.Clamp(baseDiv + (int)MathF.Round(divCv[i] * 3f), 0, DivisionLabels.Length - 1);
            }
            int targetSliceLen = Math.Clamp(
                (int)((60f / MathF.Max(40f, _trackedBpm)) * DivisionBeats[divIdx] * ctx.SampleRate),
                128,
                _ringL.Length / 2);

            if (wantStutter && !_stuttering)
            {
                // Engage stutter: lock the slice immediately preceding the current write head!
                _stuttering = true;
                _sliceLengthSamples = targetSliceLen;
                _sliceStartWritePos = (_writePos - _sliceLengthSamples) & _ringMask;
                _playOffset = mode == GlitchMode.ReverseChop ? _sliceLengthSamples - 1 : 0.0;
                _playSpeed = 1.0;
                _repeatCount = 0;
            }
            else if (!wantStutter && _stuttering)
            {
                _stuttering = false;
            }
            else if (_stuttering)
            {
                // Allow real-time ratcheting when user sweeps Slice Div while stuttering!
                _sliceLengthSamples = targetSliceLen;
            }

            float wetL = inL;
            float wetR = inR;

            if (_stuttering)
            {
                _wetFade = MathF.Min(1f, _wetFade + fadeStep);

                if (mode == GlitchMode.GatedChop)
                {
                    // Trance-gate chop directly on live audio synced to slice division
                    _playOffset += 1.0;
                    if (_playOffset >= _sliceLengthSamples)
                    {
                        _playOffset -= _sliceLengthSamples;
                        _repeatCount++;
                    }
                    double frac = _playOffset / Math.Max(1, _sliceLengthSamples);
                    float gateGain = ComputeSliceEnvelope(frac, gateDuty, _sliceLengthSamples, crossfadeSamples);
                    wetL = inL * gateGain;
                    wetR = inR * gateGain;
                }
                else
                {
                    double readIdx = _sliceStartWritePos + _playOffset;
                    ReadRingLinear(readIdx, out wetL, out wetR);

                    double frac = Math.Clamp(_playOffset / Math.Max(1, _sliceLengthSamples), 0.0, 1.0);
                    float env = mode == GlitchMode.TapeBrake
                        ? (float)Math.Clamp(_playSpeed * 3.0, 0.0, 1.0)
                        : ComputeSliceEnvelope(frac, gateDuty, _sliceLengthSamples, crossfadeSamples);
                    wetL *= env;
                    wetR *= env;

                    if (mode == GlitchMode.ReverseChop)
                    {
                        _playOffset -= 1.0;
                        if (_playOffset < 0.0)
                        {
                            _playOffset += _sliceLengthSamples;
                            _repeatCount++;
                        }
                    }
                    else if (mode == GlitchMode.TapeBrake)
                    {
                        // Smooth vinyl power-down brake to 0x speed!
                        float brakeRate = 1.0f / MathF.Max(0.08f, (0.45f - pitchStep * 0.025f) * ctx.SampleRate);
                        _playSpeed = Math.Max(0.0, _playSpeed - brakeRate);
                        _playOffset += _playSpeed;
                        if (_playOffset >= _sliceLengthSamples)
                        {
                            _playOffset -= _sliceLengthSamples;
                        }
                    }
                    else if (mode == GlitchMode.PitchStaircase)
                    {
                        _playOffset += _playSpeed;
                        if (_playOffset >= _sliceLengthSamples)
                        {
                            _playOffset -= _sliceLengthSamples;
                            _repeatCount = Math.Min(12, _repeatCount + 1);
                            _playSpeed = Math.Clamp(Math.Pow(2.0, (_repeatCount * pitchStep) / 12.0), 0.25, 4.0);
                        }
                    }
                    else // BeatRepeat
                    {
                        _playOffset += 1.0;
                        if (_playOffset >= _sliceLengthSamples)
                        {
                            _playOffset -= _sliceLengthSamples;
                            _repeatCount++;
                        }
                    }
                }

                if (filterSweep > 0.01f)
                {
                    _sweepFilterL.ProcessSample(wetL, out float lpL, out _, out _, out _);
                    _sweepFilterR.ProcessSample(wetR, out float lpR, out _, out _, out _);
                    wetL = wetL * (1f - filterSweep) + lpL * filterSweep;
                    wetR = wetR * (1f - filterSweep) + lpR * filterSweep;
                }
            }
            else
            {
                _wetFade = MathF.Max(0f, _wetFade - fadeStep);
            }

            float effWet = _wetFade * mix;
            dstL[i] = inL * (1f - effWet) + wetL * effWet;
            dstR[i] = inR * (1f - effWet) + wetR * effWet;
            outActive[i] = _stuttering ? 1f : 0f;

            _writePos = (_writePos + 1) & _ringMask;
        }

        Volatile.Write(ref _liveIsStuttering, _stuttering ? 1 : 0);
        Volatile.Write(ref _livePlayProgress, _sliceLengthSamples > 0 ? Math.Clamp((float)(_playOffset / _sliceLengthSamples), 0f, 1f) : 0f);
        Volatile.Write(ref _liveRepeatCount, _repeatCount);
        UpdateAudioMeters(output);
        UpdateCvMeter(ctx.GetCvOut(OutActiveGate));
    }

    private void ReadRingLinear(double pos, out float l, out float r)
    {
        int i0 = ((int)Math.Floor(pos)) & _ringMask;
        int i1 = (i0 + 1) & _ringMask;
        float frac = (float)(pos - Math.Floor(pos));
        l = _ringL[i0] + (_ringL[i1] - _ringL[i0]) * frac;
        r = _ringR[i0] + (_ringR[i1] - _ringR[i0]) * frac;
    }

    private static float ComputeSliceEnvelope(double normPos, float gateDuty, int sliceLen, int xfSamples)
    {
        double edge = Math.Min(0.12, (double)xfSamples / Math.Max(1, sliceLen));
        if (normPos > gateDuty) return 0f;
        float fadeIn = normPos < edge ? (float)(normPos / Math.Max(1e-5, edge)) : 1f;
        double tailDist = gateDuty - normPos;
        float fadeOut = tailDist < edge ? (float)(tailDist / Math.Max(1e-5, edge)) : 1f;
        return Math.Clamp(fadeIn * fadeOut, 0f, 1f);
    }

    private float NextRandom01()
    {
        uint x = _rngState;
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        _rngState = x;
        return (x & 0x00FF_FFFFu) / 16777216.0f;
    }
}
