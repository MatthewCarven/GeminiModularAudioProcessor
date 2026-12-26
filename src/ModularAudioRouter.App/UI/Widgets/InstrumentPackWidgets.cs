using System.Numerics;
using Hexa.NET.ImGui;
using ModularAudioRouter.Core.Media;
using ModularAudioRouter.Core.Modules;

namespace ModularAudioRouter.App.UI.Widgets;

public static class InstrumentPackWidgets
{
    private static readonly float[] s_modeLevels = new float[ModalResonatorModule.ModeCount];
    private static readonly float[] s_wtPreview = new float[64];

    public static void DrawModalSpectrum(ModalResonatorModule mod, float width, float height = 48f)
    {
        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, height));
        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        Vector2 max = origin + new Vector2(width, height);

        dl.AddRectFilled(origin, max, PatchTheme.ScopeBg, 3f);

        mod.CopyLiveModeLevels(s_modeLevels);
        int count = ModalResonatorModule.ModeCount;
        float barW = (width - 10f) / count;
        float plotH = height - 8f;

        for (int m = 0; m < count; m++)
        {
            float lvl = Math.Clamp(s_modeLevels[m], 0f, 1f);
            float x0 = origin.X + 5f + m * barW + 1.5f;
            float x1 = origin.X + 5f + (m + 1) * barW - 1.5f;
            float yBot = max.Y - 4f;
            float yTop = yBot - MathF.Max(2f, lvl * plotH);

            float t = m / (float)(count - 1);
            uint col = PatchTheme.Rgba(
                (byte)(74 + t * 168),
                (byte)(206 - t * 44),
                (byte)(236 - t * 140));
            dl.AddRectFilled(new Vector2(x0, yTop), new Vector2(x1, yBot), col, 1.5f);
        }

        dl.AddRect(origin, max, PatchTheme.MeterBorder, 3f);
    }

    public static void DrawWavetable3DPreview(WavetableSynthModule mod, float width, float height = 58f)
    {
        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, height));
        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        Vector2 max = origin + new Vector2(width, height);

        dl.AddRectFilled(origin, max, PatchTheme.ScopeBg, 3f);

        int bankIdx = mod.LiveBankIndex;
        float activePos = mod.LivePosition;
        int n = s_wtPreview.Length;
        float stepX = (width - 12f) / (n - 1);

        // Draw 4 faint stacked background frames for a crisp 3D wavetable morph feel
        for (int slice = 0; slice < 4; slice++)
        {
            float slicePos = slice / 3f;
            WavetableSynthModule.SampleBankFrameForPreview(bankIdx, slicePos, s_wtPreview);
            float baseY = origin.Y + 14f + slice * 10f;
            uint dimCol = PatchTheme.Rgba(92, 132, 172, 70);
            for (int i = 1; i < n; i++)
            {
                float x0 = origin.X + 6f + (i - 1) * stepX;
                float x1 = origin.X + 6f + i * stepX;
                float y0 = Math.Clamp(baseY - s_wtPreview[i - 1] * 11f, origin.Y + 2f, max.Y - 2f);
                float y1 = Math.Clamp(baseY - s_wtPreview[i] * 11f, origin.Y + 2f, max.Y - 2f);
                dl.AddLine(new Vector2(x0, y0), new Vector2(x1, y1), dimCol, 1.0f);
            }
        }

        // Draw live morphed waveform prominently in front
        WavetableSynthModule.SampleBankFrameForPreview(bankIdx, activePos, s_wtPreview);
        float midY = origin.Y + height * 0.5f;
        for (int i = 1; i < n; i++)
        {
            float x0 = origin.X + 6f + (i - 1) * stepX;
            float x1 = origin.X + 6f + i * stepX;
            float y0 = Math.Clamp(midY - s_wtPreview[i - 1] * (height * 0.36f), origin.Y + 3f, max.Y - 3f);
            float y1 = Math.Clamp(midY - s_wtPreview[i] * (height * 0.36f), origin.Y + 3f, max.Y - 3f);
            dl.AddLine(new Vector2(x0, y0), new Vector2(x1, y1), PatchTheme.ScopeAudioTrace, 2.0f);
        }

        dl.AddRect(origin, max, PatchTheme.MeterBorder, 3f);
    }

    public static void DrawAcid303StepStrip(Acid303SynthModule mod, float width, out bool commitUndo)
    {
        commitUndo = false;
        const float stripH = 34f;
        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.InvisibleButton("##acid_steps", new Vector2(width, stripH));
        bool hovered = ImGui.IsItemHovered();

        float colW = width / Acid303SynthModule.StepCount;
        if (hovered)
        {
            int hit = Math.Clamp((int)((ImGui.GetMousePos().X - origin.X) / colW), 0, Acid303SynthModule.StepCount - 1);
            if (ImGui.IsMouseClicked(ImGuiMouseButton.Left))
            {
                if (ImGui.GetIO().KeyShift)
                {
                    mod.SetStepSlide(hit, !mod.GetStepSlide(hit));
                }
                else
                {
                    mod.SetStepGate(hit, !mod.GetStepGate(hit));
                }
                commitUndo = true;
            }
            else if (ImGui.IsMouseClicked(ImGuiMouseButton.Right))
            {
                mod.SetStepAccent(hit, !mod.GetStepAccent(hit));
                commitUndo = true;
            }

            ImGui.SetTooltip("Left-click: Gate | Right-click: Accent (Gold) | Shift+Click: Slide (Cyan)");
        }

        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        Vector2 max = origin + new Vector2(width, stripH);
        dl.AddRectFilled(origin, max, PatchTheme.ScopeBg, 3f);

        int curStep = mod.LiveCurrentStep;
        for (int s = 0; s < Acid303SynthModule.StepCount; s++)
        {
            float x0 = origin.X + s * colW + 1.5f;
            float x1 = origin.X + (s + 1) * colW - 1.5f;
            bool gate = mod.GetStepGate(s);
            bool acc = mod.GetStepAccent(s);
            bool slide = mod.GetStepSlide(s);
            bool playing = s == curStep;

            if (playing)
            {
                dl.AddRectFilled(new Vector2(x0 - 1f, origin.Y + 1f), new Vector2(x1 + 1f, max.Y - 1f), 0x4440E880, 2f);
            }

            uint gateCol = !gate
                ? PatchTheme.Rgba(40, 44, 52)
                : playing
                    ? PatchTheme.MeterGreen
                    : acc
                        ? PatchTheme.MeterYellow
                        : PatchTheme.Rgba(225, 130, 56);

            dl.AddRectFilled(new Vector2(x0, origin.Y + 4f), new Vector2(x1, origin.Y + 21f), gateCol, 2f);

            // Bottom indicator pill: Slide (cyan) or Accent dot
            if (slide)
            {
                dl.AddRectFilled(new Vector2(x0, origin.Y + 24f), new Vector2(x1, max.Y - 3f), PatchTheme.ScopeAudioTrace, 1.5f);
            }
            else if (acc && gate)
            {
                dl.AddRectFilled(new Vector2(x0 + 2f, origin.Y + 25f), new Vector2(x1 - 2f, max.Y - 4f), PatchTheme.MeterYellow, 1f);
            }
        }

        dl.AddRect(origin, max, PatchTheme.MeterBorder, 3f);
    }

    public static void DrawMidiPianoRoll(MidiFilePlayerModule mod, float width, float height = 54f)
    {
        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.InvisibleButton("##midi_roll", new Vector2(width, height));
        bool hovered = ImGui.IsItemHovered();

        MidiSongData song = mod.Song;
        double dur = Math.Max(0.1, song.DurationSeconds);

        if (hovered && ImGui.IsMouseDown(ImGuiMouseButton.Left))
        {
            float frac = Math.Clamp((ImGui.GetMousePos().X - origin.X) / MathF.Max(1f, width), 0f, 0.999f);
            mod.Seek(frac * dur);
        }
        if (hovered)
        {
            ImGui.SetTooltip("Click or drag to scrub MIDI playhead");
        }

        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        Vector2 max = origin + new Vector2(width, height);
        dl.AddRectFilled(origin, max, PatchTheme.ScopeBg, 3f);

        int trackFilter = mod.SelectedTrackIndex;
        MidiNoteEvent[] notes = song.Notes;
        int minN = 36, maxN = 84;
        for (int i = 0; i < notes.Length; i++)
        {
            if (trackFilter >= 0 && notes[i].TrackIndex != trackFilter) continue;
            if (notes[i].NoteNumber < minN) minN = notes[i].NoteNumber;
            if (notes[i].NoteNumber > maxN) maxN = notes[i].NoteNumber;
        }
        float pitchSpan = MathF.Max(12f, maxN - minN + 2);
        double posSec = mod.PositionSeconds;

        for (int i = 0; i < notes.Length; i++)
        {
            ref readonly MidiNoteEvent ev = ref notes[i];
            if (trackFilter >= 0 && ev.TrackIndex != trackFilter) continue;

            float x0 = origin.X + (float)(ev.StartSeconds / dur) * width;
            float x1 = MathF.Max(x0 + 2f, origin.X + (float)(ev.EndSeconds / dur) * width);
            float ny = 1f - (ev.NoteNumber - minN) / pitchSpan;
            float y = origin.Y + 3f + Math.Clamp(ny, 0f, 1f) * (height - 8f);
            bool active = posSec >= ev.StartSeconds && posSec < ev.EndSeconds;

            uint col = active ? PatchTheme.MeterGreen : PatchTheme.ScopeCvTrace;
            dl.AddRectFilled(new Vector2(x0, y), new Vector2(MathF.Min(x1, max.X - 1f), y + 3.2f), col, 1f);
        }

        // Playhead vertical cursor
        float px = origin.X + Math.Clamp((float)(posSec / dur), 0f, 1f) * width;
        dl.AddLine(new Vector2(px, origin.Y + 1f), new Vector2(px, max.Y - 1f), PatchTheme.MeterHold, 1.8f);
        dl.AddRect(origin, max, PatchTheme.MeterBorder, 3f);
    }

    public static void DrawSoundFontVoiceLeds(SoundFontPlayerModule mod, float width)
    {
        const float h = 16f;
        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, h));
        ImDrawListPtr dl = ImGui.GetWindowDrawList();

        int mask = mod.ActiveVoiceMask;
        dl.AddText(new Vector2(origin.X, origin.Y + 1f), 0xFFB8C0CE, "Voices:");
        float startX = origin.X + 54f;
        float step = MathF.Min(18f, (width - 54f) / SoundFontPlayerModule.VoiceCount);

        for (int v = 0; v < SoundFontPlayerModule.VoiceCount; v++)
        {
            bool on = (mask & (1 << v)) != 0;
            float cx = startX + v * step + 6f;
            float cy = origin.Y + h * 0.5f;
            dl.AddCircleFilled(new Vector2(cx, cy), 4.2f, on ? PatchTheme.MeterGreen : PatchTheme.ScopeGrid);
            dl.AddCircle(new Vector2(cx, cy), 4.2f, PatchTheme.MeterBorder);
        }
    }
}
