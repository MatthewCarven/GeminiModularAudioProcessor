using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Serialization;

public sealed class RackDocument
{
    public const string FormatTag = "ModularAudioRouter.Rack";

    public string Format { get; set; } = FormatTag;
    public int SchemaVersion { get; set; } = 1;
    public string? Name { get; set; }
    public string? Description { get; set; }
    public List<PatchNodeDto> Nodes { get; set; } = [];
    public List<PatchCableDto> Cables { get; set; } = [];
    public List<LooseCableDto> LooseCables { get; set; } = [];
    public List<MidiCcBindingDto>? MidiCcBindings { get; set; }
}

/// <summary>
/// Exports and imports reusable modular Racks (<c>.rack.json</c>) and selection clipboard snippets
/// with normalized relative coordinates, preserved bend points, junction branches, custom labels,
/// MIDI CC bindings, and automatic internal Node ID remapping for graph-aware modules.
/// </summary>
public static class RackSerializer
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static RackDocument ExportSelection(
        PatchGraph graph,
        IReadOnlyCollection<int> selectedNodeIds,
        IReadOnlyList<MidiCcBinding>? midiCcBindings = null,
        string? name = null,
        string? description = null)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(selectedNodeIds);

        var idSet = new HashSet<int>(selectedNodeIds);
        var selectedNodes = new List<PatchNode>(idSet.Count);
        Vector2 minPos = new(float.MaxValue, float.MaxValue);

        foreach (PatchNode node in graph.Nodes)
        {
            if (!idSet.Contains(node.Id)) continue;
            selectedNodes.Add(node);
            minPos = Vector2.Min(minPos, node.GridPosition);
        }

        if (selectedNodes.Count == 0)
        {
            minPos = Vector2.Zero;
        }

        var doc = new RackDocument
        {
            Format = RackDocument.FormatTag,
            SchemaVersion = 1,
            Name = string.IsNullOrWhiteSpace(name) ? null : name.Trim(),
            Description = string.IsNullOrWhiteSpace(description) ? null : description.Trim(),
        };

        foreach (PatchNode node in selectedNodes)
        {
            Vector2 relPos = node.GridPosition - minPos;
            var dto = new PatchNodeDto
            {
                Id = node.Id,
                TypeId = node.Module.TypeId,
                CustomLabel = node.CustomLabel,
                X = relPos.X,
                Y = relPos.Y,
                Bypassed = node.Module.Bypassed,
            };

            IReadOnlyList<ParameterDescriptor> pDescs = node.Module.Parameters;
            for (int i = 0; i < pDescs.Count; i++)
            {
                dto.Parameters[pDescs[i].Key] = node.Module.GetParameter(i);
            }

            JsonElement? custom = PatchSerializer.CaptureCustomState(node.Module);
            if (custom.HasValue)
            {
                dto.CustomState = custom;
            }

            doc.Nodes.Add(dto);
        }

        var internalCableIds = new HashSet<int>();
        foreach (PatchCable cable in graph.Cables)
        {
            if (!idSet.Contains(cable.SourceNodeId) || !idSet.Contains(cable.TargetNodeId))
            {
                continue;
            }
            internalCableIds.Add(cable.Id);
        }

        foreach (PatchCable cable in graph.Cables)
        {
            if (!internalCableIds.Contains(cable.Id)) continue;

            int? trunkId = cable.TrunkLinkId.HasValue && internalCableIds.Contains(cable.TrunkLinkId.Value)
                ? cable.TrunkLinkId
                : null;

            var dto = new PatchCableDto
            {
                Id = cable.Id,
                SourceNodeId = cable.SourceNodeId,
                SourcePortIndex = cable.SourcePortIndex,
                TargetNodeId = cable.TargetNodeId,
                TargetPortIndex = cable.TargetPortIndex,
                TrunkLinkId = trunkId,
                TrunkPointIndex = trunkId.HasValue ? cable.TrunkPointIndex : null,
                Color = cable.ColorPreset != CableColorPreset.Auto ? cable.ColorPreset.ToString() : null,
            };

            foreach (Vector2 pt in cable.BendPoints)
            {
                Vector2 rel = pt - minPos;
                dto.BendPoints.Add(new PointDto { X = rel.X, Y = rel.Y });
            }

            doc.Cables.Add(dto);
        }

        foreach (LoosePatchCable loose in graph.LooseCables)
        {
            if (!idSet.Contains(loose.SourceNodeId)) continue;

            Vector2 relEnd = loose.FreeEndGridPosition - minPos;
            var dto = new LooseCableDto
            {
                Id = loose.Id,
                SourceNodeId = loose.SourceNodeId,
                SourcePortIndex = loose.SourcePortIndex,
                FreeEnd = new PointDto { X = relEnd.X, Y = relEnd.Y },
                Color = loose.ColorPreset != CableColorPreset.Auto ? loose.ColorPreset.ToString() : null,
            };

            foreach (Vector2 pt in loose.BendPoints)
            {
                Vector2 rel = pt - minPos;
                dto.BendPoints.Add(new PointDto { X = rel.X, Y = rel.Y });
            }

            doc.LooseCables.Add(dto);
        }

        if (midiCcBindings is { Count: > 0 })
        {
            var bindings = new List<MidiCcBindingDto>();
            foreach (MidiCcBinding b in midiCcBindings)
            {
                if (!idSet.Contains(b.NodeId)) continue;
                PatchNode? node = graph.FindNode(b.NodeId);
                if (node is null || (uint)b.ParamIndex >= (uint)node.Module.Parameters.Count) continue;

                bindings.Add(new MidiCcBindingDto
                {
                    CcNumber = b.CcNumber,
                    NodeId = b.NodeId,
                    ParamKey = node.Module.Parameters[b.ParamIndex].Key,
                });
            }

            if (bindings.Count > 0)
            {
                doc.MidiCcBindings = bindings;
            }
        }

        return doc;
    }

    public static string SerializeSelection(
        PatchGraph graph,
        IReadOnlyCollection<int> selectedNodeIds,
        IReadOnlyList<MidiCcBinding>? midiCcBindings = null,
        string? name = null,
        string? description = null)
    {
        RackDocument doc = ExportSelection(graph, selectedNodeIds, midiCcBindings, name, description);
        return JsonSerializer.Serialize(doc, JsonOptions);
    }

    public static bool TryParse(string? json, out RackDocument? document, bool requireFormatTag = false)
    {
        document = null;
        if (string.IsNullOrWhiteSpace(json)) return false;

        ReadOnlySpan<char> trimmed = json.AsSpan().TrimStart();
        if (trimmed.IsEmpty || trimmed[0] != '{') return false;

        try
        {
            RackDocument? parsed = JsonSerializer.Deserialize<RackDocument>(json, JsonOptions);
            if (parsed is null || parsed.Nodes is null || parsed.Nodes.Count == 0)
            {
                return false;
            }

            if (parsed.SchemaVersion > 1)
            {
                return false;
            }

            if (requireFormatTag && !string.Equals(parsed.Format, RackDocument.FormatTag, StringComparison.Ordinal))
            {
                return false;
            }

            document = parsed;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool ImportIntoGraph(
        PatchGraph targetGraph,
        RackDocument doc,
        ModuleRegistry registry,
        Vector2 originGridPos,
        out List<PatchNode> createdNodes,
        out List<MidiCcBinding> createdMidiBindings)
    {
        ArgumentNullException.ThrowIfNull(targetGraph);
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(registry);

        createdNodes = [];
        createdMidiBindings = [];

        if (doc.Nodes.Count == 0)
        {
            return false;
        }

        var oldToNewNodeId = new Dictionary<int, int>(doc.Nodes.Count);
        foreach (PatchNodeDto dto in doc.Nodes)
        {
            if (!registry.TryGet(dto.TypeId, out _))
            {
                continue;
            }

            int newId = targetGraph.AllocateNodeId();
            oldToNewNodeId[dto.Id] = newId;

            IAudioModule module = registry.Create(dto.TypeId, newId);
            module.Bypassed = dto.Bypassed;

            if (dto.CustomState.HasValue && dto.CustomState.Value.ValueKind == JsonValueKind.Object)
            {
                module.ReadCustomState(dto.CustomState.Value);
            }

            if (dto.Parameters is not null)
            {
                IReadOnlyList<ParameterDescriptor> pDescs = module.Parameters;
                for (int i = 0; i < pDescs.Count; i++)
                {
                    if (dto.Parameters.TryGetValue(pDescs[i].Key, out float val))
                    {
                        module.SetParameter(i, val);
                    }
                }
            }

            PatchNode added = targetGraph.AddNode(module, originGridPos + new Vector2(dto.X, dto.Y));
            added.CustomLabel = dto.CustomLabel;
            createdNodes.Add(added);
        }

        if (createdNodes.Count == 0)
        {
            return false;
        }

        // Remap sibling Node IDs inside any imported graph-aware modules (XY Macro Rack / Scene Morph)
        foreach (PatchNode created in createdNodes)
        {
            if (created.Module is INodeIdRemappableModule remappable)
            {
                remappable.RemapNodeIds(oldToNewNodeId);
            }
        }

        // Recreate internal cables with translated bend points & remapped junction trunk links
        var oldToNewCableId = new Dictionary<int, int>(doc.Cables.Count);
        foreach (PatchCableDto cDto in doc.Cables)
        {
            if (!oldToNewNodeId.TryGetValue(cDto.SourceNodeId, out int newSrc) ||
                !oldToNewNodeId.TryGetValue(cDto.TargetNodeId, out int newDst))
            {
                continue;
            }

            PatchCable? added = targetGraph.AddCable(newSrc, cDto.SourcePortIndex, newDst, cDto.TargetPortIndex);
            if (added is null) continue;

            oldToNewCableId[cDto.Id] = added.Id;
            added.ColorPreset = PatchSerializer.ParseCableColor(cDto.Color);
            if (cDto.BendPoints is not null)
            {
                foreach (PointDto pt in cDto.BendPoints)
                {
                    added.BendPoints.Add(originGridPos + new Vector2(pt.X, pt.Y));
                }
            }
        }

        foreach (PatchCableDto cDto in doc.Cables)
        {
            if (cDto.TrunkLinkId.HasValue &&
                oldToNewCableId.TryGetValue(cDto.Id, out int newCableId) &&
                oldToNewCableId.TryGetValue(cDto.TrunkLinkId.Value, out int newTrunkId))
            {
                PatchCable? cable = targetGraph.FindCable(newCableId);
                if (cable is not null)
                {
                    cable.TrunkLinkId = newTrunkId;
                    cable.TrunkPointIndex = cDto.TrunkPointIndex ?? 0;
                }
            }
        }

        // Recreate loose cables
        foreach (LooseCableDto lDto in doc.LooseCables)
        {
            if (!oldToNewNodeId.TryGetValue(lDto.SourceNodeId, out int newSrc)) continue;

            LoosePatchCable? added = targetGraph.AddLooseCable(
                newSrc,
                lDto.SourcePortIndex,
                originGridPos + new Vector2(lDto.FreeEnd.X, lDto.FreeEnd.Y));
            if (added is null) continue;

            added.ColorPreset = PatchSerializer.ParseCableColor(lDto.Color);
            if (lDto.BendPoints is not null)
            {
                foreach (PointDto pt in lDto.BendPoints)
                {
                    added.BendPoints.Add(originGridPos + new Vector2(pt.X, pt.Y));
                }
            }
        }

        // Remap MIDI CC bindings
        if (doc.MidiCcBindings is { Count: > 0 })
        {
            foreach (MidiCcBindingDto bDto in doc.MidiCcBindings)
            {
                if (!oldToNewNodeId.TryGetValue(bDto.NodeId, out int newNodeId)) continue;
                PatchNode? node = targetGraph.FindNode(newNodeId);
                if (node is null || string.IsNullOrWhiteSpace(bDto.ParamKey)) continue;

                IReadOnlyList<ParameterDescriptor> pDescs = node.Module.Parameters;
                for (int i = 0; i < pDescs.Count; i++)
                {
                    if (string.Equals(pDescs[i].Key, bDto.ParamKey, StringComparison.Ordinal))
                    {
                        createdMidiBindings.Add(new MidiCcBinding(Math.Clamp(bDto.CcNumber, 0, 127), newNodeId, i));
                        break;
                    }
                }
            }
        }

        return true;
    }
}
