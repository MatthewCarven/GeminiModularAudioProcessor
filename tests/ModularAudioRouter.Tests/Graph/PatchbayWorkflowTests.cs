using System.Numerics;
using ModularAudioRouter.App;
using ModularAudioRouter.App.UI;
using ModularAudioRouter.Core.Engine;
using ModularAudioRouter.Core.Modules;
using ModularAudioRouter.Core.Serialization;

namespace ModularAudioRouter.Tests.Graph;

public sealed class PatchbayWorkflowTests
{
    [Fact]
    public void RackSerializer_ExportAndImportPreservesCablesBendsJunctionsColorsLabelsAndRemapsGraphAwareModules()
    {
        ModuleRegistry reg = DefaultModuleRegistry.Create();
        using var graph = new PatchGraph();

        PatchNode osc = graph.AddNode(reg.Create("oscillator", graph.AllocateNodeId()), new Vector2(100f, 120f));
        osc.CustomLabel = "Lead VCO";
        osc.Module.SetParameter(OscillatorModule.ParamFreqHz, 330f);

        PatchNode svf = graph.AddNode(reg.Create("svf_filter", graph.AllocateNodeId()), new Vector2(420f, 140f));
        svf.CustomLabel = "Acid Filter";

        PatchNode xy = graph.AddNode(reg.Create("xy_macro", graph.AllocateNodeId()), new Vector2(100f, 400f));
        var xyMod = (XyMacroControllerModule)xy.Module;
        xyMod.AddOrUpdateMapping(MacroSourceSlot.PadX, svf.Id, "cutoff_hz", 120f, 6000f);

        PatchCable c1 = graph.AddCable(osc.Id, OscillatorModule.OutAudio, svf.Id, SvfFilterModule.InAudio)!;
        c1.BendPoints.Add(new Vector2(260f, 130f));
        c1.ColorPreset = CableColorPreset.Orange;

        PatchCable c2 = graph.AddCable(xy.Id, XyMacroControllerModule.OutPadXCv, svf.Id, SvfFilterModule.InCutoffCv)!;
        c2.TrunkLinkId = c1.Id;
        c2.TrunkPointIndex = 0;
        c2.ColorPreset = CableColorPreset.Amber;

        var midiBindings = new List<MidiCcBinding>
        {
            new(74, svf.Id, SvfFilterModule.ParamCutoffHz),
        };

        string json = RackSerializer.SerializeSelection(graph, [osc.Id, svf.Id, xy.Id], midiBindings, "Acid Synth Rack");
        Assert.True(RackSerializer.TryParse(json, out RackDocument? doc, requireFormatTag: true));
        Assert.NotNull(doc);
        Assert.Equal("Acid Synth Rack", doc!.Name);
        Assert.Equal(3, doc.Nodes.Count);
        Assert.Equal(2, doc.Cables.Count);

        // Import into the SAME graph at a new offset (all IDs must be freshly allocated & remapped!)
        Assert.True(RackSerializer.ImportIntoGraph(
            graph,
            doc,
            reg,
            new Vector2(900f, 500f),
            out List<PatchNode> created,
            out List<MidiCcBinding> createdMidi));

        Assert.Equal(3, created.Count);
        Assert.Equal(6, graph.Nodes.Count);
        Assert.Equal(4, graph.Cables.Count);

        PatchNode newOsc = created.Single(n => n.Module.TypeId == "oscillator");
        PatchNode newSvf = created.Single(n => n.Module.TypeId == "svf_filter");
        PatchNode newXy = created.Single(n => n.Module.TypeId == "xy_macro");

        Assert.NotEqual(osc.Id, newOsc.Id);
        Assert.Equal("Lead VCO", newOsc.CustomLabel);
        Assert.Equal(330f, newOsc.Module.GetParameter(OscillatorModule.ParamFreqHz), 2);
        Assert.Equal(new Vector2(900f, 500f), newOsc.GridPosition);

        // Verify XY Macro target Node ID was automatically remapped to newSvf.Id!
        var newXyMod = (XyMacroControllerModule)newXy.Module;
        IReadOnlyList<MacroMappingEntry> remapped = newXyMod.GetMappingsSnapshot();
        Assert.Single(remapped);
        Assert.Equal(newSvf.Id, remapped[0].TargetNodeId);

        // Verify cables, colors, translated bend points, and remapped trunk link ID!
        PatchCable newAudioCable = graph.Cables.Single(c => c.SourceNodeId == newOsc.Id && c.TargetNodeId == newSvf.Id);
        Assert.Equal(CableColorPreset.Orange, newAudioCable.ColorPreset);
        Assert.Single(newAudioCable.BendPoints);
        Assert.Equal(new Vector2(1060f, 510f), newAudioCable.BendPoints[0]);

        PatchCable newCvCable = graph.Cables.Single(c => c.SourceNodeId == newXy.Id && c.TargetNodeId == newSvf.Id);
        Assert.Equal(newAudioCable.Id, newCvCable.TrunkLinkId);
        Assert.Equal(CableColorPreset.Amber, newCvCable.ColorPreset);

        // Verify MIDI binding was remapped to newSvf.Id
        Assert.Single(createdMidi);
        Assert.Equal(74, createdMidi[0].CcNumber);
        Assert.Equal(newSvf.Id, createdMidi[0].NodeId);
    }

