using System.Numerics;
using Hexa.NET.ImGui;
using ModularAudioRouter.Core.Engine;
using ModularAudioRouter.Core.Modules;

namespace ModularAudioRouter.App.UI.Widgets;

public static class PossibilityWidgets
{
    public static void DrawPossibilitySeqGrid(PossibilitySeqModule seq, float width, out bool commitUndo)
    {
        commitUndo = false;
        int activeSteps = Math.Clamp((int)MathF.Round(seq.GetParameter(PossibilitySeqModule.ParamSteps)), 1, PossibilityMath.MaxSteps);
        int liveStep = seq.LiveStep;

        ImGui.TextUnformatted(seq.FormatPossibilitiesReadout());

        const int cols = 8;
        const float gap = 3f;
        float cellW = (width - gap * (cols - 1)) / cols;
        const float cellH = 26f;

        for (int row = 0; row < 2; row++)
        {
            for (int col = 0; col < cols; col++)
            {
                int i = row * cols + col;
                if (col > 0) ImGui.SameLine(0f, gap);

                ImGui.PushID(i);
                bool parked = i >= activeSteps;
                bool isLive = i == liveStep;
                string state = seq.GetStepState(i);
                float odds = seq.GetStepOdds(i);
                int resolved = seq.GetLiveResolvedStep(i);

                Vector4 btnColor = GetBitCellColor(state, parked, isLive, resolved);
                ImGui.PushStyleColor(ImGuiCol.Button, btnColor);
                ImGui.PushStyleColor(ImGuiCol.ButtonHovered, btnColor + new Vector4(0.08f, 0.08f, 0.08f, 0f));

                string label = state == "?" && MathF.Abs(odds - 0.5f) > 0.02f
                    ? $"?{MathF.Round(odds * 10f):0}"
                    : state;

                if (ImGui.Button($"{label}##cell", new Vector2(cellW, cellH)))
                {
                    seq.CycleStepState(i);
                    commitUndo = true;
                }

                ImGui.PopStyleColor(2);

                if (ImGui.IsItemHovered())
                {
                    string resolvedTxt = resolved < 0 ? "pending" : (resolved == 1 ? "HIT" : "rest");
                    ImGui.SetTooltip($"Step {i + 1}: [{state}] (odds {odds:0.00}, take: {resolvedTxt})\nL-Click: cycle 0 -> 1 -> ?\nR-Click: edit odds");
                }

                if (ImGui.BeginPopupContextItem("##odds_pop"))
                {
                    ImGui.TextUnformatted($"Step {i + 1} Odds (for ?)");
                    float p = seq.GetStepOdds(i);
                    ImGui.SetNextItemWidth(140f);
                    if (ImGui.SliderFloat("##p", ref p, 0f, 1f, "p = %.2f", ImGuiSliderFlags.NoInput))
                    {
                        seq.SetStepOdds(i, p);
                    }
                    int stepIdx = i;
                    bool openedPopup = ValueInputPopup.AttachToLastSlider(
                        $"Possibility Seq — Step {stepIdx + 1} Odds",
                        p, 0f, 1f, 0.5f, ValueInputKind.Float, "",
                        val => seq.SetStepOdds(stepIdx, val));
                    if (!openedPopup && ImGui.IsItemDeactivatedAfterEdit()) commitUndo = true;

                    if (ImGui.Button("0.2 Ghost")) { seq.SetStepOdds(i, 0.2f); commitUndo = true; }
                    ImGui.SameLine();
                    if (ImGui.Button("0.5 Fair")) { seq.SetStepOdds(i, 0.5f); commitUndo = true; }
                    ImGui.SameLine();
                    if (ImGui.Button("0.8 Likely")) { seq.SetStepOdds(i, 0.8f); commitUndo = true; }

                    ImGui.EndPopup();
                }

                ImGui.PopID();
            }
        }
    }

