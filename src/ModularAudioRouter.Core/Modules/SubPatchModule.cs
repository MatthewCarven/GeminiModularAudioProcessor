using System.Numerics;
using System.Text.Json;
using ModularAudioRouter.Core.Engine;
using ModularAudioRouter.Core.Serialization;

namespace ModularAudioRouter.Core.Modules;

public sealed record SubPatchBoundaryPort(
    string Name,
    PortKind Kind,
    int InnerNodeId,
    int InnerPortIndex);

public sealed record SubPatchMacroBinding(
    int MacroIndex,
    int TargetNodeId,
    string TargetParamKey,
    float RangeMin,
    float RangeMax,
    string Label);

/// <summary>
/// Collapsible composite modular Rack node that encapsulates a full inner PatchGraph (including
/// feedback loops, CV routing, and graph-aware modules), exposes boundary Audio/CV pins, and offers
/// up to 8 Macro knobs assignable to any inner module parameters.
/// Zero allocations and zero locks on the real-time audio thread.
/// </summary>
public sealed class SubPatchModule : ModuleBase
{
    public const int MacroCount = 8;
    private const int MaxNestingDepth = 4;

    [ThreadStatic]
    private static int t_deserializeDepth;

    private readonly ModuleRegistry _registry;
    private readonly List<PortDescriptor> _dynamicInputs;
    private readonly List<PortDescriptor> _dynamicOutputs;
    private readonly object _stateLock = new();

    private readonly PatchGraph _innerGraph = new();
    private readonly FeedbackBufferPool _innerFeedbackPool = new();
    private readonly List<SubPatchBoundaryPort> _exposedInputs = [];
    private readonly List<SubPatchBoundaryPort> _exposedOutputs = [];
    private readonly List<SubPatchMacroBinding> _macroBindings = [];

    private CompiledSubPatchRuntime? _runtime;
    private CompiledMacroEntry[] _compiledMacros = [];
    private string _rackName = "Sub-Patch Rack";
    private int _preparedSampleRate = AudioConstants.DefaultSampleRate;
    private int _preparedBlockSize = AudioConstants.DefaultBlockSize;

    public override string TypeId => "subpatch";
    public override string DisplayName => _rackName;
    public override ModuleCategory Category => ModuleCategory.Utility;
    public override bool SupportsBypass => true;

    public string RackName
    {
        get => _rackName;
        set => _rackName = string.IsNullOrWhiteSpace(value) ? "Sub-Patch Rack" : value.Trim();
    }

    public PatchGraph InnerGraph => _innerGraph;
    public int InnerNodeCount => _innerGraph.Nodes.Count;
    public int InnerCableCount => _innerGraph.Cables.Count;

    public IReadOnlyList<SubPatchBoundaryPort> ExposedInputs
    {
        get { lock (_stateLock) return _exposedInputs.ToArray(); }
    }

    public IReadOnlyList<SubPatchBoundaryPort> ExposedOutputs
    {
        get { lock (_stateLock) return _exposedOutputs.ToArray(); }
    }

    public IReadOnlyList<SubPatchMacroBinding> MacroBindings
    {
        get { lock (_stateLock) return _macroBindings.ToArray(); }
    }

    public SubPatchModule(int id, ModuleRegistry registry)
        : this(id, registry, [], [])
    {
    }

