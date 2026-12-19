using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;
using ModularAudioRouter.Core.Media;

namespace ModularAudioRouter.Core.Modules;

public enum SliceDetectionMode
{
    AutoTransients = 0,
    Equal8Grid = 1,
}

public readonly record struct SampleSliceRegion(int StartFrame, int EndFrame);

/// <summary>
/// MPC-Style Transient Slicer &amp; 8-Pad Stereo Sampler.
/// Load any audio/video file via FFmpeg, record a live take from Audio In (Mic/Synth/Looper), or use the
/// built-in procedural 8-hit demo kit; automatically chops transients into 8 slices playable via UI pads,
/// CV Trigger + Slice Select CV, Pitch CV (1V/Oct), or dedicated Pad 1-4 triggers, with Reverse &amp; Choke modes.
/// Zero allocations on the real-time audio thread.
/// </summary>
public sealed class SliceSamplerModule : ModuleBase
{
    public const int PadCount = 8;
    public const int WaveformBins = 96;
    private const double MaxBufferSeconds = 12.0;

    public const int InAudioRec = 0;
    public const int InTrigger = 1;
    public const int InSliceSelectCv = 2;
    public const int InPitchCv = 3;
    public const int InPad1Trig = 4;
    public const int InPad2Trig = 5;
    public const int InPad3Trig = 6;
    public const int InPad4Trig = 7;

    public const int OutAudio = 0;
    public const int OutGateCv = 1;

    public const int ParamPitchSemi = 0;
    public const int ParamReverse = 1;
    public const int ParamChoke = 2;
    public const int ParamSliceMode = 3;
    public const int ParamSensitivity = 4;
    public const int ParamAttackMs = 5;
    public const int ParamDecayMs = 6;
    public const int ParamGainDb = 7;

    public static readonly string[] SliceModeLabels =
    [
        "Auto Transients",
        "Equal 8-Grid",
    ];

    private sealed class SampleBankSnapshot
    {
        public readonly float[] Left;
        public readonly float[] Right;
        public readonly int LengthFrames;
        public readonly string Label;
        public readonly float[] Waveform96;

        public SampleBankSnapshot(float[] left, float[] right, int lengthFrames, string label, float[] waveform96)
        {
            Left = left;
            Right = right;
            LengthFrames = lengthFrames;
            Label = label;
            Waveform96 = waveform96;
        }
    }

    private struct PadVoice
    {
        public bool Active;
        public bool Choking;
        public int PadIndex;
        public double ReadPos;
        public int SliceStart;
        public int SliceEnd;
        public float Rate;
        public bool Reverse;
        public float Env;
        public float ChokeGain;
        public float Velocity;
        public int ElapsedSamples;
    }

    private SampleBankSnapshot _bank;
    private SampleSliceRegion[] _slices = new SampleSliceRegion[PadCount];
    private readonly PadVoice[] _voices = new PadVoice[PadCount];
    private int _nextVoiceSlot;

    // Live recording buffer (allocated in Prepare, zero-alloc while recording!)
    private float[] _recL = [];
    private float[] _recR = [];
    private int _recWriteFrames;
    private volatile bool _isRecording;
    private int _recCommitPending;

    // Thread-safe UI pad trigger queue bitmask (bits 0..7)
    private int _pendingUiPadMask;
    private readonly float[] _livePadFlash = new float[PadCount];
    private int _liveActivePad = -1;
    private float _livePlayheadNorm = -1f;
    private string _sourceFilePath = string.Empty;
    private string? _statusError;

    private bool _prevMainTrig;
    private readonly bool[] _prevPadTrig = new bool[4];
    private ParameterSmoother _gainSmoother;

    public override string TypeId => "slice_sampler";
    public override string DisplayName => "8-Pad Slice Sampler";
    public override ModuleCategory Category => ModuleCategory.Input;

    public bool IsRecording => _isRecording;
    public string SampleLabel => Volatile.Read(ref _bank).Label;
    public int SampleLengthFrames => Volatile.Read(ref _bank).LengthFrames;
    public double SampleDurationSeconds => (double)SampleLengthFrames / Math.Max(8000, SampleRate);
    public string SourceFilePath => _sourceFilePath;
    public string? StatusError => Volatile.Read(ref _statusError);
    public int LiveActivePad => Volatile.Read(ref _liveActivePad);
    public float LivePlayheadNorm => Volatile.Read(ref _livePlayheadNorm);
    public float GetPadFlash(int pad) => (uint)pad < PadCount ? Volatile.Read(ref _livePadFlash[pad]) : 0f;

