using System.Numerics;
using System.Runtime.InteropServices;
using Hexa.NET.ImGui;
using ImPatch;
using ModularAudioRouter.App.Platform;
using ModularAudioRouter.App.UI.Renderers;
using ModularAudioRouter.App.UI.Widgets;
using ModularAudioRouter.Core.Engine;
using ModularAudioRouter.Core.Modules;
using ModularAudioRouter.Core.Serialization;

namespace ModularAudioRouter.App.UI;

public sealed class PatchCanvasView
{
    private const string RackFilter = "Modular Audio Rack (*.rack.json)\0*.rack.json\0JSON Files (*.json)\0*.json\0All Files (*.*)\0*.*\0\0";

    private int[] _nodeIdBuffer = new int[64];
    private int[] _submissionOrderBuffer = new int[64];
    private int[] _selectedNodesBuffer = new int[64];
    private int[] _selectedLinksBuffer = new int[128];
    private readonly Dictionary<int, Vector2> _cachedNodeSizes = [];
    private Vector2 _lastCanvasViewportSize = new(1280f, 760f);

    private int _contextNodeId = -1;
    private int _contextLinkId = -1;
    private Vector2 _contextSpawnGridPos = new(120f, 120f);
    private bool _pendingCommitUndo;

    // Quick-Add fuzzy search palette state (Tab or Ctrl+K)
    private bool _openQuickAddPending;
    private string _quickAddQuery = string.Empty;
    private bool _quickAddFocusInput;

    // Rename Node popup state (F2 or right-click -> Rename)
    private bool _openRenamePending;
    private int _renameTargetNodeId = -1;
    private string _renameBuffer = string.Empty;
    private bool _renameFocusInput;

    // Collapse into Sub-Patch popup state
    private bool _openCollapsePending;
    private readonly List<int> _collapseTargetIds = [];
    private string _collapseNameBuffer = string.Empty;
    private bool _collapseFocusInput;