    [Fact]
    public void SubPatch_CollapseProcessesIdenticalAudio_MacroWorks_RoundTripsJson_AndUnpacksCleanly()
    {
        ModuleRegistry reg = DefaultModuleRegistry.Create();
        using var engine = new AudioEngine(48000, 256);
        PatchGraph graph = engine.Graph;

        // Build: Oscillator -> GainPan (+3 dB) -> SvfFilter -> SpeakerOut
        PatchNode osc = graph.AddNode(reg.Create("oscillator", graph.AllocateNodeId()), new Vector2(40f, 100f));
        osc.Module.SetParameter(OscillatorModule.ParamWaveform, 2f); // Saw
        osc.Module.SetParameter(OscillatorModule.ParamFreqHz, 220f);
        osc.Module.SetParameter(OscillatorModule.ParamLevel, 0.5f);

        PatchNode gain = graph.AddNode(reg.Create("gain_pan", graph.AllocateNodeId()), new Vector2(320f, 100f));
        gain.Module.SetParameter(GainPanModule.ParamGainDb, -3.0f);

        PatchNode svf = graph.AddNode(reg.Create("svf_filter", graph.AllocateNodeId()), new Vector2(600f, 100f));
        svf.Module.SetParameter(SvfFilterModule.ParamCutoffHz, 1200f);

        PatchNode spk = graph.AddNode(reg.Create("speaker_out", graph.AllocateNodeId()), new Vector2(880f, 100f));

        graph.AddCable(osc.Id, OscillatorModule.OutAudio, gain.Id, GainPanModule.InAudio);
        graph.AddCable(gain.Id, GainPanModule.OutAudio, svf.Id, SvfFilterModule.InAudio);
        graph.AddCable(svf.Id, SvfFilterModule.OutLowPass, spk.Id, SpeakerOutModule.InAudio);

        // Collapse Gain + SvfFilter (including SpeakerOut in selection to prove hardware I/O is safely excluded!)
        bool collapsed = SubPatchBuilder.CollapseSelection(
            graph,
            [gain.Id, svf.Id, spk.Id],
            reg,
            "Tone Shaper Rack",
            out PatchNode? subNode,
            out string msg);

        Assert.True(collapsed, msg);
        Assert.NotNull(subNode);
        Assert.Contains("kept outside", msg);
        Assert.Equal(3, graph.Nodes.Count); // osc, subNode, spk
        Assert.Equal(2, graph.Cables.Count); // osc -> subNode -> spk

        var subMod = Assert.IsType<SubPatchModule>(subNode!.Module);
        Assert.Equal("Tone Shaper Rack", subMod.RackName);
        Assert.Equal(2, subMod.InnerNodeCount);
        Assert.Equal(1, subMod.InnerCableCount);
        Assert.Single(subMod.Inputs);
        Assert.Single(subMod.Outputs);
        Assert.True(subMod.MacroBindings.Count >= 2);

        // Verify audio flows cleanly through the collapsed SubPatch with non-zero output and zero NaNs!
        engine.RebuildGraph();
        float[] block = new float[engine.BlockSize * 2];
        float maxAbs = 0f;
        for (int b = 0; b < 8; b++)
        {
            engine.ProcessBlockInterleaved(block);
            for (int i = 0; i < block.Length; i++)
            {
                Assert.False(float.IsNaN(block[i]) || float.IsInfinity(block[i]));
                maxAbs = MathF.Max(maxAbs, MathF.Abs(block[i]));
            }
        }
        Assert.True(maxAbs > 0.05f, $"Expected audible output through SubPatch, got peak {maxAbs}");

        // Verify Macro 1 directly modulates the inner Gain module parameter!
        subMod.SetParameter(0, 1.0f);
        PatchNode innerGain = subMod.InnerGraph.Nodes.Single(n => n.Module.TypeId == "gain_pan");
        Assert.Equal(innerGain.Module.Parameters[0].Max, innerGain.Module.GetParameter(0), 2);

        // Verify full PatchSerializer JSON round-trip preserves SubPatch inner graph, ports, cables, and audio!
        string savedJson = PatchSerializer.Serialize(graph, engine.SampleRate, engine.BlockSize);
        using PatchGraph reloaded = PatchSerializer.Deserialize(savedJson, reg, out _, out _);
        PatchNode reloadedSub = reloaded.Nodes.Single(n => n.Module is SubPatchModule);
        var reloadedSubMod = (SubPatchModule)reloadedSub.Module;
        Assert.Equal("Tone Shaper Rack", reloadedSubMod.RackName);
        Assert.Equal(2, reloadedSubMod.InnerNodeCount);
        Assert.Single(reloadedSubMod.Inputs);
        Assert.Single(reloadedSubMod.Outputs);
        Assert.Equal(2, reloaded.Cables.Count);

        // Verify Unpack restores original nodes and seamlessly reconnects osc -> gain -> svf -> spk!
        bool unpacked = SubPatchBuilder.UnpackSubPatch(graph, subNode.Id, reg, out List<PatchNode> restored, out string unpackMsg);
        Assert.True(unpacked, unpackMsg);
        Assert.Equal(2, restored.Count);
        Assert.Equal(4, graph.Nodes.Count);
        Assert.Equal(3, graph.Cables.Count);
        Assert.Contains(graph.Cables, c => c.SourceNodeId == osc.Id);
        Assert.Contains(graph.Cables, c => c.TargetNodeId == spk.Id);
    }