    public SliceSamplerModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InAudioRec, "Audio In (Rec)", PortKind.Audio, PortDirection.Input, "Live audio source to record & chop (Mic, Synth, Looper, or Deck)"),
                new PortDescriptor(InTrigger, "Trigger In", PortKind.Cv, PortDirection.Input, "Rising trigger plays slice chosen by Slice Select CV"),
                new PortDescriptor(InSliceSelectCv, "Slice Select CV", PortKind.Cv, PortDirection.Input, "0..1 CV chooses Pad 1..8 when Trigger In fires"),
                new PortDescriptor(InPitchCv, "Pitch CV (1V/Oct)", PortKind.Cv, PortDirection.Input, "Modulates pad playback pitch (1V = +12 semitones)"),
                new PortDescriptor(InPad1Trig, "Pad 1 Trig", PortKind.Cv, PortDirection.Input, "Dedicated rising trigger for Pad 1"),
                new PortDescriptor(InPad2Trig, "Pad 2 Trig", PortKind.Cv, PortDirection.Input, "Dedicated rising trigger for Pad 2"),
                new PortDescriptor(InPad3Trig, "Pad 3 Trig", PortKind.Cv, PortDirection.Input, "Dedicated rising trigger for Pad 3"),
                new PortDescriptor(InPad4Trig, "Pad 4 Trig", PortKind.Cv, PortDirection.Input, "Dedicated rising trigger for Pad 4"),
            ],
            [
                new PortDescriptor(OutAudio, "Sampler Out", PortKind.Audio, PortDirection.Output, "Stereo polyphonic / choke sliced pad audio"),
                new PortDescriptor(OutGateCv, "Pad Gate CV", PortKind.Cv, PortDirection.Output, "1.0 while any pad voice is sounding"),
            ],
            [
                new ParameterDescriptor(ParamPitchSemi, "pitch_semi", "Pitch", -24f, 24f, 0f, "st"),
                new ParameterDescriptor(ParamReverse, "reverse", "Reverse Chops", 0f, 1f, 0f, "", ParameterScale.Bool),
                new ParameterDescriptor(ParamChoke, "choke", "Mono Choke", 0f, 1f, 1f, "", ParameterScale.Bool),
                new ParameterDescriptor(ParamSliceMode, "slice_mode", "Slice Mode", 0f, 1f, 0f, "", ParameterScale.Enum, SliceModeLabels),
                new ParameterDescriptor(ParamSensitivity, "sensitivity", "Transient Sens", 0f, 1f, 0.55f),
                new ParameterDescriptor(ParamAttackMs, "attack_ms", "Pad Attack", 0f, 120f, 2f, "ms"),
                new ParameterDescriptor(ParamDecayMs, "decay_ms", "Pad Decay", 40f, 3000f, 1200f, "ms", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamGainDb, "gain_db", "Output Gain", -24f, 12f, 0f, "dB"),
            ])
    {
        _bank = BuildDemoBreakbeatBank(SampleRate);
        RecomputeSlices();
        Prepare(SampleRate, BlockSize);
        Reset();
    }

    public void TriggerPadFromUi(int padIndex)
    {
        if ((uint)padIndex < PadCount)
        {
            Interlocked.Or(ref _pendingUiPadMask, 1 << padIndex);
        }
    }

    public void CopyWaveformAndSlices(Span<float> waveformOut, Span<float> sliceNormStarts)
    {
        SampleBankSnapshot bank = Volatile.Read(ref _bank);
        int n = Math.Min(waveformOut.Length, WaveformBins);
        for (int i = 0; i < n; i++) waveformOut[i] = bank.Waveform96[i];

        SampleSliceRegion[] slices = Volatile.Read(ref _slices);
        float invLen = bank.LengthFrames > 0 ? 1f / bank.LengthFrames : 0f;
        int m = Math.Min(sliceNormStarts.Length, PadCount);
        for (int s = 0; s < m; s++)
        {
            sliceNormStarts[s] = slices[s].StartFrame * invLen;
        }
    }

    public SampleSliceRegion[] GetSlicesSnapshot() => (SampleSliceRegion[])Volatile.Read(ref _slices).Clone();

    public void StartLiveRecording()
    {
        _recWriteFrames = 0;
        _isRecording = true;
        Volatile.Write(ref _statusError, null);
    }

    public void StopLiveRecording()
    {
        if (!_isRecording) return;
        _isRecording = false;
        Interlocked.Exchange(ref _recCommitPending, 1);
    }

    public void LoadBuiltInDemoKit()
    {
        _sourceFilePath = string.Empty;
        Volatile.Write(ref _statusError, null);
        Volatile.Write(ref _bank, BuildDemoBreakbeatBank(SampleRate));
        RecomputeSlices();
    }

    public void LoadSampleBuffer(string label, ReadOnlySpan<float> left, ReadOnlySpan<float> right)
    {
        int len = Math.Min(left.Length, right.Length);
        if (len <= 0) return;
        float[] lCopy = left.Slice(0, len).ToArray();
        float[] rCopy = right.Slice(0, len).ToArray();
        Volatile.Write(ref _bank, new SampleBankSnapshot(lCopy, rCopy, len, label, BuildWaveform96(lCopy, rCopy, len)));
        RecomputeSlices();
    }

    public void LoadFileAsync(string filePath, Action<bool, string>? onCompleted = null)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            onCompleted?.Invoke(false, "File not found.");
            return;
        }

        _sourceFilePath = filePath;
        int sr = SampleRate;
        int maxFrames = (int)(sr * MaxBufferSeconds);

        Task.Run(() =>
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = FfmpegLocator.ResolveFfmpegExecutable(),
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                };
                psi.ArgumentList.Add("-nostdin");
                psi.ArgumentList.Add("-hide_banner");
                psi.ArgumentList.Add("-loglevel");
                psi.ArgumentList.Add("error");
                psi.ArgumentList.Add("-i");
                psi.ArgumentList.Add(filePath);
                psi.ArgumentList.Add("-vn");
                psi.ArgumentList.Add("-sn");
                psi.ArgumentList.Add("-dn");
                psi.ArgumentList.Add("-t");
                psi.ArgumentList.Add("12");
                psi.ArgumentList.Add("-ac");
                psi.ArgumentList.Add("2");
                psi.ArgumentList.Add("-ar");
                psi.ArgumentList.Add(sr.ToString());
                psi.ArgumentList.Add("-f");
                psi.ArgumentList.Add("f32le");
                psi.ArgumentList.Add("pipe:1");

                using System.Diagnostics.Process? proc = System.Diagnostics.Process.Start(psi);
                if (proc is null)
                {
                    Volatile.Write(ref _statusError, "Could not start FFmpeg.");
                    onCompleted?.Invoke(false, "Could not start FFmpeg.");
                    return;
                }

                var leftList = new List<float>(sr * 4);
                var rightList = new List<float>(sr * 4);
                byte[] buf = new byte[16384];
                Stream stdout = proc.StandardOutput.BaseStream;
                int read;
                while ((read = stdout.Read(buf, 0, buf.Length)) > 0 && leftList.Count < maxFrames)
                {
                    int aligned = read - (read % 8);
                    ReadOnlySpan<float> floats = MemoryMarshal.Cast<byte, float>(buf.AsSpan(0, aligned));
                    int frames = floats.Length / 2;
                    for (int f = 0; f < frames && leftList.Count < maxFrames; f++)
                    {
                        leftList.Add(floats[f * 2]);
                        rightList.Add(floats[f * 2 + 1]);
                    }
                }
                proc.WaitForExit(2000);

                if (leftList.Count < 128)
                {
                    Volatile.Write(ref _statusError, "Decoded audio was empty.");
                    onCompleted?.Invoke(false, "Decoded audio was empty.");
                    return;
                }

                float[] lArr = leftList.ToArray();
                float[] rArr = rightList.ToArray();
                string title = Path.GetFileNameWithoutExtension(filePath);
                Volatile.Write(ref _bank, new SampleBankSnapshot(lArr, rArr, lArr.Length, title, BuildWaveform96(lArr, rArr, lArr.Length)));
                Volatile.Write(ref _statusError, null);
                RecomputeSlices();
                onCompleted?.Invoke(true, $"Loaded & sliced {title} ({lArr.Length / (double)sr:0.1}s)");
            }
            catch (Exception ex)
            {
                Volatile.Write(ref _statusError, ex.Message);
                onCompleted?.Invoke(false, ex.Message);
            }
        });
    }

    public void RecomputeSlices()
    {
        SampleBankSnapshot bank = Volatile.Read(ref _bank);
        int total = bank.LengthFrames;
        var regions = new SampleSliceRegion[PadCount];
        if (total < PadCount * 16)
        {
            for (int i = 0; i < PadCount; i++) regions[i] = new SampleSliceRegion(0, Math.Max(1, total));
            Volatile.Write(ref _slices, regions);
            return;
        }

        var mode = (SliceDetectionMode)Math.Clamp((int)MathF.Round(GetParameter(ParamSliceMode)), 0, 1);
        if (mode == SliceDetectionMode.Equal8Grid)
        {
            BuildEqualSlices(total, regions);
            Volatile.Write(ref _slices, regions);
            return;
        }

        // Auto Transient Slicer via short-window RMS onset flux (10 ms blocks)
        int hop = Math.Max(64, SampleRate / 100);
        int numBlocks = total / hop;
        if (numBlocks < PadCount * 2)
        {
            BuildEqualSlices(total, regions);
            Volatile.Write(ref _slices, regions);
            return;
        }

        float[] rms = new float[numBlocks];
        for (int b = 0; b < numBlocks; b++)
        {
            int start = b * hop;
            float sumSq = 0f;
            for (int i = 0; i < hop; i++)
            {
                float m = 0.5f * (bank.Left[start + i] + bank.Right[start + i]);
                sumSq += m * m;
            }
            rms[b] = MathF.Sqrt(sumSq / hop);
        }

        float sens = Math.Clamp(GetParameter(ParamSensitivity), 0f, 1f);
        float[] flux = new float[numBlocks];
        float maxFlux = 1e-5f;
        for (int b = 1; b < numBlocks; b++)
        {
            float d = rms[b] - rms[b - 1] * 0.85f;
            flux[b] = d > 0f ? d : 0f;
            if (flux[b] > maxFlux) maxFlux = flux[b];
        }

        // Threshold scales inversely with sensitivity; minimum spacing ~75 ms
        float thresh = maxFlux * (0.45f - sens * 0.36f);
        int minSpacingBlocks = Math.Max(3, (int)(0.075 * SampleRate / hop));

        var candidates = new List<(int Frame, float Score)>();
        for (int b = 2; b < numBlocks - 2; b++)
        {
            if (flux[b] >= thresh && flux[b] >= flux[b - 1] && flux[b] >= flux[b + 1])
            {
                candidates.Add((b * hop, flux[b]));
            }
        }

        // Greedy non-maximum suppression to pick strongest well-spaced transient onsets
        candidates.Sort((a, b) => b.Score.CompareTo(a.Score));
        var chosenStarts = new List<int>(PadCount) { 0 };
        int minSpacingFrames = minSpacingBlocks * hop;

        foreach ((int frame, _) in candidates)
        {
            if (chosenStarts.Count >= PadCount) break;
            bool tooClose = false;
            for (int i = 0; i < chosenStarts.Count; i++)
            {
                if (Math.Abs(chosenStarts[i] - frame) < minSpacingFrames)
                {
                    tooClose = true;
                    break;
                }
            }
            if (!tooClose) chosenStarts.Add(frame);
        }

        // Backfill evenly inside largest gaps if fewer than 8 strong transients exist
        chosenStarts.Sort();
        while (chosenStarts.Count < PadCount)
        {
            int bestGapIdx = 0;
            int bestGapLen = -1;
            for (int i = 0; i < chosenStarts.Count; i++)
            {
                int a = chosenStarts[i];
                int b = i + 1 < chosenStarts.Count ? chosenStarts[i + 1] : total;
                if (b - a > bestGapLen)
                {
                    bestGapLen = b - a;
                    bestGapIdx = i;
                }
            }
            int gStart = chosenStarts[bestGapIdx];
            int gEnd = bestGapIdx + 1 < chosenStarts.Count ? chosenStarts[bestGapIdx + 1] : total;
            chosenStarts.Add(gStart + (gEnd - gStart) / 2);
            chosenStarts.Sort();
        }

        for (int i = 0; i < PadCount; i++)
        {
            int start = chosenStarts[i];
            int end = i + 1 < PadCount ? chosenStarts[i + 1] : total;
            regions[i] = new SampleSliceRegion(start, Math.Max(start + 64, end));
        }

        Volatile.Write(ref _slices, regions);
    }

    private static void BuildEqualSlices(int total, SampleSliceRegion[] regions)
    {
        for (int i = 0; i < PadCount; i++)
        {
            int s = (int)((long)i * total / PadCount);
            int e = (int)((long)(i + 1) * total / PadCount);
            regions[i] = new SampleSliceRegion(s, Math.Max(s + 64, e));
        }
    }

    protected override void OnParameterChanged(int paramIndex, float value)
    {
        if (paramIndex is ParamSliceMode or ParamSensitivity)
        {
            RecomputeSlices();
        }
    }

    public override void Prepare(int sampleRate, int blockSize)
    {
        base.Prepare(sampleRate, blockSize);
        _gainSmoother.Prepare(sampleRate, 8f);
        int recCap = (int)(sampleRate * MaxBufferSeconds);
        if (_recL.Length != recCap)
        {
            _recL = new float[recCap];
            _recR = new float[recCap];
        }
    }

    public override void Reset()
    {
        base.Reset();
        Array.Clear(_voices);
        _prevMainTrig = false;
        Array.Clear(_prevPadTrig);
        _gainSmoother.Reset(AudioConstants.DbToLinear(GetParameter(ParamGainDb)));
        for (int p = 0; p < PadCount; p++) Volatile.Write(ref _livePadFlash[p], 0f);
        Volatile.Write(ref _liveActivePad, -1);
        Volatile.Write(ref _livePlayheadNorm, -1f);
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer audioOut = ctx.GetAudioOut(OutAudio);
        CvBuffer gateOut = ctx.GetCvOut(OutGateCv);
        audioOut.Clear();

        // Live take recording into pre-allocated buffer (zero allocations!)
        if (_isRecording && ctx.IsInputConnected(InAudioRec))
        {
            AudioBuffer recIn = ctx.GetAudioIn(InAudioRec);
            int rem = _recL.Length - _recWriteFrames;
            int toCopy = Math.Min(ctx.BlockSize, rem);
            if (toCopy > 0)
            {
                Array.Copy(recIn.Left, 0, _recL, _recWriteFrames, toCopy);
                Array.Copy(recIn.Right, 0, _recR, _recWriteFrames, toCopy);
                _recWriteFrames += toCopy;
            }
            if (_recWriteFrames >= _recL.Length)
            {
                _isRecording = false;
                Interlocked.Exchange(ref _recCommitPending, 1);
            }
        }

        // Offload newly recorded buffer snapshot commit onto ThreadPool (never allocates on audio thread!)
        if (Interlocked.Exchange(ref _recCommitPending, 0) != 0 && _recWriteFrames > 256)
        {
            int len = _recWriteFrames;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                float[] lCopy = new float[len];
                float[] rCopy = new float[len];
                Array.Copy(_recL, lCopy, len);
                Array.Copy(_recR, rCopy, len);
                Volatile.Write(ref _bank, new SampleBankSnapshot(lCopy, rCopy, len, $"Live Take ({len / (double)SampleRate:0.1}s)", BuildWaveform96(lCopy, rCopy, len)));
                RecomputeSlices();
            });
        }

        SampleBankSnapshot bank = Volatile.Read(ref _bank);
        SampleSliceRegion[] slices = Volatile.Read(ref _slices);

        float baseSemi = Math.Clamp(GetParameter(ParamPitchSemi), -24f, 24f);
        bool reverse = GetParameter(ParamReverse) >= 0.5f;
        bool choke = GetParameter(ParamChoke) >= 0.5f;
        float attackSec = Math.Clamp(GetParameter(ParamAttackMs), 0f, 120f) * 0.001f;
        float decaySec = Math.Clamp(GetParameter(ParamDecayMs), 40f, 3000f) * 0.001f;
        float targetGain = AudioConstants.DbToLinear(Math.Clamp(GetParameter(ParamGainDb), -24f, 12f));

        // 1) UI pad clicks (atomic bitmask)
        int uiMask = Interlocked.Exchange(ref _pendingUiPadMask, 0);
        if (uiMask != 0)
        {
            float baseRate = MathF.Pow(2f, baseSemi / 12f);
            for (int p = 0; p < PadCount; p++)
            {
                if ((uiMask & (1 << p)) != 0)
                {
                    StartPadVoice(p, slices[p], baseRate, reverse, choke, velocity: 1.0f);
                }
            }
        }

        float[]? mainTrig = ctx.IsInputConnected(InTrigger) ? ctx.GetCvIn(InTrigger).Values : null;
        float[]? sliceCv = ctx.IsInputConnected(InSliceSelectCv) ? ctx.GetCvIn(InSliceSelectCv).Values : null;
        float[]? pitchCv = ctx.IsInputConnected(InPitchCv) ? ctx.GetCvIn(InPitchCv).Values : null;
        float[]? pad1Trig = ctx.IsInputConnected(InPad1Trig) ? ctx.GetCvIn(InPad1Trig).Values : null;
        float[]? pad2Trig = ctx.IsInputConnected(InPad2Trig) ? ctx.GetCvIn(InPad2Trig).Values : null;
        float[]? pad3Trig = ctx.IsInputConnected(InPad3Trig) ? ctx.GetCvIn(InPad3Trig).Values : null;
        float[]? pad4Trig = ctx.IsInputConnected(InPad4Trig) ? ctx.GetCvIn(InPad4Trig).Values : null;

        float attackStep = attackSec <= 0.0005f ? 1f : 1f / (attackSec * ctx.SampleRate);
        float decayMult = MathF.Exp(-4.6f / MathF.Max(16f, decaySec * ctx.SampleRate));
        float chokeStep = 1f / MathF.Max(16f, 0.003f * ctx.SampleRate); // 3 ms clickless MPC choke

        float[] dstL = audioOut.Left;
        float[] dstR = audioOut.Right;
        float[] gDst = gateOut.Values;
        float[] srcL = bank.Left;
        float[] srcR = bank.Right;
        int bankLen = bank.LengthFrames;

        int latestPad = -1;
        double latestReadPos = -1.0;

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            float totalSemi = baseSemi + (pitchCv is not null ? pitchCv[i] * 12f : 0f);
            float rate = Math.Clamp(MathF.Pow(2f, totalSemi / 12f), 0.125f, 4.0f);

            // Check main Trigger In + Slice Select CV
            if (mainTrig is not null)
            {
                bool high = mainTrig[i] >= 0.5f;
                if (high && !_prevMainTrig)
                {
                    int padIdx = sliceCv is not null
                        ? Math.Clamp((int)MathF.Floor(Math.Clamp(sliceCv[i], 0f, 0.9999f) * PadCount), 0, PadCount - 1)
                        : 0;
                    StartPadVoice(padIdx, slices[padIdx], rate, reverse, choke, Math.Clamp(mainTrig[i], 0.4f, 1f));
                }
                _prevMainTrig = high;
            }
            else
            {
                _prevMainTrig = false;
            }

            // Check dedicated Pad 1..4 triggers
            CheckDedicatedPadTrig(0, pad1Trig, i, slices, rate, reverse, choke);
            CheckDedicatedPadTrig(1, pad2Trig, i, slices, rate, reverse, choke);
            CheckDedicatedPadTrig(2, pad3Trig, i, slices, rate, reverse, choke);
            CheckDedicatedPadTrig(3, pad4Trig, i, slices, rate, reverse, choke);

            float sumL = 0f;
            float sumR = 0f;
            bool anyActive = false;

            for (int v = 0; v < PadCount; v++)
            {
                if (!_voices[v].Active) continue;
                ref PadVoice voice = ref _voices[v];
                anyActive = true;

                // Cubic Hermite fractional sample read inside bank
                int idx0 = (int)Math.Floor(voice.ReadPos);
                float frac = (float)(voice.ReadPos - idx0);
                float sL = SampleHermite(srcL, bankLen, idx0, frac);
                float sR = SampleHermite(srcR, bankLen, idx0, frac);

                // Attack / Decay / Choke envelope
                if (voice.ElapsedSamples * attackStep < 1f)
                {
                    voice.Env = MathF.Min(1f, voice.Env + attackStep);
                }
                else
                {
                    voice.Env *= decayMult;
                }

                if (voice.Choking)
                {
                    voice.ChokeGain -= chokeStep;
                    if (voice.ChokeGain <= 0f)
                    {
                        voice.Active = false;
                        continue;
                    }
                }

                float amp = voice.Env * voice.ChokeGain * voice.Velocity;
                sumL += sL * amp;
                sumR += sR * amp;

                if (!voice.Choking)
                {
                    latestPad = voice.PadIndex;
                    latestReadPos = voice.ReadPos;
                }

                voice.ReadPos += voice.Reverse ? -voice.Rate : voice.Rate;
                voice.ElapsedSamples++;

                bool finished = voice.Reverse
                    ? voice.ReadPos <= voice.SliceStart
                    : voice.ReadPos >= voice.SliceEnd - 1;
                if (finished || voice.Env < 1e-4f)
                {
                    voice.Active = false;
                }
            }

            float g = _gainSmoother.Next(targetGain);
            dstL[i] = sumL * g;
            dstR[i] = sumR * g;
            gDst[i] = anyActive ? 1.0f : 0.0f;
        }

        for (int p = 0; p < PadCount; p++)
        {
            Volatile.Write(ref _livePadFlash[p], Volatile.Read(ref _livePadFlash[p]) * 0.84f);
        }
        Volatile.Write(ref _liveActivePad, latestPad);
        Volatile.Write(ref _livePlayheadNorm, latestReadPos >= 0.0 && bankLen > 0 ? (float)(latestReadPos / bankLen) : -1f);
        UpdateAudioMeters(audioOut);
    }

    private void CheckDedicatedPadTrig(int padIdx, float[]? trigBuf, int sampleIdx, SampleSliceRegion[] slices, float rate, bool reverse, bool choke)
    {
        if (trigBuf is null)
        {
            _prevPadTrig[padIdx] = false;
            return;
        }
        bool high = trigBuf[sampleIdx] >= 0.5f;
        if (high && !_prevPadTrig[padIdx])
        {
            StartPadVoice(padIdx, slices[padIdx], rate, reverse, choke, Math.Clamp(trigBuf[sampleIdx], 0.4f, 1f));
        }
        _prevPadTrig[padIdx] = high;
    }

    private void StartPadVoice(int padIdx, SampleSliceRegion region, float rate, bool reverse, bool choke, float velocity)
    {
        if (choke)
        {
            for (int v = 0; v < PadCount; v++)
            {
                if (_voices[v].Active) _voices[v].Choking = true;
            }
        }

        // Find free slot or steal oldest voice
        int slot = -1;
        for (int v = 0; v < PadCount; v++)
        {
            if (!_voices[v].Active)
            {
                slot = v;
                break;
            }
        }
        if (slot < 0)
        {
            slot = _nextVoiceSlot;
            _nextVoiceSlot = (_nextVoiceSlot + 1) % PadCount;
        }

        _voices[slot] = new PadVoice
        {
            Active = true,
            Choking = false,
            PadIndex = padIdx,
            SliceStart = region.StartFrame,
            SliceEnd = region.EndFrame,
            ReadPos = reverse ? Math.Max(region.StartFrame, region.EndFrame - 2) : region.StartFrame,
            Rate = rate,
            Reverse = reverse,
            Env = 0f,
            ChokeGain = 1f,
            Velocity = velocity,
            ElapsedSamples = 0,
        };

        Volatile.Write(ref _livePadFlash[padIdx], 1.0f);
    }

    private static float SampleHermite(float[] buf, int len, int idx, float t)
    {
        int i0 = Math.Clamp(idx - 1, 0, len - 1);
        int i1 = Math.Clamp(idx, 0, len - 1);
        int i2 = Math.Clamp(idx + 1, 0, len - 1);
        int i3 = Math.Clamp(idx + 2, 0, len - 1);
        float ym1 = buf[i0], y0 = buf[i1], y1 = buf[i2], y2 = buf[i3];
        float c0 = y0;
        float c1 = 0.5f * (y1 - ym1);
        float c2 = ym1 - 2.5f * y0 + 2.0f * y1 - 0.5f * y2;
        float c3 = 0.5f * (y2 - ym1) + 1.5f * (y0 - y1);
        return ((c3 * t + c2) * t + c1) * t + c0;
    }

    private static float[] BuildWaveform96(float[] left, float[] right, int len)
    {
        float[] bins = new float[WaveformBins];
        if (len <= 0) return bins;
        float globalMax = 0.05f;
        double perBin = (double)len / WaveformBins;
        for (int b = 0; b < WaveformBins; b++)
        {
            int s0 = (int)(b * perBin);
            int s1 = Math.Min(len, Math.Max(s0 + 1, (int)((b + 1) * perBin)));
            float pk = 0f;
            for (int s = s0; s < s1; s++)
            {
                float a = MathF.Max(MathF.Abs(left[s]), MathF.Abs(right[s]));
                if (a > pk) pk = a;
            }
            bins[b] = pk;
            if (pk > globalMax) globalMax = pk;
        }
        float inv = 1f / globalMax;
        for (int b = 0; b < WaveformBins; b++) bins[b] = Math.Clamp(bins[b] * inv, 0f, 1f);
        return bins;
    }

    /// <summary>
    /// Generates a crisp 2-second 8-transient procedural stereo drum &amp; chord chop kit so Preset 30
    /// and freshly spawned Slice Samplers work immediately without needing an external audio file!
    /// </summary>
    private static SampleBankSnapshot BuildDemoBreakbeatBank(int sr)
    {
        int sliceLen = sr / 4; // 0.25s per hit -> 8 crisp hits = 2.0s total!
        int total = sliceLen * PadCount;
        float[] l = new float[total];
        float[] r = new float[total];
        uint rng = 0x1234_5678u;

        float NextNoise()
        {
            rng ^= rng << 13; rng ^= rng >> 17; rng ^= rng << 5;
            return ((rng & 0xFFFF) / 32768f) - 1f;
        }

        // 8 distinct musical hits: Kick, Hat, Snare, Chord C, Rim, Open Hat, Clap, Chord G
        for (int pad = 0; pad < PadCount; pad++)
        {
            int off = pad * sliceLen;
            double ph1 = 0.0, ph2 = 0.0, ph3 = 0.0;
            for (int i = 0; i < sliceLen; i++)
            {
                float t = (float)i / sr;
                float sL = 0f, sR = 0f;
                switch (pad)
                {
                    case 0: // Punchy sub kick
                    {
                        float f = 52f + 135f * MathF.Exp(-t * 36f);
                        ph1 += 2.0 * Math.PI * f / sr;
                        float env = MathF.Exp(-t * 10f);
                        sL = sR = MathF.Tanh(MathF.Sin((float)ph1) * 1.6f) * env * 0.85f;
                        break;
                    }
                    case 1: // Tight closed hi-hat
                    {
                        float env = MathF.Exp(-t * 48f);
                        sL = NextNoise() * env * 0.55f;
                        sR = NextNoise() * env * 0.55f;
                        break;
                    }
                    case 2: // Crisp acoustic snare
                    {
                        ph1 += 2.0 * Math.PI * 195.0 / sr;
                        float tone = MathF.Sin((float)ph1) * MathF.Exp(-t * 22f);
                        float wire = NextNoise() * MathF.Exp(-t * 16f);
                        sL = (tone * 0.5f + wire * 0.55f) * 0.85f;
                        sR = (tone * 0.5f + NextNoise() * MathF.Exp(-t * 16f) * 0.55f) * 0.85f;
                        break;
                    }
                    case 3: // Warm minor 7th synth stab (Am7)
                    {
                        ph1 += 2.0 * Math.PI * 220.0 / sr;
                        ph2 += 2.0 * Math.PI * 261.63 / sr;
                        ph3 += 2.0 * Math.PI * 329.63 / sr;
                        float env = MathF.Min(1f, t * 250f) * MathF.Exp(-t * 8.5f);
                        sL = (MathF.Sin((float)ph1) + 0.7f * MathF.Sin((float)ph2) + 0.5f * MathF.Sin((float)ph3 * 2f)) * env * 0.36f;
                        sR = (MathF.Sin((float)ph1 * 1.003f) + 0.7f * MathF.Sin((float)ph3) + 0.5f * MathF.Sin((float)ph2 * 2f)) * env * 0.36f;
                        break;
                    }
                    case 4: // Wood rimshot click
                    {
                        ph1 += 2.0 * Math.PI * 820.0 / sr;
                        ph2 += 2.0 * Math.PI * 1680.0 / sr;
                        float env = MathF.Exp(-t * 52f);
                        sL = sR = (MathF.Sin((float)ph1) * 0.6f + MathF.Sin((float)ph2) * 0.4f) * env * 0.75f;
                        break;
                    }
                    case 5: // Stereo open hat shimmer
                    {
                        float env = MathF.Exp(-t * 9.5f);
                        sL = NextNoise() * env * 0.48f;
                        sR = NextNoise() * env * 0.48f;
                        break;
                    }
                    case 6: // Double-burst hand clap
                    {
                        float env = (t < 0.012f ? MathF.Exp(-t * 120f) : 0f) + (t >= 0.014f ? MathF.Exp(-(t - 0.014f) * 14f) : 0f);
                        sL = NextNoise() * env * 0.62f;
                        sR = NextNoise() * env * 0.62f;
                        break;
                    }
                    default: // Bright 9th chord stab (Dm9)
                    {
                        ph1 += 2.0 * Math.PI * 293.66 / sr;
                        ph2 += 2.0 * Math.PI * 349.23 / sr;
                        ph3 += 2.0 * Math.PI * 440.00 / sr;
                        float env = MathF.Min(1f, t * 250f) * MathF.Exp(-t * 7.5f);
                        sL = (MathF.Sin((float)ph1) + 0.75f * MathF.Sin((float)ph2) + 0.55f * MathF.Sin((float)ph3)) * env * 0.36f;
                        sR = (MathF.Sin((float)ph1 * 0.997f) + 0.75f * MathF.Sin((float)ph3) + 0.55f * MathF.Sin((float)ph2)) * env * 0.36f;
                        break;
                    }
                }
                l[off + i] = sL;
                r[off + i] = sR;
            }
        }

        return new SampleBankSnapshot(l, r, total, "Built-in 8-Hit Demo Kit", BuildWaveform96(l, r, total));
    }

    public override void WriteCustomState(Utf8JsonWriter writer)
    {
        if (!string.IsNullOrWhiteSpace(_sourceFilePath))
        {
            writer.WriteString("filePath", _sourceFilePath);
        }
    }

    public override void ReadCustomState(JsonElement element)
    {
        if (element.TryGetProperty("filePath", out JsonElement fp) && fp.ValueKind == JsonValueKind.String)
        {
            string? path = fp.GetString();
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                LoadFileAsync(path);
            }
        }
    }
}
