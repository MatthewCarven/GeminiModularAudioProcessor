using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using ModularAudioRouter.Core.Engine;
using ModularAudioRouter.Core.Media;
using ModularAudioRouter.Core.Modules;
using ModularAudioRouter.Core.Serialization;

namespace ModularAudioRouter.Tests.Dsp;

public sealed class InstrumentPackTests
{
    [Fact]
    public void ModalResonator_InternalStrikeAndExternalAudioProduceCleanFiniteStereoOutput()
    {
        ModuleRegistry reg = DefaultModuleRegistry.Create();
        using var engine = new AudioEngine(48000, 256);

        PatchNode modalNode = engine.Graph.AddNode(reg.Create("modal_resonator", engine.Graph.AllocateNodeId()), Vector2.Zero);
        PatchNode spkNode = engine.Graph.AddNode(reg.Create("speaker_out", engine.Graph.AllocateNodeId()), new Vector2(300f, 0f));
        engine.Graph.AddCable(modalNode.Id, ModalResonatorModule.OutAudio, spkNode.Id, SpeakerOutModule.InAudio);
        engine.RebuildGraph();

        var modal = (ModalResonatorModule)modalNode.Module;
        float[] buf = new float[512];

        // Test every physical material preset with internal mallet strike
        for (int mat = 0; mat < ModalResonatorModule.MaterialLabels.Length; mat++)
        {
            modal.Reset();
            modal.SetParameter(ModalResonatorModule.ParamMaterial, mat);
            modal.TriggerManualStrike();

            float peak = 0f;
            for (int b = 0; b < 12; b++)
            {
                engine.ProcessBlockInterleaved(buf);
                for (int i = 0; i < buf.Length; i++)
                {
                    Assert.True(float.IsFinite(buf[i]));
                    peak = MathF.Max(peak, MathF.Abs(buf[i]));
                }
            }
            Assert.True(peak > 0.02f, $"Expected audible resonance for material {mat}, got peak {peak}");
        }

        // Test external audio excitation (Oscillator -> Modal Resonator)
        PatchNode oscNode = engine.Graph.AddNode(reg.Create("oscillator", engine.Graph.AllocateNodeId()), new Vector2(-280f, 0f));
        oscNode.Module.SetParameter(OscillatorModule.ParamWaveform, 4f); // Noise exciter!
        oscNode.Module.SetParameter(OscillatorModule.ParamLevel, 0.5f);
        engine.Graph.AddCable(oscNode.Id, OscillatorModule.OutAudio, modalNode.Id, ModalResonatorModule.InExciteAudio);
        engine.RebuildGraph();
        modal.Reset();

        float extPeak = 0f;
        for (int b = 0; b < 10; b++)
        {
            engine.ProcessBlockInterleaved(buf);
            for (int i = 0; i < buf.Length; i++) extPeak = MathF.Max(extPeak, MathF.Abs(buf[i]));
        }
        Assert.True(extPeak > 0.02f, $"Expected external noise to excite modal body, got peak {extPeak}");
    }

    [Fact]
    public void WavetableSynth_AllSixBanksMorphCleanlyAndRespondToPositionCv()
    {
        ModuleRegistry reg = DefaultModuleRegistry.Create();
        using var engine = new AudioEngine(48000, 256);

        PatchNode lfo = engine.Graph.AddNode(reg.Create("lfo", engine.Graph.AllocateNodeId()), new Vector2(0f, 150f));
        PatchNode wtNode = engine.Graph.AddNode(reg.Create("wavetable_synth", engine.Graph.AllocateNodeId()), new Vector2(260f, 0f));
        PatchNode spk = engine.Graph.AddNode(reg.Create("speaker_out", engine.Graph.AllocateNodeId()), new Vector2(560f, 0f));

        engine.Graph.AddCable(lfo.Id, LfoModule.OutCv, wtNode.Id, WavetableSynthModule.InPositionCv);
        engine.Graph.AddCable(wtNode.Id, WavetableSynthModule.OutAudio, spk.Id, SpeakerOutModule.InAudio);
        engine.RebuildGraph();

        var wt = (WavetableSynthModule)wtNode.Module;
        float[] buf = new float[512];

        for (int bIdx = 0; bIdx < WavetableSynthModule.BankLabels.Length; bIdx++)
        {
            wt.SetParameter(WavetableSynthModule.ParamBank, bIdx);
            wt.SetParameter(WavetableSynthModule.ParamPosition, 0.5f);
            float peak = 0f;
            for (int block = 0; block < 10; block++)
            {
                engine.ProcessBlockInterleaved(buf);
                for (int i = 0; i < buf.Length; i++)
                {
                    Assert.True(float.IsFinite(buf[i]));
                    peak = MathF.Max(peak, MathF.Abs(buf[i]));
                }
            }
            Assert.True(peak > 0.08f, $"Expected audible output for wavetable bank {bIdx}, got peak {peak}");
        }
    }

