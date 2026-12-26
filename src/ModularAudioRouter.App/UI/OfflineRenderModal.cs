using System.Numerics;
using Hexa.NET.ImGui;
using ModularAudioRouter.App.Platform;
using ModularAudioRouter.Core.Engine;
using ModularAudioRouter.Core.Media;
using ModularAudioRouter.Core.Modules;

namespace ModularAudioRouter.App.UI;

public sealed class OfflineRenderModal
{
    private string _outputPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
        "modular_export.wav");
    private OutputAudioFormat _format = OutputAudioFormat.Wav24;
    private int _bitrateKbps = 320;
    private bool _appendTimestamp = true;
    private int _durationModeIdx; // 0 = Auto EOF + Tail, 1 = Fixed Duration
    private float _fixedDurationSec = 10f;
    private float _tailSec = 3f;
    private int _selectedDiskWriterId;

    public void Render(AppController controller)
    {
        if (controller.OpenOfflineRenderRequested)
        {
            controller.OpenOfflineRenderRequested = false;
            _selectedDiskWriterId = controller.OfflineRenderTargetNodeId;

            if (controller.Engine.Graph.FindNode(_selectedDiskWriterId)?.Module is DiskWriterModule dw)
            {
                _outputPath = dw.OutputPath;
                _format = dw.Format;
                _bitrateKbps = dw.BitrateKbps;
                _appendTimestamp = dw.AppendTimestamp;
            }

            ImGui.OpenPopup("Offline Render to Disk");
        }

        bool isOpen = true;
        if (!ImGui.BeginPopupModal("Offline Render to Disk", ref isOpen, ImGuiWindowFlags.AlwaysAutoResize))
        {
            return;
        }

        var diskWriters = controller.Engine.Graph.Nodes
            .Where(n => n.Module is DiskWriterModule)
            .ToList();

        if (diskWriters.Count == 0)
        {
            ImGui.TextColored(new Vector4(1f, 0.5f, 0.4f, 1f), "Add a Disk Writer module to your patch first!");
            if (ImGui.Button("Close", new Vector2(120f, 0f)))
            {
                ImGui.CloseCurrentPopup();
            }
            ImGui.EndPopup();
            return;
        }

        if (!diskWriters.Any(d => d.Id == _selectedDiskWriterId))
        {
            _selectedDiskWriterId = diskWriters[0].Id;
            var dw = (DiskWriterModule)diskWriters[0].Module;
            _outputPath = dw.OutputPath;
            _format = dw.Format;
            _bitrateKbps = dw.BitrateKbps;
            _appendTimestamp = dw.AppendTimestamp;
        }

        bool rendering = controller.IsOfflineRendering;
        ImGui.BeginDisabled(rendering);

        // Disk writer selector
        string dwPreview = $"Disk Writer #{_selectedDiskWriterId}";
        ImGui.SetNextItemWidth(320f);
        if (ImGui.BeginCombo("Target Node", dwPreview))
        {
            foreach (PatchNode dwNode in diskWriters)
            {
                if (ImGui.Selectable($"Disk Writer #{dwNode.Id}", dwNode.Id == _selectedDiskWriterId))
                {
                    _selectedDiskWriterId = dwNode.Id;
                    var dw = (DiskWriterModule)dwNode.Module;
                    _outputPath = dw.OutputPath;
                    _format = dw.Format;
                    _bitrateKbps = dw.BitrateKbps;
                    _appendTimestamp = dw.AppendTimestamp;
                }
            }
            ImGui.EndCombo();
        }

        // Output path
        ImGui.SetNextItemWidth(260f);
        ImGui.InputText("##offpath", ref _outputPath, 1024);
        ImGui.SameLine();
        if (ImGui.Button("Browse..."))
        {
            string ext = OutputAudioFormatInfo.GetExtension(_format);
            string? picked = NativeFileDialog.SaveFile(
                "Offline Render Output File",
                "Audio Files\0*.wav;*.flac;*.mp3;*.ogg;*.opus;*.m4a\0All Files (*.*)\0*.*\0\0",
                ext,
                Path.GetFileName(_outputPath));
            if (!string.IsNullOrWhiteSpace(picked))
            {
                _outputPath = picked;
            }
        }

        ImGui.Checkbox("Append Date/Time (YYYY-MM-DD HH-mm)", ref _appendTimestamp);
        if (_appendTimestamp && !string.IsNullOrWhiteSpace(_outputPath))
        {
            string preview = Path.GetFileName(DiskWriterModule.AppendTimestampToPath(_outputPath, DateTime.Now));
            ImGui.TextDisabled($"Output: {preview}");
        }

        // Format selector
        ImGui.SetNextItemWidth(320f);
        if (ImGui.BeginCombo("Format", OutputAudioFormatInfo.GetDisplayName(_format)))
        {
            foreach (OutputAudioFormat fmt in OutputAudioFormatInfo.AllFormats)
            {
                if (ImGui.Selectable(OutputAudioFormatInfo.GetDisplayName(fmt), fmt == _format))
                {
                    _format = fmt;
                    _bitrateKbps = OutputAudioFormatInfo.GetDefaultBitrateKbps(fmt);
                    if (!string.IsNullOrWhiteSpace(_outputPath))
                    {
                        _outputPath = Path.ChangeExtension(_outputPath, OutputAudioFormatInfo.GetExtension(fmt));
                    }
                }
            }
            ImGui.EndCombo();
        }

        if (OutputAudioFormatInfo.UsesBitrate(_format))
        {
            int[] rates = [128, 192, 256, 320];
            ImGui.SetNextItemWidth(320f);
            if (ImGui.BeginCombo("Bitrate", $"{_bitrateKbps} kbps"))
            {
                foreach (int r in rates)
                {
                    if (ImGui.Selectable($"{r} kbps", _bitrateKbps == r))
                    {
                        _bitrateKbps = r;
                    }
                }
                ImGui.EndCombo();
            }
        }

        ImGui.Separator();
        string[] modeNames = ["Auto (Until File Readers Finish + Tail)", "Fixed Duration (Synths / Loops)"];
        ImGui.SetNextItemWidth(320f);
        if (ImGui.BeginCombo("Duration Mode", modeNames[_durationModeIdx]))
        {
            for (int i = 0; i < modeNames.Length; i++)
            {
                if (ImGui.Selectable(modeNames[i], _durationModeIdx == i))
                {
                    _durationModeIdx = i;
                }
            }
            ImGui.EndCombo();
        }

        if (_durationModeIdx == 0)
        {
            ImGui.SetNextItemWidth(320f);
            ImGui.SliderFloat("FX Tail (Reverb/Echo)", ref _tailSec, 0f, 15f, "%.1f sec");
            ImGui.TextDisabled("(Falls back to Fixed Duration if no media file is loaded)");
        }

        ImGui.SetNextItemWidth(320f);
        ImGui.SliderFloat("Fixed / Fallback Duration", ref _fixedDurationSec, 0.5f, 300f, "%.1f sec");

        ImGui.EndDisabled();

        ImGui.Separator();

        if (rendering)
        {
            OfflineRenderProgress p = controller.OfflineProgress;
            ImGui.ProgressBar(p.Fraction, new Vector2(360f, 0f), $"{p.StatusText} ({p.RenderedSeconds:0.0}s)");
            if (ImGui.Button("Cancel Render", new Vector2(140f, 0f)))
            {
                controller.CancelOfflineRender();
            }
        }
        else
        {
            if (controller.LastOfflineResult is OfflineRenderResult last)
            {
                Vector4 col = last.Succeeded ? new Vector4(0.4f, 0.95f, 0.5f, 1f) : new Vector4(1f, 0.45f, 0.45f, 1f);
                string msg = last.Succeeded
                    ? $"Done! Rendered {last.RenderedSeconds:0.2}s -> {Path.GetFileName(last.OutputPath)}"
                    : $"Error: {last.ErrorMessage}";
                ImGui.TextColored(col, msg);
            }

            if (ImGui.Button("Start Offline Render", new Vector2(180f, 0f)))
            {
                controller.StartOfflineRender(
                    _selectedDiskWriterId,
                    _outputPath,
                    _format,
                    _bitrateKbps,
                    _durationModeIdx == 0 ? OfflineDurationMode.AutoUntilFilesEndPlusTail : OfflineDurationMode.FixedDuration,
                    _fixedDurationSec,
                    _tailSec,
                    _appendTimestamp);
            }

            ImGui.SameLine();
            if (ImGui.Button("Close", new Vector2(100f, 0f)))
            {
                ImGui.CloseCurrentPopup();
            }
        }

        ImGui.EndPopup();
    }
}
