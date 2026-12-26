using System.Numerics;

namespace ModularAudioRouter.Core.Engine;

/// <summary>
/// Eurorack-style cable color override. <see cref="Auto"/> lets the UI automatically color-code
/// cables by signal kind (Audio, CV, Cross-Patch, or Feedback).
/// </summary>
public enum CableColorPreset
{
    Auto = 0,
    Cyan,
    Blue,
    Amber,
    Orange,
    Red,
    Green,
    Purple,
    Pink,
    White,
    Gray,
}

public sealed class PatchNode
{
    public int Id { get; }
    public IAudioModule Module { get; }
    public Vector2 GridPosition { get; set; }
    public string? CustomLabel { get; set; }

    public PatchNode(int id, IAudioModule module, Vector2 gridPosition)
    {
        Id = id;
        Module = module;
        GridPosition = gridPosition;
    }
}

public sealed class PatchCable
{
    public int Id { get; }
    public int SourceNodeId { get; }
    public int SourcePortIndex { get; }
    public int TargetNodeId { get; }
    public int TargetPortIndex { get; }
    public List<Vector2> BendPoints { get; } = [];
    public bool IsFeedback { get; internal set; }
    public CableColorPreset ColorPreset { get; set; } = CableColorPreset.Auto;

    /// <summary>Optional ImPatch junction branching off a trunk cable's bend point.</summary>
    public int? TrunkLinkId { get; set; }
    public int TrunkPointIndex { get; set; }

    public int StartPinId => PinIdCodec.Encode(SourceNodeId, PortDirection.Output, SourcePortIndex);
    public int EndPinId => PinIdCodec.Encode(TargetNodeId, PortDirection.Input, TargetPortIndex);

    public PatchCable(int id, int sourceNodeId, int sourcePortIndex, int targetNodeId, int targetPortIndex)
    {
        Id = id;
        SourceNodeId = sourceNodeId;
        SourcePortIndex = sourcePortIndex;
        TargetNodeId = targetNodeId;
        TargetPortIndex = targetPortIndex;
    }
}

public sealed class LoosePatchCable
{
    public int Id { get; }
    public int SourceNodeId { get; }
    public int SourcePortIndex { get; }
    public Vector2 FreeEndGridPosition { get; set; }
    public List<Vector2> BendPoints { get; } = [];
    public CableColorPreset ColorPreset { get; set; } = CableColorPreset.Auto;

    public int StartPinId => PinIdCodec.Encode(SourceNodeId, PortDirection.Output, SourcePortIndex);

    public LoosePatchCable(int id, int sourceNodeId, int sourcePortIndex, Vector2 freeEndGridPosition)
    {
        Id = id;
        SourceNodeId = sourceNodeId;
        SourcePortIndex = sourcePortIndex;
        FreeEndGridPosition = freeEndGridPosition;
    }
}

public sealed class PatchGraph : IDisposable
{
    private readonly List<PatchNode> _nodes = [];
    private readonly Dictionary<int, PatchNode> _nodeLookup = [];
    private readonly List<PatchCable> _cables = [];
    private readonly List<LoosePatchCable> _looseCables = [];
    private int _nextNodeId = 1;
    private int _nextCableId = 1;

    public IReadOnlyList<PatchNode> Nodes => _nodes;
    public IReadOnlyList<PatchCable> Cables => _cables;
    public IReadOnlyList<LoosePatchCable> LooseCables => _looseCables;

    public int AllocateNodeId() => _nextNodeId++;
    public int AllocateCableId() => _nextCableId++;

    public PatchNode AddNode(IAudioModule module, Vector2 gridPosition)
    {
        if (_nodeLookup.ContainsKey(module.Id))
        {
            throw new InvalidOperationException($"Node id {module.Id} already exists in graph.");
        }

        if (module.Id >= _nextNodeId)
        {
            _nextNodeId = module.Id + 1;
        }

        var node = new PatchNode(module.Id, module, gridPosition);
        _nodes.Add(node);
        _nodeLookup[node.Id] = node;
        return node;
    }

