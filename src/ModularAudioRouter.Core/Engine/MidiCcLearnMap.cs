namespace ModularAudioRouter.Core.Engine;

public readonly record struct MidiCcBinding(int CcNumber, int NodeId, int ParamIndex);

/// <summary>
/// Thread-safe global MIDI CC Learn &amp; real-time parameter binding registry.
/// Supports right-click "MIDI Learn" on any slider across any module, mapping incoming USB MIDI CC (0..127)
/// with exact logarithmic scaling for Hz frequency sliders and linear scaling for standard parameters.
/// </summary>
public sealed class MidiCcLearnMap
{
    private readonly object _lock = new();
    private readonly List<MidiCcBinding> _bindings = [];

    private bool _learnArmed;
    private int _learnNodeId;
    private int _learnParamIndex;
    private string _learnLabel = string.Empty;
    private Action<int, string>? _onLearnedNotification;

    public bool IsLearnArmed
    {
        get { lock (_lock) return _learnArmed; }
    }

    public string LearnTargetLabel
    {
        get { lock (_lock) return _learnLabel; }
    }

    public void ArmLearn(int nodeId, int paramIndex, string displayLabel, Action<int, string>? onLearned = null)
    {
        lock (_lock)
        {
            _learnArmed = true;
            _learnNodeId = nodeId;
            _learnParamIndex = paramIndex;
            _learnLabel = displayLabel;
            _onLearnedNotification = onLearned;
        }
    }

    public void CancelLearn()
    {
        lock (_lock)
        {
            _learnArmed = false;
            _onLearnedNotification = null;
        }
    }

    public int? GetBoundCc(int nodeId, int paramIndex)
    {
        lock (_lock)
        {
            for (int i = 0; i < _bindings.Count; i++)
            {
                if (_bindings[i].NodeId == nodeId && _bindings[i].ParamIndex == paramIndex)
                {
                    return _bindings[i].CcNumber;
                }
            }
            return null;
        }
    }

    public void Bind(int ccNumber, int nodeId, int paramIndex)
    {
        int cc = Math.Clamp(ccNumber, 0, 127);
        lock (_lock)
        {
            _bindings.RemoveAll(b => b.NodeId == nodeId && b.ParamIndex == paramIndex);
            _bindings.Add(new MidiCcBinding(cc, nodeId, paramIndex));
        }
    }

    public void UnbindParameter(int nodeId, int paramIndex)
    {
        lock (_lock)
        {
            _bindings.RemoveAll(b => b.NodeId == nodeId && b.ParamIndex == paramIndex);
        }
    }

    public void UnbindNode(int nodeId)
    {
        lock (_lock)
        {
            _bindings.RemoveAll(b => b.NodeId == nodeId);
        }
    }

    public void ClearAll()
    {
        lock (_lock)
        {
            _bindings.Clear();
            _learnArmed = false;
            _onLearnedNotification = null;
        }
    }

    public IReadOnlyList<MidiCcBinding> GetBindingsSnapshot()
    {
        lock (_lock)
        {
            return _bindings.ToArray();
        }
    }

    public void RestoreBindings(IEnumerable<MidiCcBinding> bindings)
    {
        ArgumentNullException.ThrowIfNull(bindings);
        lock (_lock)
        {
            _bindings.Clear();
            _learnArmed = false;
            _onLearnedNotification = null;
            foreach (MidiCcBinding b in bindings)
            {
                int cc = Math.Clamp(b.CcNumber, 0, 127);
                _bindings.RemoveAll(existing => existing.NodeId == b.NodeId && existing.ParamIndex == b.ParamIndex);
                _bindings.Add(new MidiCcBinding(cc, b.NodeId, b.ParamIndex));
            }
        }
    }

    public void AddBindings(IEnumerable<MidiCcBinding> bindings)
    {
        ArgumentNullException.ThrowIfNull(bindings);
        lock (_lock)
        {
            foreach (MidiCcBinding b in bindings)
            {
                int cc = Math.Clamp(b.CcNumber, 0, 127);
                _bindings.RemoveAll(existing => existing.NodeId == b.NodeId && existing.ParamIndex == b.ParamIndex);
                _bindings.Add(new MidiCcBinding(cc, b.NodeId, b.ParamIndex));
            }
        }
    }

    /// <summary>
    /// Called from the Windows MIDI callback thread whenever any MIDI Control Change message arrives.
    /// Applies learned bindings cleanly to matching sibling modules in <paramref name="graph"/>.
    /// </summary>
    public bool ProcessIncomingCc(int ccNumber, int ccValue0To127, PatchGraph graph)
    {
        int cc = Math.Clamp(ccNumber, 0, 127);
        float norm = Math.Clamp(ccValue0To127 / 127f, 0f, 1f);
        Action<int, string>? learnedCallback = null;
        string learnedLabel = string.Empty;
        List<MidiCcBinding>? targets = null;

        lock (_lock)
        {
            if (_learnArmed)
            {
                _bindings.RemoveAll(b => b.NodeId == _learnNodeId && b.ParamIndex == _learnParamIndex);
                _bindings.Add(new MidiCcBinding(cc, _learnNodeId, _learnParamIndex));
                _learnArmed = false;
                learnedCallback = _onLearnedNotification;
                learnedLabel = _learnLabel;
                _onLearnedNotification = null;
            }

            for (int i = 0; i < _bindings.Count; i++)
            {
                if (_bindings[i].CcNumber == cc)
                {
                    targets ??= [];
                    targets.Add(_bindings[i]);
                }
            }
        }

        learnedCallback?.Invoke(cc, learnedLabel);

        if (targets is null || targets.Count == 0)
        {
            return learnedCallback is not null;
        }

        IReadOnlyList<PatchNode> nodes = graph.Nodes;
        for (int t = 0; t < targets.Count; t++)
        {
            MidiCcBinding binding = targets[t];
            for (int n = 0; n < nodes.Count; n++)
            {
                IAudioModule mod = nodes[n].Module;
                if (mod.Id != binding.NodeId || (uint)binding.ParamIndex >= (uint)mod.Parameters.Count)
                {
                    continue;
                }

                ParameterDescriptor desc = mod.Parameters[binding.ParamIndex];
                float mapped = MapNormalizedToParameter(norm, desc);
                mod.SetParameter(binding.ParamIndex, mapped);
                break;
            }
        }

        return true;
    }

    public static float MapNormalizedToParameter(float norm01, ParameterDescriptor desc)
    {
        float t = Math.Clamp(norm01, 0f, 1f);
        if (desc.Scale == ParameterScale.Bool)
        {
            return t >= 0.5f ? 1f : 0f;
        }
        if (desc.Scale == ParameterScale.Enum)
        {
            return MathF.Round(desc.Min + (desc.Max - desc.Min) * t);
        }
        if (desc.Scale == ParameterScale.Logarithmic && desc.Min > 0f && desc.Max > desc.Min)
        {
            return desc.Min * MathF.Pow(desc.Max / desc.Min, t);
        }
        return desc.Min + (desc.Max - desc.Min) * t;
    }
}
