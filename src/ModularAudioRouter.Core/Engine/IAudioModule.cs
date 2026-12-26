using System.Text.Json;

namespace ModularAudioRouter.Core.Engine;

public enum ModuleCategory
{
    Input,
    Cv,
    Effect,
    Utility,
    Monitor,
    Output,
}

public readonly struct ProcessContext
{
    private readonly AudioBuffer?[] _audioInputs;
    private readonly CvBuffer?[] _cvInputs;
    private readonly AudioBuffer?[] _audioOutputs;
    private readonly CvBuffer?[] _cvOutputs;
    private readonly bool[] _inputConnected;

    public int SampleRate { get; }
    public int BlockSize { get; }
    public bool IsOfflineRender { get; }

    internal ProcessContext(
        int sampleRate,
        int blockSize,
        bool isOfflineRender,
        AudioBuffer?[] audioInputs,
        CvBuffer?[] cvInputs,
        AudioBuffer?[] audioOutputs,
        CvBuffer?[] cvOutputs,
        bool[] inputConnected)
    {
        SampleRate = sampleRate;
        BlockSize = blockSize;
        IsOfflineRender = isOfflineRender;
        _audioInputs = audioInputs;
        _cvInputs = cvInputs;
        _audioOutputs = audioOutputs;
        _cvOutputs = cvOutputs;
        _inputConnected = inputConnected;
    }

    public bool IsInputConnected(int inputPortIndex) =>
        (uint)inputPortIndex < (uint)_inputConnected.Length && _inputConnected[inputPortIndex];

    public AudioBuffer GetAudioIn(int inputPortIndex) =>
        _audioInputs[inputPortIndex] ?? throw new InvalidOperationException($"Input port {inputPortIndex} is not an Audio port.");

    public CvBuffer GetCvIn(int inputPortIndex) =>
        _cvInputs[inputPortIndex] ?? throw new InvalidOperationException($"Input port {inputPortIndex} is not a CV port.");

    public AudioBuffer GetAudioOut(int outputPortIndex) =>
        _audioOutputs[outputPortIndex] ?? throw new InvalidOperationException($"Output port {outputPortIndex} is not an Audio port.");

    public CvBuffer GetCvOut(int outputPortIndex) =>
        _cvOutputs[outputPortIndex] ?? throw new InvalidOperationException($"Output port {outputPortIndex} is not a CV port.");
}

public interface IAudioModule : IDisposable
{
    int Id { get; }
    string TypeId { get; }
    string DisplayName { get; }
    ModuleCategory Category { get; }
    IReadOnlyList<PortDescriptor> Inputs { get; }
    IReadOnlyList<PortDescriptor> Outputs { get; }
    IReadOnlyList<ParameterDescriptor> Parameters { get; }

    bool Bypassed { get; set; }
    bool SupportsBypass { get; }

    float MeterPeakLeft { get; }
    float MeterPeakRight { get; }
    float MeterCv { get; }

    float GetParameter(int paramIndex);
    void SetParameter(int paramIndex, float value);
    void ResetParametersToDefaults();

    void Prepare(int sampleRate, int blockSize);
    void Reset();
    void Process(in ProcessContext ctx);

    void WriteCustomState(Utf8JsonWriter writer);
    void ReadCustomState(JsonElement element);
}

public interface ISpeakerSinkModule : IAudioModule
{
    void ConsumeRenderedOutput(Span<float> mixLeft, Span<float> mixRight);
}

public interface IOfflineFileSourceModule : IAudioModule
{
    bool HasActiveMediaForOffline { get; }
    bool OfflineEndOfStream { get; }
    void BeginOfflinePlayback();
    void EndOfflinePlayback();
}

public interface IOfflineDiskSinkModule : IAudioModule
{
    void BeginOfflineCapture(string outputPath, Media.OutputAudioFormat format, int sampleRate, int bitrateKbps);
    void EndOfflineCapture();
}

/// <summary>
/// Optional offline raw stereo float32 PCM capture sink used for two-pass Auto-LUFS mastering
/// and lossless video audio-remux rendering.
/// </summary>
public interface IOfflineRawPcmSinkModule : IOfflineDiskSinkModule
{
    void BeginOfflineRawPcmCapture(Stream rawFloat32Stream);
    void EndOfflineRawPcmCapture();
}

public sealed record OfflineStemTarget(
    int StemIndex,
    string StemName,
    string FinalOutputPath,
    string? RawPcmTempPath);

/// <summary>
/// Multi-track synchronized stem sink (e.g. 6-Track Stem Writer) capable of capturing multiple
/// sample-locked stereo audio stems simultaneously in one offline pass.
/// </summary>
public interface IOfflineMultiStemSinkModule : IAudioModule
{
    IReadOnlyList<OfflineStemTarget> BeginOfflineStemCapture(
        string outputDirectory,
        string sessionPrefix,
        Media.OutputAudioFormat format,
        int sampleRate,
        int bitrateKbps,
        bool appendTimestamp,
        DateTime timestamp,
        bool captureRawPcmForMastering,
        IReadOnlyList<bool>? connectedInputMask = null);

