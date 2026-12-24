using System.Numerics;
using Hexa.NET.ImGui;
using ImPatch;
using ModularAudioRouter.App.Platform;
using ModularAudioRouter.App.UI.Widgets;
using ModularAudioRouter.Core.Engine;
using ModularAudioRouter.Core.Modules;

namespace ModularAudioRouter.App.UI;

public static class TopToolbarView
{
    private const string PatchFilter = "Modular Audio Patch (*.patch.json)\0*.patch.json\0JSON Files (*.json)\0*.json\0All Files (*.*)\0*.*\0\0";
    private static double _lastDspSampleTime = -10.0;
    private static float _displayedDspPct;

    public static void RenderMenuBar(AppController controller)
    {
        if (!ImGui.BeginMainMenuBar())
        {
            return;
        }

        if (ImGui.BeginMenu("File"))
        {
            if (ImGui.MenuItem("New Empty Patch"))
            {
                controller.NewEmptyPatch();
            }
            if (ImGui.MenuItem("Reset Default Starter Patch"))
            {
                controller.BuildStarterDefaultPatch();
            }
            ImGui.Separator();

            if (ImGui.MenuItem("Open Patch..."))
            {
                string? path = NativeFileDialog.OpenFile("Open Modular Patch", PatchFilter);
                if (!string.IsNullOrWhiteSpace(path))
                {
                    controller.LoadPatchFromFile(path);
                }
            }
            if (ImGui.MenuItem("Save Patch"))
            {
                if (!string.IsNullOrWhiteSpace(controller.CurrentPatchFilePath))
                {
                    controller.SavePatchToFile(controller.CurrentPatchFilePath);
                }
                else
                {
                    SavePatchAs(controller);
                }
            }
            if (ImGui.MenuItem("Save Patch As..."))
            {
                SavePatchAs(controller);
            }

            IReadOnlyList<string> presets = controller.DiscoverBuiltInPresets();
            if (presets.Count > 0)
            {
                ImGui.Separator();
                if (ImGui.BeginMenu("Starter Presets"))
                {
                    foreach (string presetPath in presets)
                    {
                        string label = Path.GetFileNameWithoutExtension(presetPath).Replace(".patch", "");
                        if (ImGui.MenuItem(label))
                        {
                            controller.LoadPatchFromFile(presetPath);
                        }
                    }
                    ImGui.EndMenu();
                }
            }

            ImGui.EndMenu();
        }

        if (ImGui.BeginMenu("Edit"))
        {
            if (ImGui.MenuItem("Undo", "Ctrl+Z", false, controller.History.CanUndo))
            {
                controller.Undo();
            }
            if (ImGui.MenuItem("Redo", "Ctrl+Y", false, controller.History.CanRedo))
            {
                controller.Redo();
            }
            ImGui.Separator();
            if (ImGui.MenuItem("Shake Cables", "", false, controller.CableSwingEnabled))
            {
                controller.PendingShakeLinks = true;
            }
            ImGui.EndMenu();
        }

        if (ImGui.BeginMenu("Add Module"))
        {
            Vector2 spawnPos = -NodeEditor.EditorContextGetPanning() + new Vector2(180f, 140f);
            foreach (ModuleCategory cat in Enum.GetValues<ModuleCategory>())
            {
                if (ImGui.BeginMenu($"{PatchTheme.GetCategoryTag(cat)} {cat}"))
                {
                    foreach (ModuleRegistration reg in controller.Registry.GetByCategory(cat))
                    {
                        if (ImGui.MenuItem(reg.DisplayName))
                        {
                            controller.AddModule(reg.TypeId, spawnPos);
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

        if (ImGui.BeginMenu("Audio"))
        {
            if (ImGui.MenuItem("Audio & Cable Settings..."))
            {
                controller.RefreshAudioDevices();
                controller.OpenAudioSettingsRequested = true;
            }
            if (ImGui.MenuItem("Offline Render to Disk..."))
            {
                PatchNode? firstDw = controller.Engine.Graph.Nodes.FirstOrDefault(n => n.Module is DiskWriterModule);
                controller.OfflineRenderTargetNodeId = firstDw?.Id ?? 0;
                controller.OpenOfflineRenderRequested = true;
            }
            if (ImGui.MenuItem("Batch Folder Offline Render..."))
            {
                controller.OpenBatchRenderRequested = true;
            }
            ImGui.Separator();
            if (ImGui.MenuItem("Reset All DSP Buffers (Panic)"))
            {
                controller.Engine.ResetAllModules();
                controller.SetStatus("Cleared all DSP delay/reverb/feedback buffers.");
            }
            ImGui.EndMenu();
        }

        ImGui.EndMainMenuBar();
    }

    public static void RenderTransportStrip(AppController controller)
    {
        if (ImGui.Button("Play Files"))
        {
            controller.PlayAllFileReaders();
        }
        ImGui.SameLine();
        if (ImGui.Button("Pause Files"))
        {
            controller.PauseAllFileReaders();
        }
        ImGui.SameLine();
        if (ImGui.Button("Stop Files"))
        {
            controller.StopAllFileReaders();
        }

        ImGui.SameLine();
        ImGui.TextUnformatted("|");
        ImGui.SameLine();

        bool muted = controller.Engine.MasterMuted;
        if (ImGui.Checkbox("Master Mute", ref muted))
        {
            controller.Engine.MasterMuted = muted;
        }

        ImGui.SameLine();
        if (ImGui.Button("Offline Render"))
        {
            PatchNode? firstDw = controller.Engine.Graph.Nodes.FirstOrDefault(n => n.Module is DiskWriterModule);
            controller.OfflineRenderTargetNodeId = firstDw?.Id ?? 0;
            controller.OpenOfflineRenderRequested = true;
        }

        ImGui.SameLine();
        if (ImGui.Button("Settings"))
        {
            controller.RefreshAudioDevices();
            controller.OpenAudioSettingsRequested = true;
        }

        ImGui.SameLine();
        double now = ImGui.GetTime();
        if (now - _lastDspSampleTime >= 0.50)
        {
            _lastDspSampleTime = now;
            _displayedDspPct = MathF.Round(controller.Engine.CpuLoadFraction * 100f, 1);
        }
        ImGui.TextUnformatted($"| {controller.Engine.SampleRate} Hz / {controller.Engine.BlockSize}f | DSP: {_displayedDspPct:0.0}%");

        ImGui.SameLine();
        MeterWidgets.DrawStereoHorizontalMeter(controller.Engine.MasterPeakLeft, controller.Engine.MasterPeakRight, 110f, 6f);

        ImGui.SameLine();
        ImGui.TextUnformatted($"| {controller.StatusMessage}");
    }

    private static void SavePatchAs(AppController controller)
    {
        string defaultName = string.IsNullOrWhiteSpace(controller.CurrentPatchFilePath)
            ? "my_patch.patch.json"
            : Path.GetFileName(controller.CurrentPatchFilePath);

        string? path = NativeFileDialog.SaveFile("Save Modular Patch", PatchFilter, ".patch.json", defaultName);
        if (!string.IsNullOrWhiteSpace(path))
        {
            controller.SavePatchToFile(path);
        }
    }
}