    private SubPatchModule(
        int id,
        ModuleRegistry registry,
        List<PortDescriptor> dynamicInputs,
        List<PortDescriptor> dynamicOutputs)
        : base(id, dynamicInputs, dynamicOutputs, CreateMacroParameters())
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _dynamicInputs = dynamicInputs;
        _dynamicOutputs = dynamicOutputs;
    }

    private static ParameterDescriptor[] CreateMacroParameters()
    {
        var list = new ParameterDescriptor[MacroCount];
        for (int i = 0; i < MacroCount; i++)
        {
            list[i] = new ParameterDescriptor(i, $"macro_{i + 1}", $"Macro {i + 1}", 0f, 1f, 0.5f);
        }
        return list;
    }

    /// <summary>
    /// Replaces the entire inner graph, boundary port definitions, and macro bindings, then compiles.
    /// Ownership of all modules inside <paramref name="sourceInnerGraph"/> is transferred into this SubPatch.
    /// </summary>
    public void ConfigureContents(
        string rackName,
        PatchGraph sourceInnerGraph,
        IReadOnlyList<SubPatchBoundaryPort> exposedInputs,
        IReadOnlyList<SubPatchBoundaryPort> exposedOutputs,
        IReadOnlyList<SubPatchMacroBinding> macroBindings,
        IReadOnlyList<float>? initialMacroValues = null)
    {
        lock (_stateLock)
        {
            RackName = rackName;
            _innerGraph.Clear(disposeModules: true);

            foreach (PatchNode n in sourceInnerGraph.Nodes.ToList())
            {
                PatchNode added = _innerGraph.AddNode(n.Module, n.GridPosition);
                added.CustomLabel = n.CustomLabel;
            }
            foreach (PatchCable c in sourceInnerGraph.Cables)
            {
                PatchCable? added = _innerGraph.AddCable(c.SourceNodeId, c.SourcePortIndex, c.TargetNodeId, c.TargetPortIndex, c.Id);
                if (added is not null)
                {
                    added.BendPoints.AddRange(c.BendPoints);
                    added.TrunkLinkId = c.TrunkLinkId;
                    added.TrunkPointIndex = c.TrunkPointIndex;
                    added.ColorPreset = c.ColorPreset;
                }
            }
            foreach (LoosePatchCable l in sourceInnerGraph.LooseCables)
            {
                LoosePatchCable? added = _innerGraph.AddLooseCable(l.SourceNodeId, l.SourcePortIndex, l.FreeEndGridPosition, l.Id);
                if (added is not null)
                {
                    added.BendPoints.AddRange(l.BendPoints);
                    added.ColorPreset = l.ColorPreset;
                }
            }
            sourceInnerGraph.Clear(disposeModules: false);

            _exposedInputs.Clear();
            _exposedInputs.AddRange(exposedInputs);

            _exposedOutputs.Clear();
            _exposedOutputs.AddRange(exposedOutputs);

            _macroBindings.Clear();
            _macroBindings.AddRange(macroBindings);

            RebuildDynamicPortDescriptorsLocked();
            RebuildCompiledMacrosLocked();
            RebuildRuntimeLocked();
        }

        if (initialMacroValues is not null)
        {
            int count = Math.Min(MacroCount, initialMacroValues.Count);
            for (int i = 0; i < count; i++)
            {
                SetParameter(i, initialMacroValues[i]);
            }
        }
    }

    public void AddOrUpdateMacroBinding(SubPatchMacroBinding binding)
    {
        if ((uint)binding.MacroIndex >= MacroCount) return;

        float? syncNorm = null;
        lock (_stateLock)
        {
            _macroBindings.RemoveAll(m =>
                m.MacroIndex == binding.MacroIndex &&
                m.TargetNodeId == binding.TargetNodeId &&
                string.Equals(m.TargetParamKey, binding.TargetParamKey, StringComparison.Ordinal));
            _macroBindings.Add(binding);

            // If this is the first binding on this macro slot, match the macro knob to the parameter's current value
            int slotCount = _macroBindings.Count(m => m.MacroIndex == binding.MacroIndex);
            if (slotCount == 1)
            {
                PatchNode? targetNode = _innerGraph.FindNode(binding.TargetNodeId);
                if (targetNode is not null)
                {
                    for (int p = 0; p < targetNode.Module.Parameters.Count; p++)
                    {
                        ParameterDescriptor desc = targetNode.Module.Parameters[p];
                        if (string.Equals(desc.Key, binding.TargetParamKey, StringComparison.Ordinal))
                        {
                            syncNorm = ComputeNormalizedValue(
                                targetNode.Module.GetParameter(p), desc, binding.RangeMin, binding.RangeMax);
                            break;
                        }
                    }
                }
            }

            RebuildCompiledMacrosLocked();
        }

        if (syncNorm.HasValue)
        {
            SetParameter(binding.MacroIndex, syncNorm.Value);
        }
    }

    public void RemoveMacroBinding(int macroIndex, int targetNodeId, string paramKey)
    {
        lock (_stateLock)
        {
            _macroBindings.RemoveAll(m =>
                m.MacroIndex == macroIndex &&
                m.TargetNodeId == targetNodeId &&
                string.Equals(m.TargetParamKey, paramKey, StringComparison.Ordinal));
            RebuildCompiledMacrosLocked();
        }
    }

    public void ClearMacroSlot(int macroIndex)
    {
        lock (_stateLock)
        {
            _macroBindings.RemoveAll(m => m.MacroIndex == macroIndex);
            RebuildCompiledMacrosLocked();
        }
    }

    public string GetMacroDisplayLabel(int macroIndex)
    {
        lock (_stateLock)
        {
            SubPatchMacroBinding? first = _macroBindings.FirstOrDefault(m => m.MacroIndex == macroIndex);
            if (first is null) return $"Macro {macroIndex + 1}";
            return string.IsNullOrWhiteSpace(first.Label) ? $"Macro {macroIndex + 1}" : first.Label;
        }
    }

    public bool HasMacroBinding(int macroIndex)
    {
        lock (_stateLock)
        {
            for (int i = 0; i < _macroBindings.Count; i++)
            {
                if (_macroBindings[i].MacroIndex == macroIndex) return true;
            }
            return false;
        }
    }

    protected override void OnParameterChanged(int paramIndex, float value)
    {
        CompiledMacroEntry[] entries = Volatile.Read(ref _compiledMacros);
        for (int i = 0; i < entries.Length; i++)
        {
            ref readonly CompiledMacroEntry entry = ref entries[i];
            if (entry.MacroIndex != paramIndex) continue;
            ApplyMacroEntry(in entry, value);
        }
    }

    public override void Prepare(int sampleRate, int blockSize)
    {
        base.Prepare(sampleRate, blockSize);
        lock (_stateLock)
        {
            _preparedSampleRate = sampleRate;
            _preparedBlockSize = blockSize;
            RebuildRuntimeLocked();
        }
    }

    public override void Reset()
    {
        base.Reset();
        lock (_stateLock)
        {
            foreach (PatchNode n in _innerGraph.Nodes)
            {
                n.Module.Reset();
            }
            _innerFeedbackPool.ClearAll();
        }
    }

    public override void Process(in ProcessContext ctx)
    {
        CompiledSubPatchRuntime? rt = Volatile.Read(ref _runtime);
        if (rt is null)
        {
            return;
        }

        // Bind outer input/output buffer references without any allocations
        rt.InputBridge.BindOuter(in ctx);
        rt.OutputBridge.BindOuter(in ctx);
        try
        {
            rt.Compiled.ProcessBlock(rt.ScratchMasterLeft, rt.ScratchMasterRight, ctx.IsOfflineRender);
        }
        finally
        {
            rt.InputBridge.ClearOuter();
            rt.OutputBridge.ClearOuter();
        }

        // Update meters from first exposed audio/CV outputs
        if (rt.FirstAudioOutIndex >= 0 && rt.FirstAudioOutIndex < Outputs.Count)
        {
            UpdateAudioMeters(ctx.GetAudioOut(rt.FirstAudioOutIndex));
        }
        if (rt.FirstCvOutIndex >= 0 && rt.FirstCvOutIndex < Outputs.Count)
        {
            UpdateCvMeter(ctx.GetCvOut(rt.FirstCvOutIndex));
        }
    }

    public override void WriteCustomState(Utf8JsonWriter writer)
    {
        lock (_stateLock)
        {
            writer.WriteString("rackName", _rackName);

            PatchDocument innerDoc = PatchSerializer.ToDocument(_innerGraph, _preparedSampleRate, _preparedBlockSize);
            writer.WritePropertyName("innerPatch");
            JsonSerializer.Serialize(writer, innerDoc, s_jsonOpts);

            writer.WriteStartArray("exposedInputs");
            foreach (SubPatchBoundaryPort bp in _exposedInputs)
            {
                writer.WriteStartObject();
                writer.WriteString("name", bp.Name);
                writer.WriteString("kind", bp.Kind.ToString());
                writer.WriteNumber("nodeId", bp.InnerNodeId);
                writer.WriteNumber("portIndex", bp.InnerPortIndex);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();

            writer.WriteStartArray("exposedOutputs");
            foreach (SubPatchBoundaryPort bp in _exposedOutputs)
            {
                writer.WriteStartObject();
                writer.WriteString("name", bp.Name);
                writer.WriteString("kind", bp.Kind.ToString());
                writer.WriteNumber("nodeId", bp.InnerNodeId);
                writer.WriteNumber("portIndex", bp.InnerPortIndex);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();

            writer.WriteStartArray("macros");
            foreach (SubPatchMacroBinding m in _macroBindings)
            {
                writer.WriteStartObject();
                writer.WriteNumber("macroIndex", m.MacroIndex);
                writer.WriteNumber("nodeId", m.TargetNodeId);
                writer.WriteString("paramKey", m.TargetParamKey);
                writer.WriteNumber("min", m.RangeMin);
                writer.WriteNumber("max", m.RangeMax);
                writer.WriteString("label", m.Label);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }
    }

    public override void ReadCustomState(JsonElement element)
    {
        if (t_deserializeDepth >= MaxNestingDepth)
        {
            return;
        }

        t_deserializeDepth++;
        try
        {
            string rackName = element.TryGetProperty("rackName", out JsonElement rn) && rn.ValueKind == JsonValueKind.String
                ? (rn.GetString() ?? "Sub-Patch Rack")
                : "Sub-Patch Rack";

            PatchGraph loadedInner;
            if (element.TryGetProperty("innerPatch", out JsonElement innerEl) && innerEl.ValueKind == JsonValueKind.Object)
            {
                loadedInner = PatchSerializer.Deserialize(innerEl.GetRawText(), _registry, out _, out _);
            }
            else
            {
                loadedInner = new PatchGraph();
            }

            var inPorts = ReadBoundaryList(element, "exposedInputs");
            var outPorts = ReadBoundaryList(element, "exposedOutputs");
            var macros = new List<SubPatchMacroBinding>();
            if (element.TryGetProperty("macros", out JsonElement mArr) && mArr.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in mArr.EnumerateArray())
                {
                    if (item.TryGetProperty("macroIndex", out JsonElement miEl) && miEl.TryGetInt32(out int mi) &&
                        item.TryGetProperty("nodeId", out JsonElement nidEl) && nidEl.TryGetInt32(out int nid) &&
                        item.TryGetProperty("paramKey", out JsonElement pkEl) && pkEl.ValueKind == JsonValueKind.String &&
                        item.TryGetProperty("min", out JsonElement minEl) && minEl.TryGetSingle(out float minV) &&
                        item.TryGetProperty("max", out JsonElement maxEl) && maxEl.TryGetSingle(out float maxV))
                    {
                        string key = pkEl.GetString() ?? string.Empty;
                        string label = item.TryGetProperty("label", out JsonElement lblEl) && lblEl.ValueKind == JsonValueKind.String
                            ? (lblEl.GetString() ?? $"Macro {mi + 1}")
                            : $"Macro {mi + 1}";
                        if (!string.IsNullOrWhiteSpace(key) && (uint)mi < MacroCount)
                        {
                            macros.Add(new SubPatchMacroBinding(mi, nid, key, minV, maxV, label));
                        }
                    }
                }
            }

            ConfigureContents(rackName, loadedInner, inPorts, outPorts, macros);
            loadedInner.Dispose();
        }
        finally
        {
            t_deserializeDepth--;
        }
    }

    public override void Dispose()
    {
        lock (_stateLock)
        {
            Volatile.Write(ref _runtime, null);
            Volatile.Write(ref _compiledMacros, []);
            _innerGraph.Dispose();
        }
        base.Dispose();
    }

    public static float ComputeNormalizedValue(float currentValue, ParameterDescriptor desc, float rangeMin, float rangeMax)
    {
        if (MathF.Abs(rangeMax - rangeMin) < 1e-9f)
        {
            return 0.5f;
        }

        if (desc.Scale == ParameterScale.Logarithmic && rangeMin > 0f && rangeMax > 0f && currentValue > 0f)
        {
            float ratio = MathF.Log(currentValue / rangeMin) / MathF.Log(rangeMax / rangeMin);
            return Math.Clamp(ratio, 0f, 1f);
        }

        return Math.Clamp((currentValue - rangeMin) / (rangeMax - rangeMin), 0f, 1f);
    }

    private static void ApplyMacroEntry(in CompiledMacroEntry entry, float norm01)
    {
        float t = Math.Clamp(norm01, 0f, 1f);
        float mapped;
        if (entry.IsDiscrete)
        {
            mapped = MathF.Round(entry.RangeMin + (entry.RangeMax - entry.RangeMin) * t);
        }
        else if (entry.IsLog)
        {
            mapped = entry.RangeMin * MathF.Pow(entry.RangeMax / entry.RangeMin, t);
        }
        else
        {
            mapped = entry.RangeMin + (entry.RangeMax - entry.RangeMin) * t;
        }
        entry.Target.SetParameter(entry.ParamIndex, mapped);
    }

    private void RebuildDynamicPortDescriptorsLocked()
    {
        _dynamicInputs.Clear();
        for (int i = 0; i < _exposedInputs.Count; i++)
        {
            SubPatchBoundaryPort bp = _exposedInputs[i];
            _dynamicInputs.Add(new PortDescriptor(i, bp.Name, bp.Kind, PortDirection.Input, $"Sub-Patch Input -> {bp.Name}"));
        }

        _dynamicOutputs.Clear();
        for (int i = 0; i < _exposedOutputs.Count; i++)
        {
            SubPatchBoundaryPort bp = _exposedOutputs[i];
            _dynamicOutputs.Add(new PortDescriptor(i, bp.Name, bp.Kind, PortDirection.Output, $"Sub-Patch Output <- {bp.Name}"));
        }
    }

    private void RebuildCompiledMacrosLocked()
    {
        var compiled = new List<CompiledMacroEntry>(_macroBindings.Count);
        foreach (SubPatchMacroBinding b in _macroBindings)
        {
            PatchNode? node = _innerGraph.FindNode(b.TargetNodeId);
            if (node is null) continue;

            IReadOnlyList<ParameterDescriptor> pDescs = node.Module.Parameters;
            for (int p = 0; p < pDescs.Count; p++)
            {
                ParameterDescriptor desc = pDescs[p];
                if (!string.Equals(desc.Key, b.TargetParamKey, StringComparison.Ordinal)) continue;

                bool isDiscrete = desc.Scale is ParameterScale.Bool or ParameterScale.Enum;
                bool isLog = desc.Scale == ParameterScale.Logarithmic && b.RangeMin > 0f && b.RangeMax > 0f;
                compiled.Add(new CompiledMacroEntry(b.MacroIndex, node.Module, p, isLog, isDiscrete, b.RangeMin, b.RangeMax));
                break;
            }
        }
        Volatile.Write(ref _compiledMacros, compiled.ToArray());
    }

    private void RebuildRuntimeLocked()
    {
        if (_innerGraph.Nodes.Count == 0)
        {
            Volatile.Write(ref _runtime, null);
            return;
        }

        int maxNodeId = 0;
        foreach (PatchNode n in _innerGraph.Nodes)
        {
            if (n.Id > maxNodeId) maxNodeId = n.Id;
        }

        int inBridgeId = maxNodeId + 1;
        int outBridgeId = maxNodeId + 2;

        var inBridge = new SubPatchInputBridgeModule(inBridgeId, _exposedInputs);
        var outBridge = new SubPatchOutputBridgeModule(outBridgeId, _exposedOutputs);

        var execGraph = new PatchGraph();
        try
        {
            execGraph.AddNode(inBridge, Vector2.Zero);
            foreach (PatchNode n in _innerGraph.Nodes)
            {
                execGraph.AddNode(n.Module, n.GridPosition);
            }
            execGraph.AddNode(outBridge, Vector2.Zero);

            foreach (PatchCable c in _innerGraph.Cables)
            {
                execGraph.AddCable(c.SourceNodeId, c.SourcePortIndex, c.TargetNodeId, c.TargetPortIndex);
            }

            for (int i = 0; i < _exposedInputs.Count; i++)
            {
                SubPatchBoundaryPort bp = _exposedInputs[i];
                execGraph.AddCable(inBridgeId, i, bp.InnerNodeId, bp.InnerPortIndex);
            }

            for (int i = 0; i < _exposedOutputs.Count; i++)
            {
                SubPatchBoundaryPort bp = _exposedOutputs[i];
                execGraph.AddCable(bp.InnerNodeId, bp.InnerPortIndex, outBridgeId, i);
            }

            // Bind any IGraphAwareModule inside the sub-patch to inner siblings
            IAudioModule[] innerSnapshot = _innerGraph.Nodes.Select(n => n.Module).ToArray();
            for (int i = 0; i < innerSnapshot.Length; i++)
            {
                if (innerSnapshot[i] is IGraphAwareModule aware)
                {
                    aware.BindGraphSnapshot(innerSnapshot);
                }
            }

            CompiledGraph compiled = GraphCompiler.Compile(execGraph, _preparedSampleRate, _preparedBlockSize, _innerFeedbackPool);

            int firstAudioOut = -1;
            int firstCvOut = -1;
            for (int i = 0; i < _exposedOutputs.Count; i++)
            {
                if (_exposedOutputs[i].Kind == PortKind.Audio && firstAudioOut < 0) firstAudioOut = i;
                if (_exposedOutputs[i].Kind == PortKind.Cv && firstCvOut < 0) firstCvOut = i;
            }

            Volatile.Write(ref _runtime, new CompiledSubPatchRuntime(
                compiled,
                inBridge,
                outBridge,
                new float[_preparedBlockSize],
                new float[_preparedBlockSize],
                firstAudioOut,
                firstCvOut));
        }
        finally
        {
            // Never dispose inner user modules when discarding transient execGraph!
            execGraph.Clear(disposeModules: false);
        }
    }

    private static List<SubPatchBoundaryPort> ReadBoundaryList(JsonElement element, string propName)
    {
        var list = new List<SubPatchBoundaryPort>();
        if (!element.TryGetProperty(propName, out JsonElement arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return list;
        }

        foreach (JsonElement item in arr.EnumerateArray())
        {
            if (item.TryGetProperty("name", out JsonElement nEl) && nEl.ValueKind == JsonValueKind.String &&
                item.TryGetProperty("kind", out JsonElement kEl) && kEl.ValueKind == JsonValueKind.String &&
                Enum.TryParse<PortKind>(kEl.GetString(), ignoreCase: true, out PortKind kind) &&
                item.TryGetProperty("nodeId", out JsonElement idEl) && idEl.TryGetInt32(out int nodeId) &&
                item.TryGetProperty("portIndex", out JsonElement pEl) && pEl.TryGetInt32(out int portIdx))
            {
                list.Add(new SubPatchBoundaryPort(nEl.GetString() ?? "Port", kind, nodeId, portIdx));
            }
        }
        return list;
    }

    private static readonly JsonSerializerOptions s_jsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly record struct CompiledMacroEntry(
        int MacroIndex,
        IAudioModule Target,
        int ParamIndex,
        bool IsLog,
        bool IsDiscrete,
        float RangeMin,
        float RangeMax);

    private sealed class CompiledSubPatchRuntime(
        CompiledGraph compiled,
        SubPatchInputBridgeModule inputBridge,
        SubPatchOutputBridgeModule outputBridge,
        float[] scratchMasterLeft,
        float[] scratchMasterRight,
        int firstAudioOutIndex,
        int firstCvOutIndex)
    {
        public CompiledGraph Compiled { get; } = compiled;
        public SubPatchInputBridgeModule InputBridge { get; } = inputBridge;
        public SubPatchOutputBridgeModule OutputBridge { get; } = outputBridge;
        public float[] ScratchMasterLeft { get; } = scratchMasterLeft;
        public float[] ScratchMasterRight { get; } = scratchMasterRight;
        public int FirstAudioOutIndex { get; } = firstAudioOutIndex;
        public int FirstCvOutIndex { get; } = firstCvOutIndex;
    }

    /// <summary>Internal bridge node that injects outer SubPatch input buffers into the inner CompiledGraph.</summary>
    private sealed class SubPatchInputBridgeModule : ModuleBase
    {
        private readonly PortKind[] _kinds;
        private readonly AudioBuffer?[] _outerAudio;
        private readonly CvBuffer?[] _outerCv;

        public override string TypeId => "__subpatch_in_bridge";
        public override string DisplayName => "SubPatch In";
        public override ModuleCategory Category => ModuleCategory.Utility;

        public SubPatchInputBridgeModule(int id, IReadOnlyList<SubPatchBoundaryPort> ports)
            : base(id, inputs: [], outputs: BuildPorts(ports), parameters: [])
        {
            _kinds = new PortKind[ports.Count];
            _outerAudio = new AudioBuffer?[ports.Count];
            _outerCv = new CvBuffer?[ports.Count];
            for (int i = 0; i < ports.Count; i++)
            {
                _kinds[i] = ports[i].Kind;
            }
        }

        private static PortDescriptor[] BuildPorts(IReadOnlyList<SubPatchBoundaryPort> ports)
        {
            var arr = new PortDescriptor[ports.Count];
            for (int i = 0; i < ports.Count; i++)
            {
                arr[i] = new PortDescriptor(i, ports[i].Name, ports[i].Kind, PortDirection.Output);
            }
            return arr;
        }

        public void BindOuter(in ProcessContext outerCtx)
        {
            for (int i = 0; i < _kinds.Length; i++)
            {
                if (_kinds[i] == PortKind.Audio)
                {
                    _outerAudio[i] = outerCtx.GetAudioIn(i);
                }
                else
                {
                    _outerCv[i] = outerCtx.GetCvIn(i);
                }
            }
        }

        public void ClearOuter()
        {
            Array.Clear(_outerAudio);
            Array.Clear(_outerCv);
        }

        public override void Process(in ProcessContext ctx)
        {
            for (int i = 0; i < _kinds.Length; i++)
            {
                if (_kinds[i] == PortKind.Audio)
                {
                    AudioBuffer? src = _outerAudio[i];
                    if (src is not null) ctx.GetAudioOut(i).CopyFrom(src);
                }
                else
                {
                    CvBuffer? src = _outerCv[i];
                    if (src is not null) ctx.GetCvOut(i).CopyFrom(src);
                }
            }
        }
    }

    /// <summary>Internal bridge node that copies inner CompiledGraph outputs directly to outer SubPatch outputs.</summary>
    private sealed class SubPatchOutputBridgeModule : ModuleBase
    {
        private readonly PortKind[] _kinds;
        private readonly AudioBuffer?[] _outerAudio;
        private readonly CvBuffer?[] _outerCv;

        public override string TypeId => "__subpatch_out_bridge";
        public override string DisplayName => "SubPatch Out";
        public override ModuleCategory Category => ModuleCategory.Utility;

        public SubPatchOutputBridgeModule(int id, IReadOnlyList<SubPatchBoundaryPort> ports)
            : base(id, inputs: BuildPorts(ports), outputs: [], parameters: [])
        {
            _kinds = new PortKind[ports.Count];
            _outerAudio = new AudioBuffer?[ports.Count];
            _outerCv = new CvBuffer?[ports.Count];
            for (int i = 0; i < ports.Count; i++)
            {
                _kinds[i] = ports[i].Kind;
            }
        }

        private static PortDescriptor[] BuildPorts(IReadOnlyList<SubPatchBoundaryPort> ports)
        {
            var arr = new PortDescriptor[ports.Count];
            for (int i = 0; i < ports.Count; i++)
            {
                arr[i] = new PortDescriptor(i, ports[i].Name, ports[i].Kind, PortDirection.Input);
            }
            return arr;
        }

        public void BindOuter(in ProcessContext outerCtx)
        {
            for (int i = 0; i < _kinds.Length; i++)
            {
                if (_kinds[i] == PortKind.Audio)
                {
                    _outerAudio[i] = outerCtx.GetAudioOut(i);
                }
                else
                {
                    _outerCv[i] = outerCtx.GetCvOut(i);
                }
            }
        }

        public void ClearOuter()
        {
            Array.Clear(_outerAudio);
            Array.Clear(_outerCv);
        }

        public override void Process(in ProcessContext ctx)
        {
            for (int i = 0; i < _kinds.Length; i++)
            {
                if (_kinds[i] == PortKind.Audio)
                {
                    AudioBuffer? dst = _outerAudio[i];
                    if (dst is not null) dst.CopyFrom(ctx.GetAudioIn(i));
                }
                else
                {
                    CvBuffer? dst = _outerCv[i];
                    if (dst is not null) dst.CopyFrom(ctx.GetCvIn(i));
                }
            }
        }
    }
}
