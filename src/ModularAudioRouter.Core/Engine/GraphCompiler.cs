namespace ModularAudioRouter.Core.Engine;

public static class GraphCompiler
{
    public static CompiledGraph Compile(
        PatchGraph graph,
        int sampleRate,
        int blockSize,
        FeedbackBufferPool feedbackPool)
    {
        IReadOnlyList<PatchNode> nodes = graph.Nodes;
        if (nodes.Count == 0)
        {
            feedbackPool.PruneUnused([]);
            return CompiledGraph.Empty(sampleRate, blockSize);
        }

        // Map nodeId -> PatchNode and sort deterministically by NodeId
        var nodeById = new Dictionary<int, PatchNode>(nodes.Count);
        var sortedIds = new List<int>(nodes.Count);
        foreach (PatchNode n in nodes)
        {
            nodeById[n.Id] = n;
            sortedIds.Add(n.Id);
            n.Module.Prepare(sampleRate, blockSize);
        }
        sortedIds.Sort();

        // Build adjacency and in-degree tables for Kahn topological sort with deterministic cycle breaking
        var outgoing = new Dictionary<int, List<PatchCable>>(nodes.Count);
        var incoming = new Dictionary<int, List<PatchCable>>(nodes.Count);
        var inDegree = new Dictionary<int, int>(nodes.Count);
        foreach (int id in sortedIds)
        {
            outgoing[id] = [];
            incoming[id] = [];
            inDegree[id] = 0;
        }

        var feedbackCableSet = new HashSet<int>();
        foreach (PatchCable cable in graph.Cables)
        {
            cable.IsFeedback = false;
            if (!nodeById.ContainsKey(cable.SourceNodeId) || !nodeById.ContainsKey(cable.TargetNodeId))
            {
                continue;
            }

            if (cable.SourceNodeId == cable.TargetNodeId)
            {
                // Self-loop is always a 1-block feedback edge
                cable.IsFeedback = true;
                feedbackCableSet.Add(cable.Id);
                incoming[cable.TargetNodeId].Add(cable);
                continue;
            }

            outgoing[cable.SourceNodeId].Add(cable);
            incoming[cable.TargetNodeId].Add(cable);
            inDegree[cable.TargetNodeId]++;
        }

        var orderedNodeIds = new List<int>(nodes.Count);
        var visited = new HashSet<int>(nodes.Count);
        var ready = new SortedSet<int>();

        foreach (int id in sortedIds)
        {
            if (inDegree[id] == 0)
            {
                ready.Add(id);
            }
        }

        while (orderedNodeIds.Count < nodes.Count)
        {
            if (ready.Count == 0)
            {
                // Cycle detected: deterministically pick the lowest unvisited NodeId
                // and break all incoming edges from unvisited nodes into 1-block feedback edges.
                int breakId = -1;
                foreach (int id in sortedIds)
                {
                    if (!visited.Contains(id))
                    {
                        breakId = id;
                        break;
                    }
                }

                foreach (PatchCable inc in incoming[breakId])
                {
                    if (!visited.Contains(inc.SourceNodeId) && !feedbackCableSet.Contains(inc.Id))
                    {
                        inc.IsFeedback = true;
                        feedbackCableSet.Add(inc.Id);
                        inDegree[breakId]--;
                    }
                }

                ready.Add(breakId);
            }

            int current = ready.Min;
            ready.Remove(current);
            if (!visited.Add(current))
            {
                continue;
            }

            orderedNodeIds.Add(current);

            foreach (PatchCable edge in outgoing[current])
            {
                if (feedbackCableSet.Contains(edge.Id))
                {
                    continue;
                }

                int next = edge.TargetNodeId;
                inDegree[next]--;
                if (inDegree[next] == 0 && !visited.Contains(next))
                {
                    ready.Add(next);
                }
            }
        }

        // Map nodeId -> execution step index
        var stepIndexByNodeId = new Dictionary<int, int>(orderedNodeIds.Count);
        for (int i = 0; i < orderedNodeIds.Count; i++)
        {
            stepIndexByNodeId[orderedNodeIds[i]] = i;
        }

        // Identify all (SourceNodeId, SourcePortIndex) that require persistent 1-block feedback buffers
        var activeFeedbackKeys = new HashSet<FeedbackPortKey>();
        var feedbackPortsBySourceNode = new Dictionary<int, HashSet<int>>();
        foreach (PatchCable cable in graph.Cables)
        {
            if (!cable.IsFeedback)
            {
                continue;
            }

            var key = new FeedbackPortKey(cable.SourceNodeId, cable.SourcePortIndex);
            activeFeedbackKeys.Add(key);
            if (!feedbackPortsBySourceNode.TryGetValue(cable.SourceNodeId, out HashSet<int>? set))
            {
                set = [];
                feedbackPortsBySourceNode[cable.SourceNodeId] = set;
            }
            set.Add(cable.SourcePortIndex);
        }

        feedbackPool.PruneUnused(activeFeedbackKeys);

        // Build CompiledNodeSteps
        var steps = new CompiledNodeStep[orderedNodeIds.Count];
        var speakerSinks = new List<ISpeakerSinkModule>();
        var fileSources = new List<IOfflineFileSourceModule>();

        for (int i = 0; i < orderedNodeIds.Count; i++)
        {
            int nodeId = orderedNodeIds[i];
            IAudioModule mod = nodeById[nodeId].Module;

            if (mod is ISpeakerSinkModule speaker)
            {
                speakerSinks.Add(speaker);
            }
            if (mod is IOfflineFileSourceModule fileSrc)
            {
                fileSources.Add(fileSrc);
            }

            var audioIns = new AudioBuffer?[mod.Inputs.Count];
            var cvIns = new CvBuffer?[mod.Inputs.Count];
            var inputConnected = new bool[mod.Inputs.Count];
            int primaryAudioIn = -1;

            for (int p = 0; p < mod.Inputs.Count; p++)
            {
                if (mod.Inputs[p].Kind == PortKind.Audio)
                {
                    audioIns[p] = new AudioBuffer(blockSize);
                    if (primaryAudioIn < 0) primaryAudioIn = p;
                }
                else
                {
                    cvIns[p] = new CvBuffer(blockSize);
                }
            }

            var audioOuts = new AudioBuffer?[mod.Outputs.Count];
            var cvOuts = new CvBuffer?[mod.Outputs.Count];
            int primaryAudioOut = -1;

            for (int p = 0; p < mod.Outputs.Count; p++)
            {
                if (mod.Outputs[p].Kind == PortKind.Audio)
                {
                    audioOuts[p] = new AudioBuffer(blockSize);
                    if (primaryAudioOut < 0) primaryAudioOut = p;
                }
                else
                {
                    cvOuts[p] = new CvBuffer(blockSize);
                }
            }

            // Build incoming compiled edges
            List<PatchCable> nodeIncoming = incoming[nodeId];
            var compiledEdges = new List<CompiledEdge>(nodeIncoming.Count);
            foreach (PatchCable cable in nodeIncoming)
            {
                IAudioModule srcMod = nodeById[cable.SourceNodeId].Module;
                PortKind srcKind = srcMod.Outputs[cable.SourcePortIndex].Kind;
                PortKind dstKind = mod.Inputs[cable.TargetPortIndex].Kind;
                EdgeTransferKind xfer = (srcKind, dstKind) switch
                {
                    (PortKind.Audio, PortKind.Audio) => EdgeTransferKind.AudioToAudio,
                    (PortKind.Cv, PortKind.Cv) => EdgeTransferKind.CvToCv,
                    (PortKind.Audio, PortKind.Cv) => EdgeTransferKind.AudioToCv,
                    _ => EdgeTransferKind.CvToAudio,
                };

                AudioBuffer? fbAudio = null;
                CvBuffer? fbCv = null;
                if (cable.IsFeedback)
                {
                    var fbKey = new FeedbackPortKey(cable.SourceNodeId, cable.SourcePortIndex);
                    if (srcKind == PortKind.Audio)
                    {
                        fbAudio = feedbackPool.GetOrCreateAudio(fbKey, blockSize);
                    }
                    else
                    {
                        fbCv = feedbackPool.GetOrCreateCv(fbKey, blockSize);
                    }
                }

                inputConnected[cable.TargetPortIndex] = true;
                compiledEdges.Add(new CompiledEdge(
                    stepIndexByNodeId[cable.SourceNodeId],
                    cable.SourcePortIndex,
                    cable.TargetPortIndex,
                    xfer,
                    cable.IsFeedback,
                    fbAudio,
                    fbCv));
            }

            // Build outgoing feedback copy descriptors if this node feeds any back-edges
            var fbCopies = new List<FeedbackCopyOut>();
            if (feedbackPortsBySourceNode.TryGetValue(nodeId, out HashSet<int>? fbPorts))
            {
                foreach (int outPortIdx in fbPorts)
                {
                    PortKind outKind = mod.Outputs[outPortIdx].Kind;
                    var fbKey = new FeedbackPortKey(nodeId, outPortIdx);
                    if (outKind == PortKind.Audio)
                    {
                        fbCopies.Add(new FeedbackCopyOut(outPortIdx, PortKind.Audio, feedbackPool.GetOrCreateAudio(fbKey, blockSize), null));
                    }
                    else
                    {
                        fbCopies.Add(new FeedbackCopyOut(outPortIdx, PortKind.Cv, null, feedbackPool.GetOrCreateCv(fbKey, blockSize)));
                    }
                }
            }

            steps[i] = new CompiledNodeStep
            {
                Module = mod,
                AudioInputs = audioIns,
                CvInputs = cvIns,
                AudioOutputs = audioOuts,
                CvOutputs = cvOuts,
                InputConnected = inputConnected,
                IncomingEdges = compiledEdges.ToArray(),
                FeedbackCopies = fbCopies.ToArray(),
                PrimaryAudioInIndex = primaryAudioIn,
                PrimaryAudioOutIndex = primaryAudioOut,
            };
        }

        return new CompiledGraph(
            sampleRate,
            blockSize,
            steps,
            speakerSinks.ToArray(),
            fileSources.ToArray());
    }
}
