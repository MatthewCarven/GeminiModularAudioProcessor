using System.Numerics;
using System.Text.Json;
using ModularAudioRouter.Core.Engine;
using ModularAudioRouter.Core.Serialization;

namespace ModularAudioRouter.Tests.Graph;

public sealed class PatchSerializationTests
{
    private sealed class DummyStatefulModule : ModuleBase
    {
        public string Note { get; set; } = string.Empty;

        public DummyStatefulModule(int id)
            : base(
                id,
                [new PortDescriptor(0, "In", PortKind.Audio, PortDirection.Input)],
                [new PortDescriptor(0, "Out", PortKind.Audio, PortDirection.Output)],
                [
                    new ParameterDescriptor(0, "gain", "Gain", -60f, 12f, 0f, "dB"),
                    new ParameterDescriptor(1, "mix", "Mix", 0f, 1f, 0.5f),
                ])
        { }

        public override string TypeId => "dummy_stateful";
        public override string DisplayName => "Dummy";
        public override ModuleCategory Category => ModuleCategory.Effect;
        public override bool SupportsBypass => true;

        public override void Process(in ProcessContext ctx) { }

        public override void WriteCustomState(Utf8JsonWriter writer)
        {
            if (!string.IsNullOrEmpty(Note))
            {
                writer.WriteString("note", Note);
            }
        }

        public override void ReadCustomState(JsonElement element)
        {
            if (element.TryGetProperty("note", out JsonElement prop) && prop.ValueKind == JsonValueKind.String)
            {
                Note = prop.GetString() ?? string.Empty;
            }
        }
    }

    [Fact]
    public void FullPatchRoundTripPreservesNodesParamsCustomStateCablesBendPointsAndLooseEnds()
    {
        var registry = new ModuleRegistry();
        registry.Register(new ModuleRegistration(
            "dummy_stateful",
            "Dummy",
            ModuleCategory.Effect,
            "Test module",
            id => new DummyStatefulModule(id)));

        using var original = new PatchGraph();
        var m1 = new DummyStatefulModule(1) { Note = "hello_patch", Bypassed = true };
        m1.SetParameter(0, -6.5f);
        m1.SetParameter(1, 0.82f);

        var m2 = new DummyStatefulModule(2);
        m2.SetParameter(0, 3.0f);

        PatchNode n1 = original.AddNode(m1, new Vector2(120f, 240f));
        n1.CustomLabel = "Lead FX";
        original.AddNode(m2, new Vector2(460f, 240f));

        PatchCable cable = original.AddCable(1, 0, 2, 0)!;
        cable.BendPoints.Add(new Vector2(280f, 300f));
        cable.BendPoints.Add(new Vector2(360f, 180f));

        LoosePatchCable loose = original.AddLooseCable(2, 0, new Vector2(640f, 310f))!;
        loose.BendPoints.Add(new Vector2(560f, 290f));

        string json = PatchSerializer.Serialize(original, sampleRate: 44100, blockSize: 512);

        using PatchGraph restored = PatchSerializer.Deserialize(json, registry, out int sr, out int bs);
        Assert.Equal(44100, sr);
        Assert.Equal(512, bs);
        Assert.Equal(2, restored.Nodes.Count);
        Assert.Single(restored.Cables);
        Assert.Single(restored.LooseCables);

        PatchNode rn1 = restored.FindNode(1)!;
        Assert.Equal("Lead FX", rn1.CustomLabel);
        Assert.Equal(new Vector2(120f, 240f), rn1.GridPosition);
        Assert.True(rn1.Module.Bypassed);
        Assert.Equal(-6.5f, rn1.Module.GetParameter(0), precision: 4);
        Assert.Equal(0.82f, rn1.Module.GetParameter(1), precision: 4);
        Assert.Equal("hello_patch", ((DummyStatefulModule)rn1.Module).Note);

        PatchCable rc = restored.Cables[0];
        Assert.Equal(2, rc.BendPoints.Count);
        Assert.Equal(new Vector2(280f, 300f), rc.BendPoints[0]);

        LoosePatchCable rl = restored.LooseCables[0];
        Assert.Equal(new Vector2(640f, 310f), rl.FreeEndGridPosition);
        Assert.Single(rl.BendPoints);
    }
}
