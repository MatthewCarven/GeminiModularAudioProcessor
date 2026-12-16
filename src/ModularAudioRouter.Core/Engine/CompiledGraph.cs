namespace ModularAudioRouter.Core.Engine;

public readonly record struct FeedbackPortKey(int NodeId, int OutputPortIndex);

public sealed class FeedbackBufferPool
{
    private readonly Dictionary<FeedbackPortKey, AudioBuffer> _audio = [];
    private readonly Dictionary<FeedbackPortKey, CvBuffer> _cv = [];
    private int _blockSize;

    public FeedbackBufferPool(int blockSize = AudioConstants.DefaultBlockSize)
    {
        _blockSize = blockSize;
    }

    public AudioBuffer GetOrCreateAudio(FeedbackPortKey key, int blockSize)
    {
        EnsureBlockSize(blockSize);
        if (!_audio.TryGetValue(key, out AudioBuffer? buf))
        {
            buf = new AudioBuffer(blockSize);
            _audio[key] = buf;
        }
        return buf;
    }

    public CvBuffer GetOrCreateCv(FeedbackPortKey key, int blockSize)
    {
        EnsureBlockSize(blockSize);
        if (!_cv.TryGetValue(key, out CvBuffer? buf))
        {
            buf = new CvBuffer(blockSize);
            _cv[key] = buf;
        }
        return buf;
    }

    public void PruneUnused(HashSet<FeedbackPortKey> activeKeys)
    {
        foreach (FeedbackPortKey key in _audio.Keys.ToList())
        {
            if (!activeKeys.Contains(key))
            {
                _audio.Remove(key);
            }
        }

        foreach (FeedbackPortKey key in _cv.Keys.ToList())
        {
            if (!activeKeys.Contains(key))
            {
                _cv.Remove(key);
            }
        }
    }

    public void ClearAll()
    {
        foreach (AudioBuffer buf in _audio.Values) buf.Clear();
        foreach (CvBuffer buf in _cv.Values) buf.Clear();
    }

    private void EnsureBlockSize(int blockSize)
    {
        if (_blockSize == blockSize)
        {
            return;
        }

        _blockSize = blockSize;
        _audio.Clear();
        _cv.Clear();
    }
}

internal enum EdgeTransferKind
{
    AudioToAudio,
    CvToCv,
    AudioToCv,
    CvToAudio,
}

internal readonly struct CompiledEdge
{
    public readonly int SourceStepIndex;
    public readonly int SourcePortIndex;
    public readonly int TargetPortIndex;
    public readonly EdgeTransferKind TransferKind;
    public readonly bool IsFeedback;
    public readonly AudioBuffer? FeedbackAudioBuffer;
    public readonly CvBuffer? FeedbackCvBuffer;

    public CompiledEdge(
        int sourceStepIndex,
        int sourcePortIndex,
        int targetPortIndex,
        EdgeTransferKind transferKind,
        bool isFeedback,
        AudioBuffer? feedbackAudioBuffer,
        CvBuffer? feedbackCvBuffer)
    {
        SourceStepIndex = sourceStepIndex;
        SourcePortIndex = sourcePortIndex;
        TargetPortIndex = targetPortIndex;
        TransferKind = transferKind;
        IsFeedback = isFeedback;
        FeedbackAudioBuffer = feedbackAudioBuffer;
        FeedbackCvBuffer = feedbackCvBuffer;
    }
}

internal readonly struct FeedbackCopyOut
{
    public readonly int OutputPortIndex;
    public readonly PortKind Kind;
    public readonly AudioBuffer? TargetAudio;
    public readonly CvBuffer? TargetCv;

    public FeedbackCopyOut(int outputPortIndex, PortKind kind, AudioBuffer? targetAudio, CvBuffer? targetCv)
    {
        OutputPortIndex = outputPortIndex;
        Kind = kind;
        TargetAudio = targetAudio;
        TargetCv = targetCv;
    }
}

internal sealed class CompiledNodeStep
{
    public required IAudioModule Module { get; init; }
    public required AudioBuffer?[] AudioInputs { get; init; }
    public required CvBuffer?[] CvInputs { get; init; }
    public required AudioBuffer?[] AudioOutputs { get; init; }
    public required CvBuffer?[] CvOutputs { get; init; }
    public required bool[] InputConnected { get; init; }
    public required CompiledEdge[] IncomingEdges { get; init; }
    public required FeedbackCopyOut[] FeedbackCopies { get; init; }
    public required int PrimaryAudioInIndex { get; init; }
    public required int PrimaryAudioOutIndex { get; init; }
}

public sealed class CompiledGraph
{
    internal readonly CompiledNodeStep[] Steps;
    private readonly ISpeakerSinkModule[] _speakerSinks;
    private readonly IOfflineFileSourceModule[] _fileSources;

    public int SampleRate { get; }
    public int BlockSize { get; }
    public IReadOnlyList<IAudioModule> ExecutionOrder { get; }
    public IReadOnlyList<ISpeakerSinkModule> SpeakerSinks => _speakerSinks;
    public IReadOnlyList<IOfflineFileSourceModule> FileSources => _fileSources;

