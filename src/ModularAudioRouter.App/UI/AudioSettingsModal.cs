using System.Numerics;
using Hexa.NET.ImGui;
using ModularAudioRouter.Audio.Windows;
using ModularAudioRouter.Core.Media;

namespace ModularAudioRouter.App.UI;

public sealed class AudioSettingsModal
{
    private static readonly string[] s_modeLabels =
    [
        "Shared Mode (Multi-App Friendly)",
        "Low-Latency Shared (IAudioClient3 ~3–5 ms)",
        "WASAPI Exclusive (Direct Hardware Sub-10 ms)",
    ];

    private int _latencyMs = 30;
    private WasapiAudioMode _audioMode = WasapiAudioMode.Shared;
    private bool _useRawMode;
    private string _ffmpegCustomPath = string.Empty;
    private string _ffmpegStatus = string.Empty;
    private bool _ffmpegOk;

    public void Render(AppController controller)
    {
        if (controller.OpenAudioSettingsRequested)
        {
            controller.OpenAudioSettingsRequested = false;
            _latencyMs = controller.OutputDriver.LatencyMs;
            _audioMode = controller.OutputDriver.RequestedMode;
            _useRawMode = controller.OutputDriver.UseRawMode;
            _ffmpegCustomPath = FfmpegLocator.CustomPath ?? string.Empty;
            ValidateFfmpeg();
            ImGui.OpenPopup("Audio & Patchbay Settings");
        }

        bool open = true;
        if (!ImGui.BeginPopupModal("Audio & Patchbay Settings", ref open, ImGuiWindowFlags.AlwaysAutoResize))
        {
            return;
        }

        ImGui.TextUnformatted("Windows WASAPI Audio Engine & Low-Latency Transport");
        ImGui.Separator();

        IReadOnlyList<AudioDeviceInfo> devices = controller.RenderDevices;
        string currentName = controller.OutputDriver.ActiveDeviceName;
        ImGui.SetNextItemWidth(340f);
        if (ImGui.BeginCombo("Output Device", currentName))
        {
            if (ImGui.Selectable("(System Default)", controller.OutputDriver.ActiveDeviceId is null))
            {
                controller.ApplyAudioSettings(null, _latencyMs, _audioMode, _useRawMode, controller.Engine.SampleRate, controller.Engine.BlockSize);
            }
            foreach (AudioDeviceInfo dev in devices)
            {
                string label = dev.IsDefault ? $"{dev.FriendlyName} [Default]" : dev.FriendlyName;
                if (ImGui.Selectable(label, controller.OutputDriver.ActiveDeviceId == dev.Id))
                {
                    controller.ApplyAudioSettings(dev.Id, _latencyMs, _audioMode, _useRawMode, controller.Engine.SampleRate, controller.Engine.BlockSize);
                }
            }
            ImGui.EndCombo();
        }

        ImGui.SameLine();
        if (ImGui.Button("Refresh"))
        {
            controller.RefreshAudioDevices();
        }

        // WASAPI Transport Mode (Shared / IAudioClient3 Low-Latency Shared / Direct Exclusive)
        int modeIdx = (int)_audioMode;
        ImGui.SetNextItemWidth(340f);
        if (ImGui.Combo("Transport Mode", ref modeIdx, s_modeLabels, s_modeLabels.Length))
        {
            _audioMode = (WasapiAudioMode)modeIdx;
            if (_audioMode == WasapiAudioMode.Exclusive && _latencyMs > 10) _latencyMs = 5;
            else if (_audioMode == WasapiAudioMode.LowLatencyShared && _latencyMs > 15) _latencyMs = 10;
            controller.ApplyAudioSettings(controller.OutputDriver.ActiveDeviceId, _latencyMs, _audioMode, _useRawMode, controller.Engine.SampleRate, controller.Engine.BlockSize);
        }

        if (ImGui.Checkbox("Raw Mode (Bypass Windows APO Effects / Enhancements)", ref _useRawMode))
        {
            controller.ApplyAudioSettings(controller.OutputDriver.ActiveDeviceId, _latencyMs, _audioMode, _useRawMode, controller.Engine.SampleRate, controller.Engine.BlockSize);
        }

        // Quick Low-Latency Performance Presets for Live Guitar & Vocals
        ImGui.TextDisabled("Quick Latency Presets:");
        ImGui.SameLine();
        if (ImGui.SmallButton("Ultra-Low Live (5ms/64f)"))
        {
            _audioMode = WasapiAudioMode.Exclusive;
            _latencyMs = 5;
            controller.ApplyAudioSettings(controller.OutputDriver.ActiveDeviceId, 5, WasapiAudioMode.Exclusive, _useRawMode, controller.Engine.SampleRate, 64);
        }
        ImGui.SameLine();
        if (ImGui.SmallButton("Low-Lat Shared (10ms/128f)"))
        {
            _audioMode = WasapiAudioMode.LowLatencyShared;
            _latencyMs = 10;
            controller.ApplyAudioSettings(controller.OutputDriver.ActiveDeviceId, 10, WasapiAudioMode.LowLatencyShared, _useRawMode, controller.Engine.SampleRate, 128);
        }
        ImGui.SameLine();
        if (ImGui.SmallButton("Balanced (25ms/256f)"))
        {
            _audioMode = WasapiAudioMode.Shared;
            _latencyMs = 25;
            controller.ApplyAudioSettings(controller.OutputDriver.ActiveDeviceId, 25, WasapiAudioMode.Shared, _useRawMode, controller.Engine.SampleRate, 256);
        }

        ImGui.SetNextItemWidth(240f);
        ImGui.SliderInt("Target Latency (ms)", ref _latencyMs, 3, 120);
        ImGui.SameLine();
        if (ImGui.Button("Apply Latency"))
        {
            controller.ApplyAudioSettings(controller.OutputDriver.ActiveDeviceId, _latencyMs, _audioMode, _useRawMode, controller.Engine.SampleRate, controller.Engine.BlockSize);
        }

        int[] sampleRates = [44100, 48000, 96000];
        ImGui.SetNextItemWidth(240f);
        if (ImGui.BeginCombo("Engine Sample Rate", $"{controller.Engine.SampleRate} Hz"))
        {
            foreach (int sr in sampleRates)
            {
                if (ImGui.Selectable($"{sr} Hz", controller.Engine.SampleRate == sr))
                {
                    controller.ApplyAudioSettings(controller.OutputDriver.ActiveDeviceId, _latencyMs, _audioMode, _useRawMode, sr, controller.Engine.BlockSize);
                }
            }
            ImGui.EndCombo();
        }

        int[] blockSizes = [64, 128, 256, 512];
        ImGui.SetNextItemWidth(240f);
        if (ImGui.BeginCombo("DSP Block Size", $"{controller.Engine.BlockSize} frames (~{controller.Engine.BlockSize * 1000.0 / controller.Engine.SampleRate:0.1} ms)"))
        {
            foreach (int bs in blockSizes)
            {
                if (ImGui.Selectable($"{bs} frames (~{bs * 1000.0 / controller.Engine.SampleRate:0.1} ms)", controller.Engine.BlockSize == bs))
                {
                    controller.ApplyAudioSettings(controller.OutputDriver.ActiveDeviceId, _latencyMs, _audioMode, _useRawMode, controller.Engine.SampleRate, bs);
                }
            }
            ImGui.EndCombo();
        }

        // Live active transport & estimated round-trip readout
        double dspBlockMs = controller.Engine.BlockSize * 1000.0 / controller.Engine.SampleRate;
        double outLatMs = controller.OutputDriver.ActualLatencyMs;
        double inLatMs = controller.InputManager.HasActiveCapture ? controller.InputManager.MaxActiveCaptureLatencyMs : outLatMs;
        double estRoundTripMs = outLatMs + inLatMs + dspBlockMs;
        Vector4 statusColor = controller.OutputDriver.IsExclusiveActive
            ? new Vector4(0.35f, 0.95f, 0.55f, 1f)
            : controller.OutputDriver.IsLowLatencyActive
                ? new Vector4(0.40f, 0.85f, 1.0f, 1f)
                : new Vector4(0.85f, 0.88f, 0.95f, 1f);
        ImGui.TextColored(statusColor, $"Active: {controller.OutputDriver.ModeStatusSummary} | Est. Round-Trip: ~{estRoundTripMs:0.1} ms");
        if (!string.IsNullOrEmpty(controller.OutputDriver.LastError))
        {
            ImGui.TextColored(new Vector4(1f, 0.72f, 0.35f, 1f), controller.OutputDriver.LastError);
        }

        ImGui.Spacing();
        ImGui.TextUnformatted("FFmpeg Executable (Audio Decoding & Encoding)");
        ImGui.Separator();

        ImGui.SetNextItemWidth(280f);
        ImGui.InputText("Custom Path (blank=PATH)", ref _ffmpegCustomPath, 512);
        ImGui.SameLine();
        if (ImGui.Button("Check"))
        {
            FfmpegLocator.CustomPath = _ffmpegCustomPath;
            ValidateFfmpeg();
        }

        ImGui.TextColored(
            _ffmpegOk ? new Vector4(0.4f, 0.95f, 0.5f, 1f) : new Vector4(1f, 0.4f, 0.4f, 1f),
            _ffmpegStatus);

        ImGui.Spacing();
        ImGui.TextUnformatted("ImPatch Cable & Canvas Settings (Default ImPatch Theme)");
        ImGui.Separator();

        bool sag = controller.CableSagEnabled;
        if (ImGui.Checkbox("Hanging Cable Sag", ref sag)) controller.CableSagEnabled = sag;

        if (controller.CableSagEnabled)
        {
            float slack = controller.CableSlackFraction;
            ImGui.SetNextItemWidth(240f);
            if (ImGui.SliderFloat("Cable Slack Ratio", ref slack, 0.01f, 0.25f, "%.2f"))
            {
                controller.CableSlackFraction = slack;
            }

            bool swing = controller.CableSwingEnabled;
            if (ImGui.Checkbox("Swinging Rope Physics", ref swing)) controller.CableSwingEnabled = swing;
        }

        bool mini = controller.ShowMiniMap;
        if (ImGui.Checkbox("Show Canvas MiniMap", ref mini)) controller.ShowMiniMap = mini;

        bool signalCoded = controller.SignalCodedCablesEnabled;
        if (ImGui.Checkbox("Signal-Coded Cable & Pin Colors (Audio / CV / Feedback)", ref signalCoded))
        {
            controller.SignalCodedCablesEnabled = signalCoded;
        }

        bool glow = controller.CableActivityGlowEnabled;
        if (ImGui.Checkbox("Live Signal Activity Cable Glow", ref glow))
        {
            controller.CableActivityGlowEnabled = glow;
        }

        ImGui.Spacing();
        IReadOnlyList<Core.Engine.MidiCcBinding> midiBindings = controller.MidiLearnMap.GetBindingsSnapshot();
        ImGui.TextUnformatted($"Persisted Global MIDI CC Bindings ({midiBindings.Count})");
        ImGui.Separator();

        if (midiBindings.Count == 0)
        {
            ImGui.TextDisabled("Right-click any module slider -> MIDI Learn. Bindings save inside .patch.json.");
        }
        else
        {
            if (ImGui.BeginChild("##midi_cc_list", new Vector2(440f, MathF.Min(130f, 26f * midiBindings.Count + 8f)), ImGuiChildFlags.Borders))
            {
                for (int i = 0; i < midiBindings.Count; i++)
                {
                    Core.Engine.MidiCcBinding b = midiBindings[i];
                    Core.Engine.PatchNode? node = controller.Engine.Graph.FindNode(b.NodeId);
                    string targetDesc = node is not null && (uint)b.ParamIndex < (uint)node.Module.Parameters.Count
                        ? $"{node.CustomLabel ?? node.Module.DisplayName}: {node.Module.Parameters[b.ParamIndex].Name}"
                        : $"Node #{b.NodeId} Param #{b.ParamIndex}";

                    ImGui.PushID(i);
                    if (ImGui.SmallButton("x"))
                    {
                        controller.MidiLearnMap.UnbindParameter(b.NodeId, b.ParamIndex);
                        controller.CommitUndoSnapshot();
                    }
                    ImGui.SameLine(0f, 6f);
                    ImGui.TextUnformatted($"CC #{b.CcNumber,-3} -> {targetDesc}");
                    ImGui.PopID();
                }
            }
            ImGui.EndChild();

            if (ImGui.SmallButton("Clear All MIDI CC Bindings"))
            {
                controller.MidiLearnMap.ClearAll();
                controller.CommitUndoSnapshot();
                controller.SetStatus("Cleared all global MIDI CC bindings.");
            }
        }

        ImGui.Separator();
        if (ImGui.Button("Close", new Vector2(120f, 0f)))
        {
            ImGui.CloseCurrentPopup();
        }

        ImGui.EndPopup();
    }

    private void ValidateFfmpeg()
    {
        _ffmpegOk = FfmpegLocator.TryValidate(out string versionLine, out string? error);
        _ffmpegStatus = _ffmpegOk
            ? (versionLine.Length > 68 ? versionLine[..68] + "..." : versionLine)
            : $"Not found: {error}";
    }
}