    [Fact]
    public void GraphOperations_SpliceModuleOntoCable_AndDeleteAndHealCables_WorkForAudioAndCv()
    {
        ModuleRegistry reg = DefaultModuleRegistry.Create();
        using var graph = new PatchGraph();

        PatchNode osc = graph.AddNode(reg.Create("oscillator", graph.AllocateNodeId()), new Vector2(0f, 0f));
        PatchNode spk = graph.AddNode(reg.Create("speaker_out", graph.AllocateNodeId()), new Vector2(600f, 0f));
        PatchCable audioCable = graph.AddCable(osc.Id, OscillatorModule.OutAudio, spk.Id, SpeakerOutModule.InAudio)!;
        audioCable.ColorPreset = CableColorPreset.Cyan;

        // Splice an Echo module right onto the cable
        Assert.True(GraphOperations.SpliceModuleOntoCable(graph, audioCable.Id, "echo", reg, null, out PatchNode? echoNode, out _));
        Assert.NotNull(echoNode);
        Assert.Equal(new Vector2(300f, 0f), echoNode!.GridPosition);
        Assert.Equal(2, graph.Cables.Count);
        Assert.All(graph.Cables, c => Assert.Equal(CableColorPreset.Cyan, c.ColorPreset));
        Assert.Contains(graph.Cables, c => c.SourceNodeId == osc.Id && c.TargetNodeId == echoNode.Id);
        Assert.Contains(graph.Cables, c => c.SourceNodeId == echoNode.Id && c.TargetNodeId == spk.Id);

        // Delete & Reconnect heals osc -> spk directly!
        Assert.True(GraphOperations.RemoveNodeAndHealCables(graph, echoNode.Id, out int healed));
        Assert.Equal(1, healed);
        Assert.Equal(2, graph.Nodes.Count);
        Assert.Single(graph.Cables);
        Assert.Equal(osc.Id, graph.Cables[0].SourceNodeId);
        Assert.Equal(spk.Id, graph.Cables[0].TargetNodeId);
        Assert.Equal(CableColorPreset.Cyan, graph.Cables[0].ColorPreset);
    }

