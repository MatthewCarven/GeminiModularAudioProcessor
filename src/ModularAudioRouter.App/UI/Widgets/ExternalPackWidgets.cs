using System.Numerics;
using Hexa.NET.ImGui;
using ModularAudioRouter.Core.Modules;
using ModularAudioRouter.Core.Plugins;

namespace ModularAudioRouter.App.UI.Widgets;

public static class ExternalPackWidgets
{
    private static readonly string[] s_noteNames = ["C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B"];

    public static void DrawMidiOutActivityBar(MidiOutModule mod, float width)
    {
        const float h = 28f;
        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, h));
        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        Vector2 max = origin + new Vector2(width, h);

        bool connected = mod.MidiDeviceIndex >= 0;
        float pulse = Math.Clamp(mod.ActivityPulse, 0f, 1f);

        dl.AddRectFilled(origin, max, PatchTheme.ScopeBg, 3f);

        // Glowing TX LED
        Vector2 ledCenter = new(origin.X + 12f, origin.Y + h * 0.5f);
        uint ledCol = connected
            ? PatchTheme.Rgba((byte)(58 + pulse * 165), (byte)(145 + pulse * 105), (byte)(85 + pulse * 95))
            : PatchTheme.Rgba((byte)(70 + pulse * 140), (byte)(76 + pulse * 100), (byte)(88 + pulse * 80));
        dl.AddCircleFilled(ledCenter, 5f, ledCol);
        dl.AddCircle(ledCenter, 5f, PatchTheme.MeterBorder);

        int note = mod.LastSentNote;
        string noteText = note >= 0 ? FormatMidiNote(note) : "--";
        int ccNum = mod.LastSentCcNum;
        string ccText = ccNum >= 0 ? $"CC{ccNum}:{mod.LastSentCcVal}" : "CC --";
        string txt = $"TX {mod.MessagesSentCount} | {noteText} | {ccText}";
        dl.AddText(new Vector2(origin.X + 24f, origin.Y + 6f), 0xFFE6ECF8, txt);

        uint borderCol = pulse > 0.25f ? PatchTheme.ScopeAudioTrace : PatchTheme.MeterBorder;
        dl.AddRect(origin, max, borderCol, 3f);
    }

    public static void DrawOscStatusAndMeters(OscBridgeModule mod, float width)
    {
        const float h = 58f;
        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, h));
        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        Vector2 max = origin + new Vector2(width, h);

        bool running = mod.IsNetworkRunning;
        float rxPulse = Math.Clamp(mod.RxPulse, 0f, 1f);
        float txPulse = Math.Clamp(mod.TxPulse, 0f, 1f);

        dl.AddRectFilled(origin, max, PatchTheme.ScopeBg, 3f);

        // Top status row: RX / TX LEDs + packet counts
        uint rxCol = PatchTheme.Rgba((byte)(48 + rxPulse * 95), (byte)(150 + rxPulse * 100), (byte)(210 + rxPulse * 40));
        uint txCol = PatchTheme.Rgba((byte)(190 + txPulse * 62), (byte)(130 + txPulse * 95), (byte)(45 + txPulse * 45));
        dl.AddCircleFilled(new Vector2(origin.X + 10f, origin.Y + 10f), 4f, running ? rxCol : PatchTheme.Rgba(75, 80, 92));
        dl.AddText(new Vector2(origin.X + 18f, origin.Y + 3f), 0xFFDCE8F8, $"RX {mod.RxPacketCount}");

        dl.AddCircleFilled(new Vector2(origin.X + 94f, origin.Y + 10f), 4f, running ? txCol : PatchTheme.Rgba(75, 80, 92));
        dl.AddText(new Vector2(origin.X + 102f, origin.Y + 3f), 0xFFF2DFC4, $"TX {mod.TxPacketCount}");

        string portTag = running ? $":{mod.BoundListenPort}" : "OFF";
        dl.AddText(new Vector2(max.X - 46f, origin.Y + 3f), running ? PatchTheme.MeterGreen : 0xFF8890A0, portTag);

        // 4 live OSC-In CV bar gauges
        float barAreaTop = origin.Y + 21f;
        float barW = (width - 16f) / 4f;
        for (int c = 0; c < OscBridgeModule.ChannelCount; c++)
        {
            float bx0 = origin.X + 5f + c * (barW + 2f);
            float bx1 = bx0 + barW - 2f;
            float val = mod.GetLiveRxValue(c);
            float norm = Math.Clamp(val * 0.5f + 0.5f, 0f, 1f);
            dl.AddRectFilled(new Vector2(bx0, barAreaTop), new Vector2(bx1, barAreaTop + 14f), PatchTheme.MeterBg, 2f);
            float fillW = Math.Clamp(MathF.Abs(val), 0f, 1f) * (bx1 - bx0 - 2f);
            if (fillW > 1f)
            {
                dl.AddRectFilled(
                    new Vector2(bx0 + 1f, barAreaTop + 2f),
                    new Vector2(bx0 + 1f + fillW, barAreaTop + 12f),
                    val >= 0f ? PatchTheme.ScopeAudioTrace : PatchTheme.ScopeCvTrace,
                    1.5f);
            }
            dl.AddRect(new Vector2(bx0, barAreaTop), new Vector2(bx1, barAreaTop + 14f), PatchTheme.MeterBorder, 2f);
            _ = norm;
        }

        // Last RX summary line
        string summary = mod.LastRxSummary;
        if (summary.Length > 34) summary = summary[..31] + "...";
        dl.AddText(new Vector2(origin.X + 6f, origin.Y + 39f), 0xFFA8B4C8, summary);

        dl.AddRect(origin, max, running ? PatchTheme.Rgba(72, 185, 228) : PatchTheme.MeterBorder, 3f);
    }

    public static void DrawClapHostBanner(ClapPluginHostModule mod, float width)
    {
        const float h = 38f;
        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, h));
        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        Vector2 max = origin + new Vector2(width, h);

        ClapPluginDescriptorInfo? desc = mod.LoadedDescriptor;
        bool loaded = desc is not null;
        dl.AddRectFilled(origin, max, PatchTheme.ScopeBg, 3f);

        if (loaded && desc is not null)
        {
            string title = desc.Name.Length > 28 ? desc.Name[..25] + "..." : desc.Name;
            string sub = string.IsNullOrWhiteSpace(desc.Vendor)
                ? $"CLAP | {mod.PluginParameters.Count} params"
                : $"{desc.Vendor} | {mod.PluginParameters.Count} params";
            if (sub.Length > 36) sub = sub[..33] + "...";

            dl.AddRectFilled(new Vector2(origin.X + 4f, origin.Y + 5f), new Vector2(origin.X + 8f, max.Y - 5f), PatchTheme.MeterGreen, 1.5f);
            dl.AddText(new Vector2(origin.X + 14f, origin.Y + 4f), 0xFFF2F6FF, title);
            dl.AddText(new Vector2(origin.X + 14f, origin.Y + 20f), 0xFF98A8BE, sub);
        }
        else
        {
            dl.AddText(new Vector2(origin.X + 8f, origin.Y + 5f), 0xFFA0AAC0, "No .clap Plugin Loaded");
            dl.AddText(new Vector2(origin.X + 8f, origin.Y + 20f), 0xFF707B90, "Click Browse or Drop .clap File");
        }

        dl.AddRect(origin, max, loaded ? PatchTheme.Rgba(92, 214, 128) : PatchTheme.MeterBorder, 3f);
    }

    private static string FormatMidiNote(int note)
    {
        int n = Math.Clamp(note, 0, 127);
        int oct = (n / 12) - 1;
        return $"{s_noteNames[n % 12]}{oct}";
    }
}
