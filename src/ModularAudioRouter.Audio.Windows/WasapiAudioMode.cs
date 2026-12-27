namespace ModularAudioRouter.Audio.Windows;

/// <summary>
/// Windows WASAPI audio engine transport mode.
/// </summary>
public enum WasapiAudioMode
{
    /// <summary>Standard Windows audio mixer shared mode (multi-app friendly).</summary>
    Shared = 0,

    /// <summary>Windows 10+ IAudioClient3 shared low-latency mode (~2.6–5.3 ms without locking out other apps).</summary>
    LowLatencyShared = 1,

    /// <summary>Direct WASAPI Exclusive hardware bypass (sub-10 ms for live guitar/vocals; auto-falls back if busy).</summary>
    Exclusive = 2,
}