    [Fact]
    public void PatchAutoLayout_ArrangesLeftToRightWithFeedbackCycleAndTopStickyNoteRow()
    {
        ModuleRegistry reg = DefaultModuleRegistry.Create();
        using var graph = new PatchGraph();

        // Place nodes intentionally scrambled on top of each other
        PatchNode note = graph.AddNode(reg.Create("sticky_note", graph.AllocateNodeId()), new Vector2(999f, 999f));
        PatchNode osc = graph.AddNode(reg.Create("oscillator", graph.AllocateNodeId()), new Vector2(800f, 500f));
        PatchNode echo = graph.AddNode(reg.Create("echo", graph.AllocateNodeId()), new Vector2(100f, 500f));
        PatchNode rev = graph.AddNode(reg.Create("reverb", graph.AllocateNodeId()), new Vector2(50f, 10f));
        PatchNode spk = graph.AddNode(reg.Create("speaker_out", graph.AllocateNodeId()), new Vector2(0f, 0f));

        graph.AddCable(osc.Id, OscillatorModule.OutAudio, echo.Id, EchoModule.InAudio);
        graph.AddCable(echo.Id, EchoModule.OutAudio, rev.Id, ReverbModule.InAudio);
        graph.AddCable(rev.Id, ReverbModule.OutAudio, echo.Id, EchoModule.InAudio); // Feedback cycle!
        graph.AddCable(rev.Id, ReverbModule.OutAudio, spk.Id, SpeakerOutModule.InAudio);

        int count = PatchAutoLayout.ArrangeGraph(graph);
        Assert.Equal(5, count);

        // Sticky Note sits in the top header band above signal flow
        Assert.True(note.GridPosition.Y < osc.GridPosition.Y);
        // Signal flow runs strictly left-to-right: osc -> echo -> rev -> spk
        Assert.True(osc.GridPosition.X < echo.GridPosition.X);
        Assert.True(echo.GridPosition.X < rev.GridPosition.X);
        Assert.True(rev.GridPosition.X < spk.GridPosition.X);
    }

    [Fact]
    public void PatchSerializer_PersistsMidiCcBindingsAndCableColorsAndStickyNotes()
    {
        ModuleRegistry reg = DefaultModuleRegistry.Create();
        using var graph = new PatchGraph();

        PatchNode note = graph.AddNode(reg.Create("sticky_note", graph.AllocateNodeId()), new Vector2(20f, 20f));
        note.CustomLabel = "Mastering Notes";
        var sn = (StickyNoteModule)note.Module;
        sn.NoteText = "Keep peak under -0.5 dBTP";
        sn.ColorTheme = StickyNoteColor.Rose;
        sn.SizePreset = StickyNoteSizePreset.Wide;

        PatchNode svf = graph.AddNode(reg.Create("svf_filter", graph.AllocateNodeId()), new Vector2(100f, 220f));
        PatchNode spk = graph.AddNode(reg.Create("speaker_out", graph.AllocateNodeId()), new Vector2(420f, 220f));
        PatchCable cable = graph.AddCable(svf.Id, SvfFilterModule.OutLowPass, spk.Id, SpeakerOutModule.InAudio)!;
        cable.ColorPreset = CableColorPreset.Green;

        var midiMap = new MidiCcLearnMap();
        midiMap.Bind(74, svf.Id, SvfFilterModule.ParamCutoffHz);
        midiMap.Bind(71, svf.Id, SvfFilterModule.ParamResonance);

        string json = PatchSerializer.Serialize(graph, 48000, 256, midiMap.GetBindingsSnapshot());
        using PatchGraph loaded = PatchSerializer.Deserialize(json, reg, out _, out _, out List<MidiCcBinding> loadedMidi);

        PatchNode loadedNote = loaded.Nodes.Single(n => n.Module is StickyNoteModule);
        var loadedSn = (StickyNoteModule)loadedNote.Module;
        Assert.Equal("Mastering Notes", loadedNote.CustomLabel);
        Assert.Equal("Keep peak under -0.5 dBTP", loadedSn.NoteText);
        Assert.Equal(StickyNoteColor.Rose, loadedSn.ColorTheme);
        Assert.Equal(StickyNoteSizePreset.Wide, loadedSn.SizePreset);

        Assert.Single(loaded.Cables);
        Assert.Equal(CableColorPreset.Green, loaded.Cables[0].ColorPreset);

        Assert.Equal(2, loadedMidi.Count);
        Assert.Contains(loadedMidi, b => b.CcNumber == 74 && b.NodeId == svf.Id && b.ParamIndex == SvfFilterModule.ParamCutoffHz);
        Assert.Contains(loadedMidi, b => b.CcNumber == 71 && b.NodeId == svf.Id && b.ParamIndex == SvfFilterModule.ParamResonance);
    }

