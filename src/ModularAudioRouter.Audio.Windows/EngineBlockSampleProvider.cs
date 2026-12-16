using ModularAudioRouter.Core.Engine;
using NAudio.Wave;

namespace ModularAudioRouter.Audio.Windows;

/// <summary>
/// Adapts arbitrary NAudio/WASAPI pull chunk sizes to the engine's fixed BlockSize
/// with zero per-call heap allocations and sample-exact continuity.
/// </summary>
public sealed class EngineBlockSampleProvider : ISampleProvider
{
    private readonly AudioEngine _engine;
    private float[] _blockBuffer;
    private int _readOffset;
    private int _validSamples;

    public WaveFormat WaveFormat { get; }

    public EngineBlockSampleProvider(AudioEngine engine)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(engine.SampleRate, 2);
        _blockBuffer = new float[engine.BlockSize * 2];
    }

    public int Read(Span<float> buffer)
    {
        int count = buffer.Length;
        int remaining = count;
        int dstPos = 0;
        int engineFloats = _engine.BlockSize * 2;
        if (_blockBuffer.Length != engineFloats)
        {
            _blockBuffer = new float[engineFloats];
            _readOffset = 0;
            _validSamples = 0;
        }

        while (remaining > 0)
        {
            if (_readOffset >= _validSamples)
            {
                _engine.ProcessBlockInterleaved(_blockBuffer);
                _readOffset = 0;
                _validSamples = engineFloats;
            }

            int available = _validSamples - _readOffset;
            int toCopy = Math.Min(available, remaining);
            _blockBuffer.AsSpan(_readOffset, toCopy).CopyTo(buffer.Slice(dstPos, toCopy));
            _readOffset += toCopy;
            dstPos += toCopy;
            remaining -= toCopy;
        }

        return count;
    }

    public int Read(float[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
}
