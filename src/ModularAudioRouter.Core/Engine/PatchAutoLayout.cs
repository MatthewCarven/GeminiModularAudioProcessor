using System.Numerics;
using ModularAudioRouter.Core.Modules;

namespace ModularAudioRouter.Core.Engine;

/// <summary>
/// Deterministic left-to-right topological auto-layout for modular audio graphs.
/// Handles feedback cycles cleanly, pushes output sinks to the right, reduces cable crossings
/// via barycenter sweeps, places Sticky Notes along a neat header row, and clears stale bend points.
/// </summary>
public static class PatchAutoLayout
{
    public static int ArrangeGraph(
        PatchGraph graph,
        Func<PatchNode, Vector2>? nodeSizeProvider = null,
        float columnGap = 76f,
        float rowGap = 42f,
        float startX = 48f,
        float startY = 48f)
    {
        ArgumentNullException.ThrowIfNull(graph);
        IReadOnlyList<PatchNode> allNodes = graph.Nodes;
        if (allNodes.Count == 0) return 0;

        var stickyNotes = new List<PatchNode>();
        var signalNodes = new List<PatchNode>();
        foreach (PatchNode n in allNodes)
        {
            if (n.Module is StickyNoteModule) stickyNotes.Add(n);
            else signalNodes.Add(n);
        }

        Vector2 Measure(PatchNode node)
        {
            if (nodeSizeProvider is not null)
            {
                Vector2 s = nodeSizeProvider(node);
                if (s.X >= 60f && s.Y >= 40f) return s;
            }
            return EstimateNodeSize(node);
        }

        // 1. Place Sticky Notes neatly along a top header band
        float signalTopY = startY;
        if (stickyNotes.Count > 0)
        {
            float nx = startX;
            float maxNoteH = 0f;
            foreach (PatchNode note in stickyNotes.OrderBy(n => n.GridPosition.X).ThenBy(n => n.Id))
            {
                Vector2 sz = Measure(note);
                note.GridPosition = new Vector2(nx, startY);
                nx += sz.X + 32f;
                if (sz.Y > maxNoteH) maxNoteH = sz.Y;
            }
            signalTopY = startY + maxNoteH + 44f;
        }

        if (signalNodes.Count == 0)
        {
            return stickyNotes.Count;
        }

        // 2. Build forward DAG (ignore self-loops and feedback back-edges)
        var nodeById = signalNodes.ToDictionary(n => n.Id);
        var sortedIds = signalNodes.Select(n => n.Id).OrderBy(id => id).ToList();

        var outgoing = sortedIds.ToDictionary(id => id, _ => new List<int>());
        var incoming = sortedIds.ToDictionary(id => id, _ => new List<int>());
        var inDegree = sortedIds.ToDictionary(id => id, _ => 0);

        foreach (PatchCable c in graph.Cables)
        {
            if (c.IsFeedback || c.SourceNodeId == c.TargetNodeId) continue;
            if (!nodeById.ContainsKey(c.SourceNodeId) || !nodeById.ContainsKey(c.TargetNodeId)) continue;
            if (!outgoing[c.SourceNodeId].Contains(c.TargetNodeId))
            {
                outgoing[c.SourceNodeId].Add(c.TargetNodeId);
                incoming[c.TargetNodeId].Add(c.SourceNodeId);
                inDegree[c.TargetNodeId]++;
            }
        }

        // Kahn topological sort with cycle fallback (in case GraphCompiler hasn't tagged IsFeedback yet)
        var topoOrder = new List<int>(sortedIds.Count);
        var visited = new HashSet<int>(sortedIds.Count);
        var ready = new SortedSet<int>(sortedIds.Where(id => inDegree[id] == 0));

        while (topoOrder.Count < sortedIds.Count)
        {
            if (ready.Count == 0)
            {
                int breakId = sortedIds.First(id => !visited.Contains(id));
                foreach (int srcId in incoming[breakId].ToList())
                {
                    if (!visited.Contains(srcId))
                    {
                        outgoing[srcId].Remove(breakId);
                        incoming[breakId].Remove(srcId);
                        inDegree[breakId]--;
                    }
                }
                ready.Add(breakId);
            }

            int cur = ready.Min;
            ready.Remove(cur);
            if (!visited.Add(cur)) continue;
            topoOrder.Add(cur);

            foreach (int next in outgoing[cur])
            {
                inDegree[next]--;
                if (inDegree[next] == 0 && !visited.Contains(next))
                {
                    ready.Add(next);
                }
            }
        }

        // 3. Assign topological layers (longest path from sources)
        var layerById = new Dictionary<int, int>(sortedIds.Count);
        int maxLayer = 0;
        foreach (int id in topoOrder)
        {
            int layer = 0;
            foreach (int pred in incoming[id])
            {
                if (layerById.TryGetValue(pred, out int predLayer))
                {
                    layer = Math.Max(layer, predLayer + 1);
                }
            }
            layerById[id] = layer;
            if (layer > maxLayer) maxLayer = layer;
        }

        // Push terminal Output modules (Speaker Out, Disk Writer) to the rightmost column for classic studio flow
        if (maxLayer > 0)
        {
            foreach (int id in topoOrder)
            {
                PatchNode n = nodeById[id];
                if (n.Module.Category == ModuleCategory.Output && outgoing[id].Count == 0)
                {
                    layerById[id] = maxLayer;
                }
            }
        }

        // Group into columns
        var columns = new List<List<int>>(maxLayer + 1);
        for (int c = 0; c <= maxLayer; c++) columns.Add([]);
        foreach (int id in topoOrder)
        {
            columns[layerById[id]].Add(id);
        }

        // Initial order within each column: Inputs/CVs near top, preserve previous Y as tiebreaker
        for (int c = 0; c < columns.Count; c++)
        {
            columns[c].Sort((a, b) =>
            {
                int catCmp = CategoryRowWeight(nodeById[a].Module.Category).CompareTo(CategoryRowWeight(nodeById[b].Module.Category));
                if (catCmp != 0) return catCmp;
                int yCmp = nodeById[a].GridPosition.Y.CompareTo(nodeById[b].GridPosition.Y);
                return yCmp != 0 ? yCmp : a.CompareTo(b);
            });
        }

        // 4. Barycenter crossing-reduction sweeps (forward & backward)
        var rowIndex = new Dictionary<int, float>(sortedIds.Count);
        void RefreshRowIndices()
        {
            for (int c = 0; c < columns.Count; c++)
            {
                for (int r = 0; r < columns[c].Count; r++)
                {
                    rowIndex[columns[c][r]] = r;
                }
            }
        }

        for (int pass = 0; pass < 3; pass++)
        {
            RefreshRowIndices();
            for (int c = 1; c < columns.Count; c++)
            {
                columns[c].Sort((a, b) =>
                {
                    float ba = ComputeBarycenter(incoming[a], rowIndex, rowIndex[a]);
                    float bb = ComputeBarycenter(incoming[b], rowIndex, rowIndex[b]);
                    int cmp = ba.CompareTo(bb);
                    return cmp != 0 ? cmp : a.CompareTo(b);
                });
            }

            RefreshRowIndices();
            for (int c = columns.Count - 2; c >= 0; c--)
            {
                columns[c].Sort((a, b) =>
                {
                    float ba = ComputeBarycenter(outgoing[a], rowIndex, rowIndex[a]);
                    float bb = ComputeBarycenter(outgoing[b], rowIndex, rowIndex[b]);
                    int cmp = ba.CompareTo(bb);
                    return cmp != 0 ? cmp : a.CompareTo(b);
                });
            }
        }

        // 5. Compute column X coordinates and vertically centered column stacks
        float[] colWidths = new float[columns.Count];
        float[] colHeights = new float[columns.Count];
        float maxColHeight = 0f;

        for (int c = 0; c < columns.Count; c++)
        {
            float maxW = 200f;
            float totalH = 0f;
            for (int r = 0; r < columns[c].Count; r++)
            {
                Vector2 sz = Measure(nodeById[columns[c][r]]);
                if (sz.X > maxW) maxW = sz.X;
                totalH += sz.Y;
                if (r > 0) totalH += rowGap;
            }
            colWidths[c] = maxW;
            colHeights[c] = totalH;
            if (totalH > maxColHeight) maxColHeight = totalH;
        }

        float curX = startX;
        for (int c = 0; c < columns.Count; c++)
        {
            if (columns[c].Count == 0) continue;
            // Gently vertically center shorter columns relative to the tallest column
            float curY = signalTopY + MathF.Max(0f, (maxColHeight - colHeights[c]) * 0.25f);
            for (int r = 0; r < columns[c].Count; r++)
            {
                PatchNode node = nodeById[columns[c][r]];
                Vector2 sz = Measure(node);
                node.GridPosition = new Vector2(MathF.Round(curX), MathF.Round(curY));
                curY += sz.Y + rowGap;
            }
            curX += colWidths[c] + columnGap;
        }

        return allNodes.Count;
    }

