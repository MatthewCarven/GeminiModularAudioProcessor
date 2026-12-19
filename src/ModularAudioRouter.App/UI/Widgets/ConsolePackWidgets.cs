using System.Numerics;
using Hexa.NET.ImGui;
using ModularAudioRouter.Core.Modules;

namespace ModularAudioRouter.App.UI.Widgets;

/// <summary>
/// Custom ImGui DrawList visualizers for Milestone 12 DJ, Playlist &amp; Mixing Console Pack:
/// Clickable 96-bin Playlist Waveform Scrubber, Inline 8-Ch Studio Mixer LED Meter,
/// and Live Scene A <-> B Morph Strip.
/// </summary>
public static class ConsolePackWidgets
{
    public static void DrawClickableWaveform(PlaylistDeckModule deck, float width, float height = 46f)
    {
        Span<float> peaks = stackalloc float[PlaylistDeckModule.WaveformBins];
        deck.CopyWaveform(peaks);
        double duration = deck.DurationSeconds;
        double position = deck.PositionSeconds;
        float progress = duration > 0.05 ? Math.Clamp((float)(position / duration), 0f, 1f) : 0f;

        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.InvisibleButton("##playlist_wf", new Vector2(width, height));
        bool hovered = ImGui.IsItemHovered();
        bool active = ImGui.IsItemActive();

        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        Vector2 max = origin + new Vector2(width, height);
        dl.AddRectFilled(origin, max, PatchTheme.ScopeBg, 3f);

        float midY = origin.Y + height * 0.5f;
        float halfH = (height - 8f) * 0.5f;
        dl.AddLine(new Vector2(origin.X + 2f, midY), new Vector2(max.X - 2f, midY), PatchTheme.ScopeGrid, 1f);

        float padX = 3f;
        float innerW = MathF.Max(10f, width - padX * 2f);
        float binW = innerW / PlaylistDeckModule.WaveformBins;

        for (int i = 0; i < PlaylistDeckModule.WaveformBins; i++)
        {
            float normX = (i + 0.5f) / PlaylistDeckModule.WaveformBins;
            float amp = Math.Clamp(peaks[i], 0f, 1f);
            float barH = MathF.Max(1.5f, amp * halfH);
            float bx = origin.X + padX + i * binW;
            uint col = normX <= progress ? PatchTheme.ScopeAudioTrace : 0xFF5A6578;
            dl.AddRectFilled(
                new Vector2(bx, midY - barH),
                new Vector2(bx + MathF.Max(1.4f, binW - 0.8f), midY + barH),
                col);
        }

        if (deck.TrackCount == 0)
        {
            dl.AddText(new Vector2(origin.X + 8f, midY - 7f), 0xFF8C96A8, "Add Folder / Files or Drop Songs");
        }
        else if (!deck.WaveformReady)
        {
            dl.AddText(new Vector2(origin.X + 8f, origin.Y + 3f), 0xFF9AA4B6, "Scanning waveform...");
        }

        // Playhead line
        if (duration > 0.05)
        {
            float px = origin.X + padX + progress * innerW;
            dl.AddLine(new Vector2(px, origin.Y + 2f), new Vector2(px, max.Y - 2f), PatchTheme.MeterHold, 1.8f);
        }

        // Interactive click/drag scrub with hover time indicator
        if (hovered && duration > 0.05)
        {
            float mouseX = ImGui.GetIO().MousePos.X;
            float hoverFrac = Math.Clamp((mouseX - (origin.X + padX)) / innerW, 0f, 1f);
            float hx = origin.X + padX + hoverFrac * innerW;
            dl.AddLine(new Vector2(hx, origin.Y + 2f), new Vector2(hx, max.Y - 2f), 0x99FFFFFF, 1f);

            double hoverSec = hoverFrac * duration;
            int m = (int)hoverSec / 60;
            int s = (int)hoverSec % 60;
            ImGui.SetTooltip($"Seek to {m:00}:{s:00}");

            if (ImGui.IsMouseClicked(ImGuiMouseButton.Left) || (active && ImGui.IsMouseDragging(ImGuiMouseButton.Left)))
            {
                deck.Seek(hoverSec);
            }
        }

        dl.AddRect(origin, max, deck.IsPlaying ? PatchTheme.ScopeAudioTrace : PatchTheme.MeterBorder, 3f);
    }

    public static void DrawInlineChannelMeter(float peak, float width, float height = 14f)
    {
        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, height));

        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        Vector2 max = origin + new Vector2(width, height);
        dl.AddRectFilled(origin, max, PatchTheme.MeterBg, 2f);

        float norm = Math.Clamp(peak, 0f, 1f);
        if (norm > 0.005f)
        {
            uint col = peak > 0.95f ? PatchTheme.MeterRed
                : peak > 0.72f ? PatchTheme.ScopeCvTrace
                : PatchTheme.MeterGreen;
            dl.AddRectFilled(
                new Vector2(origin.X + 1f, origin.Y + 2f),
                new Vector2(origin.X + 1f + norm * (width - 2f), max.Y - 2f),
                col, 1.5f);
        }

        dl.AddRect(origin, max, PatchTheme.MeterBorder, 2f);
    }

    public static void DrawSceneMorphBar(SceneMorphModule morph, float width, float height = 16f)
    {
        float pos = Math.Clamp(morph.LiveMorphPos, 0f, 1f);
        int sceneA = Math.Clamp((int)MathF.Round(morph.GetParameter(SceneMorphModule.ParamSceneA)), 0, SceneMorphModule.SceneCount - 1);
        int sceneB = Math.Clamp((int)MathF.Round(morph.GetParameter(SceneMorphModule.ParamSceneB)), 0, SceneMorphModule.SceneCount - 1);

        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, height));

        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        Vector2 max = origin + new Vector2(width, height);
        dl.AddRectFilled(origin, max, PatchTheme.MeterBg, 3f);

        if (pos > 0.005f)
        {
            uint fillCol = morph.IsRecallMorphing ? PatchTheme.ScopeCvTrace : PatchTheme.ScopeAudioTrace;
            dl.AddRectFilled(
                new Vector2(origin.X + 1f, origin.Y + 2f),
                new Vector2(origin.X + 1f + pos * (width - 2f), max.Y - 2f),
                fillCol, 2f);
        }

        string label = morph.IsRecallMorphing
            ? $"Gliding -> Scene {SceneMorphModule.SceneLabels[Math.Clamp(morph.ActiveSceneIndex, 0, SceneMorphModule.SceneCount - 1)]} ({(int)(pos * 100)}%)"
            : $"A:{SceneMorphModule.SceneLabels[sceneA]}  <--- {(int)(pos * 100)}% --->  B:{SceneMorphModule.SceneLabels[sceneB]}";
        dl.AddText(new Vector2(origin.X + 6f, origin.Y + 1f), 0xFFF0F4FA, label);
        dl.AddRect(origin, max, morph.IsRecallMorphing ? PatchTheme.ScopeCvTrace : PatchTheme.MeterBorder, 3f);
    }
}
