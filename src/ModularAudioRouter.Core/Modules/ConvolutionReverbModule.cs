using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;
using ModularAudioRouter.Core.Media;

namespace ModularAudioRouter.Core.Modules;

public enum BuiltInImpulsePreset
{
    ConcertCathedral = 0,
    VintageStudioPlate = 1,
    WarmVocalRoom = 2,
    DeepStoneCavern = 3,
    Boutique4x12Cab = 4,
    CustomFileIr = 5,
}

/// <summary>
/// Real-Time Stereo FFT Partitioned Convolution Reverb &amp; Custom IR Loader.
/// Loads any real-world .wav/.flac/.mp3 impulse response via FFmpeg OR uses 5 handcrafted stereo studio IRs
/// (Concert Cathedral, Vintage Plate, Warm Vocal Room, Deep Cavern, 4x12 Guitar Cab), with Pre-Delay,
/// IR Length Trim, Wet Low/High-Pass EQ, Stereo Width, and zero-allocation audio-thread processing.
/// </summary>
public sealed class ConvolutionReverbModule : ModuleBase
{
    public const int InAudio = 0;
    public const int InMixCv = 1;
    public const int OutAudio = 0;

    public const int ParamIrPreset = 0;
    public const int ParamPreDelayMs = 1;
    public const int ParamIrTrim = 2;
    public const int ParamLowCutHz = 3;
    public const int ParamHighCutHz = 4;
    public const int ParamWidth = 5;
    public const int ParamMix = 6;

    public static readonly string[] PresetNames =
    [
        "Concert Cathedral (2.4s)",
        "Vintage Studio Plate (1.6s)",
        "Warm Vocal Room (0.65s)",
        "Deep Stone Cavern (2.8s)",
        "Boutique 4x12 Cab (40ms)",
        "Custom File IR...",
    ];

    private readonly PartitionedConvolver _convolver = new();
    private readonly FractionalDelayLine _preDelayL;
    private readonly FractionalDelayLine _preDelayR;
    private BiquadFilter _hpL, _hpR;
    private BiquadFilter _lpL, _lpR;

    private float[] _wetScratchL = new float[AudioConstants.DefaultBlockSize];
    private float[] _wetScratchR = new float[AudioConstants.DefaultBlockSize];
    private ParameterSmoother _mixSmoother;
    private ParameterSmoother _widthSmoother;
    private ParameterSmoother _preDelaySmoother;

    private int _loadedPresetIndex = -1;
    private float _cachedLowCutHz = -1f;
    private float _cachedHighCutHz = -1f;
    private string _customIrPath = string.Empty;
    private string? _statusError;

    public override string TypeId => "convolution_reverb";
    public override string DisplayName => "Convolution Reverb (IR)";
    public override ModuleCategory Category => ModuleCategory.Effect;
    public override bool SupportsBypass => true;

    public string ActiveIrName => _convolver.ActiveIr?.Name ?? "Loading...";
    public double ActiveIrDurationSeconds => _convolver.ActiveIr?.DurationSeconds ?? 0.0;
    public int ActiveIrPartitions => _convolver.ActiveIr?.PartitionCount ?? 0;
    public string CustomIrPath => _customIrPath;
    public string? StatusError => Volatile.Read(ref _statusError);