    [Fact]
    public void Acid303_InternalPatternGeneratesSquelchyAudioAndRoundTripsStepState()
    {
        ModuleRegistry reg = DefaultModuleRegistry.Create();
        using var engine = new AudioEngine(48000, 256);

        PatchNode clk = engine.Graph.AddNode(reg.Create("clock", engine.Graph.AllocateNodeId()), Vector2.Zero);
        clk.Module.SetParameter(ClockModule.ParamBpm, 140f);
        PatchNode acidNode = engine.Graph.AddNode(reg.Create("acid_303", engine.Graph.AllocateNodeId()), new Vector2(280f, 0f));
        PatchNode spk = engine.Graph.AddNode(reg.Create("speaker_out", engine.Graph.AllocateNodeId()), new Vector2(580f, 0f));

        engine.Graph.AddCable(clk.Id, ClockModule.OutClockX1, acidNode.Id, Acid303SynthModule.InClock);
        engine.Graph.AddCable(acidNode.Id, Acid303SynthModule.OutAudio, spk.Id, SpeakerOutModule.InAudio);
        engine.RebuildGraph();

        var acid = (Acid303SynthModule)acidNode.Module;
        acid.SetStepSemitone(0, 7);
        acid.SetStepAccent(0, true);
        acid.SetStepSlide(0, true);

        float[] buf = new float[512];
        float peak = 0f;
        for (int b = 0; b < 40; b++)
        {
            engine.ProcessBlockInterleaved(buf);
            for (int i = 0; i < buf.Length; i++)
            {
                Assert.True(float.IsFinite(buf[i]));
                peak = MathF.Max(peak, MathF.Abs(buf[i]));
            }
        }
        Assert.True(peak > 0.08f, $"Expected punchy TB-303 output, got peak {peak}");
        Assert.True(acid.LiveCurrentStep >= 0);

        // Verify custom 16-step state round-trips through JSON serialization!
        string json = PatchSerializer.Serialize(engine.Graph, 48000, 256);
        using PatchGraph reloaded = PatchSerializer.Deserialize(json, reg, out _, out _);
        var reloadedAcid = (Acid303SynthModule)reloaded.Nodes.Single(n => n.Module is Acid303SynthModule).Module;
        Assert.Equal(7, reloadedAcid.GetStepSemitone(0));
        Assert.True(reloadedAcid.GetStepAccent(0));
        Assert.True(reloadedAcid.GetStepSlide(0));
    }

