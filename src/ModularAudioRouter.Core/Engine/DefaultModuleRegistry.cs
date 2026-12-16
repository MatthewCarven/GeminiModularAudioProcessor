using ModularAudioRouter.Core.Modules;

namespace ModularAudioRouter.Core.Engine;

public static class DefaultModuleRegistry
{
    public static ModuleRegistry Create()
    {
        var registry = new ModuleRegistry();

        // Inputs
        registry.Register(new ModuleRegistration(
            "file_reader", "File Reader (FFmpeg)", ModuleCategory.Input,
            "Decodes audio-only data from any audio or video file via FFmpeg.",
            id => new FileReaderModule(id)));

        registry.Register(new ModuleRegistration(
            "audio_input", "Mic / System Input", ModuleCategory.Input,
            "Captures live Windows Microphone or System Audio Loopback via WASAPI.",
            id => new AudioInputModule(id)));

        registry.Register(new ModuleRegistration(
            "oscillator", "Oscillator & Noise", ModuleCategory.Input,
            "Anti-aliased oscillator & noise source with 1V/Oct Pitch CV, FM CV, and Amp CV.",
            id => new OscillatorModule(id)));

        // Control Voltage (CV)
        registry.Register(new ModuleRegistration(
            "lfo", "LFO", ModuleCategory.Cv,
            "Low Frequency Oscillator with 6 shapes, Rate/Depth CV, and bipolar/unipolar outputs.",
            id => new LfoModule(id)));

        registry.Register(new ModuleRegistration(
            "cv_utility", "Env Follower & CV Math", ModuleCategory.Cv,
            "Extracts envelope CV from audio and scales/combines/offsets CV signals.",
            id => new CvUtilityModule(id)));

        // Effects
        registry.Register(new ModuleRegistration(
            "equalizer", "5-Band CV Equalizer", ModuleCategory.Effect,
            "5-band EQ with Spread CV (pitch separation), Shift CV, per-band loudness CV, and live response curve.",
            id => new EqualizerModule(id)));

        registry.Register(new ModuleRegistration(
            "echo", "Echo / Stereo Delay", ModuleCategory.Effect,
            "Smooth fractional stereo / ping-pong delay with Time, Feedback, and Mix CV.",
            id => new EchoModule(id)));

        registry.Register(new ModuleRegistration(
            "reverb", "Stereo Reverb", ModuleCategory.Effect,
            "Schroeder-Moorer algorithmic stereo reverb with Pre-Delay, Freeze, and Room/Mix CV.",
            id => new ReverbModule(id)));

        // Utilities & Monitoring
        registry.Register(new ModuleRegistration(
            "gain_pan", "Gain / Pan / VCA", ModuleCategory.Utility,
            "Volume, constant-power pan, phase invert, mute, and VCA/Auto-Pan CV.",
            id => new GainPanModule(id)));

        registry.Register(new ModuleRegistration(
            "mixer", "4-Ch Stereo Mixer", ModuleCategory.Utility,
            "4-channel stereo mixer with per-channel fader, pan, mute, solo, and master gain.",
            id => new MixerModule(id)));

        registry.Register(new ModuleRegistration(
            "meter_scope", "Meter & Scope", ModuleCategory.Monitor,
            "Pass-through stereo VU/RMS meter and triggered dual-trace Audio + CV oscilloscope.",
            id => new MeterScopeModule(id)));

        // Outputs
        registry.Register(new ModuleRegistration(
            "speaker_out", "Speaker Out", ModuleCategory.Output,
            "Routes stereo audio to Windows WASAPI speakers with volume, mute, and soft limiter.",
            id => new SpeakerOutModule(id)));

        registry.Register(new ModuleRegistration(
            "disk_writer", "Disk Writer (FFmpeg)", ModuleCategory.Output,
            "Records live audio or renders offline to WAV, FLAC, MP3, OGG, Opus, or M4A.",
            id => new DiskWriterModule(id)));

        return registry;
    }
}
