using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Serialization;

public static class PatchSerializer
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static PatchDocument ToDocument(
        PatchGraph graph,
        int sampleRate,
        int blockSize,
        IReadOnlyList<MidiCcBinding>? midiCcBindings = null)
    {
        var doc = new PatchDocument
        {
            SchemaVersion = 1,
            SampleRate = sampleRate,
            BlockSize = blockSize,
        };

        foreach (PatchNode node in graph.Nodes)
        {
            var dto = new PatchNodeDto
            {
                Id = node.Id,
                TypeId = node.Module.TypeId,
                CustomLabel = node.CustomLabel,
                X = node.GridPosition.X,
                Y = node.GridPosition.Y,
                Bypassed = node.Module.Bypassed,
            };

            IReadOnlyList<ParameterDescriptor> paramDescs = node.Module.Parameters;
            for (int i = 0; i < paramDescs.Count; i++)
            {
                dto.Parameters[paramDescs[i].Key] = node.Module.GetParameter(i);
            }

            JsonElement? custom = CaptureCustomState(node.Module);
            if (custom.HasValue)
            {
                dto.CustomState = custom;
            }

            doc.Nodes.Add(dto);
        }

        foreach (PatchCable cable in graph.Cables)
        {
            var dto = new PatchCableDto
            {
                Id = cable.Id,
                SourceNodeId = cable.SourceNodeId,
                SourcePortIndex = cable.SourcePortIndex,
                TargetNodeId = cable.TargetNodeId,
                TargetPortIndex = cable.TargetPortIndex,
                TrunkLinkId = cable.TrunkLinkId,
                TrunkPointIndex = cable.TrunkLinkId.HasValue ? cable.TrunkPointIndex : null,
                Color = cable.ColorPreset != CableColorPreset.Auto ? cable.ColorPreset.ToString() : null,
            };

            foreach (Vector2 pt in cable.BendPoints)
            {
                dto.BendPoints.Add(new PointDto { X = pt.X, Y = pt.Y });
            }

            doc.Cables.Add(dto);
        }

        foreach (LoosePatchCable loose in graph.LooseCables)
        {
            var dto = new LooseCableDto
            {
                Id = loose.Id,
                SourceNodeId = loose.SourceNodeId,
                SourcePortIndex = loose.SourcePortIndex,
                FreeEnd = new PointDto { X = loose.FreeEndGridPosition.X, Y = loose.FreeEndGridPosition.Y },
                Color = loose.ColorPreset != CableColorPreset.Auto ? loose.ColorPreset.ToString() : null,
            };

            foreach (Vector2 pt in loose.BendPoints)
            {
                dto.BendPoints.Add(new PointDto { X = pt.X, Y = pt.Y });
            }

            doc.LooseCables.Add(dto);
        }

        if (midiCcBindings is { Count: > 0 })
        {
            var list = new List<MidiCcBindingDto>(midiCcBindings.Count);
            foreach (MidiCcBinding b in midiCcBindings)
            {
                PatchNode? node = graph.FindNode(b.NodeId);
                if (node is null || (uint)b.ParamIndex >= (uint)node.Module.Parameters.Count)
                {
                    continue;
                }

                list.Add(new MidiCcBindingDto
                {
                    CcNumber = b.CcNumber,
                    NodeId = b.NodeId,
                    ParamKey = node.Module.Parameters[b.ParamIndex].Key,
                });
            }

            if (list.Count > 0)
            {
                doc.MidiCcBindings = list;
            }
        }

        return doc;
    }

    public static string Serialize(
        PatchGraph graph,
        int sampleRate = AudioConstants.DefaultSampleRate,
        int blockSize = AudioConstants.DefaultBlockSize,
        IReadOnlyList<MidiCcBinding>? midiCcBindings = null)
    {
        PatchDocument doc = ToDocument(graph, sampleRate, blockSize, midiCcBindings);
        return JsonSerializer.Serialize(doc, JsonOptions);
    }

    public static PatchGraph Deserialize(
        string json,
        ModuleRegistry registry,
        out int sampleRate,
        out int blockSize) =>
        Deserialize(json, registry, out sampleRate, out blockSize, out _);

    public static PatchGraph Deserialize(
        string json,
        ModuleRegistry registry,
        out int sampleRate,
        out int blockSize,
        out List<MidiCcBinding> midiCcBindings)
    {
        PatchDocument? doc = JsonSerializer.Deserialize<PatchDocument>(json, JsonOptions)
            ?? throw new InvalidDataException("Patch JSON could not be deserialized.");

        if (doc.SchemaVersion > 1)
        {
            throw new NotSupportedException($"Unsupported patch schema version {doc.SchemaVersion}.");
        }

        sampleRate = doc.SampleRate > 0 ? doc.SampleRate : AudioConstants.DefaultSampleRate;
        blockSize = doc.BlockSize > 0 ? doc.BlockSize : AudioConstants.DefaultBlockSize;
        midiCcBindings = [];

        var graph = new PatchGraph();
        try
        {
            foreach (PatchNodeDto dto in doc.Nodes)
            {
                if (!registry.TryGet(dto.TypeId, out _))
                {
                    continue;
                }

                IAudioModule module = registry.Create(dto.TypeId, dto.Id);
                module.Bypassed = dto.Bypassed;

                if (dto.CustomState.HasValue && dto.CustomState.Value.ValueKind == JsonValueKind.Object)
                {
                    module.ReadCustomState(dto.CustomState.Value);
                }

                if (dto.Parameters is not null)
                {
                    IReadOnlyList<ParameterDescriptor> paramDescs = module.Parameters;
                    for (int i = 0; i < paramDescs.Count; i++)
                    {
                        if (dto.Parameters.TryGetValue(paramDescs[i].Key, out float val))
                        {
                            module.SetParameter(i, val);
                        }
                    }
                }

                PatchNode added = graph.AddNode(module, new Vector2(dto.X, dto.Y));
                added.CustomLabel = dto.CustomLabel;
            }

            foreach (PatchCableDto cableDto in doc.Cables)
            {
                PatchCable? cable = graph.AddCable(
                    cableDto.SourceNodeId,
                    cableDto.SourcePortIndex,
                    cableDto.TargetNodeId,
                    cableDto.TargetPortIndex,
                    cableDto.Id);

                if (cable is not null)
                {
                    cable.TrunkLinkId = cableDto.TrunkLinkId;
                    cable.TrunkPointIndex = cableDto.TrunkPointIndex ?? 0;
                    cable.ColorPreset = ParseCableColor(cableDto.Color);
                    if (cableDto.BendPoints is not null)
                    {
                        foreach (PointDto pt in cableDto.BendPoints)
                        {
                            cable.BendPoints.Add(new Vector2(pt.X, pt.Y));
                        }
                    }
                }
            }

            foreach (LooseCableDto looseDto in doc.LooseCables)
            {
                LoosePatchCable? loose = graph.AddLooseCable(
                    looseDto.SourceNodeId,
                    looseDto.SourcePortIndex,
                    new Vector2(looseDto.FreeEnd.X, looseDto.FreeEnd.Y),
                    looseDto.Id);

                if (loose is not null)
                {
                    loose.ColorPreset = ParseCableColor(looseDto.Color);
                    if (looseDto.BendPoints is not null)
                    {
                        foreach (PointDto pt in looseDto.BendPoints)
                        {
                            loose.BendPoints.Add(new Vector2(pt.X, pt.Y));
                        }
                    }
                }
            }

            if (doc.MidiCcBindings is { Count: > 0 })
            {
                foreach (MidiCcBindingDto bDto in doc.MidiCcBindings)
                {
                    PatchNode? node = graph.FindNode(bDto.NodeId);
                    if (node is null || string.IsNullOrWhiteSpace(bDto.ParamKey))
                    {
                        continue;
                    }

                    IReadOnlyList<ParameterDescriptor> pDescs = node.Module.Parameters;
                    for (int i = 0; i < pDescs.Count; i++)
                    {
                        if (string.Equals(pDescs[i].Key, bDto.ParamKey, StringComparison.Ordinal))
                        {
                            midiCcBindings.Add(new MidiCcBinding(Math.Clamp(bDto.CcNumber, 0, 127), node.Id, i));
                            break;
                        }
                    }
                }
            }

            return graph;
        }
        catch
        {
            graph.Dispose();
            throw;
        }
    }

    internal static CableColorPreset ParseCableColor(string? colorName) =>
        !string.IsNullOrWhiteSpace(colorName) && Enum.TryParse<CableColorPreset>(colorName, ignoreCase: true, out CableColorPreset parsed)
            ? parsed
            : CableColorPreset.Auto;

    internal static JsonElement? CaptureCustomState(IAudioModule module)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            module.WriteCustomState(writer);
            writer.WriteEndObject();
        }

        string text = Encoding.UTF8.GetString(stream.ToArray());
        if (text == "{}")
        {
            return null;
        }

        using var doc = JsonDocument.Parse(text);
        return doc.RootElement.Clone();
    }
}