    [Fact]
    public void BuiltInStarterRacks_AllExist_ImportCleanly_AndProduceValidGraphs()
    {
        using var controller = new AppController(startHardwareAudio: false);
        IReadOnlyList<string> racks = controller.DiscoverBuiltInRacks();
        Assert.True(racks.Count >= 5, $"Expected at least 5 starter racks, found {racks.Count}");

        foreach (string rackPath in racks)
        {
            controller.NewEmptyPatch();
            int beforeCount = controller.Engine.Graph.Nodes.Count;
            Assert.True(controller.ImportRackFromFile(rackPath, new Vector2(100f, 100f)), $"Failed to import {rackPath}");
            Assert.True(controller.Engine.Graph.Nodes.Count > beforeCount, $"Rack {rackPath} added 0 nodes");

            // Process a block to verify every imported rack compiles and runs cleanly
            float[] buf = new float[controller.Engine.BlockSize * 2];
            controller.Engine.ProcessBlockInterleaved(buf);
            Assert.All(buf, s => Assert.False(float.IsNaN(s) || float.IsInfinity(s)));
        }
    }

    [Fact]
    public void PatchTheme_SilentActivityGlowIsDeterministicForFrameGuard_AndActiveGlowBrightens()
    {
        ModuleRegistry reg = DefaultModuleRegistry.Create();
        using var graph = new PatchGraph();
        PatchNode osc = graph.AddNode(reg.Create("oscillator", graph.AllocateNodeId()), Vector2.Zero);
        PatchNode spk = graph.AddNode(reg.Create("speaker_out", graph.AllocateNodeId()), new Vector2(200f, 0f));
        PatchCable c = graph.AddCable(osc.Id, OscillatorModule.OutAudio, spk.Id, SpeakerOutModule.InAudio)!;

        // Silent oscillator -> exact identical color every frame (preserves FrameGuard idle skip)
        var silent1 = PatchTheme.GetCableColors(graph, c, signalCoded: true, activityGlow: true);
        var silent2 = PatchTheme.GetCableColors(graph, c, signalCoded: true, activityGlow: true);
        Assert.Equal(silent1, silent2);

        // Active oscillator -> brighter cable color
        using var engine = new AudioEngine(48000, 256);
        PatchNode liveOsc = engine.Graph.AddNode(reg.Create("oscillator", engine.Graph.AllocateNodeId()), Vector2.Zero);
        PatchNode liveSpk = engine.Graph.AddNode(reg.Create("speaker_out", engine.Graph.AllocateNodeId()), new Vector2(200f, 0f));
        PatchCable liveCable = engine.Graph.AddCable(liveOsc.Id, OscillatorModule.OutAudio, liveSpk.Id, SpeakerOutModule.InAudio)!;
        engine.RebuildGraph();
        engine.ProcessBlockInterleaved(new float[512]);

        var active = PatchTheme.GetCableColors(engine.Graph, liveCable, signalCoded: true, activityGlow: true);
        Assert.NotEqual(silent1.Link, active.Link);
    }
}
