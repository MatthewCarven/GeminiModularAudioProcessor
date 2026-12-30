using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using ModularAudioRouter.Core.Engine;
using ModularAudioRouter.Core.Modules;
using ModularAudioRouter.Core.Network;
using ModularAudioRouter.Core.Plugins;

namespace ModularAudioRouter.Tests.External;

public sealed class ExternalConnectivityTests
{
    [Fact]
    public void MidiOut_TranslatesPitchGateClockAndCcIntoPackedShortMessages()
    {
        ModuleRegistry reg = DefaultModuleRegistry.Create();
        using var engine = new AudioEngine(48000, 256);

        PatchNode clk = engine.Graph.AddNode(reg.Create("clock", engine.Graph.AllocateNodeId()), Vector2.Zero);
        clk.Module.SetParameter(ClockModule.ParamBpm, 120f);
        clk.Module.SetParameter(ClockModule.ParamRun, 1f);

        PatchNode lfo = engine.Graph.AddNode(reg.Create("lfo", engine.Graph.AllocateNodeId()), new Vector2(0f, 160f));
        lfo.Module.SetParameter(LfoModule.ParamRateHz, 4f);
        lfo.Module.SetParameter(LfoModule.ParamPolarity, 1f); // Unipolar 0..1

        PatchNode moNode = engine.Graph.AddNode(reg.Create("midi_out", engine.Graph.AllocateNodeId()), new Vector2(300f, 40f));
        engine.Graph.AddCable(clk.Id, ClockModule.OutClockX1, moNode.Id, MidiOutModule.InGateCv);
        engine.Graph.AddCable(clk.Id, ClockModule.OutClockX1, moNode.Id, MidiOutModule.InClockCv);
        engine.Graph.AddCable(lfo.Id, LfoModule.OutCv, moNode.Id, MidiOutModule.InCcACv);
        engine.RebuildGraph();

        var mo = (MidiOutModule)moNode.Module;
        mo.SetParameter(MidiOutModule.ParamChannel, 2f); // Channel 2 -> status nibble 1
        mo.SetParameter(MidiOutModule.ParamCcANum, 74f);
        mo.SetParameter(MidiOutModule.ParamSendClock, 1f);

        float[] buf = new float[512];
        var messages = new List<int>();
        for (int b = 0; b < 45; b++)
        {
            engine.ProcessBlockInterleaved(buf);
            while (mo.TryDequeueMessage(out int raw))
            {
                messages.Add(raw);
            }
        }

        Assert.Contains(messages, m => (m & 0xFF) == 0x91); // Note On ch 2
        Assert.Contains(messages, m => (m & 0xFF) == 0x81); // Note Off ch 2
        Assert.Contains(messages, m => (m & 0xFF) == 0xFA); // MIDI Start
        Assert.Contains(messages, m => (m & 0xFF) == 0xF8); // 24 PPQN MIDI Clock
        Assert.Contains(messages, m => (m & 0xFF) == 0xB1 && ((m >> 8) & 0x7F) == 74); // CC #74 ch 2

        // Panic emits CC 123 (All Notes Off)
        mo.Panic();
        var panicMsgs = new List<int>();
        while (mo.TryDequeueMessage(out int raw)) panicMsgs.Add(raw);
        Assert.Contains(panicMsgs, m => (m & 0xFF) == 0xB1 && ((m >> 8) & 0x7F) == 123);

        // CustomState preserves device name
        mo.MidiDeviceName = "loopMIDI Port 1";
        JsonElement saved = CaptureCustomState(mo);
        using var restored = new MidiOutModule(99);
        restored.ReadCustomState(saved);
        Assert.Equal("loopMIDI Port 1", restored.MidiDeviceName);
    }

    [Fact]
    public void OscPacketCodec_RoundTripsFloatMessagesAndNestedBundles()
    {
        byte[] single = OscPacketCodec.EncodeFloat("/mar/in/1", 0.725f);
        var decoded = new List<OscMessage>();
        OscPacketCodec.DecodePacket(single, decoded);
        Assert.Single(decoded);
        Assert.Equal("/mar/in/1", decoded[0].Address);
        Assert.InRange(decoded[0].Value, 0.724f, 0.726f);

        byte[] bundle = OscPacketCodec.EncodeBundle([
            ("/mar/in/1", 0.25f),
            ("/mar/in/2", -0.50f),
            ("/param/4/cutoff_hz", 1850f),
        ]);
        decoded.Clear();
        OscPacketCodec.DecodePacket(bundle, decoded);
        Assert.Equal(3, decoded.Count);
        Assert.Equal("/mar/in/1", decoded[0].Address);
        Assert.InRange(decoded[0].Value, 0.249f, 0.251f);
        Assert.Equal("/mar/in/2", decoded[1].Address);
        Assert.InRange(decoded[1].Value, -0.501f, -0.499f);
        Assert.Equal("/param/4/cutoff_hz", decoded[2].Address);
        Assert.InRange(decoded[2].Value, 1849.5f, 1850.5f);
    }

