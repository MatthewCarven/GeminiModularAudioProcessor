using System.Numerics;
using System.Text.Json;
using ModularAudioRouter.Core.Modules;
using ModularAudioRouter.Core.Serialization;

namespace ModularAudioRouter.Core.Engine;

/// <summary>
/// Collapses a selected subgraph of modules into a single <see cref="SubPatchModule"/> (preserving all
/// external cables, internal topology, feedback loops, and auto-mapped Macro knobs with zero audio jump)
/// and unpacks a Sub-Patch back onto the main canvas seamlessly.
/// </summary>
public static class SubPatchBuilder
{
    public static bool IsEligibleForSubPatch(IAudioModule module) =>
        module is not SpeakerOutModule and not AudioInputModule and not DiskWriterModule and not StemWriterModule;

    public static bool CollapseSelection(
        PatchGraph graph,
        IReadOnlyCollection<int> selectedNodeIds,
        ModuleRegistry registry,
        string? rackName,
        out PatchNode? subPatchNode,
        out string statusMessage)
    {
        subPatchNode = null;
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(selectedNodeIds);
        ArgumentNullException.ThrowIfNull(registry);

        var eligibleIds = new HashSet<int>();
        int excludedHardware = 0;
        foreach (int id in selectedNodeIds)
        {
            PatchNode? n = graph.FindNode(id);
            if (n is null) continue;
            if (!IsEligibleForSubPatch(n.Module))
            {
                excludedHardware++;
                continue;
            }
            eligibleIds.Add(id);
        }

        if (eligibleIds.Count == 0)
        {
            statusMessage = excludedHardware > 0
                ? "Hardware I/O nodes (Speaker Out, Mic/System Input, Disk Writer) cannot be collapsed into a Sub-Patch."
                : "Select at least one module to collapse into a Sub-Patch.";
            return false;
        }

        // Compute centroid and top-left of selection
        Vector2 minPos = new(float.MaxValue, float.MaxValue);
        Vector2 sumPos = Vector2.Zero;
        var selectedNodes = new List<PatchNode>(eligibleIds.Count);
        foreach (PatchNode n in graph.Nodes)
        {
            if (!eligibleIds.Contains(n.Id)) continue;
            selectedNodes.Add(n);
            sumPos += n.GridPosition;
            minPos = Vector2.Min(minPos, n.GridPosition);
        }
        Vector2 centerPos = sumPos / selectedNodes.Count;

        // Partition cables: internal, incoming external, outgoing external
        var internalCables = new List<PatchCable>();
        var incomingExternal = new List<PatchCable>();
        var outgoingExternal = new List<PatchCable>();

        foreach (PatchCable c in graph.Cables)
        {
            bool srcIn = eligibleIds.Contains(c.SourceNodeId);
            bool dstIn = eligibleIds.Contains(c.TargetNodeId);
            if (srcIn && dstIn) internalCables.Add(c);
            else if (!srcIn && dstIn) incomingExternal.Add(c);
            else if (srcIn && !dstIn) outgoingExternal.Add(c);
        }

        // Build clean inner PatchGraph with renumbered inner IDs 1..N and relative positions
        var innerGraph = new PatchGraph();
        var oldToInnerId = new Dictionary<int, int>(selectedNodes.Count);
        foreach (PatchNode n in selectedNodes)
        {
            int newInnerId = innerGraph.AllocateNodeId();
            oldToInnerId[n.Id] = newInnerId;

            IAudioModule clonedMod = CloneModuleWithNewId(n.Module, newInnerId, registry);
            PatchNode addedInner = innerGraph.AddNode(clonedMod, n.GridPosition - minPos);
            addedInner.CustomLabel = n.CustomLabel;
        }

        // Remap internal references for graph-aware modules inside the selection
        foreach (PatchNode innerNode in innerGraph.Nodes)
        {
            if (innerNode.Module is INodeIdRemappableModule remappable)
            {
                remappable.RemapNodeIds(oldToInnerId);
            }
        }

        // Add internal cables (remapping trunk junction links if both cables are internal)
        var oldToInnerCableId = new Dictionary<int, int>(internalCables.Count);
        foreach (PatchCable c in internalCables)
        {
            PatchCable? added = innerGraph.AddCable(
                oldToInnerId[c.SourceNodeId], c.SourcePortIndex,
                oldToInnerId[c.TargetNodeId], c.TargetPortIndex);
            if (added is not null)
            {
                oldToInnerCableId[c.Id] = added.Id;
                added.ColorPreset = c.ColorPreset;
                foreach (Vector2 bp in c.BendPoints)
                {
                    added.BendPoints.Add(bp - minPos);
                }
            }
        }
        foreach (PatchCable c in internalCables)
        {
            if (c.TrunkLinkId.HasValue &&
                oldToInnerCableId.TryGetValue(c.Id, out int newChildId) &&
                oldToInnerCableId.TryGetValue(c.TrunkLinkId.Value, out int newTrunkId))
            {
                PatchCable? innerChild = innerGraph.FindCable(newChildId);
                if (innerChild is not null)
                {
                    innerChild.TrunkLinkId = newTrunkId;
                    innerChild.TrunkPointIndex = c.TrunkPointIndex;
                }
            }
        }

        // Determine exposed boundary inputs (unique inner target ports hit by external cables)
        var exposedInputs = new List<SubPatchBoundaryPort>();
        var inputKeyToExposedIdx = new Dictionary<(int InnerNodeId, int PortIdx), int>();

        foreach (PatchCable extIn in incomingExternal)
        {
            int innerDstId = oldToInnerId[extIn.TargetNodeId];
            var key = (innerDstId, extIn.TargetPortIndex);
            if (!inputKeyToExposedIdx.ContainsKey(key))
            {
                PatchNode innerDst = innerGraph.FindNode(innerDstId)!;
                PortDescriptor portDesc = innerDst.Module.Inputs[extIn.TargetPortIndex];
                string portName = BuildBoundaryPortName(innerDst, portDesc, multipleNodes: selectedNodes.Count > 1);
                inputKeyToExposedIdx[key] = exposedInputs.Count;
                exposedInputs.Add(new SubPatchBoundaryPort(portName, portDesc.Kind, innerDstId, extIn.TargetPortIndex));
            }
        }

        // Determine exposed boundary outputs (unique inner source ports feeding external cables)
        var exposedOutputs = new List<SubPatchBoundaryPort>();
        var outputKeyToExposedIdx = new Dictionary<(int InnerNodeId, int PortIdx), int>();

        foreach (PatchCable extOut in outgoingExternal)
        {
            int innerSrcId = oldToInnerId[extOut.SourceNodeId];
            var key = (innerSrcId, extOut.SourcePortIndex);
            if (!outputKeyToExposedIdx.ContainsKey(key))
            {
                PatchNode innerSrc = innerGraph.FindNode(innerSrcId)!;
                PortDescriptor portDesc = innerSrc.Module.Outputs[extOut.SourcePortIndex];
                string portName = BuildBoundaryPortName(innerSrc, portDesc, multipleNodes: selectedNodes.Count > 1);
                outputKeyToExposedIdx[key] = exposedOutputs.Count;
                exposedOutputs.Add(new SubPatchBoundaryPort(portName, portDesc.Kind, innerSrcId, extOut.SourcePortIndex));
            }
        }

        // Fallback: if user collapsed an unwired chain, expose its natural first Audio In and last Audio Out!
        if (exposedInputs.Count == 0)
        {
            var hasInternalIncoming = new HashSet<int>(innerGraph.Cables.Select(c => c.TargetNodeId));
            foreach (PatchNode n in innerGraph.Nodes)
            {
                if (hasInternalIncoming.Contains(n.Id)) continue;
                PortDescriptor? primaryIn = n.Module.Inputs.FirstOrDefault(p => p.Kind == PortKind.Audio)
                                         ?? n.Module.Inputs.FirstOrDefault();
                if (primaryIn is not null)
                {
                    exposedInputs.Add(new SubPatchBoundaryPort(
                        BuildBoundaryPortName(n, primaryIn, selectedNodes.Count > 1),
                        primaryIn.Kind, n.Id, primaryIn.Index));
                    break;
                }
            }
        }

        if (exposedOutputs.Count == 0)
        {
            var hasInternalOutgoing = new HashSet<int>(innerGraph.Cables.Select(c => c.SourceNodeId));
            for (int i = innerGraph.Nodes.Count - 1; i >= 0; i--)
            {
                PatchNode n = innerGraph.Nodes[i];
                if (hasInternalOutgoing.Contains(n.Id)) continue;
                PortDescriptor? primaryOut = n.Module.Outputs.FirstOrDefault(p => p.Kind == PortKind.Audio)
                                          ?? n.Module.Outputs.FirstOrDefault();
                if (primaryOut is not null)
                {
                    exposedOutputs.Add(new SubPatchBoundaryPort(
                        BuildBoundaryPortName(n, primaryOut, selectedNodes.Count > 1),
                        primaryOut.Kind, n.Id, primaryOut.Index));
                    break;
                }
            }
        }

        // Auto-populate up to 4 helpful Macro knobs from the collapsed modules with exact current values (zero jump!)
        var macros = new List<SubPatchMacroBinding>();
        var macroValues = new float[SubPatchModule.MacroCount];
        Array.Fill(macroValues, 0.5f);

        int macroSlot = 0;
        foreach (PatchNode innerNode in innerGraph.Nodes)
        {
            if (macroSlot >= 4) break;
            if (innerNode.Module.Parameters.Count == 0) continue;

            // Prefer continuous float parameters (Linear/Logarithmic) over bool switches for auto-macros
            ParameterDescriptor? bestParam = innerNode.Module.Parameters
                .FirstOrDefault(p => p.Scale is ParameterScale.Linear or ParameterScale.Logarithmic);
            if (bestParam is null) continue;

            float curVal = innerNode.Module.GetParameter(bestParam.Index);
            macroValues[macroSlot] = SubPatchModule.ComputeNormalizedValue(curVal, bestParam, bestParam.Min, bestParam.Max);
            string modShort = string.IsNullOrWhiteSpace(innerNode.CustomLabel)
                ? ShortenName(innerNode.Module.DisplayName, 14)
                : ShortenName(innerNode.CustomLabel, 14);
            macros.Add(new SubPatchMacroBinding(
                macroSlot,
                innerNode.Id,
                bestParam.Key,
                bestParam.Min,
                bestParam.Max,
                $"{modShort}: {bestParam.Name}"));
            macroSlot++;
        }

        // Create the SubPatch node on the outer graph
        int subNodeId = graph.AllocateNodeId();
        var subMod = new SubPatchModule(subNodeId, registry);
        string finalName = string.IsNullOrWhiteSpace(rackName)
            ? $"Sub-Patch ({selectedNodes.Count} mods)"
            : rackName.Trim();
        subMod.ConfigureContents(finalName, innerGraph, exposedInputs, exposedOutputs, macros, macroValues);
        innerGraph.Dispose();

        PatchNode createdNode = graph.AddNode(subMod, centerPos);
        createdNode.CustomLabel = finalName;

        // Capture external wire specs before removing old nodes
        var rewireIncoming = incomingExternal
            .Select(c => (c.SourceNodeId, c.SourcePortIndex, ExposedInIdx: inputKeyToExposedIdx[(oldToInnerId[c.TargetNodeId], c.TargetPortIndex)], c.ColorPreset))
            .ToList();
        var rewireOutgoing = outgoingExternal
            .Select(c => (ExposedOutIdx: outputKeyToExposedIdx[(oldToInnerId[c.SourceNodeId], c.SourcePortIndex)], c.TargetNodeId, c.TargetPortIndex, c.ColorPreset))
            .ToList();

        // Remove original nodes (and their old cables)
        foreach (int id in eligibleIds)
        {
            graph.RemoveNode(id, disposeModule: true);
        }

        // Reconnect external cables to the new SubPatch node's boundary ports
        foreach (var wire in rewireIncoming)
        {
            PatchCable? added = graph.AddCable(wire.SourceNodeId, wire.SourcePortIndex, createdNode.Id, wire.ExposedInIdx);
            if (added is not null) added.ColorPreset = wire.ColorPreset;
        }
        foreach (var wire in rewireOutgoing)
        {
            PatchCable? added = graph.AddCable(createdNode.Id, wire.ExposedOutIdx, wire.TargetNodeId, wire.TargetPortIndex);
            if (added is not null) added.ColorPreset = wire.ColorPreset;
        }

        subPatchNode = createdNode;
        statusMessage = excludedHardware > 0
            ? $"Collapsed {selectedNodes.Count} modules into '{finalName}' ({excludedHardware} hardware I/O node(s) kept outside)."
            : $"Collapsed {selectedNodes.Count} modules into '{finalName}'.";
        return true;
    }