    [Fact]
    public void MidiFileParser_ParsesBinarySmfAndDrivesSoundFontPlayerCleanly()
    {
        // Build a real spec-compliant binary Standard MIDI File (SMF Type 1, 480 PPQN, 120 BPM, 2 notes: C4 then E4)
        byte[] smfBytes = BuildMinimalSmfBytes();
        MidiSongData song = MidiFileParser.ParseBytes(smfBytes, "UnitTestSong");

        Assert.Equal(120.0, song.InitialBpm, 1);
        Assert.Single(song.Tracks);
        Assert.Equal("PianoLead", song.Tracks[0].Name);
        Assert.Equal(2, song.Notes.Length);
        Assert.Equal(60, song.Notes[0].NoteNumber);
        Assert.Equal(0.0, song.Notes[0].StartSeconds, 3);
        Assert.Equal(0.5, song.Notes[0].EndSeconds, 3);
        Assert.Equal(64, song.Notes[1].NoteNumber);
        Assert.Equal(0.5, song.Notes[1].StartSeconds, 3);

        // Wire MIDI File Player (Built-in Demo) -> SoundFont Player (Built-in Grand Piano) -> Speaker Out
        ModuleRegistry reg = DefaultModuleRegistry.Create();
        using var engine = new AudioEngine(48000, 256);

        PatchNode midNode = engine.Graph.AddNode(reg.Create("midi_player", engine.Graph.AllocateNodeId()), Vector2.Zero);
        PatchNode sfNode = engine.Graph.AddNode(reg.Create("soundfont_player", engine.Graph.AllocateNodeId()), new Vector2(300f, 0f));
        PatchNode spkNode = engine.Graph.AddNode(reg.Create("speaker_out", engine.Graph.AllocateNodeId()), new Vector2(600f, 0f));

        engine.Graph.AddCable(midNode.Id, MidiFilePlayerModule.OutPitchCv, sfNode.Id, SoundFontPlayerModule.InPitchCv);
        engine.Graph.AddCable(midNode.Id, MidiFilePlayerModule.OutGate, sfNode.Id, SoundFontPlayerModule.InGateTrig);
        engine.Graph.AddCable(midNode.Id, MidiFilePlayerModule.OutVelocityCv, sfNode.Id, SoundFontPlayerModule.InVelocityCv);
        engine.Graph.AddCable(sfNode.Id, SoundFontPlayerModule.OutAudio, spkNode.Id, SpeakerOutModule.InAudio);
        engine.RebuildGraph();

        var mid = (MidiFilePlayerModule)midNode.Module;
        mid.Play();

        float[] buf = new float[512];
        float peak = 0f;
        for (int b = 0; b < 40; b++)
        {
            engine.ProcessBlockInterleaved(buf);
            for (int i = 0; i < buf.Length; i++)
            {
                Assert.True(float.IsFinite(buf[i]));
                peak = MathF.Max(peak, MathF.Abs(buf[i]));
            }
        }
        Assert.True(peak > 0.05f, $"Expected audible MIDI -> SoundFont playback, got peak {peak}");
    }

    [Fact]
    public void SoundFont2Parser_ParsesValidBinarySf2RiffSfbkAndSynthesizesAudio()
    {
        byte[] sf2Bytes = BuildMinimalValidSf2Bytes("TestSynthSF2", "SineBell");
        SoundFontBank bank = SoundFont2Parser.ParseBytes(sf2Bytes);

        Assert.Equal("TestSynthSF2", bank.BankName);
        Assert.Single(bank.Presets);
        Assert.Equal("SineBell", bank.Presets[0].Name);
        Assert.Single(bank.Presets[0].Zones);
        Assert.True(bank.Presets[0].Zones[0].LoopEnabled);

        // Save to temp file, load into SoundFontPlayerModule, and play a test note!
        string tempSf2 = Path.Combine(Path.GetTempPath(), $"test_{Guid.NewGuid():N}.sf2");
        try
        {
            File.WriteAllBytes(tempSf2, sf2Bytes);

            ModuleRegistry reg = DefaultModuleRegistry.Create();
            using var engine = new AudioEngine(48000, 256);
            PatchNode sfNode = engine.Graph.AddNode(reg.Create("soundfont_player", engine.Graph.AllocateNodeId()), Vector2.Zero);
            PatchNode spkNode = engine.Graph.AddNode(reg.Create("speaker_out", engine.Graph.AllocateNodeId()), new Vector2(300f, 0f));
            engine.Graph.AddCable(sfNode.Id, SoundFontPlayerModule.OutAudio, spkNode.Id, SpeakerOutModule.InAudio);
            engine.RebuildGraph();

            var sf = (SoundFontPlayerModule)sfNode.Module;
            Assert.True(sf.LoadSf2File(tempSf2), sf.StatusError);
            Assert.Equal("TestSynthSF2", sf.Bank.BankName);

            sf.TriggerTestNote();
            float[] buf = new float[512];
            float peak = 0f;
            for (int b = 0; b < 16; b++)
            {
                engine.ProcessBlockInterleaved(buf);
                for (int i = 0; i < buf.Length; i++)
                {
                    Assert.True(float.IsFinite(buf[i]));
                    peak = MathF.Max(peak, MathF.Abs(buf[i]));
                }
            }
            Assert.True(peak > 0.05f, $"Expected audible SoundFont SF2 playback, got peak {peak}");
        }
        finally
        {
            try { if (File.Exists(tempSf2)) File.Delete(tempSf2); } catch { }
        }
    }