    [Fact]
    public void OscBridge_StreamsRealLocalhostUdpAndAppliesRemoteParamControl()
    {
        using var receiver = new OscBridgeModule(10);
        using var sender = new OscBridgeModule(11);

        // Bind receiver to OS-assigned ephemeral UDP port (0) to avoid port conflicts in CI
        receiver.ListenPort = 0;
        receiver.SetParameter(OscBridgeModule.ParamSmoothMs, 0f);
        Assert.True(receiver.StartNetwork(out string? rxErr), rxErr);
        Assert.True(receiver.BoundListenPort > 0);

        int remoteNodeId = 0;
        string remoteKey = string.Empty;
        float remoteVal = 0f;
        receiver.OnRemoteParameterMessage = (nid, key, val) =>
        {
            Volatile.Write(ref remoteKey, key);
            Volatile.Write(ref remoteVal, val);
            Volatile.Write(ref remoteNodeId, nid);
        };

        // Configure sender to target receiver's live port on localhost using /mar/in/2
        // (distinct from /mar/in/1 below so sender's initial 0.0f TX packet cannot race and clobber ch 0)
        sender.ListenPort = 0;
        sender.TargetHost = "127.0.0.1";
        sender.TargetPort = receiver.BoundListenPort;
        sender.SetOutAddress(0, "/mar/in/2");
        sender.SetParameter(OscBridgeModule.ParamSendRateHz, 60f);
        Assert.True(sender.StartNetwork(out string? txErr), txErr);

        // Send a ping + direct UDP OSC packets to receiver
        Assert.True(sender.SendTestPing(out string? pingErr), pingErr);
        using (var udp = new System.Net.Sockets.UdpClient())
        {
            byte[] p1 = OscPacketCodec.EncodeFloat("/mar/in/1", 0.82f);
            byte[] p2 = OscPacketCodec.EncodeFloat("/param/7/mix", 0.64f);
            udp.Send(p1, p1.Length, "127.0.0.1", receiver.BoundListenPort);
            udp.Send(p2, p2.Length, "127.0.0.1", receiver.BoundListenPort);
        }

        // Wait up to 2000 ms for localhost UDP delivery
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(2000);
        while (DateTime.UtcNow < deadline && (receiver.GetLiveRxValue(0) < 0.5f || Volatile.Read(ref remoteNodeId) != 7))
        {
            Thread.Sleep(10);
        }

        Assert.InRange(receiver.GetLiveRxValue(0), 0.80f, 0.84f);
        Assert.Equal(7, Volatile.Read(ref remoteNodeId));
        Assert.Equal("mix", Volatile.Read(ref remoteKey));
        Assert.InRange(Volatile.Read(ref remoteVal), 0.63f, 0.65f);
        Assert.True(receiver.RxPacketCount >= 2);
    }

    [Fact]
    public void ClapAbi_StructSizesMatchOfficialClap12X64Specification()
    {
        Assert.Equal(12, Marshal.SizeOf<ClapAbi.ClapVersion>());
        Assert.Equal(16, Marshal.SizeOf<ClapAbi.ClapEventHeader>());
        Assert.Equal(40, Marshal.SizeOf<ClapAbi.ClapEventNote>());
        Assert.Equal(56, Marshal.SizeOf<ClapAbi.ClapEventParamValue>());
        Assert.Equal(32, Marshal.SizeOf<ClapAbi.ClapAudioBuffer>());
        Assert.True(Marshal.SizeOf<ClapAbi.ClapParamInfo>() >= ClapAbi.NameSize + ClapAbi.PathSize + 32);
    }