    public static bool UnpackSubPatch(
        PatchGraph graph,
        int subPatchNodeId,
        ModuleRegistry registry,
        out List<PatchNode> unpackedNodes,
        out string statusMessage)
    {
        unpackedNodes = [];
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(registry);

        PatchNode? subNode = graph.FindNode(subPatchNodeId);
        if (subNode?.Module is not SubPatchModule subMod)
        {
            statusMessage = "Selected node is not a Sub-Patch Rack.";
            return false;
        }

        Vector2 anchorPos = subNode.GridPosition;
        IReadOnlyList<SubPatchBoundaryPort> exposedIn = subMod.ExposedInputs;
        IReadOnlyList<SubPatchBoundaryPort> exposedOut = subMod.ExposedOutputs;

        // Snapshot external wires attached to the SubPatch node
        var extIncoming = graph.Cables
            .Where(c => c.TargetNodeId == subPatchNodeId)
            .Select(c => (c.SourceNodeId, c.SourcePortIndex, SubInIdx: c.TargetPortIndex, c.ColorPreset))
            .ToList();
        var extOutgoing = graph.Cables
            .Where(c => c.SourceNodeId == subPatchNodeId)
            .Select(c => (SubOutIdx: c.SourcePortIndex, c.TargetNodeId, c.TargetPortIndex, c.ColorPreset))
            .ToList();

        // Clone all inner nodes back onto the outer graph
        PatchGraph inner = subMod.InnerGraph;
        var innerToOuterId = new Dictionary<int, int>(inner.Nodes.Count);
        foreach (PatchNode innerNode in inner.Nodes)
        {
            int outerId = graph.AllocateNodeId();
            innerToOuterId[innerNode.Id] = outerId;

            IAudioModule cloned = CloneModuleWithNewId(innerNode.Module, outerId, registry);
            PatchNode added = graph.AddNode(cloned, anchorPos + innerNode.GridPosition);
            added.CustomLabel = innerNode.CustomLabel;
            unpackedNodes.Add(added);
        }

        foreach (PatchNode n in unpackedNodes)
        {
            if (n.Module is INodeIdRemappableModule remappable)
            {
                remappable.RemapNodeIds(innerToOuterId);
            }
        }

        // Restore internal cables
        var innerToOuterCableId = new Dictionary<int, int>(inner.Cables.Count);
        foreach (PatchCable ic in inner.Cables)
        {
            PatchCable? added = graph.AddCable(
                innerToOuterId[ic.SourceNodeId], ic.SourcePortIndex,
                innerToOuterId[ic.TargetNodeId], ic.TargetPortIndex);
            if (added is not null)
            {
                innerToOuterCableId[ic.Id] = added.Id;
                added.ColorPreset = ic.ColorPreset;
                foreach (Vector2 bp in ic.BendPoints)
                {
                    added.BendPoints.Add(anchorPos + bp);
                }
            }
        }
        foreach (PatchCable ic in inner.Cables)
        {
            if (ic.TrunkLinkId.HasValue &&
                innerToOuterCableId.TryGetValue(ic.Id, out int childOuterId) &&
                innerToOuterCableId.TryGetValue(ic.TrunkLinkId.Value, out int trunkOuterId))
            {
                PatchCable? child = graph.FindCable(childOuterId);
                if (child is not null)
                {
                    child.TrunkLinkId = trunkOuterId;
                    child.TrunkPointIndex = ic.TrunkPointIndex;
                }
            }
        }

        // Remove the SubPatch container node
        string name = subNode.CustomLabel ?? subMod.DisplayName;
        graph.RemoveNode(subPatchNodeId, disposeModule: true);

        // Reconnect external incoming cables to the exact inner target nodes
        foreach (var wire in extIncoming)
        {
            if ((uint)wire.SubInIdx >= (uint)exposedIn.Count) continue;
            SubPatchBoundaryPort bp = exposedIn[wire.SubInIdx];
            if (innerToOuterId.TryGetValue(bp.InnerNodeId, out int outerTargetId))
            {
                PatchCable? added = graph.AddCable(wire.SourceNodeId, wire.SourcePortIndex, outerTargetId, bp.InnerPortIndex);
                if (added is not null) added.ColorPreset = wire.ColorPreset;
            }
        }

        // Reconnect external outgoing cables from the exact inner source nodes
        foreach (var wire in extOutgoing)
        {
            if ((uint)wire.SubOutIdx >= (uint)exposedOut.Count) continue;
            SubPatchBoundaryPort bp = exposedOut[wire.SubOutIdx];
            if (innerToOuterId.TryGetValue(bp.InnerNodeId, out int outerSourceId))
            {
                PatchCable? added = graph.AddCable(outerSourceId, bp.InnerPortIndex, wire.TargetNodeId, wire.TargetPortIndex);
                if (added is not null) added.ColorPreset = wire.ColorPreset;
            }
        }

        statusMessage = $"Unpacked '{name}' ({unpackedNodes.Count} modules restored).";
        return true;
    }