    public void Render(AppController controller, float deltaTime)
    {
        PatchTheme.SyncInteractivePreferences(controller, deltaTime);
        KeyboardWidget.PollQwertyKeyboard(controller);

        _lastCanvasViewportSize = ImGui.GetContentRegionAvail();
        if (_lastCanvasViewportSize.X < 200f) _lastCanvasViewportSize.X = 1280f;
        if (_lastCanvasViewportSize.Y < 150f) _lastCanvasViewportSize.Y = 760f;

        PatchGraph graph = controller.Engine.Graph;
        IReadOnlyList<PatchNode> nodes = graph.Nodes;

        if (_nodeIdBuffer.Length < nodes.Count)
        {
            int nextSize = Math.Max(64, nodes.Count * 2);
            _nodeIdBuffer = new int[nextSize];
            _submissionOrderBuffer = new int[nextSize];
        }

        for (int i = 0; i < nodes.Count; i++)
        {
            _nodeIdBuffer[i] = nodes[i].Id;
        }

        NodeEditor.BeginNodeEditor();

        // Submit nodes in ImPatch's z-order so overlapping nodes route mouse clicks strictly to the top node
        Span<int> nodeIds = _nodeIdBuffer.AsSpan(0, nodes.Count);
        Span<int> order = _submissionOrderBuffer.AsSpan(0, nodes.Count);
        NodeEditor.GetNodeSubmissionOrder(nodeIds, order);

        bool anyUndoCommit = false;
        bool signalCoded = controller.SignalCodedCablesEnabled;
        bool activityGlow = controller.CableActivityGlowEnabled;

        for (int i = 0; i < order.Length; i++)
        {
            PatchNode node = nodes[order[i]];

            if (controller.ConsumePendingPositionSync(node.Id))
            {
                NodeEditor.SetNodeGridSpacePos(node.Id, node.GridPosition);
            }

            IAudioModule mod = node.Module;

            // Apply distinctive visual themes for Sticky Notes and Sub-Patch Racks
            int pushedNodeColors = 0;
            if (mod is StickyNoteModule sticky)
            {
                var nc = PatchTheme.GetStickyNoteNodeColors(sticky.ColorTheme);
                NodeEditor.PushColorStyle(ImPatchCol.TitleBar, nc.TitleBar);
                NodeEditor.PushColorStyle(ImPatchCol.TitleBarHovered, nc.TitleBarHovered);
                NodeEditor.PushColorStyle(ImPatchCol.TitleBarSelected, nc.TitleBarSelected);
                NodeEditor.PushColorStyle(ImPatchCol.NodeBackground, nc.Body);
                NodeEditor.PushColorStyle(ImPatchCol.NodeBackgroundHovered, nc.BodyHovered);
                NodeEditor.PushColorStyle(ImPatchCol.NodeBackgroundSelected, nc.BodySelected);
                pushedNodeColors = 6;
            }
            else if (mod is SubPatchModule)
            {
                var spc = PatchTheme.GetSubPatchTitleColors();
                NodeEditor.PushColorStyle(ImPatchCol.TitleBar, spc.TitleBar);
                NodeEditor.PushColorStyle(ImPatchCol.TitleBarHovered, spc.TitleBarHovered);
                NodeEditor.PushColorStyle(ImPatchCol.TitleBarSelected, spc.TitleBarSelected);
                pushedNodeColors = 3;
            }

            NodeEditor.BeginNode(node.Id);

            NodeEditor.BeginNodeTitleBar();
            string tag = mod is StickyNoteModule ? "[NOTE]" : (mod is SubPatchModule ? "[RACK]" : PatchTheme.GetCategoryTag(mod.Category));
            string title = string.IsNullOrWhiteSpace(node.CustomLabel)
                ? $"{tag} {mod.DisplayName}"
                : $"{tag} {node.CustomLabel}";
            if (mod.Bypassed && mod.SupportsBypass)
            {
                title += " (BYP)";
            }
            ImGui.TextUnformatted(title);
            NodeEditor.EndNodeTitleBar();

            // Input pins (Circle = Audio, Triangle = CV)
            for (int p = 0; p < mod.Inputs.Count; p++)
            {
                PortDescriptor port = mod.Inputs[p];
                int pinId = PinIdCodec.Encode(node.Id, PortDirection.Input, port.Index);
                if (signalCoded)
                {
                    var pinCol = PatchTheme.GetPinColors(port.Kind);
                    NodeEditor.PushColorStyle(ImPatchCol.Pin, pinCol.Normal);
                    NodeEditor.PushColorStyle(ImPatchCol.PinHovered, pinCol.Hovered);
                }
                NodeEditor.BeginInputAttribute(pinId, PatchTheme.GetPinShape(port.Kind));
                string label = port.Kind == PortKind.Cv && !port.Name.Contains("CV", StringComparison.OrdinalIgnoreCase)
                    ? $"{port.Name} [CV]"
                    : port.Name;
                ImGui.TextUnformatted(label);
                NodeEditor.EndInputAttribute();
                if (signalCoded)
                {
                    NodeEditor.PopColorStyle();
                    NodeEditor.PopColorStyle();
                }
            }

            // Module controls & visualizers
            ModuleNodeRenderers.RenderModuleBody(mod, controller, out bool bodyCommit);
            if (bodyCommit)
            {
                anyUndoCommit = true;
            }

            // Output pins (Circle = Audio, Triangle = CV) — right-aligned flush beside the right-edge output pins
            float bodyWidth = ModuleNodeRenderers.GetNodeBodyWidth(mod);
            for (int p = 0; p < mod.Outputs.Count; p++)
            {
                PortDescriptor port = mod.Outputs[p];
                int pinId = PinIdCodec.Encode(node.Id, PortDirection.Output, port.Index);
                if (signalCoded)
                {
                    var pinCol = PatchTheme.GetPinColors(port.Kind);
                    NodeEditor.PushColorStyle(ImPatchCol.Pin, pinCol.Normal);
                    NodeEditor.PushColorStyle(ImPatchCol.PinHovered, pinCol.Hovered);
                }
                NodeEditor.BeginOutputAttribute(pinId, PatchTheme.GetPinShape(port.Kind));
                string label = port.Kind == PortKind.Cv && !port.Name.Contains("CV", StringComparison.OrdinalIgnoreCase)
                    ? $"{port.Name} [CV]"
                    : port.Name;

                float textWidth = ImGui.CalcTextSize(label).X;
                float pad = MathF.Max(0f, bodyWidth - textWidth);
                if (pad > 1f)
                {
                    ImGui.Dummy(new Vector2(pad, 0f));
                    ImGui.SameLine(0f, 0f);
                }

                ImGui.TextUnformatted(label);
                NodeEditor.EndOutputAttribute();
                if (signalCoded)
                {
                    NodeEditor.PopColorStyle();
                    NodeEditor.PopColorStyle();
                }
            }

            NodeEditor.EndNode();

            for (int c = 0; c < pushedNodeColors; c++)
            {
                NodeEditor.PopColorStyle();
            }
        }

        // Submit connected patch cables (supporting signal-coded & custom colors + live glow + ImPatch LinkJunction branches!)
        IReadOnlyList<PatchCable> cables = graph.Cables;
        for (int i = 0; i < cables.Count; i++)
        {
            PatchCable cable = cables[i];
            if (cable.IsFeedback)
            {
                NodeEditor.SetNextLinkLabel("FB");
            }

            var col = PatchTheme.GetCableColors(graph, cable, signalCoded, activityGlow);
            NodeEditor.PushColorStyle(ImPatchCol.Link, col.Link);
            NodeEditor.PushColorStyle(ImPatchCol.LinkHovered, col.Hovered);
            NodeEditor.PushColorStyle(ImPatchCol.LinkSelected, col.Selected);

            ReadOnlySpan<Vector2> bends = CollectionsMarshal.AsSpan(cable.BendPoints);
            if (cable.TrunkLinkId.HasValue)
            {
                PatchCable? trunk = graph.FindCable(cable.TrunkLinkId.Value);
                if (trunk is not null && (uint)cable.TrunkPointIndex < (uint)trunk.BendPoints.Count)
                {
                    NodeEditor.Link(cable.Id, cable.StartPinId, cable.EndPinId, bends, new LinkJunction(trunk.Id, cable.TrunkPointIndex));
                }
                else
                {
                    NodeEditor.Link(cable.Id, cable.StartPinId, cable.EndPinId, bends);
                }
            }
            else
            {
                NodeEditor.Link(cable.Id, cable.StartPinId, cable.EndPinId, bends);
            }

            NodeEditor.PopColorStyle();
            NodeEditor.PopColorStyle();
            NodeEditor.PopColorStyle();
        }

        // Submit dangling loose cables (ImPatch LooseLinkEnds feature)
        IReadOnlyList<LoosePatchCable> looseCables = graph.LooseCables;
        for (int i = 0; i < looseCables.Count; i++)
        {
            LoosePatchCable loose = looseCables[i];
            var col = PatchTheme.GetLooseCableColors(graph, loose, signalCoded, activityGlow);
            NodeEditor.PushColorStyle(ImPatchCol.Link, col.Link);
            NodeEditor.PushColorStyle(ImPatchCol.LinkHovered, col.Hovered);
            NodeEditor.PushColorStyle(ImPatchCol.LinkSelected, col.Selected);

            ReadOnlySpan<Vector2> bends = CollectionsMarshal.AsSpan(loose.BendPoints);
            NodeEditor.LooseLink(loose.Id, loose.StartPinId, loose.FreeEndGridPosition, bends);

            NodeEditor.PopColorStyle();
            NodeEditor.PopColorStyle();
            NodeEditor.PopColorStyle();
        }

        if (controller.PendingSettleLinks)
        {
            NodeEditor.SettleLinks();
            controller.PendingSettleLinks = false;
        }

        if (controller.PendingShakeLinks)
        {
            NodeEditor.ShakeLinks();
            controller.PendingShakeLinks = false;
        }

        if (controller.ShowMiniMap)
        {
            NodeEditor.MiniMap(0.18f, MiniMapLocation.BottomRight);
        }

        NodeEditor.EndNodeEditor();

        // Sync back dragged node positions & cache rendered dimensions for Auto-Layout / Framing
        for (int i = 0; i < nodes.Count; i++)
        {
            PatchNode node = nodes[i];
            Vector2 currentPos = NodeEditor.GetNodeGridSpacePos(node.Id);
            if (Vector2.DistanceSquared(currentPos, node.GridPosition) > 0.25f)
            {
                node.GridPosition = currentPos;
            }
            Vector2 dims = NodeEditor.GetNodeDimensions(node.Id);
            if (dims.X > 10f && dims.Y > 10f)
            {
                _cachedNodeSizes[node.Id] = dims;
            }
        }

        // Apply deferred selection requests (e.g. freshly pasted/imported/unpacked/collapsed nodes)
        if (controller.PendingSelectNodeIds.Count > 0)
        {
            NodeEditor.ClearNodeSelection();
            NodeEditor.ClearLinkSelection();
            for (int i = 0; i < controller.PendingSelectNodeIds.Count; i++)
            {
                int id = controller.PendingSelectNodeIds[i];
                if (graph.FindNode(id) is not null)
                {
                    try { NodeEditor.SelectNode(id); } catch { }
                }
            }
            controller.PendingSelectNodeIds.Clear();
        }

        // Process ImPatch link creation (including Shift+drag junction branching!), destruction, loose ends, and bend-point edits
        bool isBranching = NodeEditor.IsLinkBranching(out int branchTrunkId, out int branchPtIdx);
        if (NodeEditor.IsLinkCreated(out int startPin, out int endPin))
        {
            controller.TryCreateCable(startPin, endPin, isBranching ? branchTrunkId : null, branchPtIdx);
        }

        if (NodeEditor.IsLinkDestroyed(out int destroyedLinkId))
        {
            controller.RemoveCable(destroyedLinkId);
        }

        if (NodeEditor.IsLinkLeftLoose(out int looseStartPin, out Vector2 looseEndPos))
        {
            controller.AddLooseCable(looseStartPin, looseEndPos);
        }

        ReadOnlySpan<LinkPointEdit> edits = NodeEditor.GetLinkPointEdits();
        if (!edits.IsEmpty)
        {
            ApplyLinkPointEdits(graph, edits);
            _pendingCommitUndo = true;
        }

        if (_pendingCommitUndo && !ImGui.IsMouseDown(ImGuiMouseButton.Left))
        {
            _pendingCommitUndo = false;
            controller.CommitUndoSnapshot();
        }

        if (anyUndoCommit)
        {
            controller.CommitUndoSnapshot();
        }

        ProcessPendingMenuCommands(controller);
        RenderHoveredPinTooltip(graph);
        HandleKeyboardShortcuts(controller);
        HandleContextMenus(controller);
        RenderQuickAddPalette(controller);
        RenderRenameNodePopup(controller);
        RenderCollapseSubPatchPopup(controller);
        ValueInputPopup.Render(controller);
    }

