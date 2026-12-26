using System.Text.Json;

namespace ModularAudioRouter.Core.Serialization;

public sealed class PatchDocument
{
    public int SchemaVersion { get; set; } = 1;
    public int SampleRate { get; set; } = Engine.AudioConstants.DefaultSampleRate;
    public int BlockSize { get; set; } = Engine.AudioConstants.DefaultBlockSize;
    public List<PatchNodeDto> Nodes { get; set; } = [];
    public List<PatchCableDto> Cables { get; set; } = [];
    public List<LooseCableDto> LooseCables { get; set; } = [];
    public List<MidiCcBindingDto>? MidiCcBindings { get; set; }
}

public sealed class MidiCcBindingDto
{
    public int CcNumber { get; set; }
    public int NodeId { get; set; }
    public string ParamKey { get; set; } = string.Empty;
}

public sealed class PatchNodeDto
{
    public int Id { get; set; }
    public string TypeId { get; set; } = string.Empty;
    public string? CustomLabel { get; set; }
    public float X { get; set; }
    public float Y { get; set; }
    public bool Bypassed { get; set; }
    public Dictionary<string, float> Parameters { get; set; } = [];
    public JsonElement? CustomState { get; set; }
}

public sealed class PatchCableDto
{
    public int Id { get; set; }
    public int SourceNodeId { get; set; }
    public int SourcePortIndex { get; set; }
    public int TargetNodeId { get; set; }
    public int TargetPortIndex { get; set; }
    public List<PointDto> BendPoints { get; set; } = [];
    public int? TrunkLinkId { get; set; }
    public int? TrunkPointIndex { get; set; }
    public string? Color { get; set; }
}

public sealed class LooseCableDto
{
    public int Id { get; set; }
    public int SourceNodeId { get; set; }
    public int SourcePortIndex { get; set; }
    public PointDto FreeEnd { get; set; } = new();
    public List<PointDto> BendPoints { get; set; } = [];
    public string? Color { get; set; }
}

public sealed class PointDto
{
    public float X { get; set; }
    public float Y { get; set; }
}
