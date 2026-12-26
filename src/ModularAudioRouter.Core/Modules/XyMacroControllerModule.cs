using System.Text.Json;
using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

public enum MacroSourceSlot
{
    PadX = 0,
    PadY = 1,
    Macro1 = 2,
    Macro2 = 3,
    Macro3 = 4,
    Macro4 = 5,
}

public sealed record MacroMappingEntry(
    MacroSourceSlot Source,
    int TargetNodeId,
    string TargetParamKey,
    float RangeMin,
    float RangeMax);

/// <summary>
/// 2D Draggable XY Performance Touchpad + 4-Knob Multi-Target Macro Rack + USB MIDI CC Learn.
/// Sweep one mouse finger across the Kaoss-style XY pad (with optional spring-back) or twist a Macro knob / MIDI CC
/// to modulate multiple parameters across ANY modules in the patch simultaneously (with logarithmic Hz scaling
/// and inverted range support), PLUS direct CV outputs for every axis &amp; macro!
/// Zero allocations and zero locks on the real-time audio thread.
/// </summary>
public sealed class XyMacroControllerModule : ModuleBase, IGraphAwareModule, INodeIdRemappableModule
{
    public const int SourceCount = 6;
    public const int TrailCapacity = 24;

    public const int InPadXCv = 0;
    public const int InPadYCv = 1;
    public const int InMacro1Cv = 2;
    public const int InMacro2Cv = 3;

    public const int OutPadXCv = 0;
    public const int OutPadYCv = 1;
    public const int OutTouchGateCv = 2;
    public const int OutMacro1Cv = 3;
    public const int OutMacro2Cv = 4;
    public const int OutMacro3Cv = 5;
    public const int OutMacro4Cv = 6;

    public const int ParamPadX = 0;
    public const int ParamPadY = 1;
    public const int ParamMacro1 = 2;
    public const int ParamMacro2 = 3;
    public const int ParamMacro3 = 4;
    public const int ParamMacro4 = 5;
    public const int ParamSpringReturn = 6;
    public const int ParamSmoothMs = 7;

    public static readonly string[] SourceNames = ["Pad X", "Pad Y", "Macro 1", "Macro 2", "Macro 3", "Macro 4"];

    private readonly struct CompiledTarget
    {
        public readonly int SourceIdx;
        public readonly IAudioModule Target;
        public readonly int ParamIndex;
        public readonly bool IsLog;
        public readonly bool IsDiscrete;
        public readonly float RangeMin;
        public readonly float RangeMax;

        public CompiledTarget(int sourceIdx, IAudioModule target, int paramIndex, bool isLog, bool isDiscrete, float rangeMin, float rangeMax)
        {
            SourceIdx = sourceIdx;
            Target = target;
            ParamIndex = paramIndex;
            IsLog = isLog;
            IsDiscrete = isDiscrete;
            RangeMin = rangeMin;
            RangeMax = rangeMax;
        }
    }

    private readonly object _mapLock = new();
    private readonly List<MacroMappingEntry> _mappings = [];
    private IAudioModule[] _boundModules = [];
    private CompiledTarget[] _compiledTargets = [];

    private readonly ParameterSmoother[] _smoothers = new ParameterSmoother[SourceCount];
    private readonly float[] _lastAppliedSource = new float[SourceCount];
    private readonly float[] _liveSourceValues = new float[SourceCount];
    private readonly int[] _midiCcForSource = [-1, -1, -1, -1, -1, -1];
    private int _midiLearnArmedSource = -1;

    // 2D comet trail ring buffer for visual feedback
    private readonly float[] _trailX = new float[TrailCapacity];
    private readonly float[] _trailY = new float[TrailCapacity];
    private int _trailWriteIdx;
    private int _trailCount;
    private int _isTouched;

    public override string TypeId => "xy_macro";
    public override string DisplayName => "XY Pad & Macro Rack";
    public override ModuleCategory Category => ModuleCategory.Cv;

    public bool IsPadTouched
    {
        get => Volatile.Read(ref _isTouched) != 0;
        set => Volatile.Write(ref _isTouched, value ? 1 : 0);
    }

    public int MidiLearnArmedSource => Volatile.Read(ref _midiLearnArmedSource);

    public float GetLiveSource(MacroSourceSlot slot) => Volatile.Read(ref _liveSourceValues[(int)slot]);

    public int GetLearnedCc(MacroSourceSlot slot) => Volatile.Read(ref _midiCcForSource[(int)slot]);

