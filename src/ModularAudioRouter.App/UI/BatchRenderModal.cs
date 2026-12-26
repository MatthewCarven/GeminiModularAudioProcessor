using System.Numerics;
using Hexa.NET.ImGui;
using ModularAudioRouter.App.Platform;
using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;
using ModularAudioRouter.Core.Media;

namespace ModularAudioRouter.App.UI;

public sealed class BatchRenderModal
{
    private string _inputFolder = Environment.GetFolderPath(Environment.SpecialFolder.MyMusic);
    private string _outputFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), "ModularBatchOut");
    private OutputAudioFormat _format = OutputAudioFormat.Flac;
    private int _bitrateKbps = 320;
    private float _tailSec = 3f;
    private bool _includeSubdirs;
    private bool _remuxVideoFiles = true;
    private LufsTargetPreset _lufsPreset = LufsTargetPreset.Off;
    private float _customLufsTarget = -14.0f;
    private float _customTruePeakCeiling = -1.0f;

    public void Render(AppController controller)
    {
        if (controller.OpenBatchRenderRequested)
        {
            controller.OpenBatchRenderRequested = false;
            ImGui.OpenPopup("Batch Folder Offline Render");
        }

        bool open = true;
        if (!ImGui.BeginPopupModal("Batch Folder Offline Render", ref open, ImGuiWindowFlags.AlwaysAutoResize))
        {
            return;
        }

        ImGui.TextUnformatted("Process every audio/video file in a folder through your current patch.");
        ImGui.TextDisabled("Requires a File Reader -> ... -> Disk Writer path in the active patch.");
        ImGui.Separator();

        bool busy = controller.IsBatchRendering;
        ImGui.BeginDisabled(busy);

        ImGui.SetNextItemWidth(340f);
        ImGui.InputText("##batch_in", ref _inputFolder, 1024);
        ImGui.SameLine();
        if (ImGui.Button("Input Folder..."))
        {
            NativeFileDialog.OpenFolderAsync(folder =>
            {
                if (!string.IsNullOrWhiteSpace(folder))
                {
                    controller.EnqueueMainThreadAction(() => _inputFolder = folder);
                }
            }, _inputFolder);
        }

        ImGui.SetNextItemWidth(340f);
        ImGui.InputText("##batch_out", ref _outputFolder, 1024);
        ImGui.SameLine();
        if (ImGui.Button("Output Folder..."))
        {
            NativeFileDialog.OpenFolderAsync(folder =>
            {
                if (!string.IsNullOrWhiteSpace(folder))
                {
                    controller.EnqueueMainThreadAction(() => _outputFolder = folder);
                }
            }, _outputFolder);
        }

        ImGui.Checkbox("Include Subfolders (preserves folder structure)", ref _includeSubdirs);

        IReadOnlyList<string> detected = BatchFolderRenderer.DiscoverMediaFiles(_inputFolder, _includeSubdirs);
        int videoCount = detected.Count(FfmpegVideoRemuxer.IsVideoContainerPath);
        int audioCount = detected.Count - videoCount;
        ImGui.TextDisabled($"Detected {detected.Count} media file(s) ({videoCount} video, {audioCount} audio)");

        ImGui.Checkbox("Remux Video Files Losslessly (-c:v copy into original container)", ref _remuxVideoFiles);
        if (_remuxVideoFiles && videoCount > 0)
        {
            ImGui.TextDisabled("  Video files keep exact video stream & duration; audio-only files use Output Format.");
        }

        ImGui.SetNextItemWidth(300f);
        if (ImGui.BeginCombo("Audio Output Format", OutputAudioFormatInfo.GetDisplayName(_format)))
        {
            foreach (OutputAudioFormat fmt in OutputAudioFormatInfo.AllFormats)
            {
                if (ImGui.Selectable(OutputAudioFormatInfo.GetDisplayName(fmt), fmt == _format))
                {
                    _format = fmt;
                    _bitrateKbps = OutputAudioFormatInfo.GetDefaultBitrateKbps(fmt);
                }
            }
            ImGui.EndCombo();
        }

        if (OutputAudioFormatInfo.UsesBitrate(_format) || (_remuxVideoFiles && videoCount > 0))
        {
            int[] rates = [128, 192, 256, 320];
            ImGui.SetNextItemWidth(300f);
            if (ImGui.BeginCombo("Bitrate", $"{_bitrateKbps} kbps"))
            {
                foreach (int r in rates)
                {
                    if (ImGui.Selectable($"{r} kbps", _bitrateKbps == r)) _bitrateKbps = r;
                }
                ImGui.EndCombo();
            }
        }

        ImGui.SetNextItemWidth(300f);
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
            ImGui.SetNextItemWidth(145f);
            ImGui.SliderFloat("Target LUFS", ref _customLufsTarget, -28f, -6f, "%.1f LUFS");
            ImGui.SameLine();
            ImGui.SetNextItemWidth(145f);
            ImGui.SliderFloat("Ceiling", ref _customTruePeakCeiling, -3.0f, -0.1f, "%.1f dBTP");
        }

        ImGui.SetNextItemWidth(300f);
        ImGui.SliderFloat("Audio FX Tail (sec)", ref _tailSec, 0f, 15f, "%.1f s");

        ImGui.EndDisabled();
        ImGui.Separator();

        if (busy)
        {
            BatchFolderRenderProgress p = controller.BatchProgress;
            ImGui.ProgressBar(p.OverallFraction, new Vector2(440f, 0f), $"{p.CompletedFiles}/{p.TotalFiles}: {p.CurrentFileName}");
            if (ImGui.Button("Cancel Batch", new Vector2(140f, 0f)))
            {
                controller.CancelBatchRender();
            }
        }
        else
        {
            if (controller.LastBatchResult is BatchFolderRenderResult res)
            {
                Vector4 col = res.FailedCount == 0 && !res.Cancelled
                    ? new Vector4(0.4f, 0.95f, 0.5f, 1f)
                    : new Vector4(1f, 0.65f, 0.35f, 1f);
                string remuxTxt = res.VideoRemuxedCount > 0 ? $" | {res.VideoRemuxedCount} video remuxed" : "";
                ImGui.TextColored(col, $"Batch Result: {res.SucceededCount}/{res.TotalFiles} succeeded{remuxTxt}, {res.FailedCount} failed{(res.Cancelled ? " (Cancelled)" : "")}");
                for (int i = 0; i < Math.Min(4, res.Errors.Count); i++)
                {
                    ImGui.TextColored(new Vector4(1f, 0.45f, 0.45f, 1f), res.Errors[i]);
                }
            }

            if (ImGui.Button("Start Batch Render", new Vector2(180f, 0f)))
            {
                LufsNormalizationOptions lufsOpts = LufsNormalizationOptions.FromPreset(
                    _lufsPreset, _customLufsTarget, _customTruePeakCeiling);
                controller.StartBatchFolderRender(
                    _inputFolder,
                    _outputFolder,
                    _format,
                    _bitrateKbps,
                    _tailSec,
                    _includeSubdirs,
                    _remuxVideoFiles,
                    lufsOpts);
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
