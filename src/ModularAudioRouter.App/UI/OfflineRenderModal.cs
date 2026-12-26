using System.Numerics;
using Hexa.NET.ImGui;
using ModularAudioRouter.App.Platform;
using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;
using ModularAudioRouter.Core.Media;
using ModularAudioRouter.Core.Modules;

namespace ModularAudioRouter.App.UI;

public sealed class OfflineRenderModal
{
    private const int AllDiskWritersModeId = -100;

    private string _outputPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
        "modular_export.wav");
    private string _stemOutputDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
        "ModularStems");
    private string _stemPrefix = "session";
    private OutputAudioFormat _format = OutputAudioFormat.Wav24;
    private int _bitrateKbps = 320;
    private bool _appendTimestamp = true;
    private int _durationModeIdx; // 0 = Auto EOF + Tail, 1 = Fixed Duration
    private float _fixedDurationSec = 10f;
    private float _tailSec = 3f;
    private int _selectedTargetNodeId;

    // Studio Production Superpowers: Auto-LUFS Mastering & Lossless Video Remux
    private LufsTargetPreset _lufsPreset = LufsTargetPreset.Off;
    private float _customLufsTarget = -14.0f;
    private float _customTruePeakCeiling = -1.0f;
    private bool _remuxIntoSourceVideo;

    public void Render(AppController controller)
    {
        if (controller.OpenOfflineRenderRequested)
        {
            controller.OpenOfflineRenderRequested = false;
            _selectedTargetNodeId = controller.OfflineRenderTargetNodeId;
            SyncDefaultsFromTarget(controller, _selectedTargetNodeId);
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
        var stemWriters = controller.Engine.Graph.Nodes
            .Where(n => n.Module is StemWriterModule)
            .ToList();

        if (diskWriters.Count == 0 && stemWriters.Count == 0)
        {
            ImGui.TextColored(new Vector4(1f, 0.5f, 0.4f, 1f), "Add a Disk Writer or 6-Track Stem Writer module to your patch first!");
            if (ImGui.Button("Close", new Vector2(120f, 0f)))
            {
                ImGui.CloseCurrentPopup();
            }
            ImGui.EndPopup();
            return;
        }

        bool validSelection = _selectedTargetNodeId == AllDiskWritersModeId && diskWriters.Count >= 2
                              || diskWriters.Any(d => d.Id == _selectedTargetNodeId)
                              || stemWriters.Any(s => s.Id == _selectedTargetNodeId);
        if (!validSelection)
        {
            _selectedTargetNodeId = diskWriters.Count > 0 ? diskWriters[0].Id : stemWriters[0].Id;
            SyncDefaultsFromTarget(controller, _selectedTargetNodeId);
        }

        bool isAllDiskWriters = _selectedTargetNodeId == AllDiskWritersModeId;
        PatchNode? targetNode = isAllDiskWriters ? null : controller.Engine.Graph.FindNode(_selectedTargetNodeId);
        bool isStemMode = isAllDiskWriters || targetNode?.Module is StemWriterModule;

        string? detectedVideoSource = OfflineRenderer.ResolveSourceVideoPath(controller.Engine.Graph);
        bool hasSourceVideo = !string.IsNullOrEmpty(detectedVideoSource);
        if (!hasSourceVideo || isStemMode)
        {
            _remuxIntoSourceVideo = false;
        }

        bool rendering = controller.IsOfflineRendering;
        ImGui.BeginDisabled(rendering);

        // Target Node selector (Disk Writers, 6-Track Stem Writers, or All Disk Writers multi-track)
        string targetPreview = isAllDiskWriters
            ? $"All {diskWriters.Count} Disk Writers (Synchronized Stems)"
            : FormatNodeOption(targetNode!);

        ImGui.SetNextItemWidth(340f);
        if (ImGui.BeginCombo("Target Sink", targetPreview))
        {
            foreach (PatchNode dwNode in diskWriters)
            {
                if (ImGui.Selectable(FormatNodeOption(dwNode), dwNode.Id == _selectedTargetNodeId))
                {
                    _selectedTargetNodeId = dwNode.Id;
                    SyncDefaultsFromTarget(controller, dwNode.Id);
                }
            }
            foreach (PatchNode swNode in stemWriters)
            {
                if (ImGui.Selectable(FormatNodeOption(swNode), swNode.Id == _selectedTargetNodeId))
                {
                    _selectedTargetNodeId = swNode.Id;
                    SyncDefaultsFromTarget(controller, swNode.Id);
                }
            }
            if (diskWriters.Count >= 2)
            {
                ImGui.Separator();
                if (ImGui.Selectable($"All {diskWriters.Count} Disk Writers (Synchronized Stems)", isAllDiskWriters))
                {
                    _selectedTargetNodeId = AllDiskWritersModeId;
                }
            }
            ImGui.EndCombo();
        }

        if (isStemMode)
        {
            ImGui.SetNextItemWidth(275f);
            ImGui.InputText("Stem Folder##offstemdir", ref _stemOutputDir, 1024);
            ImGui.SameLine();
            if (ImGui.Button("Browse...##stemdir"))
            {
                NativeFileDialog.OpenFolderAsync(folder =>
                {
                    if (!string.IsNullOrWhiteSpace(folder))
                    {
                        controller.EnqueueMainThreadAction(() => _stemOutputDir = folder);
                    }
                }, _stemOutputDir);
            }

            ImGui.SetNextItemWidth(220f);
            ImGui.InputText("Session Prefix", ref _stemPrefix, 128);
            ImGui.Checkbox("Append Date/Time (YYYY-MM-DD HH-mm)", ref _appendTimestamp);
        }
        else
        {
            // Single-file output path
            ImGui.SetNextItemWidth(275f);
            ImGui.InputText("##offpath", ref _outputPath, 1024);
            ImGui.SameLine();
            if (ImGui.Button("Browse..."))
            {
                string ext = _remuxIntoSourceVideo && hasSourceVideo
                    ? Path.GetExtension(detectedVideoSource!)
                    : OutputAudioFormatInfo.GetExtension(_format);
                string filter = _remuxIntoSourceVideo
                    ? "Video Files\0*.mp4;*.mkv;*.mov;*.webm;*.avi;*.m4v\0All Files (*.*)\0*.*\0\0"
                    : "Audio Files\0*.wav;*.flac;*.mp3;*.ogg;*.opus;*.m4a\0All Files (*.*)\0*.*\0\0";
                string? picked = NativeFileDialog.SaveFile("Offline Render Output File", filter, ext, Path.GetFileName(_outputPath));
                if (!string.IsNullOrWhiteSpace(picked))
                {
                    _outputPath = picked;
                }
            }

            ImGui.Checkbox("Append Date/Time (YYYY-MM-DD HH-mm)", ref _appendTimestamp);
            if (_appendTimestamp && !string.IsNullOrWhiteSpace(_outputPath))
            {
                string effectivePath = _remuxIntoSourceVideo && hasSourceVideo && !FfmpegVideoRemuxer.IsVideoContainerPath(_outputPath)
                    ? Path.ChangeExtension(_outputPath, Path.GetExtension(detectedVideoSource!))
                    : _outputPath;
                string preview = Path.GetFileName(DiskWriterModule.AppendTimestampToPath(effectivePath, DateTime.Now));
                ImGui.TextDisabled($"Output: {preview}");
            }

            // Lossless Video Audio-Remux (-c:v copy)
            if (hasSourceVideo)
            {
                bool remux = _remuxIntoSourceVideo;
                if (ImGui.Checkbox("Mux Audio Back Into Original Video (-c:v copy, Lossless Video)", ref remux))
                {
                    _remuxIntoSourceVideo = remux;
                    if (!string.IsNullOrWhiteSpace(_outputPath))
                    {
                        string nextExt = remux
                            ? Path.GetExtension(detectedVideoSource!)
                            : OutputAudioFormatInfo.GetExtension(_format);
                        _outputPath = Path.ChangeExtension(_outputPath, nextExt);
                    }
                }
                ImGui.TextDisabled($"  Source Video: {Path.GetFileName(detectedVideoSource)} (zero video re-encoding)");
            }
        }

        // Audio format selector
        ImGui.SetNextItemWidth(340f);
        string fmtLabel = _remuxIntoSourceVideo ? "Audio Track Codec" : "Format";
        if (ImGui.BeginCombo(fmtLabel, OutputAudioFormatInfo.GetDisplayName(_format)))
        {
            foreach (OutputAudioFormat fmt in OutputAudioFormatInfo.AllFormats)
            {
                if (ImGui.Selectable(OutputAudioFormatInfo.GetDisplayName(fmt), fmt == _format))
                {
                    _format = fmt;
                    _bitrateKbps = OutputAudioFormatInfo.GetDefaultBitrateKbps(fmt);
                    if (!isStemMode && !_remuxIntoSourceVideo && !string.IsNullOrWhiteSpace(_outputPath))
                    {
                        _outputPath = Path.ChangeExtension(_outputPath, OutputAudioFormatInfo.GetExtension(fmt));
                    }
                }
            }
            ImGui.EndCombo();
        }

        if (OutputAudioFormatInfo.UsesBitrate(_format) || _remuxIntoSourceVideo)
        {
            int[] rates = [128, 192, 256, 320];
            ImGui.SetNextItemWidth(340f);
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

        // Auto-LUFS Mastering Target
        ImGui.Separator();
        ImGui.SetNextItemWidth(340f);
        if (ImGui.BeginCombo("Auto-LUFS Master", LufsNormalizationOptions.GetPresetLabel(_lufsPreset)))
        {
            foreach (LufsTargetPreset preset in Enum.GetValues<LufsTargetPreset>())
            {
                if (ImGui.Selectable(LufsNormalizationOptions.GetPresetLabel(preset), preset == _lufsPreset))
                {
                    _lufsPreset = preset;
                }
            }
            ImGui.EndCombo();
        }

        if (_lufsPreset == LufsTargetPreset.Custom)
        {
            ImGui.SetNextItemWidth(165f);
            ImGui.SliderFloat("Target LUFS", ref _customLufsTarget, -28f, -6f, "%.1f LUFS");
            ImGui.SameLine();
            ImGui.SetNextItemWidth(165f);
            ImGui.SliderFloat("True-Peak", ref _customTruePeakCeiling, -3.0f, -0.1f, "%.1f dBTP");
        }
        else if (_lufsPreset != LufsTargetPreset.Off)
        {
            ImGui.TextDisabled("Two-pass ITU-R BS.1770-4 integrated LUFS normalization + 4 ms true-peak limiter.");
        }

        // Duration Mode
        ImGui.Separator();
        string[] modeNames = ["Auto (Until File Readers Finish + Tail)", "Fixed Duration (Synths / Loops)"];
        ImGui.SetNextItemWidth(340f);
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
            ImGui.SetNextItemWidth(340f);
            ImGui.SliderFloat("FX Tail (Reverb/Echo)", ref _tailSec, 0f, 15f, "%.1f sec");
            ImGui.TextDisabled("(Falls back to Fixed Duration if no media file is loaded)");
        }

        ImGui.SetNextItemWidth(340f);
        ImGui.SliderFloat("Fixed / Fallback Duration", ref _fixedDurationSec, 0.5f, 300f, "%.1f sec");

        ImGui.EndDisabled();

        ImGui.Separator();

        if (rendering)
        {
            OfflineRenderProgress p = controller.OfflineProgress;
            ImGui.ProgressBar(p.Fraction, new Vector2(400f, 0f), $"{p.StatusText} ({p.RenderedSeconds:0.0}s)");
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
                string msg;
                if (!last.Succeeded)
                {
                    msg = $"Error: {last.ErrorMessage}";
                }
                else if (last.OutputPaths is { Count: > 1 })
                {
                    msg = $"Done! Exported {last.OutputPaths.Count} synchronized stems ({last.RenderedSeconds:0.2}s)";
                }
                else if (last.VideoRemuxed)
                {
                    msg = $"Done! Video remuxed (-c:v copy, {last.RenderedSeconds:0.2}s) -> {Path.GetFileName(last.OutputPath)}";
                }
                else
                {
                    msg = $"Done! Rendered {last.RenderedSeconds:0.2}s -> {Path.GetFileName(last.OutputPath)}";
                }
                ImGui.TextColored(col, msg);

                if (last.Succeeded && last.Loudness is LoudnessMeasurement lm)
                {
                    ImGui.TextDisabled($"Loudness: {lm.MeasuredLufs:0.1} LUFS -> {lm.AppliedGainDb:+0.1;-0.1;0.0} dB -> Final {lm.FinalLufs:0.1} LUFS ({lm.FinalTruePeakDb:0.1} dBTP)");
                }
            }

            string startLabel = isStemMode ? "Export Stems Offline" : (_remuxIntoSourceVideo ? "Render & Remux Video" : "Start Offline Render");
            if (ImGui.Button(startLabel, new Vector2(195f, 0f)))
            {
                LufsNormalizationOptions lufsOpts = LufsNormalizationOptions.FromPreset(
                    _lufsPreset, _customLufsTarget, _customTruePeakCeiling);

                controller.StartOfflineRender(
                    targetDiskWriterNodeId: isAllDiskWriters ? 0 : _selectedTargetNodeId,
                    outputPath: _outputPath,
                    format: _format,
                    bitrateKbps: _bitrateKbps,
                    durationMode: _durationModeIdx == 0 ? OfflineDurationMode.AutoUntilFilesEndPlusTail : OfflineDurationMode.FixedDuration,
                    fixedDurationSeconds: _fixedDurationSec,
                    tailSeconds: _remuxIntoSourceVideo ? 0.0 : _tailSec,
                    appendTimestamp: _appendTimestamp,
                    lufsNormalization: lufsOpts,
                    remuxIntoSourceVideo: _remuxIntoSourceVideo,
                    renderMultiTrackStems: isStemMode,
                    stemOutputDirectory: isStemMode ? _stemOutputDir : null,
                    stemSessionPrefix: isStemMode ? _stemPrefix : null);
            }

            ImGui.SameLine();
            if (ImGui.Button("Close", new Vector2(100f, 0f)))
            {
                ImGui.CloseCurrentPopup();
            }
        }

        ImGui.EndPopup();
    }

    private void SyncDefaultsFromTarget(AppController controller, int nodeId)
    {
        PatchNode? node = controller.Engine.Graph.FindNode(nodeId);
        if (node?.Module is DiskWriterModule dw)
        {
            _outputPath = dw.OutputPath;
            _format = dw.Format;
            _bitrateKbps = dw.BitrateKbps;
            _appendTimestamp = dw.AppendTimestamp;
        }
        else if (node?.Module is StemWriterModule sw)
        {
            _stemOutputDir = sw.OutputDirectory;
            _stemPrefix = sw.SessionPrefix;
            _format = sw.Format;
            _bitrateKbps = sw.BitrateKbps;
            _appendTimestamp = sw.AppendTimestamp;
        }
    }

    private static string FormatNodeOption(PatchNode node)
    {
        string baseName = string.IsNullOrWhiteSpace(node.CustomLabel)
            ? node.Module.DisplayName
            : node.CustomLabel;
        return $"{baseName} (#{node.Id})";
    }
}