    private void ProcessPendingMenuCommands(AppController controller)
    {
        if (controller.PendingSelectAll)
        {
            controller.PendingSelectAll = false;
            SelectAllNodes(controller.Engine.Graph);
        }

        if (controller.PendingCopySelection)
        {
            controller.PendingCopySelection = false;
            CopySelectedNodes(controller);
        }

        if (controller.PendingPasteClipboard)
        {
            controller.PendingPasteClipboard = false;
            Vector2 pasteOrigin = -NodeEditor.EditorContextGetPanning() + new Vector2(140f, 120f);
            PasteClipboardAt(controller, pasteOrigin);
        }

        if (controller.PendingDuplicateSelection)
        {
            controller.PendingDuplicateSelection = false;
            List<int> sel = GetSelectedNodeIds();
            if (sel.Count > 0)
            {
                controller.DuplicateNodes(sel, new Vector2(48f, 48f));
            }
        }

        if (controller.PendingRenameSelectedNode)
        {
            controller.PendingRenameSelectedNode = false;
            List<int> sel = GetSelectedNodeIds();
            if (sel.Count > 0)
            {
                OpenRenamePopup(controller, sel[0]);
            }
            else
            {
                controller.SetStatus("Select a node first to rename (or press F2 while hovering a node).");
            }
        }

        if (controller.PendingCollapseSelection)
        {
            controller.PendingCollapseSelection = false;
            List<int> sel = GetSelectedNodeIds();
            if (sel.Count > 0)
            {
                OpenCollapsePopup(sel);
            }
            else
            {
                controller.SetStatus("Select one or more modules to collapse into a Sub-Patch Rack.");
            }
        }

        if (controller.PendingSaveSelectionAsRack)
        {
            controller.PendingSaveSelectionAsRack = false;
            List<int> sel = GetSelectedNodeIds();
            if (sel.Count == 0)
            {
                controller.SetStatus("Select one or more modules first to save as a Rack.");
            }
            else
            {
                SaveNodesAsRackDialog(controller, sel);
            }
        }

        if (controller.PendingAutoLayout)
        {
            controller.PendingAutoLayout = false;
            controller.AutoLayoutPatch(n => _cachedNodeSizes.TryGetValue(n.Id, out Vector2 sz) ? sz : Vector2.Zero);
        }

        if (controller.PendingFramePatch)
        {
            controller.PendingFramePatch = false;
            FrameNodesInViewport(controller.Engine.Graph, preferSelection: true);
        }
    }

