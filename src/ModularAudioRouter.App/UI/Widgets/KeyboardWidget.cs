using System.Numerics;
using Hexa.NET.ImGui;
using ModularAudioRouter.Core.Modules;

namespace ModularAudioRouter.App.UI.Widgets;

public static class KeyboardWidget
{
    // Standard DAW 2-octave QWERTY mapping (Lower octave Z..M, Upper octave Q..I)
    private static readonly (ImGuiKey Key, int SemitoneOffset)[] QwertyMap =
    [
        // Lower octave (0..12)
        (ImGuiKey.Z, 0), (ImGuiKey.S, 1), (ImGuiKey.X, 2), (ImGuiKey.D, 3),
        (ImGuiKey.C, 4), (ImGuiKey.V, 5), (ImGuiKey.G, 6), (ImGuiKey.B, 7),
        (ImGuiKey.H, 8), (ImGuiKey.N, 9), (ImGuiKey.J, 10), (ImGuiKey.M, 11),
        (ImGuiKey.Comma, 12),
        // Upper octave (12..24)
        (ImGuiKey.Q, 12), (ImGuiKey.Key2, 13), (ImGuiKey.W, 14), (ImGuiKey.Key3, 15),
        (ImGuiKey.E, 16), (ImGuiKey.R, 17), (ImGuiKey.Key5, 18), (ImGuiKey.T, 19),
        (ImGuiKey.Key6, 20), (ImGuiKey.Y, 21), (ImGuiKey.Key7, 22), (ImGuiKey.U, 23),
        (ImGuiKey.I, 24),
    ];

    // Track per-module mouse & QWERTY active notes cleanly on UI thread
    private static readonly Dictionary<int, int> MouseHeldNoteByModule = [];
    private static readonly Dictionary<int, HashSet<int>> QwertyHeldByModule = [];

    /// <summary>
    /// Polls computer QWERTY keys for all armed KeyboardCvModules when no text box has focus.
    /// </summary>
    public static void PollQwertyKeyboard(AppController controller)
    {
        ImGuiIOPtr io = ImGui.GetIO();
        if (io.WantTextInput || io.KeyCtrl || io.KeyAlt)
        {
            return;
        }

        foreach (Core.Engine.PatchNode node in controller.Engine.Graph.Nodes)
        {
            if (node.Module is not KeyboardCvModule kbd) continue;

            if (!QwertyHeldByModule.TryGetValue(kbd.Id, out HashSet<int>? held))
            {
                held = [];
                QwertyHeldByModule[kbd.Id] = held;
            }

            if (kbd.GetParameter(KeyboardCvModule.ParamQwertyArmed) < 0.5f)
            {
                if (held.Count > 0)
                {
                    foreach (int m in held) kbd.NoteOff(m);
                    held.Clear();
                }
                continue;
            }

            int baseOct = Math.Clamp((int)MathF.Round(kbd.GetParameter(KeyboardCvModule.ParamOctave)), 1, 6);
            int baseMidi = (baseOct + 1) * 12; // Octave 4 -> MIDI 60 (C4)

            for (int i = 0; i < QwertyMap.Length; i++)
            {
                var (key, semi) = QwertyMap[i];
                int midi = baseMidi + semi;
                bool down = ImGui.IsKeyDown(key);

                if (down && !held.Contains(midi))
                {
                    held.Add(midi);
                    kbd.NoteOn(midi, 0.85f);
                }
                else if (!down && held.Contains(midi))
                {
                    held.Remove(midi);
                    kbd.NoteOff(midi);
                }
            }
        }
    }

    /// <summary>
    /// Renders an interactive 2-octave (25-key) on-screen piano supporting click and glissando drag.
    /// </summary>
    public static void DrawTwoOctavePiano(KeyboardCvModule kbd, float width, float height)
    {
        int baseOct = Math.Clamp((int)MathF.Round(kbd.GetParameter(KeyboardCvModule.ParamOctave)), 1, 6);
        int baseMidi = (baseOct + 1) * 12;

        // 15 white keys across 2 octaves + high C (C..C..C)
        ReadOnlySpan<int> whiteOffsets = [0, 2, 4, 5, 7, 9, 11, 12, 14, 16, 17, 19, 21, 23, 24];
        ReadOnlySpan<(int Semi, float Slot)> blackKeys =
        [
            (1, 0.65f), (3, 1.65f), (6, 3.65f), (8, 4.65f), (10, 5.65f),
            (13, 7.65f), (15, 8.65f), (18, 10.65f), (20, 11.65f), (22, 12.65f),
        ];

        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.InvisibleButton("##piano2oct", new Vector2(width, height));

        float whiteW = width / whiteOffsets.Length;
        float blackW = whiteW * 0.64f;
        float blackH = height * 0.60f;

        bool isActive = ImGui.IsItemActive();
        MouseHeldNoteByModule.TryGetValue(kbd.Id, out int prevMouseMidi);

        if (isActive && ImGui.IsMouseDown(ImGuiMouseButton.Left))
        {
            Vector2 m = ImGui.GetMousePos();
            int hitSemi = -1;
            for (int b = 0; b < blackKeys.Length; b++)
            {
                float bx0 = origin.X + blackKeys[b].Slot * whiteW;
                if (m.X >= bx0 && m.X <= bx0 + blackW && m.Y >= origin.Y && m.Y <= origin.Y + blackH)
                {
                    hitSemi = blackKeys[b].Semi;
                    break;
                }
            }

            if (hitSemi < 0)
            {
                int wIdx = Math.Clamp((int)((m.X - origin.X) / whiteW), 0, whiteOffsets.Length - 1);
                hitSemi = whiteOffsets[wIdx];
            }

            int hitMidi = baseMidi + hitSemi;
            if (hitMidi != prevMouseMidi)
            {
                if (prevMouseMidi > 0) kbd.NoteOff(prevMouseMidi);
                kbd.NoteOn(hitMidi, 0.90f);
                MouseHeldNoteByModule[kbd.Id] = hitMidi;
            }
        }
        else if (prevMouseMidi > 0)
        {
            kbd.NoteOff(prevMouseMidi);
            MouseHeldNoteByModule[kbd.Id] = 0;
        }

        ImDrawListPtr dl = ImGui.GetWindowDrawList();

        for (int i = 0; i < whiteOffsets.Length; i++)
        {
            int midi = baseMidi + whiteOffsets[i];
            bool held = kbd.IsNoteHeld(midi);
            float x0 = origin.X + i * whiteW;
            float x1 = x0 + whiteW - 1f;
            uint fill = held ? PatchTheme.MeterGreen : 0xFFE2E6EE;
            dl.AddRectFilled(new Vector2(x0, origin.Y), new Vector2(x1, origin.Y + height), fill, 2f);
            dl.AddRect(new Vector2(x0, origin.Y), new Vector2(x1, origin.Y + height), PatchTheme.MeterBg, 2f);
        }

        for (int b = 0; b < blackKeys.Length; b++)
        {
            int midi = baseMidi + blackKeys[b].Semi;
            bool held = kbd.IsNoteHeld(midi);
            float bx0 = origin.X + blackKeys[b].Slot * whiteW;
            float bx1 = bx0 + blackW;
            uint fill = held ? PatchTheme.ScopeCvTrace : 0xFF1A1C22;
            dl.AddRectFilled(new Vector2(bx0, origin.Y), new Vector2(bx1, origin.Y + blackH), fill, 2f);
            dl.AddRect(new Vector2(bx0, origin.Y), new Vector2(bx1, origin.Y + blackH), PatchTheme.MeterBg, 2f);
        }
    }
}