    internal CompiledGraph(
        int sampleRate,
        int blockSize,
        CompiledNodeStep[] steps,
        ISpeakerSinkModule[] speakerSinks,
        IOfflineFileSourceModule[] fileSources)
    {
        SampleRate = sampleRate;
        BlockSize = blockSize;
        Steps = steps;
        _speakerSinks = speakerSinks;
        _fileSources = fileSources;

        var order = new IAudioModule[steps.Length];
        for (int i = 0; i < steps.Length; i++)
        {
            order[i] = steps[i].Module;
        }
        ExecutionOrder = order;
    }

    public static CompiledGraph Empty(int sampleRate, int blockSize) =>
        new(sampleRate, blockSize, [], [], []);

    public void ProcessBlock(Span<float> masterLeft, Span<float> masterRight, bool isOfflineRender = false)
    {
        masterLeft.Clear();
        masterRight.Clear();

        for (int s = 0; s < Steps.Length; s++)
        {
            CompiledNodeStep step = Steps[s];

            // 1. Clear input accumulation buffers
            for (int i = 0; i < step.AudioInputs.Length; i++)
            {
                step.AudioInputs[i]?.Clear();
            }
            for (int i = 0; i < step.CvInputs.Length; i++)
            {
                step.CvInputs[i]?.Clear();
            }

            // 2. Accumulate incoming forward & feedback cables
            CompiledEdge[] edges = step.IncomingEdges;
            for (int e = 0; e < edges.Length; e++)
            {
                ref readonly CompiledEdge edge = ref edges[e];
                if (edge.IsFeedback)
                {
                    switch (edge.TransferKind)
                    {
                        case EdgeTransferKind.AudioToAudio:
                            step.AudioInputs[edge.TargetPortIndex]!.AddFrom(edge.FeedbackAudioBuffer!);
                            break;
                        case EdgeTransferKind.CvToCv:
                            step.CvInputs[edge.TargetPortIndex]!.AddFrom(edge.FeedbackCvBuffer!);
                            break;
                        case EdgeTransferKind.AudioToCv:
                            step.CvInputs[edge.TargetPortIndex]!.AddFromAudio(edge.FeedbackAudioBuffer!);
                            break;
                        case EdgeTransferKind.CvToAudio:
                            step.AudioInputs[edge.TargetPortIndex]!.AddFromCv(edge.FeedbackCvBuffer!);
                            break;
                    }
                }
                else
                {
                    CompiledNodeStep src = Steps[edge.SourceStepIndex];
                    switch (edge.TransferKind)
                    {
                        case EdgeTransferKind.AudioToAudio:
                            step.AudioInputs[edge.TargetPortIndex]!.AddFrom(src.AudioOutputs[edge.SourcePortIndex]!);
                            break;
                        case EdgeTransferKind.CvToCv:
                            step.CvInputs[edge.TargetPortIndex]!.AddFrom(src.CvOutputs[edge.SourcePortIndex]!);
                            break;
                        case EdgeTransferKind.AudioToCv:
                            step.CvInputs[edge.TargetPortIndex]!.AddFromAudio(src.AudioOutputs[edge.SourcePortIndex]!);
                            break;
                        case EdgeTransferKind.CvToAudio:
                            step.AudioInputs[edge.TargetPortIndex]!.AddFromCv(src.CvOutputs[edge.SourcePortIndex]!);
                            break;
                    }
                }
            }

            // 3. Clear outputs before module runs
            for (int i = 0; i < step.AudioOutputs.Length; i++)
            {
                step.AudioOutputs[i]?.Clear();
            }
            for (int i = 0; i < step.CvOutputs.Length; i++)
            {
                step.CvOutputs[i]?.Clear();
            }

            // 4. Bypass pass-through or invoke DSP
            if (step.Module.Bypassed && step.Module.SupportsBypass &&
                step.PrimaryAudioInIndex >= 0 && step.PrimaryAudioOutIndex >= 0)
            {
                step.AudioOutputs[step.PrimaryAudioOutIndex]!
                    .CopyFrom(step.AudioInputs[step.PrimaryAudioInIndex]!);
            }
            else
            {
                var ctx = new ProcessContext(
                    SampleRate,
                    BlockSize,
                    isOfflineRender,
                    step.AudioInputs,
                    step.CvInputs,
                    step.AudioOutputs,
                    step.CvOutputs,
                    step.InputConnected);

                step.Module.Process(in ctx);
            }

            // 5. Sanitize outputs (guards against NaNs, Infs, subnormals, runaway feedback)
            for (int i = 0; i < step.AudioOutputs.Length; i++)
            {
                step.AudioOutputs[i]?.Sanitize();
            }
            for (int i = 0; i < step.CvOutputs.Length; i++)
            {
                step.CvOutputs[i]?.Sanitize();
            }

            // 6. Store 1-block feedback snapshots only for outputs participating in cycles
            FeedbackCopyOut[] fbCopies = step.FeedbackCopies;
            for (int f = 0; f < fbCopies.Length; f++)
            {
                ref readonly FeedbackCopyOut copy = ref fbCopies[f];
                if (copy.Kind == PortKind.Audio)
                {
                    copy.TargetAudio!.CopyFrom(step.AudioOutputs[copy.OutputPortIndex]!);
                }
                else
                {
                    copy.TargetCv!.CopyFrom(step.CvOutputs[copy.OutputPortIndex]!);
                }
            }
        }

        // 7. Sum all active speaker sinks into master stereo bus
        for (int i = 0; i < _speakerSinks.Length; i++)
        {
            _speakerSinks[i].ConsumeRenderedOutput(masterLeft, masterRight);
        }
    }
}
