namespace ModularAudioRouter.Core.Plugins;

public sealed record ClapPluginDescriptorInfo(
    string FilePath,
    string PluginId,
    string Name,
    string Vendor,
    string Version,
    string Description,
    bool IsInstrument);

public sealed record ClapParameterDescriptor(
    uint Id,
    string Name,
    string ModulePath,
    double MinValue,
    double MaxValue,
    double DefaultValue,
    bool IsStepped,
    bool IsReadOnly,
    nint Cookie);

public enum ClapPendingEventKind : byte
{
    NoteOn = 0,
    NoteOff = 1,
    ParamValue = 2,
}

public readonly record struct ClapPendingEvent(
    ClapPendingEventKind Kind,
    uint SampleOffset,
    int NoteKey,
    double Velocity,
    uint ParamId,
    nint ParamCookie,
    double ParamValue);

/// <summary>
/// Host abstraction over a loaded CLAP plugin instance (real native C-ABI DLL or deterministic test backend).
/// </summary>
public interface IClapHostInstance : IDisposable
{
    ClapPluginDescriptorInfo Descriptor { get; }
    IReadOnlyList<ClapParameterDescriptor> Parameters { get; }
    bool SupportsNativeGui { get; }
    bool IsNativeGuiOpen { get; }

    void Prepare(int sampleRate, int maxBlockSize);
    void Reset();

    void Process(
        ReadOnlySpan<float> inL,
        ReadOnlySpan<float> inR,
        Span<float> outL,
        Span<float> outR,
        ReadOnlySpan<ClapPendingEvent> events,
        int frames);

    double GetParameterValue(uint paramId);
    void SetParameterValue(uint paramId, double value);
    string FormatParameterValue(uint paramId, double value);

    byte[]? SaveState();
    bool LoadState(ReadOnlySpan<byte> stateBytes);

    bool OpenNativeGui(string windowTitle);
    void CloseNativeGui();
    void PollMainThread();
}