    private List<int> GetSelectedNodeIds()
    {
        int numNodes = NodeEditor.NumSelectedNodes();
        if (numNodes <= 0) return [];
        if (_selectedNodesBuffer.Length < numNodes) _selectedNodesBuffer = new int[numNodes * 2];
        Span<int> ids = _selectedNodesBuffer.AsSpan(0, numNodes);
        NodeEditor.GetSelectedNodes(ids);
        var list = new List<int>(numNodes);
        for (int i = 0; i < ids.Length; i++) list.Add(ids[i]);
        return list;
    }

    private static void SelectAllNodes(PatchGraph graph)
    {
        NodeEditor.ClearNodeSelection();
        foreach (PatchNode n in graph.Nodes)
        {
            try { NodeEditor.SelectNode(n.Id); } catch { }
        }
    }

    private void FrameNodesInViewport(PatchGraph graph, bool preferSelection)
    {
        IReadOnlyList<PatchNode> targets;
        if (preferSelection)
        {
            List<int> selIds = GetSelectedNodeIds();
            if (selIds.Count > 0)
            {
                var selSet = new HashSet<int>(selIds);
                targets = graph.Nodes.Where(n => selSet.Contains(n.Id)).ToList();
            }
            else
            {
                targets = graph.Nodes;
            }
        }
        else
        {
            targets = graph.Nodes;
        }

        if (targets.Count == 0)
        {
            NodeEditor.EditorContextResetPanning(Vector2.Zero);
            return;
        }

        Vector2 min = new(float.MaxValue, float.MaxValue);
        Vector2 max = new(float.MinValue, float.MinValue);

        for (int i = 0; i < targets.Count; i++)
        {
            PatchNode n = targets[i];
            Vector2 sz = _cachedNodeSizes.TryGetValue(n.Id, out Vector2 cached)
                ? cached
                : new Vector2(ModuleNodeRenderers.GetNodeBodyWidth(n.Module) + 24f, 180f);
            min = Vector2.Min(min, n.GridPosition);
            max = Vector2.Max(max, n.GridPosition + sz);
        }

        Vector2 boundsCenter = (min + max) * 0.5f;
        Vector2 viewportCenter = _lastCanvasViewportSize * 0.5f;
        Vector2 boundsSize = max - min;

        // If patch is wider/taller than viewport, align top-left neatly with margin; otherwise center it
        float panX = boundsSize.X > _lastCanvasViewportSize.X - 64f
            ? -min.X + 40f
            : viewportCenter.X - boundsCenter.X;
        float panY = boundsSize.Y > _lastCanvasViewportSize.Y - 64f
            ? -min.Y + 40f
            : viewportCenter.Y - boundsCenter.Y;

        NodeEditor.EditorContextResetPanning(new Vector2(MathF.Round(panX), MathF.Round(panY)));
    }

    private void CopySelectedNodes(AppController controller, int? fallbackNodeId = null)
    {
        List<int> sel = GetSelectedNodeIds();
        if (sel.Count == 0 && fallbackNodeId.HasValue)
        {
            sel.Add(fallbackNodeId.Value);
        }
        if (sel.Count == 0) return;

        string? json = controller.CopySelectionToRackJson(sel);
        if (!string.IsNullOrWhiteSpace(json))
        {
            try { ImGui.SetClipboardText(json); } catch { }
        }
    }

    private static void PasteClipboardAt(AppController controller, Vector2 gridPos)
    {
        string? sysClip = null;
        try { sysClip = ImGui.GetClipboardTextS(); } catch { }
        if (!controller.TryPasteRackJson(sysClip, gridPos, requireFormatTag: true))
        {
            controller.SetStatus("Clipboard does not contain a copied Rack or module selection.");
        }
    }

