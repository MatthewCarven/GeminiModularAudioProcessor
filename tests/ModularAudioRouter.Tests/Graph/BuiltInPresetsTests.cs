using ModularAudioRouter.Core.Engine;
using ModularAudioRouter.Core.Serialization;

namespace ModularAudioRouter.Tests.Graph;

public sealed class BuiltInPresetsTests
{
    [Fact]
    public void AllBuiltInStarterPresetsDeserializeCompileAndProcessCleanly()
    {
        string presetsDir = Path.Combine(AppContext.BaseDirectory, "presets");
        Assert.True(Directory.Exists(presetsDir), $"Expected presets directory at {presetsDir}");

        string[] presetFiles = Directory.GetFiles(presetsDir, "*.patch.json");
        Assert.Equal(23, presetFiles.Length);

        ModuleRegistry registry = DefaultModuleRegistry.Create();

        foreach (string file in presetFiles)
        {
            string json = File.ReadAllText(file);
            using PatchGraph loaded = PatchSerializer.Deserialize(json, registry, out int sr, out int bs);
            Assert.NotEmpty(loaded.Nodes);
            Assert.NotEmpty(loaded.Cables);

            var fbPool = new FeedbackBufferPool(bs);
            CompiledGraph compiled = GraphCompiler.Compile(loaded, sr, bs, fbPool);
            Assert.Equal(loaded.Nodes.Count, compiled.ExecutionOrder.Count);

            if (Path.GetFileName(file).StartsWith("04_"))
            {
                Assert.Contains(loaded.Cables, c => c.IsFeedback);
            }

            float[] l = new float[bs];
            float[] r = new float[bs];
            for (int b = 0; b < 20; b++)
            {
                compiled.ProcessBlock(l, r);
                for (int i = 0; i < bs; i++)
                {
                    Assert.True(float.IsFinite(l[i]));
                    Assert.True(float.IsFinite(r[i]));
                }
            }
        }
    }
}