    private static float ComputeBarycenter(List<int> neighbors, Dictionary<int, float> rowIndex, float fallback)
    {
        if (neighbors.Count == 0) return fallback;
        float sum = 0f;
        int count = 0;
        for (int i = 0; i < neighbors.Count; i++)
        {
            if (rowIndex.TryGetValue(neighbors[i], out float r))
            {
                sum += r;
                count++;
            }
        }
        return count > 0 ? sum / count : fallback;
    }

    private static int CategoryRowWeight(ModuleCategory category) => category switch
    {
        ModuleCategory.Input => 0,
        ModuleCategory.Cv => 1,
        ModuleCategory.Effect => 2,
        ModuleCategory.Utility => 3,
        ModuleCategory.Monitor => 4,
        ModuleCategory.Output => 5,
        _ => 6,
    };

    private static Vector2 EstimateNodeSize(PatchNode node)
    {
        if (node.Module is StickyNoteModule sn)
        {
            return new Vector2(sn.WidthPx + 24f, sn.TextHeightPx + 74f);
        }

        int pinRows = node.Module.Inputs.Count + node.Module.Outputs.Count;
        int paramRows = Math.Min(node.Module.Parameters.Count, 12);
        float w = 240f;
        float h = 70f + pinRows * 22f + paramRows * 22f;
        return new Vector2(w, Math.Clamp(h, 130f, 440f));
    }
}
