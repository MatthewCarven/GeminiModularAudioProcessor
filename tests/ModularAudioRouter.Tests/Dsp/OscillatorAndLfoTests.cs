using System.Numerics;
using ModularAudioRouter.Core.Engine;
using ModularAudioRouter.Core.Modules;

namespace ModularAudioRouter.Tests.Dsp;

public sealed class OscillatorAndLfoTests
{
    [Fact]
    public void LfoDrivingOscillatorPitchCvSweepsFrequencyUpAndDownOneOctave()
    {
        const int sr = 48000;
        const int blockSize = 256;

        using var engine = new AudioEngine(sr, blockSize);
        var lfo = new LfoModule(1);
        lfo.SetParameter(LfoModule.ParamWaveform, (float)LfoWaveform.Square);
        lfo.SetParameter(LfoModule.ParamRateHz, 2.0f); // 0.25s high (+1), 0.25s low (-1)
        lfo.SetParameter(LfoModule.ParamDepth, 1.0f);
        lfo.SetParameter(LfoModule.ParamPolarity, 0f); // Bipolar

        var osc = new OscillatorModule(2);
        osc.SetParameter(OscillatorModule.ParamWaveform, (float)OscillatorWaveform.Sine);
        osc.SetParameter(OscillatorModule.ParamFreqHz, 440f);
        osc.SetParameter(OscillatorModule.ParamPitchCvDepth, 1.0f); // +/- 1 octave
        osc.SetParameter(OscillatorModule.ParamLevel, 0.8f);

        var spk = new SpeakerOutModule(3);
        spk.SetParameter(SpeakerOutModule.ParamSoftLimit, 0f);

        engine.Graph.AddNode(lfo, Vector2.Zero);
        engine.Graph.AddNode(osc, Vector2.Zero);
        engine.Graph.AddNode(spk, Vector2.Zero);
        engine.Graph.AddCable(1, LfoModule.OutCv, 2, OscillatorModule.InPitchCv);
        engine.Graph.AddCable(2, OscillatorModule.OutAudio, 3, SpeakerOutModule.InAudio);
        engine.RebuildGraph();

        // Render 0.5 seconds (one full 2 Hz LFO period)
        int totalSamples = sr / 2;
        float[] left = new float[totalSamples];
        float[] block = new float[blockSize * 2];
        int offset = 0;
        while (offset < totalSamples)
        {
            engine.ProcessBlockInterleaved(block);
            int n = Math.Min(blockSize, totalSamples - offset);
            for (int i = 0; i < n; i++)
            {
                left[offset + i] = block[i * 2];
            }
            offset += n;
        }

        // First half (0.05s..0.20s): LFO = +1 => 880 Hz
        double highHz = MeasureZeroCrossingFrequency(left, (int)(sr * 0.05), (int)(sr * 0.20), sr);
        // Second half (0.30s..0.45s): LFO = -1 => 220 Hz
        double lowHz = MeasureZeroCrossingFrequency(left, (int)(sr * 0.30), (int)(sr * 0.45), sr);

        Assert.InRange(highHz, 860.0, 900.0);
        Assert.InRange(lowHz, 210.0, 230.0);
    }

    [Fact]
    public void EnvelopeFollowerAndCvMathTrackSignalAndScaleCorrectly()
    {
        using var engine = new AudioEngine(48000, 256);
        var osc = new OscillatorModule(1);
        osc.SetParameter(OscillatorModule.ParamFreqHz, 440f);
        osc.SetParameter(OscillatorModule.ParamLevel, 0.8f);

        var cvUtil = new CvUtilityModule(2);
        cvUtil.SetParameter(CvUtilityModule.ParamAttackMs, 5f);
        cvUtil.SetParameter(CvUtilityModule.ParamReleaseMs, 50f);
        cvUtil.SetParameter(CvUtilityModule.ParamEnvGain, 1.5f);
        cvUtil.SetParameter(CvUtilityModule.ParamScale, 0.5f);
        cvUtil.SetParameter(CvUtilityModule.ParamOffset, 0.25f);

        var scope = new MeterScopeModule(3);

        engine.Graph.AddNode(osc, Vector2.Zero);
        engine.Graph.AddNode(cvUtil, Vector2.Zero);
        engine.Graph.AddNode(scope, Vector2.Zero);

        engine.Graph.AddCable(1, OscillatorModule.OutAudio, 2, CvUtilityModule.InAudio);
        engine.Graph.AddCable(2, CvUtilityModule.OutEnvCv, 3, MeterScopeModule.InCv);
        engine.RebuildGraph();

        float[] dummy = new float[512];
        for (int b = 0; b < 20; b++)
        {
            engine.ProcessBlockInterleaved(dummy);
        }

        Assert.InRange(scope.MeterCv, 0.4f, 1.0f);
    }

    private static double MeasureZeroCrossingFrequency(float[] samples, int start, int end, int sampleRate)
    {
        int crossings = 0;
        for (int i = start; i < end - 1; i++)
        {
            if (samples[i] <= 0f && samples[i + 1] > 0f)
            {
                crossings++;
            }
        }
        return crossings / ((end - start) / (double)sampleRate);
    }
}
