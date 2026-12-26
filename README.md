# Gemini Modular Audio Router

[![Build, Test & Release Windows Executable](https://github.com/MatthewCarven/GeminiModularAudioProcessor/actions/workflows/build-and-release.yml/badge.svg)](https://github.com/MatthewCarven/GeminiModularAudioProcessor/actions/workflows/build-and-release.yml)

A native **.NET 10 (C#)** real-time **Modular Audio & Control Voltage (CV) Router** with an interactive visual patchbay canvas powered by [ImPatch](https://github.com/MatthewCarven/ImPatch) (`Hexa.NET.ImGui 2.2.9` + SDL3 + OpenGL3), Windows WASAPI I/O via `NAudio.Wasapi 3.3.0`, and audio-only media decoding & multi-format disk writing via **FFmpeg**.

<img width="1920" height="1041" alt="ModularAudioRouter App_PXYs3HHJyQ" src="https://github.com/user-attachments/assets/78d20cfa-8419-42b2-8e8a-1bce9ae649a2" />


## Download Pre-Built Windows `.exe` (No Dev Environment Needed)

Grab the latest portable Windows x64 zip directly from **[GitHub Releases](https://github.com/MatthewCarven/GeminiModularAudioProcessor/releases)**:
- **`GeminiModularAudioRouter-win-x64-standalone.zip`** (~35 MB) — **Recommended**: self-contained with .NET 10 bundled. Extract and double-click `ModularAudioRouter.App.exe`.
- **`GeminiModularAudioRouter-win-x64-lite.zip`** (~4.5 MB) — Tiny download for slow connections if you already have the .NET 10 Runtime installed.

## Features

- **Visual Patchbay Canvas (`ImPatch`)**:
  - Draggable modular nodes, click-click patching, hanging & swinging patch cables, bend points (double-click any cable), **`Shift+drag` junction cable branching**, loose dangling cables, overlap-safe node z-ordering, minimap, **`Tab` / `Ctrl+K` Quick-Add fuzzy search palette**, and **pin hover tooltips with live dBFS / Voltage readouts**.
  - **Audio vs CV Pin Grammar & Signal-Coded Cables**: Circles = Stereo Audio (cyan), Triangles = Full Audio-Rate CV (amber), Cross-Patch Audio↔CV (violet), 1-block Feedback loops labeled `"FB"` (coral-red), optional **Live Signal Activity Cable Glow**, plus 10 per-cable Eurorack color overrides.
  - **Workflow & Rack Tools**: Multi-node **Copy / Paste / Duplicate (`Ctrl+C`/`V`/`D`, `Ctrl+A`)**, **Reusable Racks (`.rack.json`)** with 5 built-in starter racks & drag-and-drop import, **Collapsible Sub-Patch Racks** (collapse any selection into a single composite node with exposed I/O pins and 8 assignable Macro knobs, or unpack seamlessly), **Smart Cable Splice** (right-click any cable -> *Insert Module on Cable*), **Delete & Reconnect (`Shift+Del`)**, **Node Renaming (`F2`)**, **Color-Coded Sticky Notes**, **Topological Auto-Layout**, **Frame / Center Patch (`F` / `Home`)**, and **persisted Global MIDI CC Learn bindings** saved inside `.patch.json`.
- **FFmpeg Audio-Only File Reader**:
  - Strips video, subtitles, and data streams (`-vn -sn -dn -map 0:a:<track>`) to extract **only audio** from any FFmpeg-readable container (MP4, MKV, MOV, WEBM, AVI, FLAC, MP3, WAV, OGG, Opus, M4A, etc.), with multi-track selection, seek bar, loop toggle, and window drag-and-drop.
- **Dual-Mode Disk Writer, 6-Track Stem Writer, Lossless Video Remux & Auto-LUFS Mastering**:
  - **Live Recording**: Capture single mixes (`Disk Writer`) or up to **6 sample-locked stereo stems simultaneously** (`6-Track Stem Writer`: Vocals, Drums, Bass, Synth, FX Bus, Master) in parallel with Speaker Out via lock-free SPSC ring buffers.
  - **Offline Fast Render & Batch Folder Render**: Clones the current patch onto an isolated worker graph to export single files, synchronized multi-track stems, or an entire folder of audio/video files faster-than-realtime to **WAV (24-bit / 32-bit Float), FLAC, MP3, OGG Vorbis, Opus, or M4A (AAC)**.
  - **Lossless Video Audio-Remux (`-c:v copy`)**: Optionally mux processed modular audio straight back into source MP4/MKV/MOV/WEBM/AVI videos bit-for-bit with zero video re-encoding (single file or entire batch folder!).
  - **Two-Pass Auto-LUFS Target Mastering**: Streaming ITU-R BS.1770-4 gated integrated loudness normalization + 4 ms look-ahead 4x True-Peak brickwall limiter with one-click presets (`-14 LUFS` YouTube/Spotify, `-16 LUFS` Podcast, `-23 LUFS` EBU R128, `-9 LUFS` Club, or Custom).
- **74 Built-In Modules**:
  - **Inputs, Synths, Sampler & Drums**: `File Reader (FFmpeg)`, `Playlist / Jukebox Deck` (multi-track folder/file queue, clickable 96-bin waveform scrubber, Shuffle/Repeat, and 0.5x–2.0x Vinyl or pitch-preserved DJ Key Lock tempo), `Mic / System Input` (WASAPI Mic + Windows System Audio Loopback + PI-controlled ASRC crystal-drift lock), `8-Pad Slice Sampler` (MPC-style transient auto-slicer, FFmpeg audio loader, live take recording, Reverse, Mono Choke, Pitch CV), `Oscillator & Noise`, `Kick Drum`, `Snare Drum`, `Hi-Hat (808 Metal)`, `Hand Clap`, `Plucked String (K-S)` (4-voice Karplus-Strong physical-modeling harp/guitar), `Chord / SuperSaw Synth` (4-voice polyphonic chord & detuned SuperSaw with 10 chord qualities + Chord CV), `2-Op FM Bell / EP` (4-voice DX7-style phase-modulation bell/Rhodes electric piano), **`Modal Resonator (Rings)`** (4-voice 12-mode physical-modeling resonator across Strings, Marimba, Glass Bell, Metallic Plate & Sitar excited by external audio or internal mallet strikes), **`Wavetable Morph Synth`** (4-voice morphing wavetable synth with 6 multi-frame banks including Vocal Formants A–U & PPG Bell, WT Pos CV, stereo Unison & Sub-Osc), **`TB-303 Acid Bassline`** (PolyBLEP Saw/303 Square, 18 dB/oct Diode Ladder filter, Accent/60 ms Slide & clickable 16-step pattern), **`MIDI File (.mid) Player`** (pure-C# SMF Type 0/1 parser with multi-track isolation, 3 built-in demos, Clock Sync, mini piano-roll & Top/Bass/Gate/Velocity/Trig CV outs), **`SoundFont (.sf2) Player`** (pure-C# 8-voice polyphonic SF2 sample synth with preset browser, 4 built-in studio instruments, Cubic Hermite looping & SVF filter).
  - **Control Voltage (CV), Playability & Possibility-Space**: `LFO`, `Env Follower & CV Math`, `Master Clock`, `Step Sequencer`, `ADSR Envelope`, `Scale Quantizer`, `Possibility Seq`, `Possibility Selector`, `Keyboard / MIDI CV` (playable 2-octave on-screen piano, QWERTY keyboard `Z..M` / `Q..I`, and native Windows USB MIDI input via `NAudio.WinMM`), `Voice-to-CV Tracker` (sing/hum into your mic to output calibrated 1V/Oct Pitch CV, Gate, Envelope, and Note Trigger CV), `Scene Snapshots & Morph` (store 8 full-patch snapshots A–H and glide or continuously crossfade every knob across the patch via slider or CV), `XY Pad & Macro Rack` (Kaoss-style draggable 2D XY Touchpad + 4 multi-target Macro knobs + global right-click USB MIDI CC Learn), `Euclidean Rhythm Gen` (4-channel polyrhythmic Bjorklund beat generator with concentric geometric rings & Accent CV), **`Dual Function Gen (Maths)`** (dual Rise/Fall envelope, self-cycling LFO & portamento slew limiter with Log/Lin/Exp curves, EOR/EOC triggers, bipolar attenuverters, and Sum / Analog OR mixer), **`Turing Machine + S&H`** (16-bit evolving shift-register melody generator with Lock/Mutate/2x-Mirror Slip, clickable bit LEDs, rhythmic Pulse Gates & Sample & Hold), **`Audio-to-Clock & Triggers`** (3-band transient Kick/Snare/Hat detector + PLL tempo tracker locking synths to external songs/mic audio), **`Arpeggiator & Strum CV`** (1–4 octave arpeggiator & chord strummer across 10 chord qualities with Up/Down/Ping-Pong/Random/Strum modes, Latch & EOC), **`CV Logic & Bernoulli Gate`** (AND/XOR/OR/NAND/NOR logic, Analog Window Comparator & *Branches*-style probabilistic coin-flip gate router).
  - **Effects, Mastering, Vocal/Karaoke, Tape & Live Performance**: `Resonant SVF Filter`, `5-Band CV Equalizer`, `Echo / Stereo Delay`, `Stereo Reverb`, **`Convolution Reverb (IR)`** (real-time FFT partitioned stereo convolution with 5 built-in studio IRs + custom `.wav` IR loader), `Sidechain Compressor`, `Chorus / Flanger`, `Saturation & Bitcrusher`, `16-Band Analog Vocoder`, `Pitch Shifter`, `Granular Cloud`, `Stereo Imager & Scope` (Mid/Side + Bass Mono + Lissajous Vectorscope & Phase Correlation), `Brickwall Limiter + LUFS` (look-ahead true-peak limiter + ITU-R BS.1770 LUFS), `12-Stage Analog Phaser`, `Ring Mod & Freq Shifter` (Hilbert Bode SSB), `Auto-Panner & Haas`, `Stereo Audio Looper` (30s live Record/Overdub/Undo/Reverse/Half-Speed + Clock Quantize), `Studio Noise Gate` (hysteresis, hold, sidechain key, Gate Open CV), `DJ Kill-EQ & Filter` (3-band `-∞ dB` kills + bipolar club filter), `Tube Amp & Cab Sim` (Clean/Crunch/Lead/Fuzz + Tone Stack + 1x12/4x12/2x10 cabs), `Reel-to-Reel Tape Deck` (Wow/Flutter/Bias/Head Bump/Hiss + spinning NAB reels + flywheel momentum `Tape Stop CV` power-cut!), `Dub Spring Reverb` (12-stage dispersive metallic drip + slapback), `Karaoke Vocal Remover` (phase-coherent 3-band Mid/Side LR4 center vocal canceler & acapella isolator with bass preserve), `Vocal Tuner & Harmonizer` (real-time YIN vocal pitch corrector + 2 stereo diatonic/MIDI harmony voices), `Vocal Channel Strip` (Rumble HPF + relative split-band De-Esser + warm LA-2A optical leveler + condenser Air Exciter).
  - **Utilities & Monitoring**: `Gain / Pan / VCA`, `A/B Crossfader`, `4-Ch Stereo Mixer`, `8-Ch Studio Aux Mixer` (8 stereo channels with inline peak meters, Pan, Mute/Solo, and 2 shared Stereo Aux FX Send/Return buses), `Possibility Audio Router`, `3-Band LR4 Splitter` (phase-coherent 24 dB/oct Low/Mid/High crossover), **`Sticky Note`** (zero-CPU color-coded canvas annotation card), **`Sub-Patch Rack`** (collapsible composite Rack with exposed Audio/CV pins & 8 assignable Macro knobs), `Meter & Scope`, `FFT Spectrum Analyzer`, **`Spectrogram Waterfall`** (real-time 96x64 scrolling log-frequency heat-map with 4 color palettes, Freeze, and hover Hz/Note readout).
  - **Outputs**: `Speaker Out` (per-node Windows WASAPI output device selector with simultaneous multi-device routing + soft limiter), `Disk Writer (FFmpeg)`, **`6-Track Stem Writer`** (sample-locked 6-bus synchronized multi-track stem recorder for Live & Offline export).
- **Presets & Precision Editing**: Save/load `.patch.json` files and `.rack.json` snippets, 35 starter presets in `presets/`, 5 starter racks in `racks/`, drag-and-drop audio/video/`.mid`/`.sf2`/`.rack.json`/`.patch.json`, double-click numeric input on every slider (`440`, `1.5k`, `50%`, `A4`), right-click MIDI Learn (persisted in patches) & Macro mapping, and Undo/Redo (`Ctrl+Z` / `Ctrl+Y`).

## Requirements

- **.NET 10 SDK** (`10.0.404` or newer)
- **FFmpeg & FFprobe** on `PATH` (or configure custom path inside `Audio -> Audio & Cable Settings...`)
- Windows 10/11 with OpenGL 3.3+ graphics driver

## Build, Test & Run

```powershell
# Clone with ImPatch submodule:
git submodule update --init --recursive

# Build all projects:
dotnet build ModularAudioRouter.slnx

# Run the automated DSP, CV, FFmpeg, WASAPI, Preset, and headless ImPatch UI test suite:
dotnet test ModularAudioRouter.slnx

# Launch the desktop patchbay:
dotnet run --project src/ModularAudioRouter.App
```

## Extending with New Modules

1. Create a class in `src/ModularAudioRouter.Core/Modules/` inheriting `ModuleBase` (declaring `Inputs`, `Outputs`, `Parameters`, and implementing `Process(in ProcessContext ctx)`).
2. Register it in `DefaultModuleRegistry.Create()` (`src/ModularAudioRouter.Core/Engine/DefaultModuleRegistry.cs`).
3. It automatically appears in the right-click **Add Module** menu, supports JSON save/load & Undo/Redo, and renders controls immediately via the generic fallback renderer (or add a custom layout in `ModuleNodeRenderers.cs`).
