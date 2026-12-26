using System.Numerics;

namespace ModularAudioRouter.Core.Engine;

/// <summary>
/// High-level patchbay editing operations: splicing a module in-line onto an existing cable
/// and deleting an inline node while healing upstream-to-downstream cables automatically.
/// </summary>
public static class GraphOperations
{
    /// <summary>
    /// Splits <paramref name="cableId"/> and splices a newly instantiated <paramref name="typeId"/>
    /// module in-line between the original source and target pins, matching Audio/CV port kinds.
    /// </summary>
    public static bool SpliceModuleOntoCable(
        PatchGraph graph,
        int cableId,
        string typeId,
        ModuleRegistry registry,
        Vector2? positionOverride,
        out PatchNode? insertedNode,
        out string statusMessage)
    {
        insertedNode = null;
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(registry);

        PatchCable? cable = graph.FindCable(cableId);
        if (cable is null)
        {
            statusMessage = "Cable not found.";
            return false;
        }

        PatchNode? srcNode = graph.FindNode(cable.SourceNodeId);
        PatchNode? dstNode = graph.FindNode(cable.TargetNodeId);
        if (srcNode is null || dstNode is null)
        {
            statusMessage = "Cable endpoints are missing.";
            return false;
        }

        if (!registry.TryGet(typeId, out _))
        {
            statusMessage = $"Unknown module type '{typeId}'.";
            return false;
        }

        PortKind srcKind = srcNode.Module.Outputs[cable.SourcePortIndex].Kind;
        PortKind dstKind = dstNode.Module.Inputs[cable.TargetPortIndex].Kind;

        int newId = graph.AllocateNodeId();
        IAudioModule newMod = registry.Create(typeId, newId);

        int inPort = PickBestPort(newMod.Inputs, srcKind);
        int outPort = PickBestPort(newMod.Outputs, dstKind);
        if (inPort < 0 || outPort < 0)
        {
            newMod.Dispose();
            statusMessage = $"{newMod.DisplayName} needs at least one input and one output to be inserted on a cable.";
            return false;
        }

        Vector2 spawnPos = positionOverride ?? ((srcNode.GridPosition + dstNode.GridPosition) * 0.5f);
        CableColorPreset preservedColor = cable.ColorPreset;
        int srcNodeId = cable.SourceNodeId;
        int srcPortIdx = cable.SourcePortIndex;
        int dstNodeId = cable.TargetNodeId;
        int dstPortIdx = cable.TargetPortIndex;

        PatchNode node = graph.AddNode(newMod, spawnPos);
        graph.RemoveCable(cableId);

        PatchCable? c1 = graph.AddCable(srcNodeId, srcPortIdx, node.Id, inPort);
        if (c1 is not null) c1.ColorPreset = preservedColor;

        PatchCable? c2 = graph.AddCable(node.Id, outPort, dstNodeId, dstPortIdx);
        if (c2 is not null) c2.ColorPreset = preservedColor;

        insertedNode = node;
        statusMessage = $"Inserted {newMod.DisplayName} onto cable.";
        return true;
    }

    /// <summary>
    /// Removes <paramref name="nodeId"/> and automatically stitches matching upstream Audio/CV
    /// sources directly to downstream targets (Delete &amp; Reconnect).
    /// </summary>
    public static bool RemoveNodeAndHealCables(
        PatchGraph graph,
        int nodeId,
        out int healedCablesCount)
    {
        healedCablesCount = 0;
        ArgumentNullException.ThrowIfNull(graph);

        PatchNode? target = graph.FindNode(nodeId);
        if (target is null)
        {
            return false;
        }

        // Snapshot incoming and outgoing connections grouped by PortKind (Audio / CV)
        var incomingAudio = new List<(int SrcNode, int SrcPort, CableColorPreset Color)>();
        var incomingCv = new List<(int SrcNode, int SrcPort, CableColorPreset Color)>();
        var outgoingAudio = new List<(int DstNode, int DstPort, CableColorPreset Color)>();
        var outgoingCv = new List<(int DstNode, int DstPort, CableColorPreset Color)>();

        foreach (PatchCable c in graph.Cables)
        {
            if (c.SourceNodeId == nodeId && c.TargetNodeId == nodeId) continue;

            if (c.TargetNodeId == nodeId && (uint)c.TargetPortIndex < (uint)target.Module.Inputs.Count)
            {
                PortKind k = target.Module.Inputs[c.TargetPortIndex].Kind;
                if (k == PortKind.Audio) incomingAudio.Add((c.SourceNodeId, c.SourcePortIndex, c.ColorPreset));
                else incomingCv.Add((c.SourceNodeId, c.SourcePortIndex, c.ColorPreset));
            }
            else if (c.SourceNodeId == nodeId && (uint)c.SourcePortIndex < (uint)target.Module.Outputs.Count)
            {
                PortKind k = target.Module.Outputs[c.SourcePortIndex].Kind;
                if (k == PortKind.Audio) outgoingAudio.Add((c.TargetNodeId, c.TargetPortIndex, c.ColorPreset));
                else outgoingCv.Add((c.TargetNodeId, c.TargetPortIndex, c.ColorPreset));
            }
        }

        if (!graph.RemoveNode(nodeId, disposeModule: true))
        {
            return false;
        }

        healedCablesCount += HealPairs(graph, incomingAudio, outgoingAudio);
        healedCablesCount += HealPairs(graph, incomingCv, outgoingCv);
        return true;
    }

    private static int HealPairs(
        PatchGraph graph,
        List<(int SrcNode, int SrcPort, CableColorPreset Color)> incoming,
        List<(int DstNode, int DstPort, CableColorPreset Color)> outgoing)
    {
        if (incoming.Count == 0 || outgoing.Count == 0) return 0;

        int count = 0;
        foreach (var src in incoming)
        {
            foreach (var dst in outgoing)
            {
                if (src.SrcNode == dst.DstNode) continue;
                PatchCable? healed = graph.AddCable(src.SrcNode, src.SrcPort, dst.DstNode, dst.DstPort);
                if (healed is not null)
                {
                    healed.ColorPreset = src.Color != CableColorPreset.Auto ? src.Color : dst.Color;
                    count++;
                }
            }
        }
        return count;
    }

    private static int PickBestPort(IReadOnlyList<PortDescriptor> ports, PortKind preferredKind)
    {
        if (ports.Count == 0) return -1;
        for (int i = 0; i < ports.Count; i++)
        {
            if (ports[i].Kind == preferredKind) return i;
        }
        return 0;
    }
}
