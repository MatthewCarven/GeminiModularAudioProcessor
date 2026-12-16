using System.Numerics;
using Hexa.NET.ImGui;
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

        ImGui.SetNextItemWidth(380f);
        ImGui.InputText("Input Folder", ref _inputFolder, 1024);

        ImGui.SetNextItemWidth(380f);
        ImGui.InputText("Output Folder", ref _outputFolder, 1024);

        ImGui.Checkbox("Include Subfolders", ref _includeSubdirs);

        int detectedCount = BatchFolderRenderer.DiscoverMediaFiles(_inputFolder, _includeSubdirs).Count;
        ImGui.TextDisabled($"Detected media files in input folder: {detectedCount}");

        ImGui.SetNextItemWidth(260f);
        if (ImGui.BeginCombo("Output Format", OutputAudioFormatInfo.GetDisplayName(_format)))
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

        if (OutputAudioFormatInfo.UsesBitrate(_format))
        {
            int[] rates = [128, 192, 256, 320];
            ImGui.SetNextItemWidth(260f);
            if (ImGui.BeginCombo("Bitrate", $"{_bitrateKbps} kbps"))
            {
                foreach (int r in rates)
                {
                    if (ImGui.Selectable($"{r} kbps", _bitrateKbps == r)) _bitrateKbps = r;
                }
                ImGui.EndCombo();
            }
        }

        ImGui.SetNextItemWidth(260f);
        ImGui.SliderFloat("FX Tail (sec)", ref _tailSec, 0f, 15f, "%.1f s");

        ImGui.EndDisabled();
        ImGui.Separator();

        if (busy)
        {
            BatchFolderRenderProgress p = controller.BatchProgress;
            ImGui.ProgressBar(p.OverallFraction, new Vector2(400f, 0f), $"{p.CompletedFiles}/{p.TotalFiles}: {p.CurrentFileName}");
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
                ImGui.TextColored(col, $"Batch Result: {res.SucceededCount}/{res.TotalFiles} succeeded, {res.FailedCount} failed{(res.Cancelled ? " (Cancelled)" : "")}");
                for (int i = 0; i < Math.Min(4, res.Errors.Count); i++)
                {
                    ImGui.TextColored(new Vector4(1f, 0.45f, 0.45f, 1f), res.Errors[i]);
                }
            }

            if (ImGui.Button("Start Batch Render", new Vector2(180f, 0f)))
            {
                controller.StartBatchFolderRender(_inputFolder, _outputFolder, _format, _bitrateKbps, _tailSec, _includeSubdirs);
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
