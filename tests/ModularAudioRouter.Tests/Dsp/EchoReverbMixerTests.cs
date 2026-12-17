using System.Numerics;
using ModularAudioRouter.Core.Engine;
using ModularAudioRouter.Core.Modules;

namespace ModularAudioRouter.Tests.Dsp;

public sealed class EchoReverbMixerTests
{
    private sealed class ImpulseModule : ModuleBase
    {
        private bool _fired;

        public ImpulseModule(int id)
            : base(id, [], [new PortDescriptor(0, "Out", PortKind.Audio, PortDirection.Output)], [])
        { }

        public override string TypeId => "impulse";
        public override string DisplayName => "Impulse";
        public override ModuleCategory Category => ModuleCategory.Input;

        public override void Process(in ProcessContext ctx)
        {
            AudioBuffer outp = ctx.GetAudioOut(0);
            if (!_fired)
            {
                outp.Left[0] = 1.0f;
                outp.Right[0] = 1.0f;
                _fired = true;
            }
        }
    }

    [Fact]
    public void EchoProducesTimedRepeatsAndPingPongAlternatesChannels()
    {
        const int sr = 48000;
        const int blockSize = 256;
        using var engine = new AudioEngine(sr, blockSize);

        var imp = new ImpulseModule(1);
        var echo = new EchoModule(2);
        echo.SetParameter(EchoModule.ParamDelayMs, 50f); // 2400 samples
        echo.SetParameter(EchoModule.ParamFeedback, 0.5f);
        echo.SetParameter(EchoModule.ParamPingPong, 1f);
        echo.SetParameter(EchoModule.ParamMix, 1.0f); // 100% wet
        echo.SetParameter(EchoModule.ParamDampingHz, 20000f);
        echo.Reset();

        var spk = new SpeakerOutModule(3);
        spk.SetParameter(SpeakerOutModule.ParamSoftLimit, 0f);

        engine.Graph.AddNode(imp, Vector2.Zero);
        engine.Graph.AddNode(echo, Vector2.Zero);
        engine.Graph.AddNode(spk, Vector2.Zero);
        engine.Graph.AddCable(1, 0, 2, EchoModule.InAudio);
        engine.Graph.AddCable(2, EchoModule.OutAudio, 3, SpeakerOutModule.InAudio);
        engine.RebuildGraph();

        float[] left = new float[7000];
        float[] right = new float[7000];
        float[] buf = new float[blockSize * 2];
        int written = 0;
        while (written < left.Length)
        {
            engine.ProcessBlockInterleaved(buf);
            int n = Math.Min(blockSize, left.Length - written);
            for (int i = 0; i < n; i++)
            {
                left[written + i] = buf[i * 2];
                right[written + i] = buf[i * 2 + 1];
            }
            written += n;
        }

        // First echo at ~2400 samples appears strongly on Left (ping)
        float firstEchoL = MaxAbs(left, 2380, 2420);
        float firstEchoR = MaxAbs(right, 2380, 2420);
        Assert.True(firstEchoL > 0.5f);
        Assert.True(firstEchoR < 0.05f);

        // Second echo at ~4800 samples bounces to Right (pong)
        float secondEchoR = MaxAbs(right, 4780, 4820);
        Assert.True(secondEchoR > 0.2f);
    }

    [Fact]
    public void ReverbProducesDecayingStereoTailWithoutNans()
    {
        using var engine = new AudioEngine(48000, 256);
        var imp = new ImpulseModule(1);
        var rev = new ReverbModule(2);
        rev.SetParameter(ReverbModule.ParamRoomSize, 0.8f);
        rev.SetParameter(ReverbModule.ParamMix, 1.0f);
        var spk = new SpeakerOutModule(3);

        engine.Graph.AddNode(imp, Vector2.Zero);
        engine.Graph.AddNode(rev, Vector2.Zero);
        engine.Graph.AddNode(spk, Vector2.Zero);
        engine.Graph.AddCable(1, 0, 2, ReverbModule.InAudio);
        engine.Graph.AddCable(2, ReverbModule.OutAudio, 3, SpeakerOutModule.InAudio);
        engine.RebuildGraph();

        float[] buf = new float[512];
        float earlyEnergy = 0f;
        float lateEnergy = 0f;

        for (int b = 0; b < 200; b++) // ~1.06 seconds
        {
            engine.ProcessBlockInterleaved(buf);
            foreach (float s in buf)
            {
                Assert.True(float.IsFinite(s));
            }

            if (b is >= 8 and < 20)
            {
                earlyEnergy += SumAbs(buf);
            }
            else if (b is >= 170 and < 190)
            {
                lateEnergy += SumAbs(buf);
            }
        }

        Assert.True(earlyEnergy > 1.0f);
        Assert.True(lateEnergy < earlyEnergy);
    }

    [Fact]
    public void MixerSoloIsolatesChannelAndDefaultRegistryHasAll49Modules()
    {
        ModuleRegistry reg = DefaultModuleRegistry.Create();
        Assert.Equal(49, reg.Registrations.Count);

        using var engine = new AudioEngine(48000, 256);
        var osc1 = new OscillatorModule(1);
        osc1.SetParameter(OscillatorModule.ParamLevel, 0.5f);
        var osc2 = new OscillatorModule(2);
        osc2.SetParameter(OscillatorModule.ParamLevel, 0.5f);

        var mixer = new MixerModule(3);
        mixer.SetParameter(MixerModule.ChSoloParam(0), 1f); // Solo ch1 => ch2 must mute
        mixer.Reset();

        var spk = new SpeakerOutModule(4);
        spk.SetParameter(SpeakerOutModule.ParamSoftLimit, 0f);

        engine.Graph.AddNode(osc1, Vector2.Zero);
        engine.Graph.AddNode(osc2, Vector2.Zero);
        engine.Graph.AddNode(mixer, Vector2.Zero);
        engine.Graph.AddNode(spk, Vector2.Zero);
        engine.Graph.AddCable(1, 0, 3, 0);
        engine.Graph.AddCable(2, 0, 3, 1);
        engine.Graph.AddCable(3, 0, 4, 0);
        engine.RebuildGraph();

        float[] buf = new float[512];
        engine.ProcessBlockInterleaved(buf);
        Assert.True(mixer.GetChannelPeak(0) > 0.1f);
        Assert.Equal(0f, mixer.GetChannelPeak(1), precision: 4);
    }

    private static float MaxAbs(float[] arr, int start, int end)
    {
        float m = 0f;
        for (int i = start; i < end; i++) m = MathF.Max(m, MathF.Abs(arr[i]));
        return m;
    }

    private static float SumAbs(float[] arr)
    {
        float s = 0f;
        for (int i = 0; i < arr.Length; i++) s += MathF.Abs(arr[i]);
        return s;
    }
}
