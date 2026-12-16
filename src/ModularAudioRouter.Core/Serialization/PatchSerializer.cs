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

    public static PatchDocument ToDocument(PatchGraph graph, int sampleRate, int blockSize)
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
            };

            foreach (Vector2 pt in loose.BendPoints)
            {
                dto.BendPoints.Add(new PointDto { X = pt.X, Y = pt.Y });
            }

            doc.LooseCables.Add(dto);
        }

        return doc;
    }

    public static string Serialize(PatchGraph graph, int sampleRate = AudioConstants.DefaultSampleRate, int blockSize = AudioConstants.DefaultBlockSize)
    {
        PatchDocument doc = ToDocument(graph, sampleRate, blockSize);
        return JsonSerializer.Serialize(doc, JsonOptions);
    }

    public static PatchGraph Deserialize(
        string json,
        ModuleRegistry registry,
        out int sampleRate,
        out int blockSize)
    {
        PatchDocument? doc = JsonSerializer.Deserialize<PatchDocument>(json, JsonOptions)
            ?? throw new InvalidDataException("Patch JSON could not be deserialized.");

        if (doc.SchemaVersion > 1)
        {
            throw new NotSupportedException($"Unsupported patch schema version {doc.SchemaVersion}.");
        }

        sampleRate = doc.SampleRate > 0 ? doc.SampleRate : AudioConstants.DefaultSampleRate;
        blockSize = doc.BlockSize > 0 ? doc.BlockSize : AudioConstants.DefaultBlockSize;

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

                if (dto.CustomState.HasValue && dto.CustomState.Value.ValueKind == JsonValueKind.Object)
                {
                    module.ReadCustomState(dto.CustomState.Value);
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

                if (loose is not null && looseDto.BendPoints is not null)
                {
                    foreach (PointDto pt in looseDto.BendPoints)
                    {
                        loose.BendPoints.Add(new Vector2(pt.X, pt.Y));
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

    private static JsonElement? CaptureCustomState(IAudioModule module)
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
