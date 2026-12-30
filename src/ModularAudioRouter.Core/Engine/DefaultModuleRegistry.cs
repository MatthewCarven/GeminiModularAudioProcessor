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
            "playlist_deck", "Playlist / Jukebox Deck", ModuleCategory.Input,
            "Multi-track FFmpeg playlist deck with folder queue, clickable 96-bin waveform scrubber, Shuffle/Repeat, and 0.5x-2.0x Vinyl or Key-Lock tempo.",
            id => new PlaylistDeckModule(id)));

        registry.Register(new ModuleRegistration(
            "audio_input", "Mic / System Input", ModuleCategory.Input,
            "Captures live Windows Microphone or System Audio Loopback via WASAPI.",
            id => new AudioInputModule(id)));

        registry.Register(new ModuleRegistration(
            "oscillator", "Oscillator & Noise", ModuleCategory.Input,
            "Anti-aliased oscillator & noise source with 1V/Oct Pitch CV, FM CV, and Amp CV.",
            id => new OscillatorModule(id)));

        registry.Register(new ModuleRegistration(
            "kick_drum", "Kick Drum", ModuleCategory.Input,
            "Analog 808/909 kick drum with exponential pitch sweep, beater click, drive, and 1V/Oct pitch CV.",
            id => new KickDrumModule(id)));

        registry.Register(new ModuleRegistration(
            "snare_drum", "Snare Drum", ModuleCategory.Input,
            "Analog snare drum combining dual-modal resonant shell tone and SVF-filtered snare wires.",
            id => new SnareDrumModule(id)));

        registry.Register(new ModuleRegistration(
            "hihat_drum", "Hi-Hat (808 Metal)", ModuleCategory.Input,
            "TR-808 6-oscillator metallic hi-hat with separate Closed/Open triggers and authentic choke.",
            id => new HiHatModule(id)));

        registry.Register(new ModuleRegistration(
            "clap_drum", "Hand Clap", ModuleCategory.Input,
            "Multi-burst analog hand clap with staggered micro-slaps and stereo resonant tail.",
            id => new ClapModule(id)));

        registry.Register(new ModuleRegistration(
            "plucked_string", "Plucked String (K-S)", ModuleCategory.Input,
            "4-voice polyphonic Karplus-Strong waveguide plucked string / acoustic harp with exact RT60 decay and body resonance.",
            id => new PluckedStringModule(id)));

        registry.Register(new ModuleRegistration(
            "chord_synth", "Chord / SuperSaw Synth", ModuleCategory.Input,
            "4-voice polyphonic chord & detuned SuperSaw synth with 10 chord qualities, Chord Type CV, inversions, and sub-oscillator.",
            id => new ChordSynthModule(id)));

        registry.Register(new ModuleRegistration(
            "fm_voice", "2-Op FM Bell / EP", ModuleCategory.Input,
            "4-voice DX7-style 2-operator phase-modulation synth for glassy bells, Rhodes electric piano, and metallic bass.",
            id => new FmVoiceModule(id)));

        registry.Register(new ModuleRegistration(
            "slice_sampler", "8-Pad Slice Sampler", ModuleCategory.Input,
            "MPC-style 8-pad stereo sampler with FFmpeg file loading, live take recording, auto transient slicing, Reverse, Mono Choke, and Pitch CV.",
            id => new SliceSamplerModule(id)));

        registry.Register(new ModuleRegistration(
            "modal_resonator", "Modal Resonator (Rings)", ModuleCategory.Input,
            "4-voice physical-modeling 12-mode resonator (Strings, Marimba, Glass Bell, Metallic Plate, Sitar) excited by external Audio In or internal Strum triggers.",
            id => new ModalResonatorModule(id)));

        registry.Register(new ModuleRegistration(
            "wavetable_synth", "Wavetable Morph Synth", ModuleCategory.Input,
            "4-voice morphing wavetable synth with 6 multi-frame banks (Analog, Vocal Formants, PPG Bell, Acid Growl, Organ, Metallic), WT Pos CV, Unison, and Sub-Osc.",
            id => new WavetableSynthModule(id)));

        registry.Register(new ModuleRegistration(
            "acid_303", "TB-303 Acid Bassline", ModuleCategory.Input,
            "Monophonic acid squelch synth with PolyBLEP Saw/303 Square, 18 dB/oct Diode Ladder filter, authentic Accent & 60 ms Slide, and clickable 16-step pattern.",
            id => new Acid303SynthModule(id)));

        registry.Register(new ModuleRegistration(
            "midi_player", "MIDI File (.mid) Player", ModuleCategory.Input,
            "Standard MIDI File (.mid) player with multi-track isolation, 3 built-in demos, Clock Sync, mini piano-roll, and Top Pitch / Gate / Velocity / Bass CV outs.",
            id => new MidiFilePlayerModule(id)));

        registry.Register(new ModuleRegistration(
            "soundfont_player", "SoundFont (.sf2) Player", ModuleCategory.Input,
            "8-voice polyphonic SoundFont 2 (.sf2) sample synth with preset browser, 4 built-in studio instruments, Cubic Hermite looping, SVF filter, and Vibrato CV.",
            id => new SoundFontPlayerModule(id)));

        // Control Voltage (CV)
        registry.Register(new ModuleRegistration(
            "lfo", "LFO", ModuleCategory.Cv,
            "Low Frequency Oscillator with 6 shapes, Rate/Depth CV, and bipolar/unipolar outputs.",
            id => new LfoModule(id)));

        registry.Register(new ModuleRegistration(
            "cv_utility", "Env Follower & CV Math", ModuleCategory.Cv,
            "Extracts envelope CV from audio and scales/combines/offsets CV signals.",
            id => new CvUtilityModule(id)));

        registry.Register(new ModuleRegistration(
            "clock", "Master Clock", ModuleCategory.Cv,
            "Master BPM clock with swing, pulse width, x1 /2 /4 x2 dividers, and synced reset trigger.",
            id => new ClockModule(id)));

        registry.Register(new ModuleRegistration(
            "sequencer", "Step Sequencer", ModuleCategory.Cv,
            "2-to-16 step CV & Gate sequencer with direction modes, glide, accents, and EOC trigger.",
            id => new SequencerModule(id)));

        registry.Register(new ModuleRegistration(
            "adsr", "ADSR Envelope", ModuleCategory.Cv,
            "Audio-rate Attack/Decay/Sustain/Release envelope generator with exponential curve shaping.",
            id => new AdsrModule(id)));

        registry.Register(new ModuleRegistration(
            "quantizer", "Scale Quantizer", ModuleCategory.Cv,
            "Snaps continuous 1V/Oct pitch CV to musical scales and emits a note-change trigger pulse.",
            id => new QuantizerModule(id)));

        registry.Register(new ModuleRegistration(
            "possibility_seq", "Possibility Seq", ModuleCategory.Cv,
            "16-step gate sequencer with undecided (?) steps, Loop/Latch/Dice modes, and balanced shuffle-bag.",
            id => new PossibilitySeqModule(id)));

        registry.Register(new ModuleRegistration(
            "possibility_selector", "Possibility Selector", ModuleCategory.Cv,
            "1-to-4 gate router whose routes collapse from undecided (?) or subset steps (e.g. 13, 234).",
            id => new PossibilitySelectorModule(id)));

        registry.Register(new ModuleRegistration(
            "keyboard_cv", "Keyboard / MIDI CV", ModuleCategory.Cv,
            "Playable 2-octave on-screen piano, QWERTY keyboard, and Windows USB MIDI-to-CV controller.",
            id => new KeyboardCvModule(id)));

        registry.Register(new ModuleRegistration(
            "voice_to_cv", "Voice-to-CV Tracker", ModuleCategory.Cv,
            "Sing or hum into a mic to drive synths via 1V/Oct Pitch CV, Gate, Voice Envelope, Note Trigger, and Pitch Lock CV.",
            id => new VoiceToCvModule(id)));

        registry.Register(new ModuleRegistration(
            "scene_morph", "Scene Snapshots & Morph", ModuleCategory.Cv,
            "Store up to 8 full-patch parameter snapshots (Scenes A-H) and glide or continuously crossfade every knob across the patch via slider or CV.",
            id => new SceneMorphModule(id)));

        registry.Register(new ModuleRegistration(
            "xy_macro", "XY Pad & Macro Rack", ModuleCategory.Cv,
            "Kaoss-style 2D XY Touchpad + 4-knob multi-target Macro Rack + USB MIDI CC Learn to sweep multiple parameters across any modules simultaneously.",
            id => new XyMacroControllerModule(id)));

        registry.Register(new ModuleRegistration(
            "euclidean_rhythm", "Euclidean Rhythm Gen", ModuleCategory.Cv,
            "4-channel polyrhythmic Bjorklund Euclidean beat generator with concentric geometric rings, per-lane Steps/Hits/Rotate/Prob, and Accent CV.",
            id => new EuclideanRhythmModule(id)));

        registry.Register(new ModuleRegistration(
            "function_gen", "Dual Function Gen (Maths)", ModuleCategory.Cv,
            "Dual Make Noise Maths / Buchla 281 function generator, portamento slew limiter, EOR/EOC triggers, bipolar attenuverters, and Sum / Analog OR mixer.",
            id => new DualFunctionGenModule(id)));

        registry.Register(new ModuleRegistration(
            "turing_machine", "Turing Machine + S&H", ModuleCategory.Cv,
            "16-bit evolving shift-register melody generator (Lock / Mutate / 2x Mirror Slip) with clickable bit LEDs, rhythmic Pulse Gates, and classic Sample & Hold.",
            id => new TuringMachineModule(id)));

        registry.Register(new ModuleRegistration(
            "audio_to_clock", "Audio-to-Clock & Triggers", ModuleCategory.Cv,
            "3-band transient onset detector & PLL tempo tracker that extracts live BPM Beat/Sub Clocks and Kick, Snare, and Hi-Hat triggers from any audio.",
            id => new AudioToClockModule(id)));

        registry.Register(new ModuleRegistration(
            "arpeggiator", "Arpeggiator & Strum CV", ModuleCategory.Cv,
            "1-to-4 octave musical arpeggiator & chord strummer with 10 chord qualities, Up/Down/Ping-Pong/Random/Strum modes, Latch, Accent, and EOC trigger.",
            id => new ArpeggiatorModule(id)));

        registry.Register(new ModuleRegistration(
            "cv_logic", "CV Logic & Bernoulli Gate", ModuleCategory.Cv,
            "Boolean Gate Logic (AND/XOR/OR/NAND/NOR), Analog Window Comparator (LFO/Audio to Gates), and Mutable Branches-style Bernoulli probabilistic coin-flip router.",
            id => new CvLogicBernoulliModule(id)));

        // Effects
        registry.Register(new ModuleRegistration(
            "svf_filter", "Resonant SVF Filter", ModuleCategory.Effect,
            "Zero-delay feedback Cytomic TPT filter with simultaneous LP/BP/HP/Notch, Cutoff/Res CV, and live curve.",
            id => new SvfFilterModule(id)));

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

        registry.Register(new ModuleRegistration(
            "compressor", "Sidechain Compressor", ModuleCategory.Effect,
            "Stereo soft-knee dynamics compressor/limiter with external Sidechain In, live GR meter, and GR CV Out.",
            id => new CompressorModule(id)));

        registry.Register(new ModuleRegistration(
            "chorus", "Chorus / Flanger", ModuleCategory.Effect,
            "Multi-voice stereo Chorus, 4-voice Ensemble, and bipolar-feedback Jet Flanger with Rate/Depth/FB CV.",
            id => new ChorusFlangerModule(id)));

        registry.Register(new ModuleRegistration(
            "distortion", "Saturation & Bitcrusher", ModuleCategory.Effect,
            "Tube/Tape/Hard-Clip/Buchla Wavefolder saturation plus lo-fi bit-depth & downsample crusher with CV.",
            id => new DistortionModule(id)));

        registry.Register(new ModuleRegistration(
            "vocoder", "16-Band Analog Vocoder", ModuleCategory.Effect,
            "16-band cascaded SVF channel vocoder with Formant Shift CV, Vowel Freeze, consonant pass-through, and live band meter.",
            id => new VocoderModule(id)));

        registry.Register(new ModuleRegistration(
            "pitch_shifter", "Pitch Shifter", ModuleCategory.Effect,
            "Real-time stereo dual-head Hann-windowed pitch shifter & shimmer harmonizer with 1V/Oct Pitch CV and MicroPitch detune.",
            id => new PitchShifterModule(id)));

        registry.Register(new ModuleRegistration(
            "granular_cloud", "Granular Cloud", ModuleCategory.Effect,
            "4-second stereo granular freeze & cloud texture looper with 24 overlapping grains, reverse spray, and Position/Pitch/Freeze CV.",
            id => new GranularCloudModule(id)));

        registry.Register(new ModuleRegistration(
            "stereo_imager", "Stereo Imager & Scope", ModuleCategory.Effect,
            "Mid/Side stereo widener with Bass Mono crossover, live Lissajous vectorscope, and phase correlation meter.",
            id => new StereoImagerModule(id)));

        registry.Register(new ModuleRegistration(
            "brickwall_limiter", "Brickwall Limiter + LUFS", ModuleCategory.Effect,
            "Look-ahead true-peak brickwall mastering limiter with ITU-R BS.1770 K-weighted Momentary/Short-Term LUFS meter and GR CV.",
            id => new BrickwallLimiterModule(id)));

        registry.Register(new ModuleRegistration(
            "phaser", "12-Stage Analog Phaser", ModuleCategory.Effect,
            "4/6/8/12-stage stereo all-pass phaser with quadrature LFO, bipolar resonance feedback, and Rate/Center/FB CV.",
            id => new PhaserModule(id)));

        registry.Register(new ModuleRegistration(
            "ring_mod", "Ring Mod & Freq Shifter", ModuleCategory.Effect,
            "4-quadrant analog Ring Modulator (internal/external carrier) and Bode-style Hilbert SSB Frequency Shifter with spiral feedback.",
            id => new RingModFreqShifterModule(id)));

        registry.Register(new ModuleRegistration(
            "spatial_panner", "Auto-Panner & Haas", ModuleCategory.Effect,
            "Stereo auto-panner/tremolo with 5 LFO shapes, Pan/Rate CV, and mono-safe Haas arrival-time spatial widener.",
            id => new SpatialPannerModule(id)));

        registry.Register(new ModuleRegistration(
            "audio_looper", "Stereo Audio Looper", ModuleCategory.Effect,
            "30-second live stereo looper with Record, Overdub, Undo Layer, Reverse, Half-Speed (0.5x), and Clock Quantize.",
            id => new AudioLooperModule(id)));

        registry.Register(new ModuleRegistration(
            "noise_gate", "Studio Noise Gate", ModuleCategory.Effect,
            "Noise gate & downward expander with hysteresis, hold, sidechain key in, key low-cut, and Gate Open CV out.",
            id => new NoiseGateModule(id)));

        registry.Register(new ModuleRegistration(
            "dj_isolator", "DJ Kill-EQ & Filter", ModuleCategory.Effect,
            "Club 3-band phase-coherent Kill-EQ isolator (instant Low/Mid/High kills) + one-knob bipolar resonant DJ Filter.",
            id => new DjIsolatorModule(id)));

        registry.Register(new ModuleRegistration(
            "amp_cab", "Tube Amp & Cab Sim", ModuleCategory.Effect,
            "Multi-stage asymmetric tube preamp (Clean/Crunch/Lead/Fuzz), 3-band Tone Stack, Presence, and 1x12/4x12/2x10 Cab Sim.",
            id => new AmpCabModule(id)));

        registry.Register(new ModuleRegistration(
            "tape_machine", "Reel-to-Reel Tape Deck", ModuleCategory.Effect,
            "Analog reel-to-reel tape with Wow/Flutter, Saturation, Head Bump, Hiss, and momentum-driven Tape Stop CV power-cut.",
            id => new TapeMachineModule(id)));

        registry.Register(new ModuleRegistration(
            "spring_reverb", "Dub Spring Reverb", ModuleCategory.Effect,
            "Vintage surf/dub analog spring tank with 12-stage dispersive metallic drip chirp, slapback pre-delay, and tank drive.",
            id => new SpringReverbModule(id)));

        registry.Register(new ModuleRegistration(
            "karaoke_remover", "Karaoke Vocal Remover", ModuleCategory.Effect,
            "Phase-coherent 3-band Mid/Side LR4 center vocal canceler & acapella isolator with bass preserve and simultaneous Vocal Extract out.",
            id => new KaraokeRemoverModule(id)));

        registry.Register(new ModuleRegistration(
            "vocal_tuner", "Vocal Tuner & Harmonizer", ModuleCategory.Effect,
            "Real-time YIN vocal pitch corrector (subtle polish to hard T-Pain snap) plus 2 stereo-spread diatonic or MIDI-controlled harmony voices.",
            id => new VocalTunerHarmonizerModule(id)));

        registry.Register(new ModuleRegistration(
            "vocal_strip", "Vocal Channel Strip", ModuleCategory.Effect,
            "Studio live vocal chain: Rumble HPF, relative split-band De-Esser, warm LA-2A optical leveler, Presence EQ, and condenser Air Exciter.",
            id => new VocalStripModule(id)));

        registry.Register(new ModuleRegistration(
            "cursed_vocal_trainer", "Cursed Vocal Trainer (DAF)", ModuleCategory.Effect,
            "Delayed Auditory Feedback (SpeechJammer) & pitch-reflex vocal trainer with progressive exposure auto-ramp, organic delay drift, singing Immunity CV, and ear-safety ceiling.",
            id => new CursedVocalTrainerModule(id)));

        registry.Register(new ModuleRegistration(
            "convolution_reverb", "Convolution Reverb (IR)", ModuleCategory.Effect,
            "Real-time FFT partitioned stereo convolution reverb with 5 handcrafted studio IRs (Cathedral, Plate, Room, Cavern, 4x12 Cab) + custom .wav IR loader.",
            id => new ConvolutionReverbModule(id)));

        registry.Register(new ModuleRegistration(
            "spectral_freeze", "Spectral Freeze & Morph", ModuleCategory.Effect,
            "Real-time 1024-pt STFT phase-vocoder spectral freeze, temporal ambient blur, bin shift, tilt, and Audio A/B spectral cross-synthesis morpher.",
            id => new SpectralFreezeModule(id)));

        registry.Register(new ModuleRegistration(
            "glitch_stutter", "Beat-Repeat / Glitch FX", ModuleCategory.Effect,
            "Clock-synced performance micro-looper with Beat Repeat, Reverse Chop, Vinyl Tape Brake, Pitch Staircase, Gated Chop, Hold/Latch, and Auto-Chance.",
            id => new GlitchStutterModule(id)));

        registry.Register(new ModuleRegistration(
            "multiband_ott", "3-Band OTT Multiband Comp", ModuleCategory.Effect,
            "Phase-coherent LR4 3-band upward + downward OTT multiband dynamics processor with noise-floor gate, parallel Depth, Time scale, and per-band gain.",
            id => new MultibandOttModule(id)));

        registry.Register(new ModuleRegistration(
            "vowel_filter", "Vowel / Formant Filter", ModuleCategory.Effect,
            "3-formant parallel Cytomic SVF vocal-tract synthesizer & talkbox with draggable 2D Vowel Pad (I/E/A/O/U), Tract Shift, and Talkbox Grit.",
            id => new VowelFormantFilterModule(id)));

        registry.Register(new ModuleRegistration(
            "binaural_3d", "3D Binaural HRTF Panner", ModuleCategory.Effect,
            "Headphone 360-degree 3D spatializer modeling spherical-head ITD, contralateral head-shadow ILD, pinna elevation notches, front/back cues, distance & auto-orbit.",
            id => new Binaural3DPannerModule(id)));

        registry.Register(new ModuleRegistration(
            "clap_host", "CLAP Plugin Host", ModuleCategory.Effect,
            "Native 64-bit CLAP 1.2 audio plugin host with 1V/Oct Note CV, 4 CV-to-Param modulation slots, built-in parameter sliders, Win32 native GUI, and state recall.",
            id => new ClapPluginHostModule(id)));

        // External CV Bridge
        registry.Register(new ModuleRegistration(
            "osc_bridge", "OSC Bridge (UDP)", ModuleCategory.Cv,
            "Bidirectional OSC 1.0 UDP bridge for TouchOSC, TouchDesigner, Resolume & SuperCollider: 4 OSC-to-CV inputs, 4 CV-to-OSC outputs, and /param/<id>/<key> remote control.",
            id => new OscBridgeModule(id)));

        // Utilities & Monitoring
        registry.Register(new ModuleRegistration(
            "gain_pan", "Gain / Pan / VCA", ModuleCategory.Utility,
            "Volume, constant-power pan, phase invert, mute, and VCA/Auto-Pan CV.",
            id => new GainPanModule(id)));

        registry.Register(new ModuleRegistration(
            "crossfader", "A/B Crossfader", ModuleCategory.Utility,
            "Equal-power / linear / DJ-cut stereo Audio & CV morpher with Morph CV input.",
            id => new CrossfaderModule(id)));

        registry.Register(new ModuleRegistration(
            "mixer", "4-Ch Stereo Mixer", ModuleCategory.Utility,
            "4-channel stereo mixer with per-channel fader, pan, mute, solo, and master gain.",
            id => new MixerModule(id)));

        registry.Register(new ModuleRegistration(
            "studio_mixer_8ch", "8-Ch Studio Aux Mixer", ModuleCategory.Utility,
            "8-channel studio console with per-channel Gain, Pan, Mute, Solo, inline peak meters, and 2 Stereo Aux FX Send/Return buses (Aux A & B).",
            id => new StudioMixer8ChModule(id)));

        registry.Register(new ModuleRegistration(
            "possibility_audio_router", "Possibility Audio Router", ModuleCategory.Utility,
            "Click-free 1-to-4 stereo audio router whose routes collapse on each beat from undecided (?) or subset steps.",
            id => new PossibilityAudioRouterModule(id)));

        registry.Register(new ModuleRegistration(
            "multiband_splitter", "3-Band LR4 Splitter", ModuleCategory.Utility,
            "Phase-coherent 24 dB/oct Linkwitz-Riley 3-band crossover splitter (Low / Mid / High / Sum) with per-band gain, mute, solo, and live curve.",
            id => new MultibandSplitterModule(id)));

        registry.Register(new ModuleRegistration(
            "sticky_note", "Sticky Note", ModuleCategory.Utility,
            "Zero-CPU color-coded annotation card for documenting signal chains, tuning notes, and live performance cues.",
            id => new StickyNoteModule(id)));

        registry.Register(new ModuleRegistration(
            "subpatch", "Sub-Patch Rack", ModuleCategory.Utility,
            "Collapsible composite Rack encapsulating multiple modules with exposed Audio/CV pins and 8 assignable Macro knobs.",
            id => new SubPatchModule(id, registry)));

        registry.Register(new ModuleRegistration(
            "meter_scope", "Meter & Scope", ModuleCategory.Monitor,
            "Pass-through stereo VU/RMS meter and triggered dual-trace Audio + CV oscilloscope.",
            id => new MeterScopeModule(id)));

        registry.Register(new ModuleRegistration(
            "spectrum_analyzer", "FFT Spectrum Analyzer", ModuleCategory.Monitor,
            "Real-time 2048-pt 20 Hz - 20 kHz FFT spectrum analyzer with peak hold and dominant pitch readout.",
            id => new SpectrumAnalyzerModule(id)));

        registry.Register(new ModuleRegistration(
            "spectrogram", "Spectrogram Waterfall", ModuleCategory.Monitor,
            "Real-time scrolling 96x64 log-frequency FFT waterfall heat-map with 4 color palettes, Freeze, and hover Hz/Note crosshair.",
            id => new SpectrogramModule(id)));

        // Outputs
        registry.Register(new ModuleRegistration(
            "speaker_out", "Speaker Out", ModuleCategory.Output,
            "Routes stereo audio to Windows WASAPI speakers with volume, mute, and soft limiter.",
            id => new SpeakerOutModule(id)));

        registry.Register(new ModuleRegistration(
            "disk_writer", "Disk Writer (FFmpeg)", ModuleCategory.Output,
            "Records live audio or renders offline to WAV, FLAC, MP3, OGG, Opus, or M4A.",
            id => new DiskWriterModule(id)));

        registry.Register(new ModuleRegistration(
            "stem_writer", "6-Track Stem Writer", ModuleCategory.Output,
            "Sample-locked 6-bus synchronized multi-track stem recorder (Live & Offline) for exporting Vocals, Drums, Bass, Synth, FX, and Master stems.",
            id => new StemWriterModule(id)));

        registry.Register(new ModuleRegistration(
            "midi_out", "MIDI Out (USB / Virtual)", ModuleCategory.Output,
            "CV-to-MIDI bridge sending 1V/Oct Notes, Velocity, 24 PPQN MIDI Clock, and 2 CC Mod streams to USB hardware synths or DAWs via virtual MIDI ports.",
            id => new MidiOutModule(id)));

        return registry;
    }
}
