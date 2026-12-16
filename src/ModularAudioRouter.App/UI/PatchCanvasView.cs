using System.Numerics;
using System.Runtime.InteropServices;
using Hexa.NET.ImGui;
using ImPatch;
using ModularAudioRouter.App.UI.Renderers;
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

    public void Render(AppController controller, float deltaTime)
    {
        PatchTheme.SyncInteractivePreferences(controller, deltaTime);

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

            // Output pins (Circle = Audio, Triangle = CV)
            for (int p = 0; p < mod.Outputs.Count; p++)
            {
                PortDescriptor port = mod.Outputs[p];
                int pinId = PinIdCodec.Encode(node.Id, PortDirection.Output, port.Index);
                NodeEditor.BeginOutputAttribute(pinId, PatchTheme.GetPinShape(port.Kind));
                string label = port.Kind == PortKind.Cv && !port.Name.Contains("CV", StringComparison.OrdinalIgnoreCase)
                    ? $"{port.Name} [CV]"
                    : port.Name;
                ImGui.TextUnformatted(label);
                NodeEditor.EndOutputAttribute();
            }

            NodeEditor.EndNode();
        }

        // Submit connected patch cables
        IReadOnlyList<PatchCable> cables = graph.Cables;
        for (int i = 0; i < cables.Count; i++)
        {
            PatchCable cable = cables[i];
            if (cable.IsFeedback)
            {
                NodeEditor.SetNextLinkLabel("FB");
            }

            ReadOnlySpan<Vector2> bends = CollectionsMarshal.AsSpan(cable.BendPoints);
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

        // Process ImPatch link creation, destruction, loose ends, and bend-point edits
        if (NodeEditor.IsLinkCreated(out int startPin, out int endPin))
        {
            controller.TryCreateCable(startPin, endPin);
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

        HandleKeyboardShortcuts(controller);
        HandleContextMenus(controller);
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
}