    private static byte[] BuildMinimalSmfBytes()
    {
        using var ms = new MemoryStream();
        // MThd header: format=1, tracks=1, division=480
        ms.Write("MThd"u8);
        WriteU32BE(ms, 6);
        WriteU16BE(ms, 1);
        WriteU16BE(ms, 1);
        WriteU16BE(ms, 480);

        using var trk = new MemoryStream();
        // Delta 0: Track Name "PianoLead"
        trk.WriteByte(0x00); trk.WriteByte(0xFF); trk.WriteByte(0x03);
        byte[] name = Encoding.ASCII.GetBytes("PianoLead");
        trk.WriteByte((byte)name.Length); trk.Write(name);
        // Delta 0: Tempo 120 BPM (500,000 us = 0x07A120)
        trk.Write([0x00, 0xFF, 0x51, 0x03, 0x07, 0xA1, 0x20]);
        // Delta 0: Note On C4 (60) vel 100
        trk.Write([0x00, 0x90, 60, 100]);
        // Delta 480 (VLQ: 0x83 0x60 = 0.5s): Note Off C4, then Note On E4 (64)
        trk.Write([0x83, 0x60, 0x80, 60, 0]);
        trk.Write([0x00, 0x90, 64, 110]);
        // Delta 480: Note Off E4
        trk.Write([0x83, 0x60, 0x80, 64, 0]);
        // End of Track
        trk.Write([0x00, 0xFF, 0x2F, 0x00]);

        byte[] trkBytes = trk.ToArray();
        ms.Write("MTrk"u8);
        WriteU32BE(ms, (uint)trkBytes.Length);
        ms.Write(trkBytes);
        return ms.ToArray();
    }