    void EndOfflineStemCapture();
    string? StatusError { get; }
}

/// <summary>
/// Optional interface for patch-level utility/controller modules (such as Scene Snapshots &amp; Morph)
/// that need an immutable, lock-free snapshot of sibling modules whenever the audio graph is rebuilt.
/// </summary>
public interface IGraphAwareModule : IAudioModule
{
    void BindGraphSnapshot(IReadOnlyList<IAudioModule> allModules);
}

/// <summary>
/// Optional interface for modules that store references to sibling node IDs (such as XY Macro Rack
/// and Scene Morph) so Copy/Paste and Rack imports remap internal target node IDs seamlessly.
/// </summary>
public interface INodeIdRemappableModule : IAudioModule
{
    void RemapNodeIds(IReadOnlyDictionary<int, int> nodeIdMap);
}

public abstract class ModuleBase : IAudioModule
{
    private readonly float[] _paramValues;
    private volatile bool _bypassed;
    private float _meterPeakLeft;
    private float _meterPeakRight;
    private float _meterCv;

    public int Id { get; }
    public abstract string TypeId { get; }
    public abstract string DisplayName { get; }
    public abstract ModuleCategory Category { get; }
    public IReadOnlyList<PortDescriptor> Inputs { get; }
    public IReadOnlyList<PortDescriptor> Outputs { get; }
    public IReadOnlyList<ParameterDescriptor> Parameters { get; }
    public virtual bool SupportsBypass => false;

    public bool Bypassed
    {
        get => _bypassed;
        set => _bypassed = value;
    }

    public float MeterPeakLeft => Volatile.Read(ref _meterPeakLeft);
    public float MeterPeakRight => Volatile.Read(ref _meterPeakRight);
    public float MeterCv => Volatile.Read(ref _meterCv);

    protected int SampleRate { get; private set; } = AudioConstants.DefaultSampleRate;
    protected int BlockSize { get; private set; } = AudioConstants.DefaultBlockSize;

    protected ModuleBase(
        int id,
        IReadOnlyList<PortDescriptor> inputs,
        IReadOnlyList<PortDescriptor> outputs,
        IReadOnlyList<ParameterDescriptor> parameters)
    {
        Id = id;
        Inputs = inputs;
        Outputs = outputs;
        Parameters = parameters;
        _paramValues = new float[parameters.Count];
        ResetParametersToDefaults();
    }

    public float GetParameter(int paramIndex)
    {
        return Volatile.Read(ref _paramValues[paramIndex]);
    }

    public void SetParameter(int paramIndex, float value)
    {
        ParameterDescriptor desc = Parameters[paramIndex];
        float clamped = Math.Clamp(value, desc.Min, desc.Max);
        Volatile.Write(ref _paramValues[paramIndex], clamped);
        OnParameterChanged(paramIndex, clamped);
    }

    public void ResetParametersToDefaults()
    {
        for (int i = 0; i < Parameters.Count; i++)
        {
            Volatile.Write(ref _paramValues[i], Parameters[i].Default);
        }
    }

    protected virtual void OnParameterChanged(int paramIndex, float value) { }

    public virtual void Prepare(int sampleRate, int blockSize)
    {
        SampleRate = sampleRate;
        BlockSize = blockSize;
    }

    public virtual void Reset()
    {
        Volatile.Write(ref _meterPeakLeft, 0f);
        Volatile.Write(ref _meterPeakRight, 0f);
        Volatile.Write(ref _meterCv, 0f);
    }

    public abstract void Process(in ProcessContext ctx);

    public virtual void WriteCustomState(Utf8JsonWriter writer) { }
    public virtual void ReadCustomState(JsonElement element) { }

    protected void UpdateAudioMeters(AudioBuffer buffer)
    {
        float peakL = 0f;
        float peakR = 0f;
        float[] l = buffer.Left;
        float[] r = buffer.Right;
        for (int i = 0; i < buffer.Length; i++)
        {
            float al = MathF.Abs(l[i]);
            float ar = MathF.Abs(r[i]);
            if (al > peakL) peakL = al;
            if (ar > peakR) peakR = ar;
        }

        SetRawAudioMeterPeaks(peakL, peakR);
    }

    protected void SetRawAudioMeterPeaks(float peakL, float peakR)
    {
        float prevL = Volatile.Read(ref _meterPeakLeft);
        float prevR = Volatile.Read(ref _meterPeakRight);
        Volatile.Write(ref _meterPeakLeft, MathF.Max(peakL, prevL * 0.90f));
        Volatile.Write(ref _meterPeakRight, MathF.Max(peakR, prevR * 0.90f));
    }

    protected void UpdateCvMeter(CvBuffer buffer)
    {
        if (buffer.Length > 0)
        {
            Volatile.Write(ref _meterCv, buffer.Values[buffer.Length - 1]);
        }
    }

    public virtual void Dispose()
    {
        GC.SuppressFinalize(this);
    }
}
