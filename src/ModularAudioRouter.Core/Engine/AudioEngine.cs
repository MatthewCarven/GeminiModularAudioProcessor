using System.Diagnostics;

namespace ModularAudioRouter.Core.Engine;

public sealed class AudioEngine : IDisposable
{
    private readonly FeedbackBufferPool _feedbackPool;
    private CompiledGraph _activeGraph;
    private float[] _masterLeft;
    private float[] _masterRight;
    private float _cpuLoadFraction;
    private float _masterPeakLeft;
    private float _masterPeakRight;
    private volatile bool _isMuted;

    public PatchGraph Graph { get; }
    public int SampleRate { get; private set; }
    public int BlockSize { get; private set; }
    public float CpuLoadFraction => Volatile.Read(ref _cpuLoadFraction);
    public float MasterPeakLeft => Volatile.Read(ref _masterPeakLeft);
    public float MasterPeakRight => Volatile.Read(ref _masterPeakRight);

    public bool MasterMuted
    {
        get => _isMuted;
        set => _isMuted = value;
    }

    public CompiledGraph ActiveCompiledGraph => Volatile.Read(ref _activeGraph);

    public AudioEngine(int sampleRate = AudioConstants.DefaultSampleRate, int blockSize = AudioConstants.DefaultBlockSize)
    {
        SampleRate = sampleRate;
        BlockSize = blockSize;
        Graph = new PatchGraph();
        _feedbackPool = new FeedbackBufferPool(blockSize);
        _masterLeft = new float[blockSize];
        _masterRight = new float[blockSize];
        _activeGraph = CompiledGraph.Empty(sampleRate, blockSize);
    }

    public void ConfigureFormat(int sampleRate, int blockSize)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(blockSize);
        SampleRate = sampleRate;
        BlockSize = blockSize;
        _masterLeft = new float[blockSize];
        _masterRight = new float[blockSize];
        RebuildGraph();
    }

    public void RebuildGraph()
    {
        IAudioModule[] moduleSnapshot = new IAudioModule[Graph.Nodes.Count];
        for (int i = 0; i < Graph.Nodes.Count; i++)
        {
            moduleSnapshot[i] = Graph.Nodes[i].Module;
        }

        for (int i = 0; i < moduleSnapshot.Length; i++)
        {
            if (moduleSnapshot[i] is IGraphAwareModule aware)
            {
                aware.BindGraphSnapshot(moduleSnapshot);
            }
        }

        CompiledGraph compiled = GraphCompiler.Compile(Graph, SampleRate, BlockSize, _feedbackPool);
        Volatile.Write(ref _activeGraph, compiled);
    }

    public void ResetAllModules()
    {
        foreach (PatchNode node in Graph.Nodes)
        {
            node.Module.Reset();
        }
        _feedbackPool.ClearAll();
    }

    /// <summary>
    /// Renders one engine block (BlockSize stereo frames) into an interleaved float span of length 2 * BlockSize.
    /// Zero allocations, zero locks — safe to invoke from real-time WASAPI audio threads.
    /// </summary>
    public void ProcessBlockInterleaved(Span<float> interleavedStereoOut, bool isOfflineRender = false)
    {
        CompiledGraph graph = Volatile.Read(ref _activeGraph);
        int frames = graph.BlockSize;
        if (interleavedStereoOut.Length < frames * 2)
        {
            throw new ArgumentException($"Output span must hold at least {frames * 2} floats.", nameof(interleavedStereoOut));
        }

        // Ensure scratch matches graph block size (only differs momentarily if ConfigureFormat races; guard safely)
        float[] left = _masterLeft.Length == frames ? _masterLeft : new float[frames];
        float[] right = _masterRight.Length == frames ? _masterRight : new float[frames];

        long startTick = Stopwatch.GetTimestamp();

        graph.ProcessBlock(left, right, isOfflineRender);

        float peakL = 0f;
        float peakR = 0f;
        bool muted = _isMuted;

        for (int i = 0; i < frames; i++)
        {
            float l = muted ? 0f : SignalSanitizer.Sanitize(left[i]);
            float r = muted ? 0f : SignalSanitizer.Sanitize(right[i]);
            interleavedStereoOut[i * 2] = l;
            interleavedStereoOut[i * 2 + 1] = r;

            float al = MathF.Abs(l);
            float ar = MathF.Abs(r);
            if (al > peakL) peakL = al;
            if (ar > peakR) peakR = ar;
        }

        if (!muted)
        {
            IReadOnlyList<ISpeakerSinkModule> sinks = graph.SpeakerSinks;
            for (int s = 0; s < sinks.Count; s++)
            {
                if (sinks[s] is IAudioModule mod)
                {
                    if (mod.MeterPeakLeft > peakL) peakL = mod.MeterPeakLeft;
                    if (mod.MeterPeakRight > peakR) peakR = mod.MeterPeakRight;
                }
            }
        }

        long elapsedTicks = Stopwatch.GetTimestamp() - startTick;
        double elapsedSec = (double)elapsedTicks / Stopwatch.Frequency;
        double budgetSec = (double)frames / graph.SampleRate;
        float load = (float)(elapsedSec / budgetSec);

        float prevLoad = Volatile.Read(ref _cpuLoadFraction);
        Volatile.Write(ref _cpuLoadFraction, prevLoad * 0.90f + load * 0.10f);
        Volatile.Write(ref _masterPeakLeft, MathF.Max(peakL, Volatile.Read(ref _masterPeakLeft) * 0.90f));
        Volatile.Write(ref _masterPeakRight, MathF.Max(peakR, Volatile.Read(ref _masterPeakRight) * 0.90f));
    }

    public void Dispose()
    {
        Volatile.Write(ref _activeGraph, CompiledGraph.Empty(SampleRate, BlockSize));
        Graph.Dispose();
    }
}
