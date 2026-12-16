using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

/// <summary>
/// Pass-through Stereo Real-Time FFT Spectrum Analyzer (2048-point capture ring).
/// Audio thread only copies mono mix into a lock-free rolling buffer; FFT runs cleanly on the UI thread.
/// </summary>
public sealed class SpectrumAnalyzerModule : ModuleBase
{
    public const int InAudio = 0;
    public const int OutAudioThru = 0;

    public const int FftSize = 2048;

    private readonly float[] _ring = new float[FftSize];
    private int _writeIndex;

    public override string TypeId => "spectrum_analyzer";
    public override string DisplayName => "FFT Spectrum Analyzer";
    public override ModuleCategory Category => ModuleCategory.Monitor;

    public SpectrumAnalyzerModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InAudio, "Audio In", PortKind.Audio, PortDirection.Input, "Stereo audio to inspect in frequency domain"),
            ],
            [
                new PortDescriptor(OutAudioThru, "Audio Thru", PortKind.Audio, PortDirection.Output, "Unmodified stereo pass-through"),
            ],
            [])
    { }

    public override void Reset()
    {
        base.Reset();
        Array.Clear(_ring);
        Volatile.Write(ref _writeIndex, 0);
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer input = ctx.GetAudioIn(InAudio);
        AudioBuffer output = ctx.GetAudioOut(OutAudioThru);
        output.CopyFrom(input);

        float[] l = input.Left;
        float[] r = input.Right;
        int w = Volatile.Read(ref _writeIndex);

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            _ring[w] = 0.5f * (l[i] + r[i]);
            w = (w + 1) & (FftSize - 1);
        }

        Volatile.Write(ref _writeIndex, w);
        UpdateAudioMeters(input);
    }

    /// <summary>
    /// Copies the latest 2048 chronological mono samples for UI FFT spectrum plotting.
    /// </summary>
    public void CopyTimeDomainSnapshot(Span<float> destination)
    {
        int count = Math.Min(FftSize, destination.Length);
        int head = Volatile.Read(ref _writeIndex);
        int start = (head - count) & (FftSize - 1);
        for (int i = 0; i < count; i++)
        {
            destination[i] = _ring[(start + i) & (FftSize - 1)];
        }
    }
}