    public PatchNode? FindNode(int nodeId) =>
        _nodeLookup.TryGetValue(nodeId, out PatchNode? node) ? node : null;

    public bool RemoveNode(int nodeId, bool disposeModule = true)
    {
        if (!_nodeLookup.Remove(nodeId, out PatchNode? node))
        {
            return false;
        }

        _nodes.Remove(node);
        _cables.RemoveAll(c => c.SourceNodeId == nodeId || c.TargetNodeId == nodeId);
        _looseCables.RemoveAll(l => l.SourceNodeId == nodeId);
        if (disposeModule)
        {
            node.Module.Dispose();
        }
        return true;
    }

    public PatchCable? AddCable(int sourceNodeId, int sourcePortIndex, int targetNodeId, int targetPortIndex, int? explicitId = null)
    {
        PatchNode? src = FindNode(sourceNodeId);
        PatchNode? dst = FindNode(targetNodeId);
        if (src is null || dst is null)
        {
            return null;
        }

        if ((uint)sourcePortIndex >= (uint)src.Module.Outputs.Count ||
            (uint)targetPortIndex >= (uint)dst.Module.Inputs.Count)
        {
            return null;
        }

        // Prevent exact duplicate cable between the exact same pair of pins.
        foreach (PatchCable existing in _cables)
        {
            if (existing.SourceNodeId == sourceNodeId &&
                existing.SourcePortIndex == sourcePortIndex &&
                existing.TargetNodeId == targetNodeId &&
                existing.TargetPortIndex == targetPortIndex)
            {
                return null;
            }
        }

        int id = explicitId ?? AllocateCableId();
        if (id >= _nextCableId)
        {
            _nextCableId = id + 1;
        }

        var cable = new PatchCable(id, sourceNodeId, sourcePortIndex, targetNodeId, targetPortIndex);
        _cables.Add(cable);
        return cable;
    }

    public bool RemoveCable(int cableId)
    {
        int removed = _cables.RemoveAll(c => c.Id == cableId);
        if (removed > 0)
        {
            // Detach any branches that referenced the removed trunk cable so they remain valid standalone cables
            foreach (PatchCable remaining in _cables)
            {
                if (remaining.TrunkLinkId == cableId)
                {
                    remaining.TrunkLinkId = null;
                    remaining.TrunkPointIndex = 0;
                }
            }
            return true;
        }

        return _looseCables.RemoveAll(l => l.Id == cableId) > 0;
    }

    public PatchCable? FindCable(int cableId) => _cables.Find(c => c.Id == cableId);
    public LoosePatchCable? FindLooseCable(int cableId) => _looseCables.Find(l => l.Id == cableId);

    public LoosePatchCable? AddLooseCable(int sourceNodeId, int sourcePortIndex, Vector2 freeEndGridPosition, int? explicitId = null)
    {
        PatchNode? src = FindNode(sourceNodeId);
        if (src is null || (uint)sourcePortIndex >= (uint)src.Module.Outputs.Count)
        {
            return null;
        }

        int id = explicitId ?? AllocateCableId();
        if (id >= _nextCableId)
        {
            _nextCableId = id + 1;
        }

        var loose = new LoosePatchCable(id, sourceNodeId, sourcePortIndex, freeEndGridPosition);
        _looseCables.Add(loose);
        return loose;
    }

    public void Clear(bool disposeModules = true)
    {
        if (disposeModules)
        {
            foreach (PatchNode node in _nodes)
            {
                node.Module.Dispose();
            }
        }

        _nodes.Clear();
        _nodeLookup.Clear();
        _cables.Clear();
        _looseCables.Clear();
        _nextNodeId = 1;
        _nextCableId = 1;
    }

    public void Dispose()
    {
        Clear(disposeModules: true);
    }
}