    internal static IAudioModule CloneModuleWithNewId(IAudioModule source, int newId, ModuleRegistry registry)
    {
        IAudioModule copy = registry.Create(source.TypeId, newId);
        copy.Bypassed = source.Bypassed;

        JsonElement? custom = PatchSerializer.CaptureCustomState(source);
        if (custom.HasValue && custom.Value.ValueKind == JsonValueKind.Object)
        {
            copy.ReadCustomState(custom.Value);
        }

        int paramCount = Math.Min(source.Parameters.Count, copy.Parameters.Count);
        for (int i = 0; i < paramCount; i++)
        {
            copy.SetParameter(i, source.GetParameter(i));
        }

        return copy;
    }

    private static string BuildBoundaryPortName(PatchNode node, PortDescriptor port, bool multipleNodes)
    {
        if (!multipleNodes) return port.Name;
        string prefix = string.IsNullOrWhiteSpace(node.CustomLabel)
            ? ShortenName(node.Module.DisplayName, 12)
            : ShortenName(node.CustomLabel, 12);
        return $"{prefix}: {port.Name}";
    }

    private static string ShortenName(string name, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(name)) return "Mod";
        string trimmed = name.Trim();
        return trimmed.Length <= maxLen ? trimmed : trimmed[..maxLen].TrimEnd();
    }
}
