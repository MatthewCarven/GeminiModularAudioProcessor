using System.Numerics;
using System.Runtime.InteropServices;
using Hexa.NET.ImGui;
using ImPatch;
using ModularAudioRouter.App.UI.Renderers;
using ModularAudioRouter.App.UI.Widgets;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.App.UI;

public sealed class PatchCanvasView
{
    private int[] _nodeIdBuffer = new int[64];
    private int[] _submissionOrderBuffer = new int[64];
    private int[] _selectedNodesBuffer = new int[64];
    private int[] _selectedLinksBuffer = new int[128];

    private int _contextNodeId = -1;
    private Vector2 _contextSpawnGridPos = new(120f, 120f);
    private bool _pendingCommitUndo;

    // Quick-Add fuzzy search palette state (Tab or Ctrl+K)
    private bool _openQuickAddPending;
    private string _quickAddQuery = string.Empty;
    private bool _quickAddFocusInput;

    public void Render(AppController controller, float deltaTime)
    {
        PatchTheme.SyncInteractivePreferences(controller, deltaTime);
        KeyboardWidget.PollQwertyKeyboard(controller);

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

        for (int i = 0; i < order.Length; i++)
        {
            PatchNode node = nodes[order[i]];

            if (controller.ConsumePendingPositionSync(node.Id))
            {
                NodeEditor.SetNodeGridSpacePos(node.Id, node.GridPosition);
            }

            IAudioModule mod = node.Module;

            NodeEditor.BeginNode(node.Id);

            NodeEditor.BeginNodeTitleBar();
            string tag = PatchTheme.GetCategoryTag(mod.Category);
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
                NodeEditor.BeginInputAttribute(pinId, PatchTheme.GetPinShape(port.Kind));
                string label = port.Kind == PortKind.Cv && !port.Name.Contains("CV", StringComparison.OrdinalIgnoreCase)
                    ? $"{port.Name} [CV]"
                    : port.Name;
                ImGui.TextUnformatted(label);
                NodeEditor.EndInputAttribute();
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
            }

            NodeEditor.EndNode();
        }

        // Submit connected patch cables (supporting ImPatch LinkJunction branches!)
        IReadOnlyList<PatchCable> cables = graph.Cables;
        for (int i = 0; i < cables.Count; i++)
        {
            PatchCable cable = cables[i];
            if (cable.IsFeedback)
            {
                NodeEditor.SetNextLinkLabel("FB");
            }

            ReadOnlySpan<Vector2> bends = CollectionsMarshal.AsSpan(cable.BendPoints);
            if (cable.TrunkLinkId.HasValue)
            {
                PatchCable? trunk = graph.FindCable(cable.TrunkLinkId.Value);
                if (trunk is not null && (uint)cable.TrunkPointIndex < (uint)trunk.BendPoints.Count)
                {
                    NodeEditor.Link(cable.Id, cable.StartPinId, cable.EndPinId, bends, new LinkJunction(trunk.Id, cable.TrunkPointIndex));
                    continue;
                }
            }

            NodeEditor.Link(cable.Id, cable.StartPinId, cable.EndPinId, bends);
        }

        // Submit dangling loose cables (ImPatch LooseLinkEnds feature)
        IReadOnlyList<LoosePatchCable> looseCables = graph.LooseCables;
        for (int i = 0; i < looseCables.Count; i++)
        {
            LoosePatchCable loose = looseCables[i];
            ReadOnlySpan<Vector2> bends = CollectionsMarshal.AsSpan(loose.BendPoints);
            NodeEditor.LooseLink(loose.Id, loose.StartPinId, loose.FreeEndGridPosition, bends);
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

        // Sync back dragged node positions into PatchGraph model
        for (int i = 0; i < nodes.Count; i++)
        {
            PatchNode node = nodes[i];
            Vector2 currentPos = NodeEditor.GetNodeGridSpacePos(node.Id);
            if (Vector2.DistanceSquared(currentPos, node.GridPosition) > 0.25f)
            {
                node.GridPosition = currentPos;
            }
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

        RenderHoveredPinTooltip(graph);
        HandleKeyboardShortcuts(controller);
        HandleContextMenus(controller);
        RenderQuickAddPalette(controller);
        ValueInputPopup.Render(controller);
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

        if ((ImGui.IsKeyPressed(ImGuiKey.Tab) && !io.KeyCtrl && !io.KeyAlt) || (io.KeyCtrl && ImGui.IsKeyPressed(ImGuiKey.K)))
        {
            Vector2 mouseScreen = ImGui.GetMousePos();
            Vector2 winPos = ImGui.GetWindowPos();
            Vector2 pan = NodeEditor.EditorContextGetPanning();
            _contextSpawnGridPos = mouseScreen - winPos - pan;
            _quickAddQuery = string.Empty;
            _quickAddFocusInput = true;
            _openQuickAddPending = true;
            return;
        }

        if (ImGui.IsKeyPressed(ImGuiKey.Delete) || ImGui.IsKeyPressed(ImGuiKey.Backspace))
        {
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
            Vector2 mouseScreen = ImGui.GetMousePos();
            Vector2 winPos = ImGui.GetWindowPos();
            Vector2 pan = NodeEditor.EditorContextGetPanning();
            _contextSpawnGridPos = mouseScreen - winPos - pan;

            if (NodeEditor.IsNodeHovered(out int hoveredNode))
            {
                _contextNodeId = hoveredNode;
                ImGui.OpenPopup("NodeContextMenu");
            }
            else if (NodeEditor.IsLinkHovered(out int hoveredLink))
            {
                _contextNodeId = hoveredLink;
                ImGui.OpenPopup("LinkContextMenu");
            }
            else
            {
                _contextNodeId = -1;
                ImGui.OpenPopup("CanvasAddModuleMenu");
            }
        }

        if (ImGui.BeginPopup("CanvasAddModuleMenu"))
        {
            ImGui.TextUnformatted("Add Module");
            ImGui.Separator();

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

            ImGui.EndPopup();
        }

        if (ImGui.BeginPopup("NodeContextMenu"))
        {
            PatchNode? node = controller.Engine.Graph.FindNode(_contextNodeId);
            if (node is not null)
            {
                ImGui.TextUnformatted(node.Module.DisplayName);
                ImGui.Separator();

                if (node.Module.SupportsBypass)
                {
                    bool byp = node.Module.Bypassed;
                    if (ImGui.MenuItem("Bypass", "", ref byp))
                    {
                        node.Module.Bypassed = byp;
                        controller.CommitUndoSnapshot();
                    }
                }

                if (ImGui.MenuItem("Duplicate"))
                {
                    controller.DuplicateNode(node.Id);
                }

                if (ImGui.MenuItem("Reset Parameters"))
                {
                    node.Module.ResetParametersToDefaults();
                    node.Module.Reset();
                    controller.CommitUndoSnapshot();
                }

                ImGui.Separator();
                if (ImGui.MenuItem("Delete Node"))
                {
                    controller.RemoveNode(node.Id);
                }
            }
            ImGui.EndPopup();
        }

        if (ImGui.BeginPopup("LinkContextMenu"))
        {
            if (ImGui.MenuItem("Delete Cable"))
            {
                controller.RemoveCable(_contextNodeId);
            }
            ImGui.EndPopup();
        }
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
