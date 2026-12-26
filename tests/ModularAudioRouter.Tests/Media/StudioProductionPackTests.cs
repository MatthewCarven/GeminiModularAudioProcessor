using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;
using ModularAudioRouter.Core.Media;
using ModularAudioRouter.Core.Modules;
using ModularAudioRouter.Core.Serialization;

namespace ModularAudioRouter.Tests.Media;

public sealed class StudioProductionPackTests : IDisposable
{
    private readonly string _tempDir;

    public StudioProductionPackTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"MarStudioPackTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup
        }
    }

    [Fact]
    public void Itu1770LoudnessMeter_GatesSilenceAndMeasuresCalibratedStereoSineAccurately()
    {
        const int sr = 48000;
        var meter = new Itu1770LoudnessMeter(sr);

        // 1.5s of calibrated 1 kHz stereo sine at -20 dBFS peak (amp = 0.1) + trailing digital silence
        float[] tone = GenerateStereoSine(sr, durationSec: 1.5, freqHz: 1000.0, amplitude: 0.1f);
        float[] silence1s = new float[sr * 2];      // 1.0s silence (crosses 3 boundary 400ms blocks)
        float[] silence4s = new float[sr * 2 * 4];  // 4.0s more pure silence (100% gated out!)

        meter.ProcessInterleaved(tone);
        double toneOnlyLufs = meter.ComputeIntegratedLufs();

        meter.ProcessInterleaved(silence1s);
        double after1sSilenceLufs = meter.ComputeIntegratedLufs();

        meter.ProcessInterleaved(silence4s);
        double after5sSilenceLufs = meter.ComputeIntegratedLufs();

        // Transition boundary adds ~0.46 dB per ITU-R BS.1770-4 75% block overlap, then pure silence has 0.000 dB effect!
        Assert.InRange(Math.Abs(after1sSilenceLufs - toneOnlyLufs), 0.0, 0.55);
        Assert.InRange(Math.Abs(after5sSilenceLufs - after1sSilenceLufs), 0.0, 0.001);
        // Stereo 1 kHz sine at amp 0.1 (-20 dBFS peak -> -23 dBFS RMS per ch -> -20 dBFS sum -> ~ -20.0 LUFS)
        Assert.InRange(toneOnlyLufs, -21.5, -18.5);
        Assert.InRange(meter.TruePeakDb, -20.5, -19.5);
    }

    [Fact]
    public void LufsMasterProcessor_TwoPassNormalizesQuietAndHotSignalsAndEnforcesTruePeakCeiling()
    {
        const int sr = 48000;
        string rawQuietPath = Path.Combine(_tempDir, "quiet.f32");
        float[] quiet = GenerateStereoSine(sr, durationSec: 1.2, freqHz: 440.0, amplitude: 0.05f); // ~ -26 LUFS
        File.WriteAllBytes(rawQuietPath, MemoryMarshal.AsBytes(quiet.AsSpan()).ToArray());

        var collected = new List<float>(quiet.Length);
        LoudnessMeasurement boostRes = LufsMasterProcessor.NormalizeAndLimitRawPcmFile(
            rawQuietPath,
            sr,
            LufsNormalizationOptions.FromPreset(LufsTargetPreset.StreamingMinus14),
            chunk => collected.AddRange(chunk.ToArray()));

        Assert.Equal(quiet.Length, collected.Count);
        Assert.True(boostRes.AppliedGainDb > 8.0, $"Expected positive boost, got {boostRes.AppliedGainDb:0.2} dB");
        Assert.InRange(boostRes.FinalLufs, -14.6, -13.4);
        Assert.True(boostRes.FinalTruePeakDb <= -0.90, $"True peak exceeded ceiling: {boostRes.FinalTruePeakDb:0.2} dBTP");

        // Now test a hot signal (-6 dBFS peak -> ~ -6 LUFS) attenuated & limited to -16 LUFS / -1.0 dBTP
        string rawHotPath = Path.Combine(_tempDir, "hot.f32");
        float[] hot = GenerateStereoSine(sr, durationSec: 1.2, freqHz: 880.0, amplitude: 0.95f);
        File.WriteAllBytes(rawHotPath, MemoryMarshal.AsBytes(hot.AsSpan()).ToArray());

        int outFloatCount = 0;
        LoudnessMeasurement cutRes = LufsMasterProcessor.NormalizeAndLimitRawPcmFile(
            rawHotPath,
            sr,
            LufsNormalizationOptions.FromPreset(LufsTargetPreset.PodcastMinus16),
            chunk => outFloatCount += chunk.Length);

        Assert.Equal(hot.Length, outFloatCount);
        Assert.True(cutRes.AppliedGainDb < -5.0, $"Expected attenuation, got {cutRes.AppliedGainDb:0.2} dB");
        Assert.InRange(cutRes.FinalLufs, -16.6, -15.4);
        Assert.True(cutRes.FinalTruePeakDb <= -0.90);
    }

    [Fact]
    public void OfflineRenderer_AutoLufsTargetMastering_HitsMinus14LufsAndTruePeakCeiling()
    {
        ModuleRegistry reg = DefaultModuleRegistry.Create();
        using var graph = new PatchGraph();

        PatchNode osc = graph.AddNode(reg.Create("oscillator", graph.AllocateNodeId()), Vector2.Zero);
        osc.Module.SetParameter(OscillatorModule.ParamWaveform, 0f); // Sine
        osc.Module.SetParameter(OscillatorModule.ParamFreqHz, 440f);
        osc.Module.SetParameter(OscillatorModule.ParamLevel, 0.08f); // Quiet source (~ -25 LUFS)

        PatchNode dw = graph.AddNode(reg.Create("disk_writer", graph.AllocateNodeId()), new Vector2(300f, 0f));
        graph.AddCable(osc.Id, OscillatorModule.OutAudio, dw.Id, DiskWriterModule.InAudio);

        string outWav = Path.Combine(_tempDir, "mastered_minus14.wav");
        var req = new OfflineRenderRequest(
            PatchJson: PatchSerializer.Serialize(graph, 48000, 256),
            TargetDiskWriterNodeId: dw.Id,
            OutputPath: outWav,
            Format: OutputAudioFormat.Wav24,
            SampleRate: 48000,
            BlockSize: 256,
            DurationMode: OfflineDurationMode.FixedDuration,
            FixedDurationSeconds: 1.5,
            LufsNormalization: LufsNormalizationOptions.FromPreset(LufsTargetPreset.StreamingMinus14));

        OfflineRenderResult res = OfflineRenderer.Render(req, reg);
        Assert.True(res.Succeeded, res.ErrorMessage);
        Assert.True(File.Exists(outWav));
        Assert.NotNull(res.Loudness);
        Assert.InRange(res.Loudness!.FinalLufs, -14.7, -13.3);
        Assert.True(res.Loudness.FinalTruePeakDb <= -0.90);
    }

    [Fact]
    public void OfflineRenderer_LosslessVideoAudioRemux_PreservesVideoStreamAndMuxesMasteredAudio()
    {
        string srcVideo = Path.Combine(_tempDir, "source_clip.mp4");
        GenerateTestMp4(srcVideo, durationSec: 1.2, audioFreqHz: 440);

        MediaProbeResult srcProbe = FfmpegMediaProbe.Probe(srcVideo);
        Assert.True(srcProbe.HasVideoStream);
        Assert.Single(srcProbe.AudioStreams);

        ModuleRegistry reg = DefaultModuleRegistry.Create();
        using var graph = new PatchGraph();

        PatchNode frNode = graph.AddNode(reg.Create("file_reader", graph.AllocateNodeId()), Vector2.Zero);
        var fr = (FileReaderModule)frNode.Module;
        Assert.True(fr.LoadFile(srcVideo, autoPlay: false));
        Assert.True(fr.ProbeResult?.HasVideoStream);

        PatchNode gain = graph.AddNode(reg.Create("gain_pan", graph.AllocateNodeId()), new Vector2(280f, 0f));
        gain.Module.SetParameter(GainPanModule.ParamGainDb, -6.0f);

        PatchNode dw = graph.AddNode(reg.Create("disk_writer", graph.AllocateNodeId()), new Vector2(560f, 0f));
        graph.AddCable(frNode.Id, FileReaderModule.OutAudio, gain.Id, GainPanModule.InAudio);
        graph.AddCable(gain.Id, GainPanModule.OutAudio, dw.Id, DiskWriterModule.InAudio);

        string outVideo = Path.Combine(_tempDir, "cleaned_clip.mp4");
        var req = new OfflineRenderRequest(
            PatchJson: PatchSerializer.Serialize(graph, 48000, 256),
            TargetDiskWriterNodeId: dw.Id,
            OutputPath: outVideo,
            Format: OutputAudioFormat.M4aAac,
            SampleRate: 48000,
            BlockSize: 256,
            BitrateKbps: 192,
            DurationMode: OfflineDurationMode.AutoUntilFilesEndPlusTail,
            TailSeconds: 0.0,
            LufsNormalization: LufsNormalizationOptions.FromPreset(LufsTargetPreset.PodcastMinus16),
            RemuxIntoSourceVideo: true);

        OfflineRenderResult res = OfflineRenderer.Render(req, reg);
        Assert.True(res.Succeeded, res.ErrorMessage);
        Assert.True(res.VideoRemuxed);
        Assert.True(File.Exists(outVideo));
        Assert.NotNull(res.Loudness);
        Assert.InRange(res.Loudness!.FinalLufs, -16.8, -15.2);

        // Probe the remuxed MP4: video stream must be intact alongside newly processed audio!
        MediaProbeResult outProbe = FfmpegMediaProbe.Probe(outVideo);
        Assert.True(outProbe.HasVideoStream);
        Assert.Single(outProbe.AudioStreams);
        Assert.Equal("aac", outProbe.AudioStreams[0].CodecName);
    }

    [Fact]
    public void BatchFolderRenderer_RemuxesVideosLosslesslyAndEncodesAudioFilesInSameFolder()
    {
        string inDir = Path.Combine(_tempDir, "batch_in");
        string outDir = Path.Combine(_tempDir, "batch_out");
        Directory.CreateDirectory(inDir);

        string mp4File = Path.Combine(inDir, "video_take.mp4");
        string wavFile = Path.Combine(inDir, "voice_only.wav");
        GenerateTestMp4(mp4File, durationSec: 1.0, audioFreqHz: 520);
        GenerateTestWav(wavFile, durationSec: 1.0, audioFreqHz: 330);

        ModuleRegistry reg = DefaultModuleRegistry.Create();
        using var graph = new PatchGraph();
        PatchNode fr = graph.AddNode(reg.Create("file_reader", graph.AllocateNodeId()), Vector2.Zero);
        PatchNode dw = graph.AddNode(reg.Create("disk_writer", graph.AllocateNodeId()), new Vector2(300f, 0f));
        graph.AddCable(fr.Id, FileReaderModule.OutAudio, dw.Id, DiskWriterModule.InAudio);

        var req = new BatchFolderRenderRequest(
            PatchJson: PatchSerializer.Serialize(graph, 48000, 256),
            InputDirectory: inDir,
            OutputDirectory: outDir,
            OutputFormat: OutputAudioFormat.Flac,
            SampleRate: 48000,
            BlockSize: 256,
            TailSeconds: 0.2,
            IncludeSubdirectories: false,
            RemuxVideoFiles: true,
            LufsNormalization: LufsNormalizationOptions.FromPreset(LufsTargetPreset.StreamingMinus14));

        BatchFolderRenderResult res = BatchFolderRenderer.RenderFolder(req, reg);
        Assert.Equal(2, res.TotalFiles);
        Assert.Equal(2, res.SucceededCount);
        Assert.Equal(0, res.FailedCount);
        Assert.Equal(1, res.VideoRemuxedCount);

        string outMp4 = Path.Combine(outDir, "video_take.mp4");
        string outFlac = Path.Combine(outDir, "voice_only.flac");
        Assert.True(File.Exists(outMp4));
        Assert.True(File.Exists(outFlac));

        MediaProbeResult mp4Probe = FfmpegMediaProbe.Probe(outMp4);
        Assert.True(mp4Probe.HasVideoStream);
        Assert.Single(mp4Probe.AudioStreams);
    }

    [Fact]
    public void StemWriterModule_OfflineExportsSampleLockedSynchronizedStemsAndRoundTripsState()
    {
        ModuleRegistry reg = DefaultModuleRegistry.Create();
        using var graph = new PatchGraph();

        PatchNode osc1 = graph.AddNode(reg.Create("oscillator", graph.AllocateNodeId()), new Vector2(0f, 0f));
        osc1.Module.SetParameter(OscillatorModule.ParamFreqHz, 220f);
        osc1.Module.SetParameter(OscillatorModule.ParamLevel, 0.35f);

        PatchNode osc2 = graph.AddNode(reg.Create("oscillator", graph.AllocateNodeId()), new Vector2(0f, 200f));
        osc2.Module.SetParameter(OscillatorModule.ParamFreqHz, 440f);
        osc2.Module.SetParameter(OscillatorModule.ParamLevel, 0.25f);

        PatchNode osc3 = graph.AddNode(reg.Create("oscillator", graph.AllocateNodeId()), new Vector2(0f, 400f));
        osc3.Module.SetParameter(OscillatorModule.ParamFreqHz, 660f);
        osc3.Module.SetParameter(OscillatorModule.ParamLevel, 0.15f);

        PatchNode swNode = graph.AddNode(reg.Create("stem_writer", graph.AllocateNodeId()), new Vector2(360f, 120f));
        var sw = (StemWriterModule)swNode.Module;
        sw.OutputDirectory = Path.Combine(_tempDir, "stems_out");
        sw.SessionPrefix = "jam";
        sw.Format = OutputAudioFormat.Wav24;
        sw.AppendTimestamp = false;
        sw.OnlyConnectedStems = true;
        sw.SetStemName(0, "Lead Vocals");
        sw.SetStemName(1, "Synth Pad");
        sw.SetStemName(2, "Bass Sub");

        // Wire only 3 of the 6 stems (stems 4..6 stay unconnected and should be skipped cleanly!)
        graph.AddCable(osc1.Id, OscillatorModule.OutAudio, swNode.Id, 0);
        graph.AddCable(osc2.Id, OscillatorModule.OutAudio, swNode.Id, 1);
        graph.AddCable(osc3.Id, OscillatorModule.OutAudio, swNode.Id, 2);

        // Verify SubPatchBuilder safely excludes StemWriterModule
        Assert.False(SubPatchBuilder.IsEligibleForSubPatch(sw));

        // Verify JSON custom state round-trip
        string patchJson = PatchSerializer.Serialize(graph, 48000, 256);
        using PatchGraph reloaded = PatchSerializer.Deserialize(patchJson, reg, out _, out _);
        var reloadedSw = (StemWriterModule)reloaded.Nodes.Single(n => n.Module is StemWriterModule).Module;
        Assert.Equal("jam", reloadedSw.SessionPrefix);
        Assert.Equal("Lead Vocals", reloadedSw.GetStemName(0));
        Assert.Equal("Synth Pad", reloadedSw.GetStemName(1));
        Assert.Equal("Bass Sub", reloadedSw.GetStemName(2));

        // Export offline stems with two-pass Auto-LUFS mastering!
        var req = new OfflineRenderRequest(
            PatchJson: patchJson,
            TargetDiskWriterNodeId: swNode.Id,
            OutputPath: sw.OutputDirectory,
            Format: OutputAudioFormat.Wav24,
            SampleRate: 48000,
            BlockSize: 256,
            DurationMode: OfflineDurationMode.FixedDuration,
            FixedDurationSeconds: 1.0,
            AppendTimestamp: false,
            LufsNormalization: LufsNormalizationOptions.FromPreset(LufsTargetPreset.StreamingMinus14),
            RenderMultiTrackStems: true,
            StemOutputDirectory: sw.OutputDirectory,
            StemSessionPrefix: "jam");

        OfflineRenderResult res = OfflineRenderer.Render(req, reg);
        Assert.True(res.Succeeded, res.ErrorMessage);
        Assert.NotNull(res.OutputPaths);
        Assert.Equal(3, res.OutputPaths!.Count);

        long expectedLen = new FileInfo(res.OutputPaths[0]).Length;
        Assert.True(expectedLen > 40_000);
        foreach (string path in res.OutputPaths)
        {
            Assert.True(File.Exists(path));
            // Sample-locked: all 3 PCM WAV stems must have the EXACT same byte length!
            Assert.Equal(expectedLen, new FileInfo(path).Length);
        }

        Assert.Contains(res.OutputPaths, p => Path.GetFileName(p) == "jam_01_Lead_Vocals.wav");
        Assert.Contains(res.OutputPaths, p => Path.GetFileName(p) == "jam_02_Synth_Pad.wav");
        Assert.Contains(res.OutputPaths, p => Path.GetFileName(p) == "jam_03_Bass_Sub.wav");
    }

    [Fact]
    public void OfflineRenderer_RenderAllDiskWritersMultiTrack_ExportsSynchronizedFiles()
    {
        ModuleRegistry reg = DefaultModuleRegistry.Create();
        using var graph = new PatchGraph();

        PatchNode osc = graph.AddNode(reg.Create("oscillator", graph.AllocateNodeId()), Vector2.Zero);
        osc.Module.SetParameter(OscillatorModule.ParamLevel, 0.4f);

        PatchNode rev = graph.AddNode(reg.Create("reverb", graph.AllocateNodeId()), new Vector2(260f, 150f));
        PatchNode dwDry = graph.AddNode(reg.Create("disk_writer", graph.AllocateNodeId()), new Vector2(540f, 0f));
        dwDry.CustomLabel = "Dry_Osc";
        PatchNode dwWet = graph.AddNode(reg.Create("disk_writer", graph.AllocateNodeId()), new Vector2(540f, 200f));
        dwWet.CustomLabel = "Wet_Reverb";

        graph.AddCable(osc.Id, OscillatorModule.OutAudio, dwDry.Id, DiskWriterModule.InAudio);
        graph.AddCable(osc.Id, OscillatorModule.OutAudio, rev.Id, ReverbModule.InAudio);
        graph.AddCable(rev.Id, ReverbModule.OutAudio, dwWet.Id, DiskWriterModule.InAudio);

        string stemDir = Path.Combine(_tempDir, "multi_dw");
        var req = new OfflineRenderRequest(
            PatchJson: PatchSerializer.Serialize(graph, 48000, 256),
            TargetDiskWriterNodeId: 0,
            OutputPath: Path.Combine(stemDir, "take.wav"),
            Format: OutputAudioFormat.Wav24,
            SampleRate: 48000,
            BlockSize: 256,
            DurationMode: OfflineDurationMode.FixedDuration,
            FixedDurationSeconds: 0.75,
            AppendTimestamp: false,
            RenderMultiTrackStems: true,
            StemOutputDirectory: stemDir,
            StemSessionPrefix: "take");

        OfflineRenderResult res = OfflineRenderer.Render(req, reg);
        Assert.True(res.Succeeded, res.ErrorMessage);
        Assert.NotNull(res.OutputPaths);
        Assert.Equal(2, res.OutputPaths!.Count);
        Assert.Equal(new FileInfo(res.OutputPaths[0]).Length, new FileInfo(res.OutputPaths[1]).Length);
    }

    private static float[] GenerateStereoSine(int sampleRate, double durationSec, double freqHz, float amplitude)
    {
        int frames = (int)Math.Round(sampleRate * durationSec);
        float[] buf = new float[frames * 2];
        double omega = 2.0 * Math.PI * freqHz / sampleRate;
        for (int i = 0; i < frames; i++)
        {
            float s = (float)(Math.Sin(i * omega) * amplitude);
            buf[i * 2] = s;
            buf[i * 2 + 1] = s;
        }
        return buf;
    }

    private static void GenerateTestMp4(string outPath, double durationSec, int audioFreqHz)
    {
        string ffmpeg = FfmpegLocator.ResolveFfmpegExecutable();
        using var proc = new Process();
        proc.StartInfo = new ProcessStartInfo
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        var a = proc.StartInfo.ArgumentList;
        a.Add("-nostdin");
        a.Add("-y");
        a.Add("-v"); a.Add("error");
        a.Add("-f"); a.Add("lavfi"); a.Add("-i"); a.Add($"testsrc=duration={durationSec:0.##}:size=160x120:rate=15");
        a.Add("-f"); a.Add("lavfi"); a.Add("-i"); a.Add($"sine=frequency={audioFreqHz}:sample_rate=48000:duration={durationSec:0.##}");
        a.Add("-c:v"); a.Add("mpeg4");
        a.Add("-c:a"); a.Add("aac");
        a.Add("-b:a"); a.Add("128k");
        a.Add("-shortest");
        a.Add(outPath);

        proc.Start();
        string err = proc.StandardError.ReadToEnd();
        proc.WaitForExit(15_000);
        Assert.True(proc.ExitCode == 0, $"Failed to create test MP4: {err}");
    }

    private static void GenerateTestWav(string outPath, double durationSec, int audioFreqHz)
    {
        string ffmpeg = FfmpegLocator.ResolveFfmpegExecutable();
        using var proc = new Process();
        proc.StartInfo = new ProcessStartInfo
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        var a = proc.StartInfo.ArgumentList;
        a.Add("-nostdin");
        a.Add("-y");
        a.Add("-v"); a.Add("error");
        a.Add("-f"); a.Add("lavfi"); a.Add("-i"); a.Add($"sine=frequency={audioFreqHz}:sample_rate=48000:duration={durationSec:0.##}");
        a.Add("-ac"); a.Add("2");
        a.Add("-c:a"); a.Add("pcm_s16le");
        a.Add(outPath);

        proc.Start();
        string err = proc.StandardError.ReadToEnd();
        proc.WaitForExit(15_000);
        Assert.True(proc.ExitCode == 0, $"Failed to create test WAV: {err}");
    }
}