    public XyMacroControllerModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InPadXCv, "Pad X CV In", PortKind.Cv, PortDirection.Input, "External CV modulation for Pad X"),
                new PortDescriptor(InPadYCv, "Pad Y CV In", PortKind.Cv, PortDirection.Input, "External CV modulation for Pad Y"),
                new PortDescriptor(InMacro1Cv, "Macro 1 CV In", PortKind.Cv, PortDirection.Input, "External CV modulation for Macro 1"),
                new PortDescriptor(InMacro2Cv, "Macro 2 CV In", PortKind.Cv, PortDirection.Input, "External CV modulation for Macro 2"),
            ],
            [
                new PortDescriptor(OutPadXCv, "Pad X Out", PortKind.Cv, PortDirection.Output, "Smoothed [0..1] X-axis CV"),
                new PortDescriptor(OutPadYCv, "Pad Y Out", PortKind.Cv, PortDirection.Output, "Smoothed [0..1] Y-axis CV"),
                new PortDescriptor(OutTouchGateCv, "Touch Gate", PortKind.Cv, PortDirection.Output, "1.0 while dragging XY pad, 0.0 when released"),
                new PortDescriptor(OutMacro1Cv, "Macro 1 Out", PortKind.Cv, PortDirection.Output, "Smoothed [0..1] Macro 1 CV"),
                new PortDescriptor(OutMacro2Cv, "Macro 2 Out", PortKind.Cv, PortDirection.Output, "Smoothed [0..1] Macro 2 CV"),
                new PortDescriptor(OutMacro3Cv, "Macro 3 Out", PortKind.Cv, PortDirection.Output, "Smoothed [0..1] Macro 3 CV"),
                new PortDescriptor(OutMacro4Cv, "Macro 4 Out", PortKind.Cv, PortDirection.Output, "Smoothed [0..1] Macro 4 CV"),
            ],
            [
                new ParameterDescriptor(ParamPadX, "pad_x", "Pad X", 0f, 1f, 0.5f),
                new ParameterDescriptor(ParamPadY, "pad_y", "Pad Y", 0f, 1f, 0.5f),
                new ParameterDescriptor(ParamMacro1, "macro_1", "Macro 1", 0f, 1f, 0.5f),
                new ParameterDescriptor(ParamMacro2, "macro_2", "Macro 2", 0f, 1f, 0.5f),
                new ParameterDescriptor(ParamMacro3, "macro_3", "Macro 3", 0f, 1f, 0.5f),
                new ParameterDescriptor(ParamMacro4, "macro_4", "Macro 4", 0f, 1f, 0.5f),
                new ParameterDescriptor(ParamSpringReturn, "spring_return", "Kaoss Spring Back", 0f, 1f, 0f, "", ParameterScale.Bool),
                new ParameterDescriptor(ParamSmoothMs, "smooth_ms", "Glide Smooth", 1f, 250f, 18f, "ms"),
            ])
    {
        Prepare(SampleRate, BlockSize);
        Reset();
    }

    public void ArmMidiLearn(MacroSourceSlot slot)
    {
        int idx = (int)slot;
        int cur = Volatile.Read(ref _midiLearnArmedSource);
        Volatile.Write(ref _midiLearnArmedSource, cur == idx ? -1 : idx);
    }

    public void ClearLearnedCc(MacroSourceSlot slot)
    {
        Volatile.Write(ref _midiCcForSource[(int)slot], -1);
    }

    /// <summary>
    /// Called from Windows MIDI input thread on any incoming CC message.
    /// Learns CC if armed, and smoothly updates any bound Pad X/Y or Macro 1-4 controls!
    /// </summary>
    public bool HandleIncomingMidiCc(int ccNumber, int value0To127, out string? learnedSlotName)
    {
        learnedSlotName = null;
        int cc = Math.Clamp(ccNumber, 0, 127);
        float norm = Math.Clamp(value0To127 / 127f, 0f, 1f);

        int armed = Interlocked.Exchange(ref _midiLearnArmedSource, -1);
        if (armed >= 0 && armed < SourceCount)
        {
            Volatile.Write(ref _midiCcForSource[armed], cc);
            learnedSlotName = SourceNames[armed];
        }

        bool matched = learnedSlotName is not null;
        for (int s = 0; s < SourceCount; s++)
        {
            if (Volatile.Read(ref _midiCcForSource[s]) == cc)
            {
                SetParameter(ParamPadX + s, norm);
                matched = true;
            }
        }
        return matched;
    }

    public void RecordTrailPoint(float x, float y)
    {
        int idx = _trailWriteIdx;
        Volatile.Write(ref _trailX[idx], Math.Clamp(x, 0f, 1f));
        Volatile.Write(ref _trailY[idx], Math.Clamp(y, 0f, 1f));
        _trailWriteIdx = (idx + 1) % TrailCapacity;
        if (_trailCount < TrailCapacity) _trailCount++;
    }

    public int CopyTrailPoints(Span<float> outX, Span<float> outY)
    {
        int count = Math.Min(_trailCount, Math.Min(outX.Length, outY.Length));
        int start = (_trailWriteIdx - count + TrailCapacity) % TrailCapacity;
        for (int i = 0; i < count; i++)
        {
            int idx = (start + i) % TrailCapacity;
            outX[i] = Volatile.Read(ref _trailX[idx]);
            outY[i] = Volatile.Read(ref _trailY[idx]);
        }
        return count;
    }

    public IReadOnlyList<MacroMappingEntry> GetMappingsSnapshot()
    {
        lock (_mapLock) return _mappings.ToArray();
    }

    public void AddOrUpdateMapping(MacroSourceSlot source, int targetNodeId, string paramKey, float rangeMin, float rangeMax)
    {
        if (targetNodeId == Id || string.IsNullOrWhiteSpace(paramKey)) return;
        lock (_mapLock)
        {
            _mappings.RemoveAll(m => m.Source == source && m.TargetNodeId == targetNodeId && m.TargetParamKey == paramKey);
            _mappings.Add(new MacroMappingEntry(source, targetNodeId, paramKey, rangeMin, rangeMax));
        }
        RebuildCompiledTargets();
        _lastAppliedSource[(int)source] = -99f;
    }

    public void RemoveMappingAt(int index)
    {
        lock (_mapLock)
        {
            if (index >= 0 && index < _mappings.Count)
            {
                _mappings.RemoveAt(index);
            }
        }
        RebuildCompiledTargets();
    }

    public void ClearMappings()
    {
        lock (_mapLock) _mappings.Clear();
        RebuildCompiledTargets();
    }

    public void RemapNodeIds(IReadOnlyDictionary<int, int> nodeIdMap)
    {
        ArgumentNullException.ThrowIfNull(nodeIdMap);
        lock (_mapLock)
        {
            for (int i = 0; i < _mappings.Count; i++)
            {
                MacroMappingEntry m = _mappings[i];
                if (nodeIdMap.TryGetValue(m.TargetNodeId, out int newId))
                {
                    _mappings[i] = m with { TargetNodeId = newId };
                }
            }
        }
        RebuildCompiledTargets();
    }

    public void BindGraphSnapshot(IReadOnlyList<IAudioModule> allModules)
    {
        IAudioModule[] copy = new IAudioModule[allModules.Count];
        for (int i = 0; i < allModules.Count; i++) copy[i] = allModules[i];
        Volatile.Write(ref _boundModules, copy);
        RebuildCompiledTargets();
    }

    private void RebuildCompiledTargets()
    {
        IAudioModule[] modules = Volatile.Read(ref _boundModules);
        var list = new List<CompiledTarget>();

        lock (_mapLock)
        {
            for (int i = 0; i < _mappings.Count; i++)
            {
                MacroMappingEntry entry = _mappings[i];
                for (int m = 0; m < modules.Length; m++)
                {
                    IAudioModule mod = modules[m];
                    if (mod.Id != entry.TargetNodeId || mod.Id == Id || mod is XyMacroControllerModule) continue;

                    for (int p = 0; p < mod.Parameters.Count; p++)
                    {
                        ParameterDescriptor desc = mod.Parameters[p];
                        if (!string.Equals(desc.Key, entry.TargetParamKey, StringComparison.Ordinal)) continue;

                        bool isDiscrete = desc.Scale is ParameterScale.Bool or ParameterScale.Enum;
                        bool isLog = desc.Scale == ParameterScale.Logarithmic && entry.RangeMin > 0f && entry.RangeMax > 0f;
                        list.Add(new CompiledTarget((int)entry.Source, mod, p, isLog, isDiscrete, entry.RangeMin, entry.RangeMax));
                        break;
                    }
                    break;
                }
            }
        }

        Volatile.Write(ref _compiledTargets, list.ToArray());
    }

    public override void Prepare(int sampleRate, int blockSize)
    {
        base.Prepare(sampleRate, blockSize);
        float smoothMs = Math.Clamp(GetParameter(ParamSmoothMs), 1f, 250f);
        for (int s = 0; s < SourceCount; s++)
        {
            _smoothers[s].Prepare(sampleRate, smoothMs);
        }
    }

    public override void Reset()
    {
        base.Reset();
        for (int s = 0; s < SourceCount; s++)
        {
            float v = GetParameter(ParamPadX + s);
            _smoothers[s].Reset(v);
            _lastAppliedSource[s] = -99f;
            Volatile.Write(ref _liveSourceValues[s], v);
        }
        _trailCount = 0;
        _trailWriteIdx = 0;
        Volatile.Write(ref _isTouched, 0);
    }

    public override void Process(in ProcessContext ctx)
    {
        float smoothMs = Math.Clamp(GetParameter(ParamSmoothMs), 1f, 250f);
        bool springReturn = GetParameter(ParamSpringReturn) >= 0.5f;
        bool touched = Volatile.Read(ref _isTouched) != 0;

        // Kaoss spring-back gently pulls Pad X/Y back toward center (0.5, 0.5) when finger releases
        if (springReturn && !touched)
        {
            float springAlpha = 1f - MathF.Exp(-((float)ctx.BlockSize / ctx.SampleRate) / 0.14f);
            float curX = GetParameter(ParamPadX);
            float curY = GetParameter(ParamPadY);
            if (MathF.Abs(curX - 0.5f) > 1e-4f) SetParameter(ParamPadX, curX + springAlpha * (0.5f - curX));
            if (MathF.Abs(curY - 0.5f) > 1e-4f) SetParameter(ParamPadY, curY + springAlpha * (0.5f - curY));
        }

        float[]? inXCv = ctx.IsInputConnected(InPadXCv) ? ctx.GetCvIn(InPadXCv).Values : null;
        float[]? inYCv = ctx.IsInputConnected(InPadYCv) ? ctx.GetCvIn(InPadYCv).Values : null;
        float[]? inM1Cv = ctx.IsInputConnected(InMacro1Cv) ? ctx.GetCvIn(InMacro1Cv).Values : null;
        float[]? inM2Cv = ctx.IsInputConnected(InMacro2Cv) ? ctx.GetCvIn(InMacro2Cv).Values : null;

        float[] outX = ctx.GetCvOut(OutPadXCv).Values;
        float[] outY = ctx.GetCvOut(OutPadYCv).Values;
        float[] outGate = ctx.GetCvOut(OutTouchGateCv).Values;
        float[] outM1 = ctx.GetCvOut(OutMacro1Cv).Values;
        float[] outM2 = ctx.GetCvOut(OutMacro2Cv).Values;
        float[] outM3 = ctx.GetCvOut(OutMacro3Cv).Values;
        float[] outM4 = ctx.GetCvOut(OutMacro4Cv).Values;

        Span<float> baseVals = stackalloc float[SourceCount];
        for (int s = 0; s < SourceCount; s++)
        {
            baseVals[s] = GetParameter(ParamPadX + s);
            _smoothers[s].Prepare(ctx.SampleRate, smoothMs);
        }

        Span<float> endVals = stackalloc float[SourceCount];
        float gateVal = touched ? 1.0f : 0.0f;

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            float vx = _smoothers[0].Next(Math.Clamp(baseVals[0] + (inXCv is not null ? inXCv[i] * 0.5f : 0f), 0f, 1f));
            float vy = _smoothers[1].Next(Math.Clamp(baseVals[1] + (inYCv is not null ? inYCv[i] * 0.5f : 0f), 0f, 1f));
            float vm1 = _smoothers[2].Next(Math.Clamp(baseVals[2] + (inM1Cv is not null ? inM1Cv[i] * 0.5f : 0f), 0f, 1f));
            float vm2 = _smoothers[3].Next(Math.Clamp(baseVals[3] + (inM2Cv is not null ? inM2Cv[i] * 0.5f : 0f), 0f, 1f));
            float vm3 = _smoothers[4].Next(Math.Clamp(baseVals[4], 0f, 1f));
            float vm4 = _smoothers[5].Next(Math.Clamp(baseVals[5], 0f, 1f));

            outX[i] = vx;
            outY[i] = vy;
            outGate[i] = gateVal;
            outM1[i] = vm1;
            outM2[i] = vm2;
            outM3[i] = vm3;
            outM4[i] = vm4;

            if (i == ctx.BlockSize - 1)
            {
                endVals[0] = vx; endVals[1] = vy; endVals[2] = vm1;
                endVals[3] = vm2; endVals[4] = vm3; endVals[5] = vm4;
            }
        }

        // Apply wireless Macro mappings ONLY for sources that moved -> preserves free manual knob tweaks!
        CompiledTarget[] targets = Volatile.Read(ref _compiledTargets);
        if (targets.Length > 0)
        {
            Span<bool> sourceChanged = stackalloc bool[SourceCount];
            bool anyChanged = false;
            for (int s = 0; s < SourceCount; s++)
            {
                if (MathF.Abs(endVals[s] - _lastAppliedSource[s]) > 1e-5f)
                {
                    sourceChanged[s] = true;
                    _lastAppliedSource[s] = endVals[s];
                    anyChanged = true;
                }
            }

            if (anyChanged)
            {
                for (int t = 0; t < targets.Length; t++)
                {
                    ref readonly CompiledTarget entry = ref targets[t];
                    if (!sourceChanged[entry.SourceIdx]) continue;

                    float norm = endVals[entry.SourceIdx];
                    float val;
                    if (entry.IsDiscrete)
                    {
                        val = MathF.Round(entry.RangeMin + (entry.RangeMax - entry.RangeMin) * norm);
                    }
                    else if (entry.IsLog)
                    {
                        val = entry.RangeMin * MathF.Pow(entry.RangeMax / entry.RangeMin, norm);
                    }
                    else
                    {
                        val = entry.RangeMin + (entry.RangeMax - entry.RangeMin) * norm;
                    }
                    entry.Target.SetParameter(entry.ParamIndex, val);
                }
            }
        }

        for (int s = 0; s < SourceCount; s++)
        {
            Volatile.Write(ref _liveSourceValues[s], endVals[s]);
        }
        UpdateCvMeter(ctx.GetCvOut(OutPadXCv));
    }

    public override void WriteCustomState(Utf8JsonWriter writer)
    {
        writer.WriteStartArray("midiCc");
        for (int s = 0; s < SourceCount; s++)
        {
            writer.WriteNumberValue(Volatile.Read(ref _midiCcForSource[s]));
        }
        writer.WriteEndArray();

        lock (_mapLock)
        {
            if (_mappings.Count > 0)
            {
                writer.WriteStartArray("mappings");
                foreach (MacroMappingEntry m in _mappings)
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("source", (int)m.Source);
                    writer.WriteNumber("nodeId", m.TargetNodeId);
                    writer.WriteString("paramKey", m.TargetParamKey);
                    writer.WriteNumber("min", m.RangeMin);
                    writer.WriteNumber("max", m.RangeMax);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
            }
        }
    }

    public override void ReadCustomState(JsonElement element)
    {
        if (element.TryGetProperty("midiCc", out JsonElement ccArr) && ccArr.ValueKind == JsonValueKind.Array)
        {
            int idx = 0;
            foreach (JsonElement item in ccArr.EnumerateArray())
            {
                if (idx >= SourceCount) break;
                if (item.TryGetInt32(out int cc))
                {
                    Volatile.Write(ref _midiCcForSource[idx], cc);
                }
                idx++;
            }
        }

        lock (_mapLock)
        {
            _mappings.Clear();
            if (element.TryGetProperty("mappings", out JsonElement mapArr) && mapArr.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in mapArr.EnumerateArray())
                {
                    if (item.TryGetProperty("source", out JsonElement srcEl) && srcEl.TryGetInt32(out int src) &&
                        item.TryGetProperty("nodeId", out JsonElement nodeEl) && nodeEl.TryGetInt32(out int nodeId) &&
                        item.TryGetProperty("paramKey", out JsonElement keyEl) && keyEl.ValueKind == JsonValueKind.String &&
                        item.TryGetProperty("min", out JsonElement minEl) && minEl.TryGetSingle(out float minV) &&
                        item.TryGetProperty("max", out JsonElement maxEl) && maxEl.TryGetSingle(out float maxV))
                    {
                        string? pKey = keyEl.GetString();
                        if (!string.IsNullOrWhiteSpace(pKey))
                        {
                            _mappings.Add(new MacroMappingEntry(
                                (MacroSourceSlot)Math.Clamp(src, 0, SourceCount - 1),
                                nodeId, pKey, minV, maxV));
                        }
                    }
                }
            }
        }

        RebuildCompiledTargets();
    }
}
