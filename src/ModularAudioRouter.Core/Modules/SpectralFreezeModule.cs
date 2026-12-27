using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

/// <summary>
/// Real-Time STFT Phase-Vocoder Spectral Freeze, Blur &amp; Cross-Synthesis Engine.
/// Uses 1024-pt 4x-overlapping WOLA sqrt(Hann) STFT with coherent phase progression:
/// - Freeze: captures the instantaneous harmonic spectrum and sustains it indefinitely as an ethereal glass pad
/// - Blur: smooths spectral magnitudes over time with subtle phase dispersion for lush ambient clouds
/// - Bin Shift &amp; Spectral Tilt: harmonic frequency shift &amp; brightness contour
/// - Cross-Synthesis (Audio B): blends or cross-multiplies two input spectra in real time!
/// Zero heap allocations and zero locks on the audio thread.
/// </summary>
public sealed class SpectralFreezeModule : ModuleBase
{
    public const int FftSize = 1024;
    public const int HopSize = 256; // 4x overlap (75%)
    public const int HalfBins = FftSize / 2 + 1;
    public const int VisualBins = 48;

    public const int InAudioA = 0;
    public const int InAudioB = 1;
    public const int InFreezeCv = 2;
    public const int InBlurCv = 3;
    public const int InMorphCv = 4;

    public const int OutAudio = 0;

    public const int ParamFreeze = 0;
    public const int ParamBlur = 1;
    public const int ParamMorphAb = 2;
    public const int ParamBinShift = 3;
    public const int ParamTilt = 4;
    public const int ParamStereoWidth = 5;
    public const int ParamMix = 6;

    private readonly float[] _window = new float[FftSize];
    private readonly ChannelStftState _stftL = new();
    private readonly ChannelStftState _stftR = new();

    // Shared scratch buffers for FFT (audio thread only, zero-alloc)
    private readonly float[] _realA = new float[FftSize];
    private readonly float[] _imagA = new float[FftSize];
    private readonly float[] _realB = new float[FftSize];
    private readonly float[] _imagB = new float[FftSize];
    private readonly float[] _shiftMag = new float[HalfBins];
    private readonly float[] _shiftPhase = new float[HalfBins];

    // Live UI telemetry (48 log-spaced bins)
    private readonly float[] _liveSpectrum = new float[VisualBins];
    private readonly float[] _frozenSpectrum = new float[VisualBins];
    private int _isFrozenActive;
    private uint _rngState = 0x5EC7_AA11u;

    public override string TypeId => "spectral_freeze";
    public override string DisplayName => "Spectral Freeze & Morph";
    public override ModuleCategory Category => ModuleCategory.Effect;
    public override bool SupportsBypass => true;

    public bool IsFrozenActive => Volatile.Read(ref _isFrozenActive) != 0;

