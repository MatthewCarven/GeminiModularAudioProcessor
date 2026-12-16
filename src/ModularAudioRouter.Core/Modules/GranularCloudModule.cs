using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

/// <summary>
/// Stereo Granular Freeze &amp; Cloud Texture Looper with a rolling 4-second capture buffer,
/// a zero-allocation pool of 24 overlapping Hann-windowed grains, Position/Pitch/Freeze CV,
/// reverse-grain probability, stereo pan spray, and live waveform/grain telemetry.
/// </summary>
public sealed class GranularCloudModule : ModuleBase
{
    public const int MaxGrains = 24;
    public const int WaveformBins = 64;
    private const int BufferSeconds = 4;

    public const int InAudio = 0;
    public const int InPositionCv = 1;
    public const int InPitchCv = 2;
    public const int InFreezeCv = 3;
    public const int OutAudio = 0;

    public const int ParamPosition = 0;
    public const int ParamGrainSizeMs = 1;
    public const int ParamDensityHz = 2;
    public const int ParamSpray = 3;
    public const int ParamPitchSt = 4;
    public const int ParamPitchJitter = 5;
    public const int ParamReverseProb = 6;
    public const int ParamStereoSpread = 7;
    public const int ParamFreeze = 8;
    public const int ParamMix = 9;

    private struct Grain
    {
        public bool Active;
        public double ReadPos;
        public double Step;
        public int Age;
        public int LengthSamples;
        public float PanGainL;
        public float PanGainR;
    }

    private float[] _bufL = [];
    private float[] _bufR = [];
    private int _bufferLength;
    private int _writeIndex;

    private readonly Grain[] _grains = new Grain[MaxGrains];
    private readonly float[] _waveformPeaks = new float[WaveformBins];
    private readonly float[] _liveGrainNormPos = new float[MaxGrains];
    private readonly float[] _liveGrainEnv = new float[MaxGrains];

    private int _currentWaveformBin = -1;
    private float _currentBinPeak;
    private double _spawnAccumulator;
    private FastXorShiftRandom _rng;
    private ParameterSmoother _mixSmoother;
    private ParameterSmoother _overlapGainSmoother;

    private float _liveWriteHeadNorm;
    private float _liveTargetPosNorm;
    private int _liveFrozen;
    private int _liveActiveGrains;

    public override string TypeId => "granular_cloud";
    public override string DisplayName => "Granular Cloud";
    public override ModuleCategory Category => ModuleCategory.Effect;
    public override bool SupportsBypass => true;

    public float LiveWriteHeadNorm => Volatile.Read(ref _liveWriteHeadNorm);
    public float LiveTargetPosNorm => Volatile.Read(ref _liveTargetPosNorm);
    public bool LiveFrozen => Volatile.Read(ref _liveFrozen) != 0;
    public int LiveActiveGrains => Volatile.Read(ref _liveActiveGrains);

