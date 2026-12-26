using System.Numerics;
using Hexa.NET.ImGui;
using ImPatch;
using ModularAudioRouter.App;
using ModularAudioRouter.App.UI;
using ModularAudioRouter.Core.Engine;
using ModularAudioRouter.Core.Modules;

namespace ModularAudioRouter.Tests.UI;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class HeadlessImGuiCollection
{
    public const string Name = "Headless ImGui Collection";
}

[Collection(HeadlessImGuiCollection.Name)]
public sealed class HeadlessPatchCanvasTests
{
    [Fact]
    public void PatchCanvasRendersAll13ModulesCablesFeedbackAndVisualizersHeadless()
    {
        ImGuiContextPtr ctx = CreateHeadlessContext(new Vector2(1400f, 900f));
        NodeEditor.CreateContext();
        try
        {
            PatchTheme.ApplyDefaultImPatchStyle();
            using var controller = new AppController(startHardwareAudio: false);
            controller.Engine.Graph.Clear(disposeModules: true);

            // Spawn every single one of the 13 registered modules
            float x = 20f;
            float y = 20f;
            var created = new Dictionary<string, PatchNode>();
            foreach (ModuleRegistration reg in controller.Registry.Registrations)
            {
                PatchNode node = controller.AddModule(reg.TypeId, new Vector2(x, y), recordUndo: false);
                created[reg.TypeId] = node;
                x += 260f;
                if (x > 1100f)
                {
                    x = 20f;
                    y += 280f;
                }
            }

            // Wire Audio, CV, and a Feedback loop!
            controller.TryCreateCable(
                PinIdCodec.Encode(created["lfo"].Id, PortDirection.Output, LfoModule.OutCv),
                PinIdCodec.Encode(created["oscillator"].Id, PortDirection.Input, OscillatorModule.InPitchCv));
            controller.TryCreateCable(
                PinIdCodec.Encode(created["lfo"].Id, PortDirection.Output, LfoModule.OutCv),
                PinIdCodec.Encode(created["equalizer"].Id, PortDirection.Input, EqualizerModule.InSpreadCv));
            controller.TryCreateCable(
                PinIdCodec.Encode(created["oscillator"].Id, PortDirection.Output, OscillatorModule.OutAudio),
                PinIdCodec.Encode(created["equalizer"].Id, PortDirection.Input, EqualizerModule.InAudio));
            controller.TryCreateCable(
                PinIdCodec.Encode(created["equalizer"].Id, PortDirection.Output, EqualizerModule.OutAudio),
                PinIdCodec.Encode(created["echo"].Id, PortDirection.Input, EchoModule.InAudio));
            // Feedback loop: Echo -> Equalizer!
            controller.TryCreateCable(
                PinIdCodec.Encode(created["echo"].Id, PortDirection.Output, EchoModule.OutAudio),
                PinIdCodec.Encode(created["equalizer"].Id, PortDirection.Input, EqualizerModule.InAudio));
            controller.TryCreateCable(
                PinIdCodec.Encode(created["echo"].Id, PortDirection.Output, EchoModule.OutAudio),
                PinIdCodec.Encode(created["meter_scope"].Id, PortDirection.Input, MeterScopeModule.InAudio));
            controller.TryCreateCable(
                PinIdCodec.Encode(created["meter_scope"].Id, PortDirection.Output, MeterScopeModule.OutAudioThru),
                PinIdCodec.Encode(created["speaker_out"].Id, PortDirection.Input, SpeakerOutModule.InAudio));
            controller.TryCreateCable(
                PinIdCodec.Encode(created["meter_scope"].Id, PortDirection.Output, MeterScopeModule.OutAudioThru),
                PinIdCodec.Encode(created["disk_writer"].Id, PortDirection.Input, DiskWriterModule.InAudio));

            // Also test bend points, junction branch, custom cable color, Sticky Note & loose cable
            PatchCable trunk = controller.Engine.Graph.Cables[0];
            trunk.BendPoints.Add(new Vector2(200f, 150f));
            trunk.ColorPreset = CableColorPreset.Purple;
            PatchCable branch = controller.Engine.Graph.Cables[1];
            branch.TrunkLinkId = trunk.Id;
            branch.TrunkPointIndex = 0;

            controller.AddLooseCable(
                PinIdCodec.Encode(created["lfo"].Id, PortDirection.Output, LfoModule.OutInvCv),
                new Vector2(300f, 400f));

            // Test Sticky Note custom label + text and a live MIDI CC binding shown in Settings
            created["sticky_note"].CustomLabel = "Live Test Note";
            ((StickyNoteModule)created["sticky_note"].Module).ColorTheme = StickyNoteColor.Teal;
            controller.MidiLearnMap.Bind(74, created["oscillator"].Id, OscillatorModule.ParamFreqHz);

            // Process a couple of audio blocks so meters, EQ curve, spectrum, and scope have live data
            float[] audioOut = new float[controller.Engine.BlockSize * 2];
            controller.Engine.ProcessBlockInterleaved(audioOut);
            controller.Engine.ProcessBlockInterleaved(audioOut);

            var canvas = new PatchCanvasView();
            var offlineModal = new OfflineRenderModal();
            var batchModal = new BatchRenderModal();
            var settingsModal = new AudioSettingsModal();

            // Exercise ValueInputPopup headless rendering (double-click numeric editor)
            ModularAudioRouter.App.UI.Widgets.ValueInputPopup.Open(
                "Oscillator & Noise — Frequency",
                440f, 20f, 8000f, 220f, ValueInputKind.Float, "Hz",
                _ => { },
                commitUndo: false,
                new Vector2(300f, 300f));

            // Render 3 full frames headless (warms ImPatch pools & exercises swing/sag/junctions/labels/colors/minimap/popups)
            for (int frame = 0; frame < 3; frame++)
            {
                ImGui.NewFrame();
                TopToolbarView.RenderMenuBar(controller);
                ImGui.SetNextWindowPos(new Vector2(0f, 24f));
                ImGui.SetNextWindowSize(new Vector2(1400f, 876f));
                if (ImGui.Begin("Modular Patchbay"))
                {
                    TopToolbarView.RenderTransportStrip(controller);
                    ImGui.Separator();
                    canvas.Render(controller, 1f / 60f);
                }
                ImGui.End();
                offlineModal.Render(controller);
                batchModal.Render(controller);
                settingsModal.Render(controller);
                ImGui.Render();
            }

            Assert.Equal(64, controller.Engine.Graph.Nodes.Count);
            Assert.Contains(controller.Engine.Graph.Cables, c => c.IsFeedback);
        }
        finally
        {
            NodeEditor.DestroyContext();
            ImGui.DestroyContext(ctx);
        }
    }

    private static ImGuiContextPtr CreateHeadlessContext(Vector2 displaySize)
    {
        ImGuiContextPtr context = ImGui.CreateContext();
        ImGui.SetCurrentContext(context);
        ImGuiIOPtr io = ImGui.GetIO();
        typeof(ImGuiIOPtr).GetProperty("IniFilename")!.SetValue(io, null);
        typeof(ImFontAtlasPtr).GetMethod("AddFontDefault", Type.EmptyTypes)!.Invoke(io.Fonts, null);
        io.BackendFlags |= ImGuiBackendFlags.RendererHasTextures;
        io.DisplaySize = displaySize;
        io.DeltaTime = 1f / 60f;
        return context;
    }
}