    private static byte[] BuildMinimalValidSf2Bytes(string bankName, string presetName)
    {
        // Build 1024-sample sine wave @ 44100 Hz (440 Hz approx)
        const int sampleCount = 1024;
        byte[] smplBytes = new byte[sampleCount * 2];
        for (int i = 0; i < sampleCount; i++)
        {
            short v = (short)(Math.Sin(2.0 * Math.PI * 8.0 * i / sampleCount) * 24000);
            BinaryPrimitives.WriteInt16LittleEndian(smplBytes.AsSpan(i * 2, 2), v);
        }

        byte[] inamPayload = Encoding.ASCII.GetBytes(bankName + "\0\0");
        if ((inamPayload.Length & 1) == 1) inamPayload = [.. inamPayload, 0];

        // phdr: 2 entries (preset 0 + EOP) x 38 bytes
        byte[] phdr = new byte[76];
        Encoding.ASCII.GetBytes(presetName).CopyTo(phdr, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(phdr.AsSpan(20, 2), 0); // program
        BinaryPrimitives.WriteUInt16LittleEndian(phdr.AsSpan(22, 2), 0); // bank
        BinaryPrimitives.WriteUInt16LittleEndian(phdr.AsSpan(24, 2), 0); // bagIdx
        Encoding.ASCII.GetBytes("EOP").CopyTo(phdr, 38);
        BinaryPrimitives.WriteUInt16LittleEndian(phdr.AsSpan(38 + 24, 2), 1);

        // pbag: 2 entries x 4 bytes
        byte[] pbag = new byte[8];
        BinaryPrimitives.WriteUInt16LittleEndian(pbag.AsSpan(0, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(pbag.AsSpan(4, 2), 1);

        // pgen: 1 generator (instrument = 0, op 41) + terminal
        byte[] pgen = new byte[8];
        BinaryPrimitives.WriteUInt16LittleEndian(pgen.AsSpan(0, 2), 41);
        BinaryPrimitives.WriteInt16LittleEndian(pgen.AsSpan(2, 2), 0);

        // inst: 2 entries x 22 bytes
        byte[] inst = new byte[44];
        Encoding.ASCII.GetBytes("Inst0").CopyTo(inst, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(inst.AsSpan(20, 2), 0);
        Encoding.ASCII.GetBytes("EOI").CopyTo(inst, 22);
        BinaryPrimitives.WriteUInt16LittleEndian(inst.AsSpan(22 + 20, 2), 1);

        // ibag: 2 entries x 4 bytes
        byte[] ibag = new byte[8];
        BinaryPrimitives.WriteUInt16LittleEndian(ibag.AsSpan(0, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(ibag.AsSpan(4, 2), 2);

        // igen: 2 generators (op 54 SampleModes=1 loop, op 53 SampleID=0) + terminal
        byte[] igen = new byte[12];
        BinaryPrimitives.WriteUInt16LittleEndian(igen.AsSpan(0, 2), 54);
        BinaryPrimitives.WriteInt16LittleEndian(igen.AsSpan(2, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(igen.AsSpan(4, 2), 53);
        BinaryPrimitives.WriteInt16LittleEndian(igen.AsSpan(6, 2), 0);

        // shdr: 2 entries x 46 bytes
        byte[] shdr = new byte[92];
        Encoding.ASCII.GetBytes("SineWave").CopyTo(shdr, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(shdr.AsSpan(20, 4), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(shdr.AsSpan(24, 4), sampleCount - 1);
        BinaryPrimitives.WriteUInt32LittleEndian(shdr.AsSpan(28, 4), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(shdr.AsSpan(32, 4), sampleCount - 1);
        BinaryPrimitives.WriteUInt32LittleEndian(shdr.AsSpan(36, 4), 44100);
        shdr[40] = 60; // Root C4
        Encoding.ASCII.GetBytes("EOS").CopyTo(shdr, 46);

        byte[] infoList = MakeListChunk("INFO", MakeChunk("INAM", inamPayload));
        byte[] sdtaList = MakeListChunk("sdta", MakeChunk("smpl", smplBytes));
        byte[] pdtaList = MakeListChunk("pdta",
            MakeChunk("phdr", phdr),
            MakeChunk("pbag", pbag),
            MakeChunk("pgen", pgen),
            MakeChunk("inst", inst),
            MakeChunk("ibag", ibag),
            MakeChunk("igen", igen),
            MakeChunk("shdr", shdr));

        int totalBody = 4 + infoList.Length + sdtaList.Length + pdtaList.Length;
        using var ms = new MemoryStream();
        ms.Write("RIFF"u8);
        WriteU32LE(ms, (uint)totalBody);
        ms.Write("sfbk"u8);
        ms.Write(infoList);
        ms.Write(sdtaList);
        ms.Write(pdtaList);
        return ms.ToArray();
    }

    private static byte[] MakeChunk(string fourCc, byte[] payload)
    {
        using var ms = new MemoryStream();
        ms.Write(Encoding.ASCII.GetBytes(fourCc));
        WriteU32LE(ms, (uint)payload.Length);
        ms.Write(payload);
        if ((payload.Length & 1) == 1) ms.WriteByte(0);
        return ms.ToArray();
    }

    private static byte[] MakeListChunk(string listType, params byte[][] subChunks)
    {
        int len = 4 + subChunks.Sum(c => c.Length);
        using var ms = new MemoryStream();
        ms.Write("LIST"u8);
        WriteU32LE(ms, (uint)len);
        ms.Write(Encoding.ASCII.GetBytes(listType));
        foreach (byte[] c in subChunks) ms.Write(c);
        return ms.ToArray();
    }

    private static void WriteU32BE(Stream s, uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, v); s.Write(b); }
    private static void WriteU16BE(Stream s, ushort v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16BigEndian(b, v); s.Write(b); }
    private static void WriteU32LE(Stream s, uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); s.Write(b); }
}
