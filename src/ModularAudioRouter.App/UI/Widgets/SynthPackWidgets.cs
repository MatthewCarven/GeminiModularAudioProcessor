using System.Numerics;
using Hexa.NET.ImGui;
using ModularAudioRouter.Core.Modules;

namespace ModularAudioRouter.App.UI.Widgets;

/// <summary>
/// Custom ImGui DrawList visualizers for Milestone 8 Physical Modeling &amp; Polyphonic Chord Synths:
/// 4-string vibrating Karplus-Strong harp display, 2-octave Chord Piano diagram, and live 2-Op FM waveform preview.
/// </summary>
public static class SynthPackWidgets
{
    private static readonly bool[] IsBlackKey = [false, true, false, true, false, false, true, false, true, false, true, false];

    public static void DrawPluckedStringsVisualizer(PluckedStringModule harp, float width, float height)
    {
        Span<float> levels = stackalloc float[PluckedStringModule.VoiceCount];
        harp.CopyVoiceLevels(levels);
        float pluckPos = Math.Clamp(harp.GetParameter(PluckedStringModule.ParamPluckPos), 0.05f, 0.50f);

        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, height));

        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        Vector2 max = origin + new Vector2(width, height);
        dl.AddRectFilled(origin, max, PatchTheme.ScopeBg, 3f);

        // Vertical pluck-position indicator line
        float px = origin.X + 6f + pluckPos * (width - 12f);
        dl.AddLine(new Vector2(px, origin.Y + 2f), new Vector2(px, max.Y - 2f), 0x553EA6FF, 1.5f);

        double timePhase = Environment.TickCount64 * 0.045;
        float rowH = (height - 8f) / PluckedStringModule.VoiceCount;

        for (int v = 0; v < PluckedStringModule.VoiceCount; v++)
        {
            float cy = origin.Y + 4f + (v + 0.5f) * rowH;
            float amp = Math.Clamp(levels[v], 0f, 1f);
            float maxDisp = Math.Min(rowH * 0.42f, 5.5f) * amp;

            uint col = amp > 0.03f ? PatchTheme.ScopeAudioTrace : 0xFF454B59;
            const int segs = 28;
            Vector2 prev = default;
            for (int s = 0; s <= segs; s++)
            {
                float u = (float)s / segs;
                float x = origin.X + 4f + u * (width - 8f);
                // Fundamental + 2nd harmonic standing-wave envelope pinned at both string ends
                float standing = MathF.Sin(MathF.PI * u) * MathF.Sin((float)(timePhase * (1.0 + v * 0.37) + u * 3.14f));
                float y = cy + standing * maxDisp;
                Vector2 pt = new(x, y);
                if (s > 0) dl.AddLine(prev, pt, col, amp > 0.05f ? 1.8f : 1.0f);
                prev = pt;
            }
        }

        dl.AddRect(origin, max, PatchTheme.MeterBorder, 3f);
    }

    public static void DrawChordPianoDiagram(ChordSynthModule chord, float width, float height)
    {
        int chordType = chord.LiveChordType;
        int inv = chord.LiveInversion;
        int rootMidi = (int)MathF.Round(chord.LiveRootMidi);
        int rootPc = ((rootMidi % 12) + 12) % 12;

        Span<int> semis = stackalloc int[ChordSynthModule.ChordNotes];
        ChordSynthModule.GetVoicedSemitones(chordType, inv, semis);

        // Map voiced notes into a 24-semitone (2-octave) display window anchored at C
        Span<bool> activeKeys = stackalloc bool[24];
        for (int n = 0; n < ChordSynthModule.ChordNotes; n++)
        {
            int rel = rootPc + semis[n];
            while (rel < 0) rel += 12;
            while (rel >= 24) rel -= 12;
            activeKeys[rel] = true;
        }

        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, height));

        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        Vector2 max = origin + new Vector2(width, height);
        dl.AddRectFilled(origin, max, PatchTheme.ScopeBg, 3f);

        const float headerH = 14f;
        float kTop = origin.Y + headerH;
        float kH = Math.Max(14f, height - headerH - 2f);
        float kW = width - 4f;

        // 14 white keys across 2 octaves
        float whiteW = kW / 14f;
        int whiteIdx = 0;
        for (int semi = 0; semi < 24; semi++)
        {
            if (IsBlackKey[semi % 12]) continue;
            float x0 = origin.X + 2f + whiteIdx * whiteW;
            float x1 = x0 + whiteW - 1f;
            uint fill = activeKeys[semi] ? PatchTheme.ScopeAudioTrace : 0xFFDCE2EC;
            dl.AddRectFilled(new Vector2(x0, kTop), new Vector2(x1, kTop + kH), fill, 1f);
            dl.AddRect(new Vector2(x0, kTop), new Vector2(x1, kTop + kH), 0xFF282C34, 1f);
            whiteIdx++;
        }

        // Black keys overlaid on top
        float blackW = whiteW * 0.64f;
        float blackH = kH * 0.60f;
        whiteIdx = 0;
        for (int semi = 0; semi < 24; semi++)
        {
            if (!IsBlackKey[semi % 12])
            {
                whiteIdx++;
                continue;
            }
            float cx = origin.X + 2f + whiteIdx * whiteW;
            float x0 = cx - blackW * 0.5f;
            float x1 = cx + blackW * 0.5f;
            uint fill = activeKeys[semi] ? PatchTheme.ScopeCvTrace : 0xFF1A1D24;
            dl.AddRectFilled(new Vector2(x0, kTop), new Vector2(x1, kTop + blackH), fill, 1f);
            dl.AddRect(new Vector2(x0, kTop), new Vector2(x1, kTop + blackH), 0xFF0E1014, 1f);
        }

        int oct = (int)Math.Floor(rootMidi / 12.0) - 1;
        string rootName = QuantizerModule.NoteNames[rootPc];
        string chordName = ChordSynthModule.ChordTypeNames[Math.Clamp(chordType, 0, ChordSynthModule.ChordTypeCount - 1)];
        dl.AddText(new Vector2(origin.X + 5f, origin.Y + 1f), 0xFFE6EAF2, $"{rootName}{oct} {chordName}");

        dl.AddRect(origin, max, PatchTheme.MeterBorder, 3f);
    }

    public static void DrawFmOperatorDiagram(FmVoiceModule fm, float width, float height)
    {
        float ratio = fm.GetParameter(FmVoiceModule.ParamModRatio);
        float baseIndex = fm.GetParameter(FmVoiceModule.ParamFmIndex);
        float fb = fm.GetParameter(FmVoiceModule.ParamFeedback);
        float liveIdxEnv = fm.LiveIndexEnv;
        float liveAmp = fm.LiveAmpEnv;

        // Show live animated modulation when ringing, or static preview of the dialed timbre when idle
        float previewIndex = liveAmp > 0.02f ? baseIndex * liveIdxEnv : baseIndex * 0.75f;

        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, height));

        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        Vector2 max = origin + new Vector2(width, height);
        dl.AddRectFilled(origin, max, PatchTheme.ScopeBg, 3f);

        float midY = origin.Y + height * 0.56f;
        float halfH = (height - 16f) * 0.44f;
        dl.AddLine(new Vector2(origin.X + 2f, midY), new Vector2(max.X - 2f, midY), PatchTheme.ScopeGrid, 1f);

        const int pts = 84;
        float prevMod = 0f;
        Vector2 prev = default;
        uint traceCol = liveAmp > 0.02f ? PatchTheme.ScopeAudioTrace : PatchTheme.ScopeCvTrace;

        for (int i = 0; i <= pts; i++)
        {
            float u = (float)i / pts;
            double t = u * 2.0; // Show 2 carrier cycles
            float mod = MathF.Sin((float)(t * ratio * 2.0 * Math.PI) + fb * prevMod);
            prevMod = 0.5f * (prevMod + mod);
            float y = MathF.Sin((float)(t * 2.0 * Math.PI) + previewIndex * mod);
            Vector2 pt = new(origin.X + 3f + u * (width - 6f), midY - y * halfH);
            if (i > 0) dl.AddLine(prev, pt, traceCol, 1.8f);
            prev = pt;
        }

        dl.AddText(new Vector2(origin.X + 5f, origin.Y + 2f), 0xFFB8C2D4, $"MOD {ratio:0.00}x -> CAR | Idx {previewIndex:0.0}");
        dl.AddRect(origin, max, PatchTheme.MeterBorder, 3f);
    }
}