    public ConvolutionReverbModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InAudio, "Audio In", PortKind.Audio, PortDirection.Input, "Stereo audio input to convolve"),
                new PortDescriptor(InMixCv, "Mix CV", PortKind.Cv, PortDirection.Input, "Modulates wet/dry reverb blend"),
            ],
            [
                new PortDescriptor(OutAudio, "Convolved Out", PortKind.Audio, PortDirection.Output, "Stereo convolved reverb / cabinet output"),
            ],
            [
                new ParameterDescriptor(ParamIrPreset, "ir_preset", "Impulse Preset", 0f, PresetNames.Length - 1, 0f, "", ParameterScale.Enum, PresetNames),
                new ParameterDescriptor(ParamPreDelayMs, "pre_delay_ms", "Pre-Delay", 0f, 150f, 16f, "ms"),
                new ParameterDescriptor(ParamIrTrim, "ir_trim", "IR Tail Trim", 0.15f, 1.0f, 1.0f),
                new ParameterDescriptor(ParamLowCutHz, "low_cut_hz", "Wet Low-Cut", 20f, 600f, 95f, "Hz", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamHighCutHz, "high_cut_hz", "Wet High-Cut", 1200f, 18000f, 12500f, "Hz", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamWidth, "width", "Stereo Width", 0f, 1.5f, 1.0f, "x"),
                new ParameterDescriptor(ParamMix, "mix", "Wet/Dry Mix", 0f, 1f, 0.35f),
            ])
    {
        int preCap = (int)Math.Ceiling(SampleRate * 0.18);
        _preDelayL = new FractionalDelayLine(preCap);
        _preDelayR = new FractionalDelayLine(preCap);
        Prepare(SampleRate, BlockSize);
        LoadBuiltInPreset(BuiltInImpulsePreset.ConcertCathedral);
        Reset();
    }

    public void CopyIrPreview(Span<float> destination)
    {
        CompiledImpulseResponse? ir = _convolver.ActiveIr;
        if (ir is null)
        {
            destination.Clear();
            return;
        }
        int n = Math.Min(destination.Length, ir.PreviewEnvelope.Length);
        ir.PreviewEnvelope.AsSpan(0, n).CopyTo(destination);
    }

    public void LoadCustomImpulseBuffer(string name, ReadOnlySpan<float> left, ReadOnlySpan<float> right, bool normalizeEnergy = true)
    {
        CompiledImpulseResponse compiled = CompiledImpulseResponse.Compile(name, SampleRate, left, right, normalizeEnergy);
        _convolver.SetImpulseResponse(compiled);
        _loadedPresetIndex = (int)BuiltInImpulsePreset.CustomFileIr;
        Volatile.Write(ref _statusError, null);
    }

    public void LoadBuiltInPreset(BuiltInImpulsePreset preset)
    {
        if (preset == BuiltInImpulsePreset.CustomFileIr)
        {
            return;
        }

        _loadedPresetIndex = (int)preset;
        CompiledImpulseResponse compiled = BuildProceduralStudioIr(preset, SampleRate);
        _convolver.SetImpulseResponse(compiled);
        Volatile.Write(ref _statusError, null);
    }

    public void LoadIrFileAsync(string filePath, Action<bool, string>? onCompleted = null)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            onCompleted?.Invoke(false, "IR file not found.");
            return;
        }

        _customIrPath = filePath;
        int sr = SampleRate;
        int maxFrames = CompiledImpulseResponse.MaxPartitions * CompiledImpulseResponse.PartitionSize;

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
                psi.ArgumentList.Add("3.2");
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

                var lList = new List<float>(sr * 2);
                var rList = new List<float>(sr * 2);
                byte[] buf = new byte[16384];
                Stream stdout = proc.StandardOutput.BaseStream;
                int read;
                while ((read = stdout.Read(buf, 0, buf.Length)) > 0 && lList.Count < maxFrames)
                {
                    int aligned = read - (read % 8);
                    ReadOnlySpan<float> floats = MemoryMarshal.Cast<byte, float>(buf.AsSpan(0, aligned));
                    int frames = floats.Length / 2;
                    for (int f = 0; f < frames && lList.Count < maxFrames; f++)
                    {
                        lList.Add(floats[f * 2]);
                        rList.Add(floats[f * 2 + 1]);
                    }
                }
                proc.WaitForExit(2000);

                if (lList.Count < 8)
                {
                    Volatile.Write(ref _statusError, "IR file contained no audio.");
                    onCompleted?.Invoke(false, "IR file contained no audio.");
                    return;
                }

                string title = Path.GetFileNameWithoutExtension(filePath);
                CompiledImpulseResponse compiled = CompiledImpulseResponse.Compile(title, sr, lList.ToArray(), rList.ToArray(), normalizeEnergy: true);
                _convolver.SetImpulseResponse(compiled);
                _loadedPresetIndex = (int)BuiltInImpulsePreset.CustomFileIr;
                SetParameter(ParamIrPreset, (float)BuiltInImpulsePreset.CustomFileIr);
                Volatile.Write(ref _statusError, null);
                onCompleted?.Invoke(true, $"Loaded IR: {title} ({compiled.DurationSeconds:0.2}s)");
            }
            catch (Exception ex)
            {
                Volatile.Write(ref _statusError, ex.Message);
                onCompleted?.Invoke(false, ex.Message);
            }
        });
    }

    protected override void OnParameterChanged(int paramIndex, float value)
    {
        if (paramIndex == ParamIrPreset)
        {
            int idx = Math.Clamp((int)MathF.Round(value), 0, PresetNames.Length - 1);
            if (idx != _loadedPresetIndex && idx < (int)BuiltInImpulsePreset.CustomFileIr)
            {
                LoadBuiltInPreset((BuiltInImpulsePreset)idx);
            }
        }
    }

    public override void Prepare(int sampleRate, int blockSize)
    {
        bool rateChanged = sampleRate != SampleRate;
        base.Prepare(sampleRate, blockSize);
        _preDelayL.Resize((int)Math.Ceiling(sampleRate * 0.18));
        _preDelayR.Resize((int)Math.Ceiling(sampleRate * 0.18));
        if (_wetScratchL.Length != blockSize)
        {
            _wetScratchL = new float[blockSize];
            _wetScratchR = new float[blockSize];
        }
        _mixSmoother.Prepare(sampleRate, 10f);
        _widthSmoother.Prepare(sampleRate, 12f);
        _preDelaySmoother.Prepare(sampleRate, 20f);
        _cachedLowCutHz = -1f;
        _cachedHighCutHz = -1f;

        if (rateChanged && _loadedPresetIndex >= 0 && _loadedPresetIndex < (int)BuiltInImpulsePreset.CustomFileIr)
        {
            LoadBuiltInPreset((BuiltInImpulsePreset)_loadedPresetIndex);
        }
    }

    public override void Reset()
    {
        base.Reset();
        _convolver.Reset();
        _preDelayL.Clear();
        _preDelayR.Clear();
        _hpL.ResetState(); _hpR.ResetState();
        _lpL.ResetState(); _lpR.ResetState();
        _mixSmoother.Reset(GetParameter(ParamMix));
        _widthSmoother.Reset(GetParameter(ParamWidth));
        _preDelaySmoother.Reset(GetParameter(ParamPreDelayMs));
        _cachedLowCutHz = -1f;
        _cachedHighCutHz = -1f;
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer input = ctx.GetAudioIn(InAudio);
        AudioBuffer output = ctx.GetAudioOut(OutAudio);

        float preDelayMs = Math.Clamp(GetParameter(ParamPreDelayMs), 0f, 150f);
        float trim = Math.Clamp(GetParameter(ParamIrTrim), 0.15f, 1.0f);
        float lowCutHz = Math.Clamp(GetParameter(ParamLowCutHz), 20f, 600f);
        float highCutHz = Math.Clamp(GetParameter(ParamHighCutHz), 1200f, 18000f);
        float widthTarget = Math.Clamp(GetParameter(ParamWidth), 0f, 1.5f);
        float baseMix = Math.Clamp(GetParameter(ParamMix), 0f, 1f);

        if (MathF.Abs(lowCutHz - _cachedLowCutHz) > 0.5f)
        {
            _hpL.Configure(BiquadFilterType.HighPass, ctx.SampleRate, lowCutHz, 0.7071);
            _hpR.Configure(BiquadFilterType.HighPass, ctx.SampleRate, lowCutHz, 0.7071);
            _cachedLowCutHz = lowCutHz;
        }
        if (MathF.Abs(highCutHz - _cachedHighCutHz) > 2f)
        {
            _lpL.Configure(BiquadFilterType.LowPass, ctx.SampleRate, highCutHz, 0.7071);
            _lpR.Configure(BiquadFilterType.LowPass, ctx.SampleRate, highCutHz, 0.7071);
            _cachedHighCutHz = highCutHz;
        }

        float[] srcL = input.Left;
        float[] srcR = input.Right;
        float[] dstL = output.Left;
        float[] dstR = output.Right;
        float[]? mixCv = ctx.IsInputConnected(InMixCv) ? ctx.GetCvIn(InMixCv).Values : null;

        int totalParts = Math.Max(1, _convolver.ActiveIr?.PartitionCount ?? 1);
        int activeParts = Math.Clamp((int)MathF.Ceiling(totalParts * trim), 1, totalParts);

        // Run zero-allocation partitioned FFT convolution into wet scratch buffers
        _convolver.ProcessBlock(
            srcL.AsSpan(0, ctx.BlockSize),
            srcR.AsSpan(0, ctx.BlockSize),
            _wetScratchL.AsSpan(0, ctx.BlockSize),
            _wetScratchR.AsSpan(0, ctx.BlockSize),
            activeParts);

        float msToSamples = ctx.SampleRate * 0.001f;
        float maxPre = _preDelayL.MaxDelaySamples;

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            float wL = _hpL.ProcessSample(_lpL.ProcessSample(_wetScratchL[i]));
            float wR = _hpR.ProcessSample(_lpR.ProcessSample(_wetScratchR[i]));

            _preDelayL.Write(wL);
            _preDelayR.Write(wR);

            float pdSamples = Math.Clamp(_preDelaySmoother.Next(preDelayMs) * msToSamples, 0f, maxPre);
            if (pdSamples >= 1f)
            {
                wL = _preDelayL.Read(pdSamples);
                wR = _preDelayR.Read(pdSamples);
            }

            // M/S Stereo Width on convolved tail
            float width = _widthSmoother.Next(widthTarget);
            float mid = 0.5f * (wL + wR);
            float side = 0.5f * (wL - wR) * width;
            wL = mid + side;
            wR = mid - side;

            float mix = _mixSmoother.Next(Math.Clamp(baseMix + (mixCv is not null ? mixCv[i] * 0.5f : 0f), 0f, 1f));
            float dry = 1f - mix;
            dstL[i] = srcL[i] * dry + wL * mix;
            dstR[i] = srcR[i] * dry + wR * mix;
        }

        UpdateAudioMeters(output);
    }

    private static CompiledImpulseResponse BuildProceduralStudioIr(BuiltInImpulsePreset preset, int sr)
    {
        (string name, double durSec, double rt60, double dampHz, int earlyTaps, bool isCab) = preset switch
        {
            BuiltInImpulsePreset.VintageStudioPlate => ("Vintage Studio Plate", 1.60, 1.55, 11500.0, 14, false),
            BuiltInImpulsePreset.WarmVocalRoom => ("Warm Vocal Room", 0.65, 0.58, 7200.0, 18, false),
            BuiltInImpulsePreset.DeepStoneCavern => ("Deep Stone Cavern", 2.75, 2.70, 2900.0, 20, false),
            BuiltInImpulsePreset.Boutique4x12Cab => ("Boutique 4x12 Cab", 0.04, 0.018, 4600.0, 6, true),
            _ => ("Concert Cathedral", 2.40, 2.35, 6200.0, 22, false),
        };

        int frames = Math.Clamp((int)(sr * durSec), 256, CompiledImpulseResponse.MaxPartitions * CompiledImpulseResponse.PartitionSize);
        float[] l = new float[frames];
        float[] r = new float[frames];

        if (isCab)
        {
            // Resonant multi-mode speaker cabinet IR (110 Hz cab thump + 2.4 kHz speaker cone + 4.8 kHz rolloff)
            BiquadFilter lp = default, peak1 = default, peak2 = default, hp = default;
            hp.Configure(BiquadFilterType.HighPass, sr, 85.0, 0.8);
            peak1.Configure(BiquadFilterType.Peaking, sr, 125.0, 1.8, 5.5);
            peak2.Configure(BiquadFilterType.Peaking, sr, 2400.0, 1.4, 4.5);
            lp.Configure(BiquadFilterType.LowPass, sr, 4600.0, 0.85);

            for (int i = 0; i < frames; i++)
            {
                float imp = i == 0 ? 1.0f : (i == 19 ? -0.18f : (i == 47 ? 0.11f : 0f));
                float y = lp.ProcessSample(peak2.ProcessSample(peak1.ProcessSample(hp.ProcessSample(imp))));
                l[i] = y;
                r[i] = y;
            }
            return CompiledImpulseResponse.Compile(name, sr, l, r, normalizeEnergy: true);
        }

        // Decorrelated stereo studio velvet-noise tail + early reflections + progressive air damping
        uint rngL = (uint)(0x9E37_79B9u ^ ((int)preset + 1) * 7919);
        uint rngR = (uint)(0x85EB_CA6Bu ^ ((int)preset + 1) * 104729);
        static float NextNoise(ref uint st)
        {
            st ^= st << 13; st ^= st >> 17; st ^= st << 5;
            return ((st & 0xFFFF) / 32768f) - 1f;
        }

        BiquadFilter dampL = default, dampR = default;
        dampL.Configure(BiquadFilterType.LowPass, sr, dampHz, 0.7071);
        dampR.Configure(BiquadFilterType.LowPass, sr, dampHz, 0.7071);

        double decayRate = 6.907755 / Math.Max(0.1, rt60); // exact -60 dB at rt60
        for (int i = 0; i < frames; i++)
        {
            double t = (double)i / sr;
            float fadeIn = (float)Math.Min(1.0, t / 0.015);
            float env = (float)Math.Exp(-decayRate * t) * fadeIn;
            l[i] = dampL.ProcessSample(NextNoise(ref rngL)) * env;
            r[i] = dampR.ProcessSample(NextNoise(ref rngR)) * env;
        }

        // Inject crisp stereo early reflections in first 8..65 ms
        for (int tap = 0; tap < earlyTaps; tap++)
        {
            double frac = (double)(tap + 1) / (earlyTaps + 1);
            int posL = Math.Clamp((int)((0.006 + frac * 0.058) * sr), 1, frames - 1);
            int posR = Math.Clamp((int)((0.008 + frac * 0.062) * sr), 1, frames - 1);
            float amp = (float)(0.65 * Math.Exp(-frac * 2.2));
            float sign = (tap % 2 == 0) ? 1f : -1f;
            l[posL] += amp * sign;
            r[posR] += amp * -sign;
        }

        return CompiledImpulseResponse.Compile(name, sr, l, r, normalizeEnergy: true);
    }

    public override void WriteCustomState(Utf8JsonWriter writer)
    {
        if (!string.IsNullOrWhiteSpace(_customIrPath))
        {
            writer.WriteString("customIrPath", _customIrPath);
        }
    }

    public override void ReadCustomState(JsonElement element)
    {
        if (element.TryGetProperty("customIrPath", out JsonElement p) && p.ValueKind == JsonValueKind.String)
        {
            string? path = p.GetString();
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                LoadIrFileAsync(path);
            }
        }
    }
}