    private static bool HasPasteableClipboard(AppController controller)
    {
        if (!string.IsNullOrWhiteSpace(controller.GetInternalClipboardRackJson())) return true;
        try
        {
            string? clip = ImGui.GetClipboardTextS();
            return !string.IsNullOrWhiteSpace(clip) && clip.Contains(RackDocument.FormatTag, StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    private static void SaveNodesAsRackDialog(AppController controller, IReadOnlyCollection<int> nodeIds)
    {
        string? path = NativeFileDialog.SaveFile("Save Modular Rack", RackFilter, ".rack.json", "my_rack.rack.json");
        if (!string.IsNullOrWhiteSpace(path))
        {
            controller.SaveSelectionAsRackFile(nodeIds, path);
        }
    }

    private static void ImportRackDialog(AppController controller, Vector2 spawnGridPos)
    {
        string? path = NativeFileDialog.OpenFile("Import Modular Rack", RackFilter);
        if (!string.IsNullOrWhiteSpace(path))
        {
            controller.ImportRackFromFile(path, spawnGridPos);
        }
    }

    private void OpenRenamePopup(AppController controller, int nodeId)
    {
        PatchNode? node = controller.Engine.Graph.FindNode(nodeId);
        if (node is null) return;
        _renameTargetNodeId = nodeId;
        _renameBuffer = node.CustomLabel ?? node.Module.DisplayName;
        _renameFocusInput = true;
        _openRenamePending = true;
    }

    private void OpenCollapsePopup(IReadOnlyCollection<int> nodeIds)
    {
        _collapseTargetIds.Clear();
        _collapseTargetIds.AddRange(nodeIds);
        _collapseNameBuffer = $"Sub-Patch ({_collapseTargetIds.Count} mods)";
        _collapseFocusInput = true;
        _openCollapsePending = true;
    }

    private static void RenderHoveredPinTooltip(PatchGraph graph)
    {
        if (!NodeEditor.IsPinHovered(out int hoveredPinId))
        {
            return;
        }

        var (nodeId, dir, portIdx) = PinIdCodec.Decode(hoveredPinId);
        PatchNode? node = graph.FindNode(nodeId);
        if (node is null)
        {
            return;
        }

        IReadOnlyList<PortDescriptor> ports = dir == PortDirection.Input ? node.Module.Inputs : node.Module.Outputs;
        if ((uint)portIdx >= (uint)ports.Count)
        {
            return;
        }

        PortDescriptor port = ports[portIdx];
        string kindLabel = port.Kind == PortKind.Audio ? "Stereo Audio (Circle)" : "Audio-Rate CV (Triangle)";
        string dirLabel = dir == PortDirection.Input ? "Input" : "Output";

        ImGui.BeginTooltip();
        ImGui.TextUnformatted($"{node.Module.DisplayName} -> {port.Name}");
        ImGui.TextDisabled($"{dirLabel} | {kindLabel}");
        if (!string.IsNullOrWhiteSpace(port.Tooltip))
        {
            ImGui.TextUnformatted(port.Tooltip);
        }
        if (port.Kind == PortKind.Audio)
        {
            ImGui.TextDisabled($"Module Audio Peak: L {AudioConstants.LinearToDb(node.Module.MeterPeakLeft):0.0} dB | R {AudioConstants.LinearToDb(node.Module.MeterPeakRight):0.0} dB");
        }
        else
        {
            ImGui.TextDisabled($"Module Live CV: {node.Module.MeterCv:+0.000;-0.000; 0.000} V");
        }
        ImGui.EndTooltip();
    }

    private static void ApplyLinkPointEdits(PatchGraph graph, ReadOnlySpan<LinkPointEdit> edits)
    {
        for (int i = 0; i < edits.Length; i++)
        {
            LinkPointEdit edit = edits[i];
            PatchCable? cable = graph.FindCable(edit.LinkId);
            if (cable is not null)
            {
                ApplyPointEditToList(cable.BendPoints, edit);
                continue;
            }

            LoosePatchCable? loose = graph.FindLooseCable(edit.LinkId);
            if (loose is not null)
            {
                if (edit.Kind == LinkPointEditKind.EndMoved)
                {
                    loose.FreeEndGridPosition = edit.Position;
                }
                else
                {
                    ApplyPointEditToList(loose.BendPoints, edit);
                }
            }
        }
    }

    private static void ApplyPointEditToList(List<Vector2> list, LinkPointEdit edit)
    {
        switch (edit.Kind)
        {
            case LinkPointEditKind.Added:
                int ins = Math.Clamp(edit.Index, 0, list.Count);
                list.Insert(ins, edit.Position);
                break;
            case LinkPointEditKind.Moved:
                if ((uint)edit.Index < (uint)list.Count)
                {
                    list[edit.Index] = edit.Position;
                }
                break;
            case LinkPointEditKind.Removed:
                if ((uint)edit.Index < (uint)list.Count)
                {
                    list.RemoveAt(edit.Index);
                }
                break;
        }
    }

    private Vector2 GetMouseGridPos()
    {
        Vector2 mouseScreen = ImGui.GetMousePos();
        Vector2 winPos = ImGui.GetWindowPos();
        Vector2 pan = NodeEditor.EditorContextGetPanning();
        return mouseScreen - winPos - pan;
    }

    private void HandleKeyboardShortcuts(AppController controller)
    {
        ImGuiIOPtr io = ImGui.GetIO();
        if (io.WantTextInput)
        {
            return;
        }

        if (io.KeyCtrl && ImGui.IsKeyPressed(ImGuiKey.Z))
        {
            controller.Undo();
            return;
        }

        if (io.KeyCtrl && ImGui.IsKeyPressed(ImGuiKey.Y))
        {
            controller.Redo();
            return;
        }

        if (io.KeyCtrl && ImGui.IsKeyPressed(ImGuiKey.A))
        {
            SelectAllNodes(controller.Engine.Graph);
            return;
        }

        if (io.KeyCtrl && ImGui.IsKeyPressed(ImGuiKey.C))
        {
            CopySelectedNodes(controller);
            return;
        }

        if (io.KeyCtrl && ImGui.IsKeyPressed(ImGuiKey.V))
        {
            PasteClipboardAt(controller, GetMouseGridPos());
            return;
        }

        if (io.KeyCtrl && ImGui.IsKeyPressed(ImGuiKey.D))
        {
            List<int> sel = GetSelectedNodeIds();
            if (sel.Count > 0)
            {
                controller.DuplicateNodes(sel, new Vector2(48f, 48f));
            }
            return;
        }

        if (ImGui.IsKeyPressed(ImGuiKey.F2))
        {
            List<int> sel = GetSelectedNodeIds();
            if (sel.Count > 0)
            {
                OpenRenamePopup(controller, sel[0]);
            }
            else if (NodeEditor.IsNodeHovered(out int hovered))
            {
                OpenRenamePopup(controller, hovered);
            }
            return;
        }

        if ((!io.KeyCtrl && !io.KeyAlt && ImGui.IsKeyPressed(ImGuiKey.Home)) ||
            (!io.KeyCtrl && !io.KeyAlt && !io.KeyShift && ImGui.IsKeyPressed(ImGuiKey.F) && NodeEditor.IsEditorHovered()))
        {
            FrameNodesInViewport(controller.Engine.Graph, preferSelection: true);
            return;
        }

        if ((ImGui.IsKeyPressed(ImGuiKey.Tab) && !io.KeyCtrl && !io.KeyAlt) || (io.KeyCtrl && ImGui.IsKeyPressed(ImGuiKey.K)))
        {
            _contextSpawnGridPos = GetMouseGridPos();
            _quickAddQuery = string.Empty;
            _quickAddFocusInput = true;
            _openQuickAddPending = true;
            return;
        }

        if (ImGui.IsKeyPressed(ImGuiKey.Delete) || ImGui.IsKeyPressed(ImGuiKey.Backspace))
        {
            // Shift+Delete -> Delete selected nodes and heal/reconnect matching Audio & CV cables!
            if (io.KeyShift)
            {
                List<int> selNodes = GetSelectedNodeIds();
                if (selNodes.Count > 0)
                {
                    controller.RemoveNodesAndHealCables(selNodes);
                    NodeEditor.ClearNodeSelection();
                    return;
                }
            }

            bool changed = false;

            int numLinks = NodeEditor.NumSelectedLinks();
            if (numLinks > 0)
            {
                if (_selectedLinksBuffer.Length < numLinks) _selectedLinksBuffer = new int[numLinks * 2];
                Span<int> linkIds = _selectedLinksBuffer.AsSpan(0, numLinks);
                NodeEditor.GetSelectedLinks(linkIds);
                for (int i = 0; i < linkIds.Length; i++)
                {
                    controller.RemoveCable(linkIds[i], recordUndo: false);
                    changed = true;
                }
                NodeEditor.ClearLinkSelection();
            }

            int numNodes = NodeEditor.NumSelectedNodes();
            if (numNodes > 0)
            {
                if (_selectedNodesBuffer.Length < numNodes) _selectedNodesBuffer = new int[numNodes * 2];
                Span<int> nodeIds = _selectedNodesBuffer.AsSpan(0, numNodes);
                NodeEditor.GetSelectedNodes(nodeIds);
                for (int i = 0; i < nodeIds.Length; i++)
                {
                    controller.RemoveNode(nodeIds[i], recordUndo: false);
                    changed = true;
                }
                NodeEditor.ClearNodeSelection();
            }

            if (changed)
            {
                controller.CommitUndoSnapshot();
            }
        }
    }

    private void HandleContextMenus(AppController controller)
    {
        bool openPopup = ImGui.IsMouseReleased(ImGuiMouseButton.Right)
                         && NodeEditor.IsEditorHovered()
                         && !NodeEditor.IsLinkHeld(out _)
                         && !ImGui.IsPopupOpen(string.Empty, ImGuiPopupFlags.AnyPopupId);
        if (openPopup)
        {
            _contextSpawnGridPos = GetMouseGridPos();

            if (NodeEditor.IsNodeHovered(out int hoveredNode))
            {
                _contextNodeId = hoveredNode;
                _contextLinkId = -1;
                ImGui.OpenPopup("NodeContextMenu");
            }
            else if (NodeEditor.IsLinkHovered(out int hoveredLink))
            {
                _contextLinkId = hoveredLink;
                _contextNodeId = -1;
                ImGui.OpenPopup("LinkContextMenu");
            }
            else
            {
                _contextNodeId = -1;
                _contextLinkId = -1;
                ImGui.OpenPopup("CanvasAddModuleMenu");
            }
        }

        if (ImGui.BeginPopup("CanvasAddModuleMenu"))
        {
            ImGui.TextUnformatted("Patchbay Canvas");
            ImGui.Separator();

            if (ImGui.BeginMenu("Add Module"))
            {
                foreach (ModuleCategory cat in Enum.GetValues<ModuleCategory>())
                {
                    if (ImGui.BeginMenu($"{PatchTheme.GetCategoryTag(cat)} {cat}"))
                    {
                        foreach (ModuleRegistration reg in controller.Registry.GetByCategory(cat))
                        {
                            if (ImGui.MenuItem(reg.DisplayName))
                            {
                                controller.AddModule(reg.TypeId, _contextSpawnGridPos);
                            }
                            if (ImGui.IsItemHovered())
                            {
                                ImGui.SetTooltip(reg.Description);
                            }
                        }
                        ImGui.EndMenu();
                    }
                }
                ImGui.EndMenu();
            }

            if (ImGui.MenuItem("Add Sticky Note"))
            {
                controller.AddModule("sticky_note", _contextSpawnGridPos);
            }

            ImGui.Separator();

            bool canPaste = HasPasteableClipboard(controller);
            if (ImGui.MenuItem("Paste Here", "Ctrl+V", false, canPaste))
            {
                PasteClipboardAt(controller, _contextSpawnGridPos);
            }

            if (ImGui.MenuItem("Import Rack (.rack.json)..."))
            {
                ImportRackDialog(controller, _contextSpawnGridPos);
            }

            IReadOnlyList<string> starterRacks = controller.DiscoverBuiltInRacks();
            if (starterRacks.Count > 0 && ImGui.BeginMenu("Starter Racks"))
            {
                foreach (string rackPath in starterRacks)
                {
                    string label = Path.GetFileNameWithoutExtension(rackPath).Replace(".rack", "", StringComparison.OrdinalIgnoreCase);
                    if (ImGui.MenuItem(label))
                    {
                        controller.ImportRackFromFile(rackPath, _contextSpawnGridPos);
                    }
                }
                ImGui.EndMenu();
            }

            ImGui.Separator();

            if (ImGui.MenuItem("Auto-Layout Patch"))
            {
                controller.AutoLayoutPatch(n => _cachedNodeSizes.TryGetValue(n.Id, out Vector2 sz) ? sz : Vector2.Zero);
            }

            if (ImGui.MenuItem("Frame / Center Patch", "F"))
            {
                FrameNodesInViewport(controller.Engine.Graph, preferSelection: false);
            }

            ImGui.EndPopup();
        }

        if (ImGui.BeginPopup("NodeContextMenu"))
        {
            PatchNode? node = controller.Engine.Graph.FindNode(_contextNodeId);
            if (node is not null)
            {
                List<int> selIds = GetSelectedNodeIds();
                List<int> scopeIds = selIds.Count > 1 && selIds.Contains(node.Id)
                    ? selIds
                    : [node.Id];
                bool multi = scopeIds.Count > 1;

                ImGui.TextUnformatted(multi
                    ? $"{scopeIds.Count} Selected Modules"
                    : (node.CustomLabel ?? node.Module.DisplayName));
                ImGui.Separator();

                if (ImGui.MenuItem("Rename Node...", "F2"))
                {
                    OpenRenamePopup(controller, node.Id);
                }

                if (node.Module.SupportsBypass)
                {
                    bool byp = node.Module.Bypassed;
                    if (ImGui.MenuItem("Bypass", "", ref byp))
                    {
                        node.Module.Bypassed = byp;
                        controller.CommitUndoSnapshot();
                    }
                }

                if (ImGui.MenuItem(multi ? $"Duplicate Selection ({scopeIds.Count})" : "Duplicate", "Ctrl+D"))
                {
                    controller.DuplicateNodes(scopeIds, new Vector2(48f, 48f));
                }

                if (ImGui.MenuItem(multi ? $"Copy Selection ({scopeIds.Count})" : "Copy", "Ctrl+C"))
                {
                    CopySelectedNodes(controller, node.Id);
                }

                ImGui.Separator();

                if (node.Module is SubPatchModule && !multi)
                {
                    if (ImGui.MenuItem("Unpack / Expand Sub-Patch"))
                    {
                        controller.UnpackSubPatchNode(node.Id);
                    }
                }

                bool anyEligibleForSubPatch = scopeIds.Any(id =>
                {
                    PatchNode? pn = controller.Engine.Graph.FindNode(id);
                    return pn is not null && SubPatchBuilder.IsEligibleForSubPatch(pn.Module);
                });
                if (anyEligibleForSubPatch && ImGui.MenuItem(
                        multi ? $"Collapse {scopeIds.Count} Nodes into Sub-Patch..." : "Collapse into Sub-Patch..."))
                {
                    OpenCollapsePopup(scopeIds);
                }

                if (ImGui.MenuItem(multi ? $"Save {scopeIds.Count} Nodes as Rack..." : "Save as Rack (.rack.json)..."))
                {
                    SaveNodesAsRackDialog(controller, scopeIds);
                }

                ImGui.Separator();

                if (!multi && node.Module.Parameters.Count > 0 && ImGui.MenuItem("Reset Parameters"))
                {
                    node.Module.ResetParametersToDefaults();
                    node.Module.Reset();
                    controller.CommitUndoSnapshot();
                }

                if (ImGui.MenuItem(multi ? "Delete & Reconnect Cables" : "Delete & Reconnect Cables", "Shift+Del"))
                {
                    controller.RemoveNodesAndHealCables(scopeIds);
                    NodeEditor.ClearNodeSelection();
                }

                if (ImGui.MenuItem(multi ? $"Delete {scopeIds.Count} Nodes" : "Delete Node", "Del"))
                {
                    foreach (int id in scopeIds)
                    {
                        controller.RemoveNode(id, recordUndo: false);
                    }
                    NodeEditor.ClearNodeSelection();
                    controller.CommitUndoSnapshot();
                }
            }
            ImGui.EndPopup();
        }

        if (ImGui.BeginPopup("LinkContextMenu"))
        {
            PatchCable? cable = controller.Engine.Graph.FindCable(_contextLinkId);
            LoosePatchCable? loose = cable is null ? controller.Engine.Graph.FindLooseCable(_contextLinkId) : null;

            if (cable is not null)
            {
                if (ImGui.BeginMenu("Insert Module on Cable"))
                {
                    IReadOnlyList<ModuleRegistration> spliceable = controller.GetSpliceableModules();
                    ModuleCategory[] spliceCats = [ModuleCategory.Effect, ModuleCategory.Utility, ModuleCategory.Cv, ModuleCategory.Monitor];
                    foreach (ModuleCategory cat in spliceCats)
                    {
                        List<ModuleRegistration> inCat = spliceable.Where(r => r.Category == cat).ToList();
                        if (inCat.Count == 0) continue;

                        if (ImGui.BeginMenu($"{PatchTheme.GetCategoryTag(cat)} {cat}"))
                        {
                            foreach (ModuleRegistration reg in inCat)
                            {
                                if (ImGui.MenuItem(reg.DisplayName))
                                {
                                    controller.SpliceModuleOntoCable(cable.Id, reg.TypeId, _contextSpawnGridPos);
                                }
                                if (ImGui.IsItemHovered())
                                {
                                    ImGui.SetTooltip(reg.Description);
                                }
                            }
                            ImGui.EndMenu();
                        }
                    }
                    ImGui.EndMenu();
                }

                RenderCableColorMenu(cable.ColorPreset, chosen =>
                {
                    cable.ColorPreset = chosen;
                    controller.CommitUndoSnapshot();
                });

                if (cable.BendPoints.Count > 0 && ImGui.MenuItem($"Clear Bend Points ({cable.BendPoints.Count})"))
                {
                    cable.BendPoints.Clear();
                    controller.PendingSettleLinks = true;
                    controller.CommitUndoSnapshot();
                }

                ImGui.Separator();
            }
            else if (loose is not null)
            {
                RenderCableColorMenu(loose.ColorPreset, chosen =>
                {
                    loose.ColorPreset = chosen;
                    controller.CommitUndoSnapshot();
                });
                ImGui.Separator();
            }

            if (ImGui.MenuItem("Delete Cable"))
            {
                controller.RemoveCable(_contextLinkId);
            }
            ImGui.EndPopup();
        }
    }

    private static void RenderCableColorMenu(CableColorPreset current, Action<CableColorPreset> onSelect)
    {
        if (!ImGui.BeginMenu("Cable Color")) return;

        foreach (CableColorPreset preset in Enum.GetValues<CableColorPreset>())
        {
            string label = preset == CableColorPreset.Auto ? "Auto (Signal-Coded)" : preset.ToString();
            if (preset != CableColorPreset.Auto)
            {
                Vector4 swatch = PatchTheme.ToVec4(PatchTheme.GetCablePresetBaseRgb(preset));
                ImGui.ColorButton($"##cc_{preset}", swatch, ImGuiColorEditFlags.NoTooltip | ImGuiColorEditFlags.NoDragDrop, new Vector2(12f, 12f));
                ImGui.SameLine(0f, 6f);
            }
            if (ImGui.MenuItem(label, "", current == preset))
            {
                onSelect(preset);
            }
        }

        ImGui.EndMenu();
    }

    private void RenderRenameNodePopup(AppController controller)
    {
        if (_openRenamePending)
        {
            _openRenamePending = false;
            ImGui.OpenPopup("Rename Node");
        }

        if (!ImGui.BeginPopup("Rename Node"))
        {
            return;
        }

        ImGui.TextUnformatted("Custom Node Label (blank = default):");
        if (_renameFocusInput)
        {
            ImGui.SetKeyboardFocusHere();
            _renameFocusInput = false;
        }

        ImGui.SetNextItemWidth(260f);
        bool enter = ImGui.InputText("##rename_in", ref _renameBuffer, 96, ImGuiInputTextFlags.EnterReturnsTrue | ImGuiInputTextFlags.AutoSelectAll);

        if (enter || ImGui.Button("Apply", new Vector2(85f, 0f)))
        {
            controller.RenameNode(_renameTargetNodeId, _renameBuffer);
            ImGui.CloseCurrentPopup();
        }
        ImGui.SameLine();
        if (ImGui.Button("Reset", new Vector2(80f, 0f)))
        {
            controller.RenameNode(_renameTargetNodeId, null);
            ImGui.CloseCurrentPopup();
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel", new Vector2(80f, 0f)) || ImGui.IsKeyPressed(ImGuiKey.Escape))
        {
            ImGui.CloseCurrentPopup();
        }

        ImGui.EndPopup();
    }

    private void RenderCollapseSubPatchPopup(AppController controller)
    {
        if (_openCollapsePending)
        {
            _openCollapsePending = false;
            ImGui.OpenPopup("Collapse into Sub-Patch Rack");
        }

        if (!ImGui.BeginPopup("Collapse into Sub-Patch Rack"))
        {
            return;
        }

        ImGui.TextUnformatted($"Rack Name ({_collapseTargetIds.Count} modules):");
        if (_collapseFocusInput)
        {
            ImGui.SetKeyboardFocusHere();
            _collapseFocusInput = false;
        }

        ImGui.SetNextItemWidth(260f);
        bool enter = ImGui.InputText("##subpatch_name", ref _collapseNameBuffer, 96, ImGuiInputTextFlags.EnterReturnsTrue | ImGuiInputTextFlags.AutoSelectAll);

        if (enter || ImGui.Button("Collapse", new Vector2(125f, 0f)))
        {
            controller.CollapseSelectionIntoSubPatch(_collapseTargetIds, _collapseNameBuffer);
            ImGui.CloseCurrentPopup();
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel", new Vector2(125f, 0f)) || ImGui.IsKeyPressed(ImGuiKey.Escape))
        {
            ImGui.CloseCurrentPopup();
        }

        ImGui.EndPopup();
    }

    private void RenderQuickAddPalette(AppController controller)
    {
        if (_openQuickAddPending)
        {
            _openQuickAddPending = false;
            ImGui.OpenPopup("QuickAddModulePalette");
        }

        if (!ImGui.BeginPopup("QuickAddModulePalette"))
        {
            return;
        }

        ImGui.TextUnformatted("Quick Add Module (Enter = Spawn Top Match)");
        if (_quickAddFocusInput)
        {
            ImGui.SetKeyboardFocusHere();
            _quickAddFocusInput = false;
        }

        ImGui.SetNextItemWidth(320f);
        bool enterPressed = ImGui.InputText("##qsearch", ref _quickAddQuery, 128, ImGuiInputTextFlags.EnterReturnsTrue);
        ImGui.Separator();

        string q = _quickAddQuery.Trim();
        ModuleRegistration? firstMatch = null;
        int shown = 0;

        foreach (ModuleRegistration reg in controller.Registry.Registrations)
        {
            if (!MatchesQuery(reg, q)) continue;
            firstMatch ??= reg;
            shown++;

            string tag = PatchTheme.GetCategoryTag(reg.Category);
            if (ImGui.Selectable($"{tag} {reg.DisplayName}##qa_{reg.TypeId}"))
            {
                controller.AddModule(reg.TypeId, _contextSpawnGridPos);
                ImGui.CloseCurrentPopup();
            }
            if (ImGui.IsItemHovered())
            {
                ImGui.SetTooltip(reg.Description);
            }

            if (shown >= 14) break;
        }

        if (shown == 0)
        {
            ImGui.TextDisabled("No matching modules.");
        }

        if (enterPressed && firstMatch is not null)
        {
            controller.AddModule(firstMatch.TypeId, _contextSpawnGridPos);
            ImGui.CloseCurrentPopup();
        }

        if (ImGui.IsKeyPressed(ImGuiKey.Escape))
        {
            ImGui.CloseCurrentPopup();
        }

        ImGui.EndPopup();
    }

    private static bool MatchesQuery(ModuleRegistration reg, string query)
    {
        if (string.IsNullOrEmpty(query)) return true;
        if (reg.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            reg.TypeId.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            reg.Category.ToString().Contains(query, StringComparison.OrdinalIgnoreCase) ||
            reg.Description.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Subsequence fuzzy match (e.g. "pseq" -> "Possibility Seq", "svf" -> "Resonant SVF Filter")
        int qi = 0;
        string hay = reg.DisplayName;
        for (int i = 0; i < hay.Length && qi < query.Length; i++)
        {
            if (char.ToLowerInvariant(hay[i]) == char.ToLowerInvariant(query[qi]))
            {
                qi++;
            }
        }
        return qi == query.Length;
    }
}