    public GranularCloudModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InAudio, "Audio In", PortKind.Audio, PortDirection.Input, "Stereo audio captured into rolling 4-second granular buffer"),
                new PortDescriptor(InPositionCv, "Position CV", PortKind.Cv, PortDirection.Input, "Modulates grain scrub position across the 4s buffer"),
                new PortDescriptor(InPitchCv, "Pitch CV (1V/Oct)", PortKind.Cv, PortDirection.Input, "1V/Oct grain playback pitch modulation"),
                new PortDescriptor(InFreezeCv, "Freeze CV", PortKind.Cv, PortDirection.Input, "Freezes the 4-second capture buffer when >= 0.5 V"),
            ],
            [
                new PortDescriptor(OutAudio, "Audio Out", PortKind.Audio, PortDirection.Output, "Stereo granular texture output"),
            ],
            [
                new ParameterDescriptor(ParamPosition, "position", "Position", 0.0f, 1.0f, 0.15f),
                new ParameterDescriptor(ParamGrainSizeMs, "grain_size_ms", "Grain Size", 15.0f, 450.0f, 140.0f, "ms", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamDensityHz, "density_hz", "Density", 1.5f, 55.0f, 14.0f, "/s", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamSpray, "spray", "Position Spray", 0.0f, 1.0f, 0.25f),
                new ParameterDescriptor(ParamPitchSt, "pitch_st", "Grain Pitch", -24.0f, 24.0f, 0.0f, "st"),
                new ParameterDescriptor(ParamPitchJitter, "pitch_jitter", "Pitch Scatter", 0.0f, 12.0f, 0.0f, "st"),
                new ParameterDescriptor(ParamReverseProb, "reverse_prob", "Reverse Prob", 0.0f, 1.0f, 0.20f),
                new ParameterDescriptor(ParamStereoSpread, "stereo_spread", "Stereo Spread", 0.0f, 1.0f, 0.75f),
                new ParameterDescriptor(ParamFreeze, "freeze", "Freeze Buffer", 0.0f, 1.0f, 0.0f, "", ParameterScale.Bool),
                new ParameterDescriptor(ParamMix, "mix", "Wet/Dry Mix", 0.0f, 1.0f, 0.70f),
            ])
    {
        _rng = new FastXorShiftRandom((uint)(0x51A7BEEFu ^ (id * 2654435761u)));
        Prepare(SampleRate, BlockSize);
        Reset();
    }

    public void CopyTelemetry(Span<float> waveformPeaks, Span<float> grainNormPositions, Span<float> grainEnvelopes)
    {
        int wfCount = Math.Min(waveformPeaks.Length, WaveformBins);
        for (int i = 0; i < wfCount; i++)
        {
            waveformPeaks[i] = Volatile.Read(ref _waveformPeaks[i]);
        }

        int gCount = Math.Min(Math.Min(grainNormPositions.Length, grainEnvelopes.Length), MaxGrains);
        for (int g = 0; g < gCount; g++)
        {
            grainNormPositions[g] = Volatile.Read(ref _liveGrainNormPos[g]);
            grainEnvelopes[g] = Volatile.Read(ref _liveGrainEnv[g]);
        }
    }

    public override void Prepare(int sampleRate, int blockSize)
    {
        base.Prepare(sampleRate, blockSize);
        int targetLen = Math.Max(4096, sampleRate * BufferSeconds);
        if (_bufferLength != targetLen)
        {
            _bufferLength = targetLen;
            _bufL = new float[targetLen];
            _bufR = new float[targetLen];
            _writeIndex = 0;
        }

        _mixSmoother.Prepare(sampleRate, 12f);
        _overlapGainSmoother.Prepare(sampleRate, 35f);
    }

    public override void Reset()
    {
        base.Reset();
        Array.Clear(_bufL);
        Array.Clear(_bufR);
        Array.Clear(_grains);
        Array.Clear(_waveformPeaks);
        Array.Clear(_liveGrainNormPos);
        Array.Clear(_liveGrainEnv);
        _writeIndex = 0;
        _currentWaveformBin = -1;
        _currentBinPeak = 0f;
        _spawnAccumulator = 1.0; // Spawn first grain promptly once audio starts
        _mixSmoother.Reset(GetParameter(ParamMix));
        _overlapGainSmoother.Reset(1f);
        Volatile.Write(ref _liveWriteHeadNorm, 0f);
        Volatile.Write(ref _liveTargetPosNorm, 0f);
        Volatile.Write(ref _liveFrozen, GetParameter(ParamFreeze) >= 0.5f ? 1 : 0);
        Volatile.Write(ref _liveActiveGrains, 0);
    }

    private void SpawnGrain(
        int sampleRate,
        bool frozen,
        float positionNorm,
        float grainSizeMs,
        float spray,
        float pitchSt,
        float pitchJitterSt,
        float reverseProb,
        float stereoSpread)
    {
        // Find an inactive grain slot, or recycle the oldest active grain
        int slot = -1;
        int oldestAge = -1;
        int oldestSlot = 0;
        for (int g = 0; g < MaxGrains; g++)
        {
            if (!_grains[g].Active)
            {
                slot = g;
                break;
            }
            if (_grains[g].Age > oldestAge)
            {
                oldestAge = _grains[g].Age;
                oldestSlot = g;
            }
        }
        if (slot < 0) slot = oldestSlot;

        int lengthSamples = Math.Clamp((int)MathF.Round(grainSizeMs * 0.001f * sampleRate), 64, _bufferLength - 256);

        float randPitch = pitchJitterSt > 0.001f ? _rng.NextBipolar() * pitchJitterSt : 0f;
        double speed = Math.Pow(2.0, Math.Clamp(pitchSt + randPitch, -36.0, 36.0) / 12.0);

        float revRoll = (_rng.NextBipolar() + 1.0f) * 0.5f;
        bool reverse = revRoll < reverseProb;

        // Compute start position inside circular buffer relative to _writeIndex so pressing Freeze never jumps
        double startPos;
        if (frozen)
        {
            double maxSpan = _bufferLength - 256.0;
            double delaySamples = positionNorm * maxSpan + _rng.NextBipolar() * spray * 0.35 * maxSpan;
            startPos = _writeIndex - delaySamples;
        }
        else
        {
            // When live, positionNorm is lookback distance behind _writeIndex; enforce safety margin for fast forward grains
            double maxLookback = _bufferLength - 512.0;
            double minSafeDelay = reverse
                ? 64.0
                : Math.Max(64.0, (speed - 1.0) * lengthSamples + 128.0);
            minSafeDelay = Math.Min(minSafeDelay, maxLookback - 64.0);

            double baseDelay = minSafeDelay + positionNorm * (maxLookback - minSafeDelay);
            double jitterDelay = _rng.NextBipolar() * spray * 0.30 * (maxLookback - minSafeDelay);
            double delaySamples = Math.Clamp(baseDelay + jitterDelay, minSafeDelay, maxLookback);
            startPos = _writeIndex - delaySamples;
        }

        // Wrap into [0, _bufferLength)
        startPos %= _bufferLength;
        if (startPos < 0.0) startPos += _bufferLength;

        // Constant-power stereo pan placement per grain
        float pan = _rng.NextBipolar() * stereoSpread; // [-1, +1]
        float angle = (pan + 1.0f) * 0.25f * MathF.PI; // [0, pi/2]
        // Maintain center unity loudness (cos(pi/4) * sqrt(2) == 1)
        const float panCenterNorm = 1.41421356f;

        _grains[slot] = new Grain
        {
            Active = true,
            ReadPos = startPos,
            Step = reverse ? -speed : speed,
            Age = 0,
            LengthSamples = lengthSamples,
            PanGainL = MathF.Cos(angle) * panCenterNorm,
            PanGainR = MathF.Sin(angle) * panCenterNorm,
        };
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer input = ctx.GetAudioIn(InAudio);
        AudioBuffer output = ctx.GetAudioOut(OutAudio);

        float basePos = Math.Clamp(GetParameter(ParamPosition), 0f, 1f);
        float grainSizeMs = Math.Clamp(GetParameter(ParamGrainSizeMs), 15f, 450f);
        float densityHz = Math.Clamp(GetParameter(ParamDensityHz), 1.5f, 55f);
        float spray = Math.Clamp(GetParameter(ParamSpray), 0f, 1f);
        float basePitchSt = GetParameter(ParamPitchSt);
        float pitchJitterSt = Math.Clamp(GetParameter(ParamPitchJitter), 0f, 12f);
        float reverseProb = Math.Clamp(GetParameter(ParamReverseProb), 0f, 1f);
        float stereoSpread = Math.Clamp(GetParameter(ParamStereoSpread), 0f, 1f);
        bool paramFreeze = GetParameter(ParamFreeze) >= 0.5f;
        float mixTarget = Math.Clamp(GetParameter(ParamMix), 0f, 1f);

        float[]? posCv = ctx.IsInputConnected(InPositionCv) ? ctx.GetCvIn(InPositionCv).Values : null;
        float[]? pitchCv = ctx.IsInputConnected(InPitchCv) ? ctx.GetCvIn(InPitchCv).Values : null;
        float[]? freezeCv = ctx.IsInputConnected(InFreezeCv) ? ctx.GetCvIn(InFreezeCv).Values : null;

        float[] srcL = input.Left;
        float[] srcR = input.Right;
        float[] dstL = output.Left;
        float[] dstR = output.Right;

        int bufLen = _bufferLength;
        double invSr = 1.0 / ctx.SampleRate;
        double spawnStepBase = densityHz * invSr;

        // Overlap loudness normalization keeps dense 24-grain clouds smooth and consistent
        float expectedOverlap = Math.Clamp(densityHz * (grainSizeMs * 0.001f), 0.5f, MaxGrains);
        float normGainTarget = 1.0f / MathF.Sqrt(Math.Max(1.0f, expectedOverlap * 0.55f));

        bool lastFrozen = paramFreeze;
        float lastTargetNorm = basePos;

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            float inL = srcL[i];
            float inR = srcR[i];
            bool frozen = paramFreeze || (freezeCv is not null && freezeCv[i] >= 0.5f);
            lastFrozen = frozen;

            // 1. Record incoming audio into rolling buffer when not frozen
            if (!frozen)
            {
                _bufL[_writeIndex] = inL;
                _bufR[_writeIndex] = inR;

                int bin = (int)((long)_writeIndex * WaveformBins / bufLen);
                float amp = Math.Max(MathF.Abs(inL), MathF.Abs(inR));
                if (bin != _currentWaveformBin)
                {
                    if (_currentWaveformBin >= 0 && _currentWaveformBin < WaveformBins)
                    {
                        Volatile.Write(ref _waveformPeaks[_currentWaveformBin], Math.Clamp(_currentBinPeak, 0f, 1.2f));
                    }
                    _currentWaveformBin = bin;
                    _currentBinPeak = amp;
                }
                else if (amp > _currentBinPeak)
                {
                    _currentBinPeak = amp;
                }

                _writeIndex++;
                if (_writeIndex >= bufLen) _writeIndex = 0;
            }

            // 2. Compute modulated position & spawn overlapping grains
            float modPos = Math.Clamp(basePos + (posCv is not null ? posCv[i] * 0.5f : 0f), 0f, 1f);
            lastTargetNorm = ((_writeIndex / (float)bufLen) - modPos + 1.0f) % 1.0f;

            _spawnAccumulator += spawnStepBase;
            if (_spawnAccumulator >= 1.0)
            {
                _spawnAccumulator -= 1.0;
                // Add subtle organic timing scatter when spray > 0 so dense clouds feel lush instead of buzzing
                if (spray > 0.05f)
                {
                    _spawnAccumulator -= (_rng.NextBipolar() * 0.18 * spray);
                }

                float modPitch = basePitchSt + (pitchCv is not null ? pitchCv[i] * 12.0f : 0f);
                SpawnGrain(ctx.SampleRate, frozen, modPos, grainSizeMs, spray, modPitch, pitchJitterSt, reverseProb, stereoSpread);
            }

            // 3. Accumulate all active grains with Hann windowing and linear fractional interpolation
            float wetL = 0f;
            float wetR = 0f;

            for (int g = 0; g < MaxGrains; g++)
            {
                ref Grain grain = ref _grains[g];
                if (!grain.Active) continue;

                float phase = (float)grain.Age / grain.LengthSamples;
                float s = MathF.Sin(MathF.PI * phase);
                float win = s * s; // Hann window sin^2(pi * phase)

                double rp = grain.ReadPos;
                int idx0 = (int)rp;
                if (idx0 >= bufLen) idx0 -= bufLen;
                else if (idx0 < 0) idx0 += bufLen;

                int idx1 = idx0 + 1;
                if (idx1 >= bufLen) idx1 = 0;
                float frac = (float)(rp - Math.Floor(rp));

                float sampleL = _bufL[idx0] + (_bufL[idx1] - _bufL[idx0]) * frac;
                float sampleR = _bufR[idx0] + (_bufR[idx1] - _bufR[idx0]) * frac;

                wetL += sampleL * win * grain.PanGainL;
                wetR += sampleR * win * grain.PanGainR;

                // Advance grain read cursor & lifetime
                rp += grain.Step;
                if (rp >= bufLen) rp -= bufLen;
                else if (rp < 0.0) rp += bufLen;
                grain.ReadPos = rp;

                grain.Age++;
                if (grain.Age >= grain.LengthSamples)
                {
                    grain.Active = false;
                }
            }

            float normGain = _overlapGainSmoother.Next(normGainTarget);
            wetL = AudioConstants.SoftLimit(wetL * normGain, 0.96f);
            wetR = AudioConstants.SoftLimit(wetR * normGain, 0.96f);

            float mix = _mixSmoother.Next(mixTarget);
            float dry = 1f - mix;
            dstL[i] = inL * dry + wetL * mix;
            dstR[i] = inR * dry + wetR * mix;
        }

        // Flush live bin peak & publish lock-free cloud telemetry for UI
        if (!lastFrozen && _currentWaveformBin >= 0 && _currentWaveformBin < WaveformBins)
        {
            Volatile.Write(ref _waveformPeaks[_currentWaveformBin], Math.Clamp(_currentBinPeak, 0f, 1.2f));
        }

        int activeCount = 0;
        for (int g = 0; g < MaxGrains; g++)
        {
            if (_grains[g].Active)
            {
                activeCount++;
                float normPos = (float)(_grains[g].ReadPos / bufLen);
                float phase = (float)_grains[g].Age / Math.Max(1, _grains[g].LengthSamples);
                float s = MathF.Sin(MathF.PI * phase);
                Volatile.Write(ref _liveGrainNormPos[g], normPos);
                Volatile.Write(ref _liveGrainEnv[g], s * s);
            }
            else
            {
                Volatile.Write(ref _liveGrainEnv[g], 0f);
            }
        }

        Volatile.Write(ref _liveWriteHeadNorm, (float)_writeIndex / bufLen);
        Volatile.Write(ref _liveTargetPosNorm, lastTargetNorm);
        Volatile.Write(ref _liveFrozen, lastFrozen ? 1 : 0);
        Volatile.Write(ref _liveActiveGrains, activeCount);

        UpdateAudioMeters(output);
    }
}
