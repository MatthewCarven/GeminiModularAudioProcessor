using System.Runtime.CompilerServices;

namespace ModularAudioRouter.Core.Dsp;

/// <summary>
/// Stereo Freeverb (Schroeder-Moorer) algorithmic reverb core with sample-rate scaled
/// comb and allpass filters, damping, stereo width, freeze mode, and pre-delay.
/// </summary>
public sealed class FreeverbCore
{
    private static readonly int[] CombTunings = [1116, 1188, 1277, 1356, 1422, 1491, 1557, 1617];
    private static readonly int[] AllpassTunings = [556, 441, 341, 225];
    private const int StereoSpread44100 = 23;
    private const float FixedInputGain = 0.015f;
    private const float AllpassFeedback = 0.5f;

    private struct CombFilter
    {
        public float[] Buffer;
        public int Index;
        public float FilterStore;

        public void Init(int length)
        {
            Buffer = new float[Math.Max(1, length)];
            Index = 0;
            FilterStore = 0f;
        }

        public void Clear()
        {
            Array.Clear(Buffer);
            Index = 0;
            FilterStore = 0f;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float Process(float input, float feedback, float damp1, float damp2)
        {
            float output = Buffer[Index];
            FilterStore = output * damp2 + FilterStore * damp1;
            if (MathF.Abs(FilterStore) < 1e-20f) FilterStore = 0f;
            Buffer[Index] = input + FilterStore * feedback;
            if (++Index >= Buffer.Length) Index = 0;
            return output;
        }
    }

    private struct AllpassFilter
    {
        public float[] Buffer;
        public int Index;

        public void Init(int length)
        {
            Buffer = new float[Math.Max(1, length)];
            Index = 0;
        }

        public void Clear()
        {
            Array.Clear(Buffer);
            Index = 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float Process(float input)
        {
            float bufOut = Buffer[Index];
            float output = -input + bufOut;
            Buffer[Index] = input + bufOut * AllpassFeedback;
            if (++Index >= Buffer.Length) Index = 0;
            return output;
        }
    }

    private readonly CombFilter[] _combL = new CombFilter[8];
    private readonly CombFilter[] _combR = new CombFilter[8];
    private readonly AllpassFilter[] _allpassL = new AllpassFilter[4];
    private readonly AllpassFilter[] _allpassR = new AllpassFilter[4];
    private FractionalDelayLine _preDelayL;
    private FractionalDelayLine _preDelayR;
    private int _sampleRate;

    public FreeverbCore(int sampleRate = 48000)
    {
        _preDelayL = new FractionalDelayLine(sampleRate / 5);
        _preDelayR = new FractionalDelayLine(sampleRate / 5);
        Prepare(sampleRate);
    }

    public void Prepare(int sampleRate)
    {
        if (_sampleRate == sampleRate && _combL[0].Buffer is not null)
        {
            return;
        }

        _sampleRate = Math.Max(8000, sampleRate);
        double scale = _sampleRate / 44100.0;
        int spread = Math.Max(1, (int)Math.Round(StereoSpread44100 * scale));

        for (int i = 0; i < 8; i++)
        {
            int len = Math.Max(8, (int)Math.Round(CombTunings[i] * scale));
            _combL[i].Init(len);
            _combR[i].Init(len + spread);
        }

        for (int i = 0; i < 4; i++)
        {
            int len = Math.Max(8, (int)Math.Round(AllpassTunings[i] * scale));
            _allpassL[i].Init(len);
            _allpassR[i].Init(len + spread);
        }

        int maxPreDelay = (int)Math.Ceiling(_sampleRate * 0.12);
        _preDelayL.Resize(maxPreDelay);
        _preDelayR.Resize(maxPreDelay);
        Reset();
    }

    public void Reset()
    {
        for (int i = 0; i < 8; i++)
        {
            _combL[i].Clear();
            _combR[i].Clear();
        }
        for (int i = 0; i < 4; i++)
        {
            _allpassL[i].Clear();
            _allpassR[i].Clear();
        }
        _preDelayL.Clear();
        _preDelayR.Clear();
    }

    public void ProcessSample(
        float inL,
        float inR,
        float roomSize,
        float damping,
        float width,
        float preDelayMs,
        bool freeze,
        out float wetL,
        out float wetR)
    {
        float preDelaySamples = Math.Clamp(preDelayMs * 0.001f * _sampleRate, 0f, _preDelayL.MaxDelaySamples);
        float dL, dR;
        if (preDelaySamples >= 1.0f)
        {
            dL = _preDelayL.Read(preDelaySamples);
            dR = _preDelayR.Read(preDelaySamples);
            _preDelayL.Write(inL);
            _preDelayR.Write(inR);
        }
        else
        {
            dL = inL;
            dR = inR;
            _preDelayL.Write(inL);
            _preDelayR.Write(inR);
        }

        float monoIn = freeze ? 0f : (dL + dR) * FixedInputGain;
        float feedback = freeze ? 1.0f : Math.Clamp(roomSize, 0f, 0.99f) * 0.28f + 0.70f;
        float damp1 = freeze ? 0f : Math.Clamp(damping, 0f, 1f) * 0.4f;
        float damp2 = 1.0f - damp1;

        float outL = 0f;
        float outR = 0f;

        for (int i = 0; i < 8; i++)
        {
            outL += _combL[i].Process(monoIn, feedback, damp1, damp2);
            outR += _combR[i].Process(monoIn, feedback, damp1, damp2);
        }

        for (int i = 0; i < 4; i++)
        {
            outL = _allpassL[i].Process(outL);
            outR = _allpassR[i].Process(outR);
        }

        float w = Math.Clamp(width, 0f, 1f);
        float wet1 = 0.5f * (1f + w);
        float wet2 = 0.5f * (1f - w);

        wetL = outL * wet1 + outR * wet2;
        wetR = outR * wet1 + outL * wet2;
    }
}