    public SpectralFreezeModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InAudioA, "Audio A In", PortKind.Audio, PortDirection.Input, "Primary stereo audio to freeze, blur, or cross-synthesize"),
                new PortDescriptor(InAudioB, "Audio B (Morph)", PortKind.Audio, PortDirection.Input, "Optional second stereo signal for STFT spectral cross-synthesis / morph"),
                new PortDescriptor(InFreezeCv, "Freeze CV", PortKind.Cv, PortDirection.Input, "Gate (>0.5) holds the frozen harmonic spectrum indefinitely"),
                new PortDescriptor(InBlurCv, "Blur CV", PortKind.Cv, PortDirection.Input, "Modulates spectral smear / blur amount"),
                new PortDescriptor(InMorphCv, "Morph A<->B CV", PortKind.Cv, PortDirection.Input, "Modulates spectral cross-synthesis blend with Audio B"),
            ],
            [
                new PortDescriptor(OutAudio, "Audio Out", PortKind.Audio, PortDirection.Output, "Phase-vocoder processed stereo output"),
            ],
            [
                new ParameterDescriptor(ParamFreeze, "freeze", "Spectral Freeze", 0f, 1f, 0f, "", ParameterScale.Bool),
                new ParameterDescriptor(ParamBlur, "blur", "Spectral Blur", 0f, 0.98f, 0.35f),
                new ParameterDescriptor(ParamMorphAb, "morph_ab", "Cross-Synth B", 0f, 1f, 0.50f),
                new ParameterDescriptor(ParamBinShift, "bin_shift", "Bin Shift", -24f, 24f, 0f, "bins"),
                new ParameterDescriptor(ParamTilt, "tilt", "Spectral Tilt", -1f, 1f, 0f),
                new ParameterDescriptor(ParamStereoWidth, "stereo_width", "Cloud Width", 0f, 1f, 0.50f),
                new ParameterDescriptor(ParamMix, "mix", "Dry/Wet Mix", 0f, 1f, 0.78f),
            ])
    {
        // sqrt(Hann) window for unity-gain 4x WOLA reconstruction
        Span<float> hann = stackalloc float[FftSize];
        Radix2Fft.ComputeHannWindow(hann);
        for (int i = 0; i < FftSize; i++)
        {
            _window[i] = MathF.Sqrt(MathF.Max(0f, hann[i]));
        }

        Reset();
    }

    public void CopyVisualSpectra(Span<float> liveOut, Span<float> frozenOut)
    {
        int n = Math.Min(VisualBins, Math.Min(liveOut.Length, frozenOut.Length));
        for (int i = 0; i < n; i++)
        {
            liveOut[i] = Volatile.Read(ref _liveSpectrum[i]);
            frozenOut[i] = Volatile.Read(ref _frozenSpectrum[i]);
        }
    }

    public override void Reset()
    {
        base.Reset();
        _stftL.Reset();
        _stftR.Reset();
        Array.Clear(_liveSpectrum);
        Array.Clear(_frozenSpectrum);
        Volatile.Write(ref _isFrozenActive, 0);
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer inA = ctx.GetAudioIn(InAudioA);
        bool hasB = ctx.IsInputConnected(InAudioB);
        AudioBuffer? inB = hasB ? ctx.GetAudioIn(InAudioB) : null;

        float[]? freezeCv = ctx.IsInputConnected(InFreezeCv) ? ctx.GetCvIn(InFreezeCv).Values : null;
        float[]? blurCv = ctx.IsInputConnected(InBlurCv) ? ctx.GetCvIn(InBlurCv).Values : null;
        float[]? morphCv = ctx.IsInputConnected(InMorphCv) ? ctx.GetCvIn(InMorphCv).Values : null;

        AudioBuffer output = ctx.GetAudioOut(OutAudio);

        bool freezeParam = GetParameter(ParamFreeze) >= 0.5f;
        bool freezeNow = freezeParam || (freezeCv is not null && freezeCv[0] >= 0.5f);
        float blur = Math.Clamp(GetParameter(ParamBlur) + (blurCv is not null ? blurCv[0] * 0.5f : 0f), 0f, 0.985f);
        float morph = Math.Clamp(GetParameter(ParamMorphAb) + (morphCv is not null ? morphCv[0] * 0.5f : 0f), 0f, 1f);
        int binShift = Math.Clamp((int)MathF.Round(GetParameter(ParamBinShift)), -24, 24);
        float tilt = Math.Clamp(GetParameter(ParamTilt), -1f, 1f);
        float cloudWidth = Math.Clamp(GetParameter(ParamStereoWidth), 0f, 1f);
        float mix = Math.Clamp(GetParameter(ParamMix), 0f, 1f);

        Volatile.Write(ref _isFrozenActive, freezeNow ? 1 : 0);

        float[] aL = inA.Left, aR = inA.Right;
        float[]? bL = hasB ? inB!.Left : null;
        float[]? bR = hasB ? inB!.Right : null;
        float[] oL = output.Left, oR = output.Right;

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            float dryL = aL[i];
            float dryR = aR[i];
            float sbL = hasB ? bL![i] : 0f;
            float sbR = hasB ? bR![i] : 0f;

            float wetL = PushAndPullStft(_stftL, dryL, sbL, hasB, freezeNow, blur, morph, binShift, tilt, cloudWidth, isRight: false);
            float wetR = PushAndPullStft(_stftR, dryR, sbR, hasB, freezeNow, blur, morph, binShift, tilt, cloudWidth, isRight: true);

            oL[i] = AudioConstants.SoftLimit(dryL * (1f - mix) + wetL * mix);
            oR[i] = AudioConstants.SoftLimit(dryR * (1f - mix) + wetR * mix);
        }

        UpdateAudioMeters(output);
    }

    private float PushAndPullStft(
        ChannelStftState st,
        float sampleA,
        float sampleB,
        bool hasB,
        bool freezeNow,
        float blur,
        float morph,
        int binShift,
        float tilt,
        float cloudWidth,
        bool isRight)
    {
        int wIdx = st.InWritePos;
        st.InRingA[wIdx] = sampleA;
        st.InRingB[wIdx] = sampleB;
        st.InWritePos = (wIdx + 1) & (FftSize - 1);

        // Read overlapping output sample & clear slot
        int outPos = st.OutReadPos;
        float wetOut = st.OutAccum[outPos];
        st.OutAccum[outPos] = 0f;
        st.OutReadPos = (outPos + 1) & (FftSize - 1);

        st.HopCounter++;
        if (st.HopCounter >= HopSize)
        {
            st.HopCounter = 0;
            ProcessStftFrame(st, hasB, freezeNow, blur, morph, binShift, tilt, cloudWidth, isRight);
        }

        return wetOut;
    }

    private void ProcessStftFrame(
        ChannelStftState st,
        bool hasB,
        bool freezeNow,
        float blur,
        float morph,
        int binShift,
        float tilt,
        float cloudWidth,
        bool isRight)
    {
        // Gather windowed time frame for A (and B if connected)
        int start = st.InWritePos;
        for (int i = 0; i < FftSize; i++)
        {
            int idx = (start + i) & (FftSize - 1);
            float w = _window[i];
            _realA[i] = st.InRingA[idx] * w;
            _imagA[i] = 0f;
            if (hasB)
            {
                _realB[i] = st.InRingB[idx] * w;
                _imagB[i] = 0f;
            }
        }

        Radix2Fft.Forward(_realA, _imagA);
        if (hasB)
        {
            Radix2Fft.Forward(_realB, _imagB);
        }

        bool freezeJustEngaged = freezeNow && !st.WasFrozen;
        st.WasFrozen = freezeNow;

        const float twoPi = 2f * MathF.PI;
        const float expectedHopPhaseFactor = twoPi * HopSize / FftSize;

        // 1. Analyze bins, apply Freeze / Blur / Cross-Synthesis
        for (int k = 0; k < HalfBins; k++)
        {
            float reA = _realA[k];
            float imA = _imagA[k];
            float magA = MathF.Sqrt(reA * reA + imA * imA);
            float phaseA = MathF.Atan2(imA, reA);

            float targetMag = magA;
            float deltaPhase = phaseA - st.PrevPhaseA[k];
            st.PrevPhaseA[k] = phaseA;

            // Wrap delta phase around expected bin step so frozen tones stay cleanly tuned!
            float expected = k * expectedHopPhaseFactor;
            float dev = deltaPhase - expected;
            dev -= twoPi * MathF.Round(dev / twoPi);
            float trueFreqStep = expected + dev;

            if (hasB)
            {
                float reB = _realB[k];
                float imB = _imagB[k];
                float magB = MathF.Sqrt(reB * reB + imB * imB);
                // Smooth spectral cross-synthesis: morph 0 = A, 0.5 = geometric cross-product, 1.0 = B envelope on A!
                float crossMag = MathF.Sqrt(magA * magB) * 1.35f;
                targetMag = morph <= 0.5f
                    ? magA + (crossMag - magA) * (morph * 2f)
                    : crossMag + (magB - crossMag) * ((morph - 0.5f) * 2f);
            }

            if (freezeJustEngaged)
            {
                st.FrozenMag[k] = MathF.Max(st.BlurMag[k], targetMag);
                st.FrozenPhaseStep[k] = trueFreqStep;
                st.SynthPhase[k] = phaseA;
            }

            float outMag;
            float outPhase;

            if (freezeNow)
            {
                outMag = st.FrozenMag[k];
                // Advance coherent phase + subtle stereo cloud decorrelation so frozen pads bloom cleanly!
                float stereoJitter = (isRight ? cloudWidth : -cloudWidth) * 0.045f * MathF.Sin(k * 1.618f);
                st.SynthPhase[k] += st.FrozenPhaseStep[k] + stereoJitter;
                if (st.SynthPhase[k] > MathF.PI) st.SynthPhase[k] -= twoPi;
                else if (st.SynthPhase[k] < -MathF.PI) st.SynthPhase[k] += twoPi;
                outPhase = st.SynthPhase[k];
            }
            else
            {
                // Temporal spectral blur smoothing
                float smooth = blur * 0.94f;
                st.BlurMag[k] = st.BlurMag[k] * smooth + targetMag * (1f - smooth);
                outMag = st.BlurMag[k];

                if (blur > 0.02f)
                {
                    float jitter = NextSignedNoise() * blur * blur * 0.95f + (isRight ? cloudWidth * 0.35f * blur : 0f);
                    st.SynthPhase[k] += trueFreqStep + jitter;
                    // Gently pull synth phase back to true phase when blur is mild
                    float diff = phaseA - st.SynthPhase[k];
                    diff -= twoPi * MathF.Round(diff / twoPi);
                    st.SynthPhase[k] += diff * (1f - blur);
                    outPhase = st.SynthPhase[k];
                }
                else
                {
                    st.SynthPhase[k] = phaseA;
                    outPhase = phaseA;
                }
            }

            // Apply spectral tilt (-1 = dark warm low-pass tilt, +1 = airy bright boost)
            if (MathF.Abs(tilt) > 0.01f && k > 0)
            {
                float normBin = k / (float)HalfBins; // 0..1
                float tiltGain = MathF.Pow(MathF.Max(0.08f, normBin * 4.5f), tilt * 0.65f);
                outMag *= Math.Clamp(tiltGain, 0.12f, 3.2f);
            }

            _shiftMag[k] = outMag;
            _shiftPhase[k] = outPhase;
        }

        // 2. Apply optional Bin Shift and reconstruct Hermitian-symmetric complex spectrum
        Array.Clear(_realA);
        Array.Clear(_imagA);
        for (int k = 1; k < HalfBins - 1; k++)
        {
            int dstBin = k + binShift;
            if (dstBin <= 0 || dstBin >= HalfBins - 1) continue;

            float mag = _shiftMag[k];
            float ph = _shiftPhase[k];
            float re = mag * MathF.Cos(ph);
            float im = mag * MathF.Sin(ph);

            _realA[dstBin] = re;
            _imagA[dstBin] = im;
            _realA[FftSize - dstBin] = re;
            _imagA[FftSize - dstBin] = -im;
        }

        // Update UI 48-bin visualization snapshot from Left channel
        if (!isRight)
        {
            UpdateVisualBins(st, freezeNow);
        }

        // 3. Inverse FFT + sqrt(Hann) synthesis window + 4x overlap-add (gain norm = 0.5 for 4x Hann^2 sum = 2.0)
        Radix2Fft.Inverse(_realA, _imagA);

        int outBase = st.OutReadPos;
        const float wolaScale = 0.5f;
        for (int i = 0; i < FftSize; i++)
        {
            int idx = (outBase + i) & (FftSize - 1);
            st.OutAccum[idx] += _realA[i] * _window[i] * wolaScale;
        }
    }

    private void UpdateVisualBins(ChannelStftState st, bool freezeNow)
    {
        const float norm = 4.0f / FftSize;
        for (int b = 0; b < VisualBins; b++)
        {
            // Log-spaced bin mapping across 1..HalfBins-1
            float t = b / (float)(VisualBins - 1);
            int k = Math.Clamp((int)MathF.Round(MathF.Pow(HalfBins - 2, t)), 1, HalfBins - 1);
            float mag = _shiftMag[k] * norm;
            float db = mag > 1e-6f ? 20f * MathF.Log10(mag) : -80f;
            float lvl = Math.Clamp((db + 64f) / 64f, 0f, 1f);

            float prev = Volatile.Read(ref _liveSpectrum[b]);
            Volatile.Write(ref _liveSpectrum[b], MathF.Max(lvl, prev * 0.78f));

            if (freezeNow)
            {
                float fMag = st.FrozenMag[k] * norm;
                float fDb = fMag > 1e-6f ? 20f * MathF.Log10(fMag) : -80f;
                Volatile.Write(ref _frozenSpectrum[b], Math.Clamp((fDb + 64f) / 64f, 0f, 1f));
            }
            else
            {
                Volatile.Write(ref _frozenSpectrum[b], Volatile.Read(ref _frozenSpectrum[b]) * 0.72f);
            }
        }
    }

    private float NextSignedNoise()
    {
        uint x = _rngState;
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        _rngState = x;
        return ((x & 0x00FF_FFFFu) / 8388608.0f) - 1.0f;
    }

    private sealed class ChannelStftState
    {
        public readonly float[] InRingA = new float[FftSize];
        public readonly float[] InRingB = new float[FftSize];
        public readonly float[] OutAccum = new float[FftSize];
        public readonly float[] PrevPhaseA = new float[HalfBins];
        public readonly float[] SynthPhase = new float[HalfBins];
        public readonly float[] BlurMag = new float[HalfBins];
        public readonly float[] FrozenMag = new float[HalfBins];
        public readonly float[] FrozenPhaseStep = new float[HalfBins];
        public int InWritePos;
        public int OutReadPos;
        public int HopCounter;
        public bool WasFrozen;

        public void Reset()
        {
            Array.Clear(InRingA);
            Array.Clear(InRingB);
            Array.Clear(OutAccum);
            Array.Clear(PrevPhaseA);
            Array.Clear(SynthPhase);
            Array.Clear(BlurMag);
            Array.Clear(FrozenMag);
            Array.Clear(FrozenPhaseStep);
            InWritePos = 0;
            OutReadPos = 0;
            HopCounter = 0;
            WasFrozen = false;
        }
    }
}
