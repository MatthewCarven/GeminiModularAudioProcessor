using System.Numerics;
using ModularAudioRouter.Audio.Windows;
using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;
using ModularAudioRouter.Core.Modules;
using ModularAudioRouter.Core.Serialization;

namespace ModularAudioRouter.Tests.Dsp;

public sealed class SpeakerOutMultiDeviceTests
{
    [Fact]
    public void SpeakerOutPersistsSelectedDeviceIdAndNameInPatchJson()
    {
        ModuleRegistry reg = DefaultModuleRegistry.Create();
        using var graph = new PatchGraph();
        var spk = new SpeakerOutModule(1)
        {
            DeviceId = "{0.0.0.00000000}.{11111111-2222-3333-4444-555555555555}",
            DeviceName = "Studio Headphones (USB DAC)",
        };
        graph.AddNode(spk, new Vector2(100f, 100f));

        string json = PatchSerializer.Serialize(graph, 48000, 256);
        using PatchGraph loaded = PatchSerializer.Deserialize(json, reg, out _, out _);

        var loadedSpk = Assert.IsType<SpeakerOutModule>(Assert.Single(loaded.Nodes).Module);
        Assert.Equal(spk.DeviceId, loadedSpk.DeviceId);
        Assert.Equal(spk.DeviceName, loadedSpk.DeviceName);
    }

    [Fact]
    public void DualSpeakerOutsIsolateDedicatedOutputFromDefaultMasterBusAndHonorMasterMute()
    {
        const int sr = 48000;
        const int blockSize = 256;
        using var engine = new AudioEngine(sr, blockSize);

        var oscDefault = new OscillatorModule(1);
        oscDefault.SetParameter(OscillatorModule.ParamWaveform, (float)OscillatorWaveform.Sine);
        oscDefault.SetParameter(OscillatorModule.ParamFreqHz, 220f);
        oscDefault.SetParameter(OscillatorModule.ParamLevel, 0.5f);

        var oscDedicated = new OscillatorModule(2);
        oscDedicated.SetParameter(OscillatorModule.ParamWaveform, (float)OscillatorWaveform.Sine);
        oscDedicated.SetParameter(OscillatorModule.ParamFreqHz, 880f);
        oscDedicated.SetParameter(OscillatorModule.ParamLevel, 0.5f);

        var spkDefault = new SpeakerOutModule(3);
        spkDefault.SetParameter(SpeakerOutModule.ParamSoftLimit, 0f);

        var spkDedicated = new SpeakerOutModule(4);
        spkDedicated.SetParameter(SpeakerOutModule.ParamSoftLimit, 0f);
        spkDedicated.SetDedicatedOutputActive(true);

        engine.Graph.AddNode(oscDefault, Vector2.Zero);
        engine.Graph.AddNode(oscDedicated, Vector2.Zero);
        engine.Graph.AddNode(spkDefault, Vector2.Zero);
        engine.Graph.AddNode(spkDedicated, Vector2.Zero);

        engine.Graph.AddCable(1, OscillatorModule.OutAudio, 3, SpeakerOutModule.InAudio);
        engine.Graph.AddCable(2, OscillatorModule.OutAudio, 4, SpeakerOutModule.InAudio);
        engine.RebuildGraph();

        var provider = new SpeakerRingSampleProvider(spkDedicated, sr, () => engine.MasterMuted);
        float[] masterBlock = new float[blockSize * 2];
        float[] dedicatedRead = new float[blockSize * 2];

        float[] masterMono = new float[2048];
        float[] dedicatedMono = new float[2048];
        int masterPos = 0;
        int dedPos = 0;

        // Run enough blocks to prime the 30ms cushion and collect 2048 samples from each independent output
        for (int b = 0; b < 45; b++)
        {
            engine.ProcessBlockInterleaved(masterBlock);
            provider.Read(dedicatedRead);

            if (b >= 15)
            {
                for (int i = 0; i < blockSize; i++)
                {
                    if (masterPos < masterMono.Length)
                    {
                        masterMono[masterPos++] = masterBlock[i * 2];
                    }
                    if (dedPos < dedicatedMono.Length)
                    {
                        dedicatedMono[dedPos++] = dedicatedRead[i * 2];
                    }
                }
            }
        }

        float[] hann = new float[2048];
        float[] re = new float[2048];
        float[] im = new float[2048];
        float[] magDb = new float[1024];
        Radix2Fft.ComputeHannWindow(hann);

        float masterHz = Radix2Fft.ComputeMagnitudeDb(masterMono, hann, re, im, magDb, sr, out float masterDb);
        float dedicatedHz = Radix2Fft.ComputeMagnitudeDb(dedicatedMono, hann, re, im, magDb, sr, out float dedDb);

        Assert.True(masterDb > -15f);
        Assert.True(dedDb > -15f);
        Assert.InRange(masterHz, 200f, 240f);    // Default Speaker Out receives ONLY 220 Hz
        Assert.InRange(dedicatedHz, 850f, 910f); // Dedicated Speaker Out receives ONLY 880 Hz

        // Verify Master Mute silences the dedicated output stream as well
        engine.MasterMuted = true;
        engine.ProcessBlockInterleaved(masterBlock);
        provider.Read(dedicatedRead);
        Assert.All(dedicatedRead, s => Assert.Equal(0f, s));

        // Verify drift trimming via SpscRingBuffer.Discard keeps backlog bounded
        engine.MasterMuted = false;
        for (int b = 0; b < 30; b++)
        {
            engine.ProcessBlockInterleaved(masterBlock);
        }
        int before = spkDedicated.DedicatedAvailableToRead;
        provider.Read(dedicatedRead);
        int after = spkDedicated.DedicatedAvailableToRead;
        Assert.True(after < before, $"Expected drift trim to reduce excess ring backlog ({before} -> {after})");
    }
}