    public static void DrawPossibilityRouteGrid(
        PossibilityRouteEngine engine,
        int activeSteps,
        float width,
        out bool commitUndo)
    {
        commitUndo = false;
        int liveStep = engine.LiveStep;
        int liveRoute = engine.LiveRoute;

        ImGui.TextUnformatted(engine.FormatPossibilitiesReadout(activeSteps));
        if (liveRoute > 0)
        {
            ImGui.TextDisabled($"Live Step {liveStep + 1} -> Out {liveRoute}");
        }
        else
        {
            ImGui.TextDisabled(liveStep >= 0 ? $"Live Step {liveStep + 1} -> Rest" : "Waiting for clock...");
        }

        const int cols = 8;
        const float gap = 3f;
        float cellW = (width - gap * (cols - 1)) / cols;
        const float cellH = 26f;

        for (int row = 0; row < 2; row++)
        {
            for (int col = 0; col < cols; col++)
            {
                int i = row * cols + col;
                if (col > 0) ImGui.SameLine(0f, gap);

                ImGui.PushID(i);
                bool parked = i >= activeSteps;
                bool isLive = i == liveStep;
                int mask = engine.GetStepMask(i);
                string state = PossibilityMath.FormatRouteMask(mask);
                int resolved = engine.GetLiveResolvedRoute(i);

                Vector4 btnColor = GetRouteCellColor(mask, parked, isLive);
                ImGui.PushStyleColor(ImGuiCol.Button, btnColor);
                ImGui.PushStyleColor(ImGuiCol.ButtonHovered, btnColor + new Vector4(0.08f, 0.08f, 0.08f, 0f));

                if (ImGui.Button($"{state}##rcell", new Vector2(cellW, cellH)))
                {
                    engine.CycleStepState(i);
                    commitUndo = true;
                }

                ImGui.PopStyleColor(2);

                if (ImGui.IsItemHovered())
                {
                    string resTxt = resolved < 0 ? "pending" : (resolved == 0 ? "rest" : $"Out {resolved}");
                    ImGui.SetTooltip($"Step {i + 1}: [{state}] (take: {resTxt})\nL-Click: cycle 0->1->2->3->4->?\nR-Click: pick route subset (e.g. 13, 234)");
                }

                if (ImGui.BeginPopupContextItem("##subset_pop"))
                {
                    ImGui.TextUnformatted($"Step {i + 1} Allowed Routes");
                    ImGui.Separator();

                    int curMask = engine.GetStepMask(i);
                    for (int k = 0; k < PossibilityMath.RouteOutputCount; k++)
                    {
                        bool enabled = (curMask & (1 << k)) != 0;
                        if (ImGui.Checkbox($"Out {k + 1}", ref enabled))
                        {
                            curMask = enabled ? (curMask | (1 << k)) : (curMask & ~(1 << k));
                            engine.SetStepMask(i, curMask);
                            commitUndo = true;
                        }
                    }

                    ImGui.Separator();
                    if (ImGui.Button("Rest (0)"))
                    {
                        engine.SetStepMask(i, 0);
                        commitUndo = true;
                    }
                    ImGui.SameLine();
                    if (ImGui.Button("Any (?)"))
                    {
                        engine.SetStepMask(i, PossibilityMath.FullRouteMask);
                        commitUndo = true;
                    }

                    ImGui.EndPopup();
                }

                ImGui.PopID();
            }
        }
    }

    private static Vector4 GetBitCellColor(string state, bool parked, bool isLive, int resolved)
    {
        if (parked) return new Vector4(0.16f, 0.17f, 0.19f, 1f);
        if (isLive) return new Vector4(0.20f, 0.62f, 0.34f, 1f);
        return state switch
        {
            "1" => new Vector4(0.22f, 0.44f, 0.64f, 1f),
            "?" => resolved == 1
                ? new Vector4(0.68f, 0.46f, 0.16f, 1f)
                : new Vector4(0.46f, 0.32f, 0.14f, 1f),
            _ => new Vector4(0.22f, 0.24f, 0.28f, 1f),
        };
    }

    private static Vector4 GetRouteCellColor(int mask, bool parked, bool isLive)
    {
        if (parked) return new Vector4(0.16f, 0.17f, 0.19f, 1f);
        if (isLive) return new Vector4(0.20f, 0.62f, 0.34f, 1f);
        int count = PossibilityMath.CountRouteCandidates(mask);
        if (count == 0) return new Vector4(0.22f, 0.24f, 0.28f, 1f);
        if (count == 1) return new Vector4(0.22f, 0.44f, 0.64f, 1f);
        return new Vector4(0.58f, 0.38f, 0.16f, 1f); // Undecided (? or subset)
    }
}
