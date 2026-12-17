using System.Numerics;
using Hexa.NET.ImGui;
using ModularAudioRouter.Core.Modules;

namespace ModularAudioRouter.App.UI.Widgets;

/// <summary>
/// Custom ImGui DrawList visualizers for Milestone 10 Live Broadcast, DJ, Looper &amp; Analog Tape modules:
/// Animated 2-spool Reel-to-Reel Tape Deck (reacting to flywheel momentum Tape Stop!),
/// Circular Stereo Looper ring + waveform, Noise Gate threshold/LED meter, and Bipolar DJ Filter bar.
/// </summary>
public static class LiveAndTapeWidgets
{
    public static void DrawReelToReelDeck(TapeMachineModule tape, float width, float height)
    {
        float speed = Math.Clamp(tape.LiveMotorSpeed, 0f, 1.2f);
        float angle = tape.LiveReelAngle;
        bool powerCut = tape.LivePowerCut;

        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, height));

        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        Vector2 max = origin + new Vector2(width, height);
        dl.AddRectFilled(origin, max, 0xFF181614, 4f); // Vintage warm charcoal deck faceplate

        float reelY = origin.Y + height * 0.44f;
        float reelRad = MathF.Min(height * 0.34f, width * 0.19f);
        float leftX = origin.X + width * 0.27f;
        float rightX = origin.X + width * 0.73f;

        // Tape path threading from left spool -> bottom silver repro head -> right spool
        float headX = origin.X + width * 0.50f;
        float headY = max.Y - 12f;
        uint tapeCol = 0xFF284266; // Magnetic oxide brown (ABGR)
        dl.AddLine(new Vector2(leftX - reelRad * 0.65f, reelY + reelRad * 0.55f), new Vector2(headX - 18f, headY), tapeCol, 2.0f);
        dl.AddLine(new Vector2(headX - 18f, headY), new Vector2(headX + 18f, headY), tapeCol, 2.0f);
        dl.AddLine(new Vector2(headX + 18f, headY), new Vector2(rightX + reelRad * 0.65f, reelY + reelRad * 0.55f), tapeCol, 2.0f);

        // Silver capstan & magnetic repro head block
        dl.AddRectFilled(new Vector2(headX - 16f, headY - 6f), new Vector2(headX + 16f, headY + 4f), 0xFF7B828E, 2f);
        dl.AddCircleFilled(new Vector2(headX - 20f, headY - 1f), 3.0f, 0xFFB0B6C0);
        dl.AddCircleFilled(new Vector2(headX + 20f, headY - 1f), 3.0f, 0xFFB0B6C0);

        // Draw left & right 3-spoke NAB aluminium tape reels rotating at live flywheel speed!
        DrawNabReel(dl, new Vector2(leftX, reelY), reelRad, angle);
        DrawNabReel(dl, new Vector2(rightX, reelY), reelRad, angle * 1.07f + 0.8f);

        // Status LED & IPS tape speed readout
        uint ledCol = powerCut
            ? (speed > 0.02f ? PatchTheme.ScopeCvTrace : PatchTheme.MeterRed)
            : (speed > 0.95f ? PatchTheme.MeterGreen : PatchTheme.ScopeCvTrace);
        dl.AddCircleFilled(new Vector2(origin.X + 9f, origin.Y + 9f), 3.8f, ledCol);

        float ips = speed * 15.0f;
        string stateTxt = powerCut
            ? (speed > 0.02f ? $"COAST {ips:0.0} ips" : "STOPPED")
            : (speed < 0.96f ? $"SPINUP {ips:0.0} ips" : "15.0 ips");
        dl.AddText(new Vector2(origin.X + 17f, origin.Y + 2f), powerCut ? 0xFF8894FF : 0xFFDCE2EC, stateTxt);

        dl.AddRect(origin, max, powerCut ? PatchTheme.MeterRed : PatchTheme.MeterBorder, 4f);
    }

    private static void DrawNabReel(ImDrawListPtr dl, Vector2 center, float radius, float angle)
    {
        // Outer aluminium flange + dark oxide tape pack
        dl.AddCircleFilled(center, radius, 0xFF3E424A, 28);
        dl.AddCircleFilled(center, radius * 0.82f, 0xFF202A3A, 24);
        dl.AddCircle(center, radius, 0xFF9EA6B4, 28, 1.5f);

        // 3 classic NAB cutout spokes rotating with reelAngle!
        for (int s = 0; s < 3; s++)
        {
            float a = angle + s * (2f * MathF.PI / 3f);
            Vector2 inner = center + new Vector2(MathF.Cos(a), MathF.Sin(a)) * (radius * 0.28f);
            Vector2 outer = center + new Vector2(MathF.Cos(a), MathF.Sin(a)) * (radius * 0.86f);
            dl.AddLine(inner, outer, 0xFFC8D0DC, 2.6f);
        }

        // Center silver hub
        dl.AddCircleFilled(center, radius * 0.26f, 0xFFD8DEE8, 16);
        dl.AddCircleFilled(center, radius * 0.10f, 0xFF22252A, 12);
    }

    public static void DrawLooperRingAndWaveform(AudioLooperModule looper, float width, float height)
    {
        Span<float> wf = stackalloc float[AudioLooperModule.WaveformBins];
        looper.CopyWaveform(wf);
        LooperTransportState st = looper.LiveState;
        bool armed = looper.LiveArmPending;
        float progress = Math.Clamp(looper.LiveProgress, 0f, 1f);
        float lenSec = looper.LiveLoopSeconds;

        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, height));

        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        Vector2 max = origin + new Vector2(width, height);
        dl.AddRectFilled(origin, max, PatchTheme.ScopeBg, 3f);

        // Left circular loop transport ring
        float ringBox = MathF.Min(height - 6f, 54f);
        Vector2 center = new(origin.X + 6f + ringBox * 0.5f, origin.Y + height * 0.5f);
        float rad = ringBox * 0.44f;
        dl.AddCircle(center, rad, PatchTheme.ScopeGrid, 28, 3.0f);

        uint stateCol = st switch
        {
            LooperTransportState.Recording => PatchTheme.MeterRed,
            LooperTransportState.Overdubbing => PatchTheme.ScopeCvTrace,
            LooperTransportState.Playing => PatchTheme.MeterGreen,
            _ => armed ? PatchTheme.ScopeAudioTrace : 0xFF687082,
        };

        if (progress > 0.005f)
        {
            int segs = Math.Max(3, (int)(progress * 32f));
            Vector2 prev = default;
            for (int i = 0; i <= segs; i++)
            {
                float a = -MathF.PI * 0.5f + ((float)i / segs) * progress * 2f * MathF.PI;
                Vector2 pt = center + new Vector2(MathF.Cos(a), MathF.Sin(a)) * rad;
                if (i > 0) dl.AddLine(prev, pt, stateCol, 3.0f);
                prev = pt;
            }
        }

        string tag = armed && st == LooperTransportState.Empty ? "ARM" : st switch
        {
            LooperTransportState.Recording => "REC",
            LooperTransportState.Overdubbing => "DUB",
            LooperTransportState.Playing => "PLAY",
            LooperTransportState.Stopped => "STOP",
            _ => "IDLE",
        };
        dl.AddText(new Vector2(center.X - 13f, center.Y - 6f), stateCol, tag);

        // Right waveform & moving playhead
        float wfX0 = origin.X + ringBox + 12f;
        float wfW = MathF.Max(20f, max.X - wfX0 - 5f);
        float midY = origin.Y + height * 0.56f;
        float halfH = (height - 20f) * 0.44f;

        dl.AddText(new Vector2(wfX0, origin.Y + 2f), 0xFFB8C2D4, lenSec > 0.01f ? $"Loop: {lenSec:0.00}s" : "Press Rec or Trigger CV");
        dl.AddLine(new Vector2(wfX0, midY), new Vector2(wfX0 + wfW, midY), PatchTheme.ScopeGrid, 1f);

        float binW = wfW / AudioLooperModule.WaveformBins;
        for (int i = 0; i < AudioLooperModule.WaveformBins; i++)
        {
            float amp = Math.Clamp(wf[i], 0f, 1f);
            if (amp < 0.01f) continue;
            float bx = wfX0 + i * binW;
            float bh = MathF.Max(1.5f, amp * halfH);
            dl.AddRectFilled(new Vector2(bx, midY - bh), new Vector2(bx + MathF.Max(1.5f, binW - 0.8f), midY + bh), stateCol);
        }

        if (st is LooperTransportState.Playing or LooperTransportState.Overdubbing or LooperTransportState.Recording)
        {
            float px = wfX0 + progress * wfW;
            dl.AddLine(new Vector2(px, origin.Y + 15f), new Vector2(px, max.Y - 3f), PatchTheme.MeterHold, 1.5f);
        }

        dl.AddRect(origin, max, st == LooperTransportState.Recording ? PatchTheme.MeterRed : PatchTheme.MeterBorder, 3f);
    }

    public static void DrawNoiseGateMeter(NoiseGateModule gate, float width, float height)
    {
        float detDb = Math.Clamp(gate.LiveDetectorDb, -72f, 0f);
        float threshDb = Math.Clamp(gate.GetParameter(NoiseGateModule.ParamThresholdDb), -72f, 0f);
        float closeDb = Math.Clamp(threshDb - gate.GetParameter(NoiseGateModule.ParamHysteresisDb), -72f, 0f);
        GateState st = gate.LiveGateState;

        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, height));

        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        Vector2 max = origin + new Vector2(width, height);
        dl.AddRectFilled(origin, max, PatchTheme.ScopeBg, 3f);

        uint ledCol = st switch
        {
            GateState.Open => PatchTheme.MeterGreen,
            GateState.Hold => PatchTheme.ScopeCvTrace,
            _ => PatchTheme.MeterRed,
        };
        dl.AddCircleFilled(new Vector2(origin.X + 9f, origin.Y + 9f), 4f, ledCol);
        dl.AddText(new Vector2(origin.X + 18f, origin.Y + 2f), 0xFFE6EAF2, $"{st.ToString().ToUpperInvariant()}  |  Atten -{gate.LiveAttenuationDb:0.0} dB");

        float bx0 = origin.X + 5f;
        float bw = width - 10f;
        float by0 = origin.Y + 19f;
        float by1 = max.Y - 4f;
        dl.AddRectFilled(new Vector2(bx0, by0), new Vector2(bx0 + bw, by1), PatchTheme.MeterBg, 2f);

        float detNorm = (detDb + 72f) / 72f;
        if (detNorm > 0.01f)
        {
            dl.AddRectFilled(new Vector2(bx0 + 1f, by0 + 1f), new Vector2(bx0 + 1f + detNorm * (bw - 2f), by1 - 1f), ledCol, 1.5f);
        }

        // Open threshold (bright) & Hysteresis close marker (dimmed)
        float openX = bx0 + ((threshDb + 72f) / 72f) * bw;
        float closeX = bx0 + ((closeDb + 72f) / 72f) * bw;
        dl.AddLine(new Vector2(closeX, by0 - 1f), new Vector2(closeX, by1 + 1f), 0x88FFFFFF, 1.0f);
        dl.AddLine(new Vector2(openX, by0 - 2f), new Vector2(openX, by1 + 2f), PatchTheme.MeterHold, 1.8f);

        dl.AddRect(origin, max, PatchTheme.MeterBorder, 3f);
    }

    public static void DrawDjFilterBar(DjIsolatorModule dj, float width, float height = 16f)
    {
        float pos = Math.Clamp(dj.LiveFilterPos, -1f, 1f);
        Vector2 origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, height));

        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        Vector2 max = origin + new Vector2(width, height);
        dl.AddRectFilled(origin, max, PatchTheme.MeterBg, 3f);

        float midX = origin.X + width * 0.5f;
        dl.AddLine(new Vector2(midX, origin.Y + 2f), new Vector2(midX, max.Y - 2f), PatchTheme.ScopeZeroLine, 1.5f);

        if (MathF.Abs(pos) > 0.01f)
        {
            float px = midX + pos * (width * 0.46f);
            uint col = pos < 0f ? PatchTheme.ScopeAudioTrace : PatchTheme.ScopeCvTrace;
            dl.AddRectFilled(new Vector2(MathF.Min(midX, px), origin.Y + 3f), new Vector2(MathF.Max(midX, px), max.Y - 3f), col, 2f);
        }

        dl.AddText(new Vector2(origin.X + 4f, origin.Y + 1f), 0xFFB8C2D4, "LPF");
        dl.AddText(new Vector2(max.X - 24f, origin.Y + 1f), 0xFFB8C2D4, "HPF");
        dl.AddRect(origin, max, PatchTheme.MeterBorder, 3f);
    }
}