    [Fact]
    public void ClapPluginHost_ProcessesAudioDeliversNoteAndModCvEventsAndPersistsState()
    {
        ModuleRegistry reg = DefaultModuleRegistry.Create();
        using var engine = new AudioEngine(48000, 256);

        PatchNode osc = engine.Graph.AddNode(reg.Create("oscillator", engine.Graph.AllocateNodeId()), Vector2.Zero);
        osc.Module.SetParameter(OscillatorModule.ParamLevel, 0.5f);

        PatchNode lfo = engine.Graph.AddNode(reg.Create("lfo", engine.Graph.AllocateNodeId()), new Vector2(0f, 150f));
        lfo.Module.SetParameter(LfoModule.ParamWaveform, 3f); // Square
        lfo.Module.SetParameter(LfoModule.ParamRateHz, 8f);
        lfo.Module.SetParameter(LfoModule.ParamPolarity, 1f); // 0..1 gate/mod

        PatchNode hostNode = engine.Graph.AddNode(reg.Create("clap_host", engine.Graph.AllocateNodeId()), new Vector2(300f, 40f));
        PatchNode spk = engine.Graph.AddNode(reg.Create("speaker_out", engine.Graph.AllocateNodeId()), new Vector2(600f, 40f));

        engine.Graph.AddCable(osc.Id, OscillatorModule.OutAudio, hostNode.Id, ClapPluginHostModule.InAudio);
        engine.Graph.AddCable(lfo.Id, LfoModule.OutCv, hostNode.Id, ClapPluginHostModule.InGateCv);
        engine.Graph.AddCable(lfo.Id, LfoModule.OutCv, hostNode.Id, ClapPluginHostModule.InModCv1);
        engine.Graph.AddCable(hostNode.Id, ClapPluginHostModule.OutAudio, spk.Id, SpeakerOutModule.InAudio);
        engine.RebuildGraph();

        var host = (ClapPluginHostModule)hostNode.Module;
        var mock = new MockClapPluginInstance();
        host.AttachInstance(mock);
        host.SetModTargetParamIndex(0, 0); // Mod CV 1 -> Gain param (id 100)
        host.SetParameter(ClapPluginHostModule.ParamModDepth1, 1.0f);

        float[] buf = new float[512];
        float peak = 0f;
        for (int b = 0; b < 30; b++)
        {
            engine.ProcessBlockInterleaved(buf);
            for (int i = 0; i < buf.Length; i++)
            {
                Assert.True(float.IsFinite(buf[i]));
                peak = MathF.Max(peak, MathF.Abs(buf[i]));
            }
        }

        Assert.True(peak > 0.1f);
        Assert.True(mock.NoteOnCount > 0, "Expected CLAP Note On events from Gate CV");
        Assert.True(mock.ParamEventCount > 0, "Expected CLAP Param Value events from Mod CV 1");

        // Verify Base64 clap.state export & restore
        JsonElement exported = CaptureCustomState(host);
        Assert.True(exported.TryGetProperty("stateBase64", out JsonElement b64) && !string.IsNullOrEmpty(b64.GetString()));

        using var restoredHost = new ClapPluginHostModule(77);
        restoredHost.ReadCustomState(exported);
        var restoredMock = new MockClapPluginInstance();
        restoredHost.AttachInstance(restoredMock);
        Assert.Equal("MOCK_CLAP_STATE_V1", restoredMock.RestoredStateText);
    }

    private static JsonElement CaptureCustomState(IAudioModule mod)
    {
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            mod.WriteCustomState(writer);
            writer.WriteEndObject();
        }
        using JsonDocument doc = JsonDocument.Parse(ms.ToArray());
        return doc.RootElement.Clone();
    }

    private sealed class MockClapPluginInstance : IClapHostInstance
    {
        private double _gain = 0.5;
        public int NoteOnCount { get; private set; }
        public int ParamEventCount { get; private set; }
        public string RestoredStateText { get; private set; } = string.Empty;

        public ClapPluginDescriptorInfo Descriptor { get; } = new(
            "mock.clap", "com.test.mockgain", "Mock CLAP Gain", "TestVendor", "1.0", "Synthetic test plugin", false);

        public IReadOnlyList<ClapParameterDescriptor> Parameters { get; } =
        [
            new ClapParameterDescriptor(100u, "Gain", "Main", 0.0, 2.0, 0.5, false, false, 0),
        ];

        public bool SupportsNativeGui => false;
        public bool IsNativeGuiOpen => false;

        public void Prepare(int sampleRate, int maxBlockSize) { }
        public void Reset() { }

        public void Process(
            ReadOnlySpan<float> inL,
            ReadOnlySpan<float> inR,
            Span<float> outL,
            Span<float> outR,
            ReadOnlySpan<ClapPendingEvent> events,
            int frames)
        {
            for (int e = 0; e < events.Length; e++)
            {
                if (events[e].Kind == ClapPendingEventKind.NoteOn) NoteOnCount++;
                else if (events[e].Kind == ClapPendingEventKind.ParamValue && events[e].ParamId == 100u)
                {
                    _gain = events[e].ParamValue;
                    ParamEventCount++;
                }
            }

            float g = (float)_gain;
            for (int i = 0; i < frames; i++)
            {
                outL[i] = inL[i] * g;
                outR[i] = inR[i] * g;
            }
        }

        public double GetParameterValue(uint paramId) => paramId == 100u ? _gain : 0.0;
        public void SetParameterValue(uint paramId, double value) { if (paramId == 100u) _gain = value; }
        public string FormatParameterValue(uint paramId, double value) => $"{value:0.00}x";
        public byte[] SaveState() => Encoding.UTF8.GetBytes("MOCK_CLAP_STATE_V1");
        public bool LoadState(ReadOnlySpan<byte> stateBytes)
        {
            RestoredStateText = Encoding.UTF8.GetString(stateBytes);
            return true;
        }
        public bool OpenNativeGui(string windowTitle) => false;
        public void CloseNativeGui() { }
        public void PollMainThread() { }
        public void Dispose() { }
    }
}
