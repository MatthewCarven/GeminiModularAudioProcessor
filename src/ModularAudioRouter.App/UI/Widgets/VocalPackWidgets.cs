using System.Numerics;
using Hexa.NET.ImGui;
using ModularAudioRouter.Core.Modules;

namespace ModularAudioRouter.App.UI.Widgets;

/// <summary>
/// Custom ImGui DrawList visualizers for Milestone 11 Live Vocal &amp; Karaoke Pack:
/// Karaoke Mid/Side 3-band notch display, Chromatic Vocal Tuner &amp; Harmony badge meter,
/// Dual De-Esser + Optical Leveler GR meters, and Voice-to-CV Pitch/Gate/Envelope display.
/// </summary>
public static class VocalPackWidgets
{
    public static void DrawKaraokeBandDisplay(KaraokeRemoverModule kar, float width, float height = 54f)
    {
        var mode = (KaraokeRemoverMode)Math.Clamp((int)MathF.Round(kar.GetParameter(KaraokeRemoverModule.ParamMode)), 0, 2);
        float lowHz = Math.Clamp(kar.GetParameter(KaraokeRemoverModule.ParamLowCutHz), 60f, 500f);
        float highHz = Math.Clamp(kar.GetParameter(KaraokeRemoverModule.ParamHighCutHz), MathF.Max(lowHz * 2f, 1200f), 12000f);
        float cancel = Math.Clamp(kar.LiveCancelDepth, 0f, 1f);
        float bassKeep = Math.Clamp(kar.GetParameter(KaraokeRemoverModule.ParamBassKeep), 0f, 1f);

        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, height));

        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        Vector2 max = origin + new Vector2(width, height);
        dl.AddRectFilled(origin, max, PatchTheme.ScopeBg, 3f);

        // Log frequency mapping 40 Hz -> 16000 Hz across upper band graph
        float gx0 = origin.X + 4f;
        float gw = width - 8f;
        float gy0 = origin.Y + 4f;
        float gh = height - 20f;
        float gy1 = gy0 + gh;

        static float FreqToNorm(float hz) =>
            Math.Clamp((MathF.Log10(MathF.Max(40f, hz)) - MathF.Log10(40f)) / (MathF.Log10(16000f) - MathF.Log10(40f)), 0f, 1f);

        float xLow = gx0 + FreqToNorm(lowHz) * gw;
        float xHigh = gx0 + FreqToNorm(highHz) * gw;

        // Compute normalized center-band heights (1.0 = kept, 0.0 = cancelled)
        float hLow, hVoc, hAir;
        if (mode == KaraokeRemoverMode.VocalIsolate)
        {
            hLow = 1f - cancel * 0.92f;
            hVoc = 1f;
            hAir = 1f - cancel * 0.92f;
        }
        else if (mode == KaraokeRemoverMode.FullCenterKill)
        {
            hLow = bassKeep;
            hVoc = 1f - cancel;
            hAir = 1f - cancel;
        }
        else
        {
            hLow = 1f - cancel * (1f - bassKeep);
            hVoc = 1f - cancel;
            hAir = 1f - cancel * 0.25f;
        }

        // Fill Bass / Vocal Center / Air regions
        uint colBass = 0x5556D888; // Kept punchy bass (green tint)
        uint colVoc = mode == KaraokeRemoverMode.VocalIsolate ? 0x6644CCFFu : 0x554455EEu; // Isolated cyan or cancelled red
        uint colAir = 0x55E0B450; // Preserved air shimmer

        dl.AddRectFilled(new Vector2(gx0, gy1 - gh * hLow), new Vector2(xLow, gy1), colBass);
        dl.AddRectFilled(new Vector2(xLow, gy1 - gh * hVoc), new Vector2(xHigh, gy1), colVoc);
        dl.AddRectFilled(new Vector2(xHigh, gy1 - gh * hAir), new Vector2(gx0 + gw, gy1), colAir);

        // Crossover boundary markers & labels
        dl.AddLine(new Vector2(xLow, gy0), new Vector2(xLow, gy1), PatchTheme.ScopeGrid, 1f);
        dl.AddLine(new Vector2(xHigh, gy0), new Vector2(xHigh, gy1), PatchTheme.ScopeGrid, 1f);

        dl.AddText(new Vector2(gx0 + 2f, gy0 + 1f), 0xFFB8E8C8, "BASS");
        string midLbl = mode == KaraokeRemoverMode.VocalIsolate ? "VOCAL SOLO" : $"VOCAL -{(int)(cancel * 100)}%";
        dl.AddText(new Vector2(xLow + 4f, gy0 + 1f), 0xFFE8ECF4, midLbl);

        // Bottom live Mid (center) vs Side (stereo) energy strip
        float barY = gy1 + 4f;
        float barH = 8f;
        float halfW = (gw - 8f) * 0.5f;
        float midNorm = Math.Clamp(kar.LiveMidEnergy * 1.4f, 0f, 1f);
        float sideNorm = Math.Clamp(kar.LiveSideEnergy * 1.4f, 0f, 1f);

        dl.AddRectFilled(new Vector2(gx0, barY), new Vector2(gx0 + halfW, barY + barH), PatchTheme.MeterBg, 1.5f);
        if (midNorm > 0.01f)
        {
            dl.AddRectFilled(new Vector2(gx0, barY), new Vector2(gx0 + halfW * midNorm, barY + barH), PatchTheme.ScopeCvTrace, 1.5f);
        }

        float sx0 = gx0 + halfW + 8f;
        dl.AddRectFilled(new Vector2(sx0, barY), new Vector2(sx0 + halfW, barY + barH), PatchTheme.MeterBg, 1.5f);
        if (sideNorm > 0.01f)
        {
            dl.AddRectFilled(new Vector2(sx0, barY), new Vector2(sx0 + halfW * sideNorm, barY + barH), PatchTheme.ScopeAudioTrace, 1.5f);
        }

        dl.AddRect(origin, max, PatchTheme.MeterBorder, 3f);
    }

    public static void DrawVocalTunerMeter(VocalTunerHarmonizerModule tuner, float width, float height = 64f)
    {
        bool voiced = tuner.LiveIsVoiced;
        float detMidi = tuner.LiveDetectedMidi;
        float tgtMidi = tuner.LiveTargetMidi;
        float cents = Math.Clamp(tuner.LiveCentsError, -50f, 50f);
        float corrSemi = tuner.LiveCorrectionSemi;

        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, height));

        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        Vector2 max = origin + new Vector2(width, height);
        dl.AddRectFilled(origin, max, PatchTheme.ScopeBg, 3f);

        // Top row: Voiced LED + Detected -> Target Note + Harmony badges
        uint ledCol = voiced ? PatchTheme.MeterGreen : 0xFF5A6270;
        dl.AddCircleFilled(new Vector2(origin.X + 9f, origin.Y + 10f), 4f, ledCol);

        string detName = VocalTunerHarmonizerModule.FormatMidiNoteName(detMidi);
        string tgtName = VocalTunerHarmonizerModule.FormatMidiNoteName(tgtMidi);
        string topTxt = voiced
            ? $"{detName} -> {tgtName}  ({corrSemi:+0.00;-0.00;0.00} st)"
            : "Sing into Mic / Audio In...";
        dl.AddText(new Vector2(origin.X + 18f, origin.Y + 3f), voiced ? 0xFFF0F4FA : 0xFF8C96A8, topTxt);

        // Middle: Chromatic Cents Deviation Bar (-50c .. 0 .. +50c)
        float bx0 = origin.X + 6f;
        float bw = width - 12f;
        float by0 = origin.Y + 23f;
        float by1 = origin.Y + 38f;
        float midX = bx0 + bw * 0.5f;

        dl.AddRectFilled(new Vector2(bx0, by0), new Vector2(bx0 + bw, by1), PatchTheme.MeterBg, 2f);
        // Subtle green "in-tune" center sweet spot (+/- 10 cents)
        dl.AddRectFilled(new Vector2(midX - bw * 0.10f, by0 + 1f), new Vector2(midX + bw * 0.10f, by1 - 1f), 0x3340E080);
        dl.AddLine(new Vector2(midX, by0), new Vector2(midX, by1), PatchTheme.ScopeZeroLine, 1.5f);

        if (voiced)
        {
            float errX = midX + (cents / 50f) * (bw * 0.48f);
            uint barCol = MathF.Abs(cents) < 12f ? PatchTheme.MeterGreen
                : MathF.Abs(cents) < 28f ? PatchTheme.ScopeCvTrace
                : PatchTheme.MeterRed;

            // Raw pitch bar (amber/red) + Target lock needle (bright green)
            dl.AddRectFilled(new Vector2(MathF.Min(midX, errX), by0 + 3f), new Vector2(MathF.Max(midX, errX), by1 - 3f), barCol, 1.5f);
            dl.AddLine(new Vector2(errX, by0 - 1f), new Vector2(errX, by1 + 1f), PatchTheme.MeterHold, 2f);
        }

        // Bottom row: Active Harmony 1 & Harmony 2 note badges
        var h1Opt = (HarmonyIntervalOption)Math.Clamp((int)MathF.Round(tuner.GetParameter(VocalTunerHarmonizerModule.ParamHarm1)), 0, VocalTunerHarmonizerModule.HarmonyLabels.Length - 1);
        var h2Opt = (HarmonyIntervalOption)Math.Clamp((int)MathF.Round(tuner.GetParameter(VocalTunerHarmonizerModule.ParamHarm2)), 0, VocalTunerHarmonizerModule.HarmonyLabels.Length - 1);
        string h1Txt = h1Opt == HarmonyIntervalOption.Off ? "H1: Off" : $"H1: {(voiced ? VocalTunerHarmonizerModule.FormatMidiNoteName(tuner.LiveHarm1Midi) : VocalTunerHarmonizerModule.HarmonyLabels[(int)h1Opt])}";
        string h2Txt = h2Opt == HarmonyIntervalOption.Off ? "H2: Off" : $"H2: {(voiced ? VocalTunerHarmonizerModule.FormatMidiNoteName(tuner.LiveHarm2Midi) : VocalTunerHarmonizerModule.HarmonyLabels[(int)h2Opt])}";
        dl.AddText(new Vector2(origin.X + 6f, origin.Y + 44f), h1Opt != HarmonyIntervalOption.Off ? PatchTheme.ScopeAudioTrace : 0xFF707886, h1Txt);
        dl.AddText(new Vector2(origin.X + width * 0.52f, origin.Y + 44f), h2Opt != HarmonyIntervalOption.Off ? PatchTheme.ScopeCvTrace : 0xFF707886, h2Txt);

        dl.AddRect(origin, max, voiced ? PatchTheme.MeterGreen : PatchTheme.MeterBorder, 3f);
    }

    public static void DrawVocalStripMeters(VocalStripModule strip, float width, float height = 40f)
    {
        float deEssDb = Math.Clamp(strip.LiveDeEssGrDb, 0f, 14f);
        float optoDb = Math.Clamp(strip.LiveOptoGrDb, 0f, 20f);

        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, height));

        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        Vector2 max = origin + new Vector2(width, height);
        dl.AddRectFilled(origin, max, PatchTheme.ScopeBg, 3f);

        float pad = 5f;
        float halfW = (width - pad * 3f) * 0.5f;
        float barY0 = origin.Y + 20f;
        float barY1 = max.Y - 5f;

        // Left: De-Esser Sibilance GR meter (draws right-to-left like classic studio GR meters!)
        float lx0 = origin.X + pad;
        dl.AddText(new Vector2(lx0, origin.Y + 3f), 0xFFE6C88A, $"DE-ESS -{deEssDb:0.0}dB");
        dl.AddRectFilled(new Vector2(lx0, barY0), new Vector2(lx0 + halfW, barY1), PatchTheme.MeterBg, 2f);
        float deNorm = deEssDb / 14f;
        if (deNorm > 0.01f)
        {
            float fillW = deNorm * (halfW - 2f);
            dl.AddRectFilled(new Vector2(lx0 + halfW - 1f - fillW, barY0 + 1f), new Vector2(lx0 + halfW - 1f, barY1 - 1f), PatchTheme.ScopeCvTrace, 1.5f);
        }

        // Right: Optical Leveler GR meter
        float rx0 = lx0 + halfW + pad;
        dl.AddText(new Vector2(rx0, origin.Y + 3f), 0xFF9EE6D8, $"OPTO -{optoDb:0.0}dB");
        dl.AddRectFilled(new Vector2(rx0, barY0), new Vector2(rx0 + halfW, barY1), PatchTheme.MeterBg, 2f);
        float opNorm = optoDb / 20f;
        if (opNorm > 0.01f)
        {
            float fillW = opNorm * (halfW - 2f);
            dl.AddRectFilled(new Vector2(rx0 + halfW - 1f - fillW, barY0 + 1f), new Vector2(rx0 + halfW - 1f, barY1 - 1f), PatchTheme.ScopeAudioTrace, 1.5f);
        }

        dl.AddRect(origin, max, PatchTheme.MeterBorder, 3f);
    }

    public static void DrawVoiceToCvDisplay(VoiceToCvModule v2c, float width, float height = 48f)
    {
        bool gate = v2c.LiveGate;
        float midi = v2c.LiveMidi;
        float hz = v2c.LiveHz;
        float env = Math.Clamp(v2c.LiveEnvelope, 0f, 1f);
        float conf = Math.Clamp(v2c.LiveConfidence, 0f, 1f);

        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, height));

        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        Vector2 max = origin + new Vector2(width, height);
        dl.AddRectFilled(origin, max, PatchTheme.ScopeBg, 3f);

        uint ledCol = gate ? PatchTheme.MeterGreen : 0xFF555D6B;
        dl.AddCircleFilled(new Vector2(origin.X + 9f, origin.Y + 10f), 4f, ledCol);

        string noteName = VocalTunerHarmonizerModule.FormatMidiNoteName(midi);
        string status = gate ? $"{noteName}  ({hz:0.0} Hz)  GATE ON" : $"{noteName}  (Held)  IDLE";
        dl.AddText(new Vector2(origin.X + 18f, origin.Y + 3f), gate ? 0xFFF2F6FC : 0xFF8C96A8, status);

        // Two compact live CV bars: Pitch Lock confidence + Voice Envelope
        float bx0 = origin.X + 5f;
        float bw = width - 10f;

        float y1 = origin.Y + 22f;
        dl.AddRectFilled(new Vector2(bx0, y1), new Vector2(bx0 + bw, y1 + 8f), PatchTheme.MeterBg, 1.5f);
        if (conf > 0.01f)
        {
            dl.AddRectFilled(new Vector2(bx0, y1), new Vector2(bx0 + bw * conf, y1 + 8f), PatchTheme.ScopeAudioTrace, 1.5f);
        }

        float y2 = origin.Y + 34f;
        dl.AddRectFilled(new Vector2(bx0, y2), new Vector2(bx0 + bw, y2 + 8f), PatchTheme.MeterBg, 1.5f);
        if (env > 0.01f)
        {
            dl.AddRectFilled(new Vector2(bx0, y2), new Vector2(bx0 + bw * env, y2 + 8f), PatchTheme.ScopeCvTrace, 1.5f);
        }

        dl.AddRect(origin, max, gate ? PatchTheme.MeterGreen : PatchTheme.MeterBorder, 3f);
    }

    public static void DrawCursedVocalDisplay(CursedVocalTrainerModule trainer, float width, float height = 76f)
    {
        bool singing = trainer.LiveIsSinging;
        float delayMs = trainer.LiveDelayMs;
        float detuneCt = trainer.LiveDetuneCents;
        float mix = Math.Clamp(trainer.LiveExposureMix, 0f, 1f);
        float streakSec = trainer.LiveStreakSeconds;
        float immunity = Math.Clamp(trainer.LiveImmunity, 0f, 1f);

        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, height));

        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        Vector2 max = origin + new Vector2(width, height);
        dl.AddRectFilled(origin, max, PatchTheme.ScopeBg, 3f);

        // Top status strip: LED + live DAF delay, pitch reflex detune, and streak
        uint ledCol = !singing
            ? 0xFF5A6270u
            : immunity >= 0.85f ? PatchTheme.MeterGreen : 0xFFE050E8u;
        dl.AddCircleFilled(new Vector2(origin.X + 9f, origin.Y + 10f), 4f, ledCol);

        string header = singing
            ? $"DAF {delayMs:0}ms | {detuneCt:+0;-0;0}ct | {streakSec:0.0}s"
            : $"HEADPHONES ONLY | {delayMs:0}ms DAF";
        dl.AddText(new Vector2(origin.X + 18f, origin.Y + 3f), singing ? 0xFFF2F5FAu : 0xFF9EA8BAu, header);

        // Middle: Real-time Dry Voice (cyan) vs Delayed Ghost Voice (cursed magenta/amber) syllable collision trace
        float gx0 = origin.X + 5f;
        float gw = width - 10f;
        float gy0 = origin.Y + 21f;
        float gh = 29f;
        float gy1 = gy0 + gh;
        dl.AddRectFilled(new Vector2(gx0, gy0), new Vector2(gx0 + gw, gy1), PatchTheme.MeterBg, 2f);

        Span<float> dryBins = stackalloc float[CursedVocalTrainerModule.TimelineBins];
        Span<float> ghostBins = stackalloc float[CursedVocalTrainerModule.TimelineBins];
        trainer.CopyTimeline(dryBins, ghostBins);

        float binW = gw / CursedVocalTrainerModule.TimelineBins;
        for (int i = 0; i < CursedVocalTrainerModule.TimelineBins; i++)
        {
            float bx = gx0 + i * binW;
            float dryH = dryBins[i] * (gh - 2f);
            float ghostH = ghostBins[i] * (gh - 2f);

            if (dryH > 0.8f)
            {
                dl.AddRectFilled(
                    new Vector2(bx + 0.5f, gy1 - 1f - dryH),
                    new Vector2(bx + MathF.Max(1.5f, binW - 0.5f), gy1 - 1f),
                    0xAA55D8FFu);
            }
            if (ghostH > 0.8f)
            {
                dl.AddRectFilled(
                    new Vector2(bx + 0.5f, gy1 - 1f - ghostH),
                    new Vector2(bx + MathF.Max(1.5f, binW - 0.5f), gy1 - 1f),
                    0xB8E052E8u);
            }
        }

        // Bottom dual bars: Exposure Mix % (left) and Immunity Streak % (right)
        float barY = gy1 + 5f;
        float barH = 15f;
        float halfW = (gw - 6f) * 0.5f;

        dl.AddRectFilled(new Vector2(gx0, barY), new Vector2(gx0 + halfW, barY + barH), PatchTheme.MeterBg, 2f);
        if (mix > 0.01f)
        {
            dl.AddRectFilled(new Vector2(gx0 + 1f, barY + 1f), new Vector2(gx0 + 1f + (halfW - 2f) * mix, barY + barH - 1f), 0xCC9844DDu, 1.5f);
        }
        dl.AddText(new Vector2(gx0 + 4f, barY + 1f), 0xFFF0F4FAu, $"CURSE {(int)(mix * 100)}%");

        float rx0 = gx0 + halfW + 6f;
        dl.AddRectFilled(new Vector2(rx0, barY), new Vector2(rx0 + halfW, barY + barH), PatchTheme.MeterBg, 2f);
        if (immunity > 0.01f)
        {
            uint immCol = immunity >= 0.85f ? PatchTheme.MeterGreen : PatchTheme.ScopeAudioTrace;
            dl.AddRectFilled(new Vector2(rx0 + 1f, barY + 1f), new Vector2(rx0 + 1f + (halfW - 2f) * immunity, barY + barH - 1f), immCol, 1.5f);
        }
        dl.AddText(new Vector2(rx0 + 4f, barY + 1f), 0xFFF0F4FAu, $"IMMUNE {(int)(immunity * 100)}%");

        uint borderCol = singing ? (immunity >= 0.85f ? PatchTheme.MeterGreen : 0xFFC058D8u) : PatchTheme.MeterBorder;
        dl.AddRect(origin, max, borderCol, 3f);
    }
}
