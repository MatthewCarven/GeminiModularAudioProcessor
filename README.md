# Gemini Modular Audio Router

A native **.NET 10 (C#)** real-time **Modular Audio & Control Voltage (CV) Router** with an interactive visual patchbay canvas powered by [ImPatch](https://github.com/MatthewCarven/ImPatch) (`Hexa.NET.ImGui 2.2.9` + SDL3 + OpenGL3), Windows WASAPI I/O via `NAudio.Wasapi 3.3.0`, and audio-only media decoding & multi-format disk writing via **FFmpeg**.

## Features

- **Visual Patchbay Canvas (`ImPatch`)**:
  - Draggable modular nodes, click-click patching, hanging & swinging patch cables, bend points (double-click any cable), loose dangling cables, overlap-safe node z-ordering, and minimap.
  - **Audio vs CV Pin Grammar**: Circles = Stereo Audio, Triangles = Full Audio-Rate Control Voltage (CV). Multi-destination fan-out, automatic multi-cable input summing, cross-kind Audio↔CV patching, and deterministic **1-block feedback loops** labeled `"FB"`.
- **FFmpeg Audio-Only File Reader**:
  - Strips video, subtitles, and data streams (`-vn -sn -dn -map 0:a:<track>`) to extract **only audio** from any FFmpeg-readable container (MP4, MKV, MOV, WEBM, AVI, FLAC, MP3, WAV, OGG, Opus, M4A, etc.), with multi-track selection, seek bar, loop toggle, and window drag-and-drop.
- **Dual-Mode Disk Writer**:
  - **Live Recording**: Capture real-time routed audio (including live knob tweaks) in parallel with Speaker Out via lock-free SPSC ring buffers.
  - **Offline Fast Render**: Clones the current patch onto an isolated worker graph to export faster-than-realtime with Auto-EOF + Reverb/Echo tail or Fixed Duration to **WAV (24-bit / 32-bit Float), FLAC, MP3, OGG Vorbis, Opus, or M4A (AAC)**.
- **25 Built-In Modules**:
  - **Inputs & Drum Synths**: `File Reader (FFmpeg)`, `Mic / System Input` (WASAPI Mic + Windows System Audio Loopback), `Oscillator & Noise` (Sine/Tri/PolyBLEP Saw/Square/White/Pink + 1V/Oct Pitch CV, FM CV, Amp CV), **`Kick Drum`** (808/909 pitch-swept body + beater click + drive + 1V/Oct Pitch CV), **`Snare Drum`** (dual-modal shell + SVF snare wires), **`Hi-Hat (808 Metal)`** (6-oscillator inharmonic metal bank, Closed/Open triggers with authentic choke), **`Hand Clap`** (multi-burst stereo resonant clap).
  - **Control Voltage (CV) & Possibility-Space Generation**: `LFO` (6 waveforms + Rate/Depth CV + Normal/Inverted outputs), `Env Follower & CV Math` (audio-to-CV envelope follower + CV attenuverter/math), `Master Clock` (BPM CV, MPC swing, x1 /2 /4 x2 dividers, Reset Out), `Step Sequencer` (2–16 steps, interactive step grid, Gate/Accent/EOC triggers, glide, direction modes), `ADSR Envelope` (live curve visualizer, Gate/Retrig/Velocity CV), `Scale Quantizer` (12 musical scales + custom mini-keyboard + automatic Note-Change Trigger), `Possibility Seq` (16-step undecided `?` gate sequencer with `Loop`/`Latch`/`Dice` modes, per-step odds, deterministic seed, and balanced width-1 shuffle-bag), `Possibility Selector` (1-to-4 gate router with undecided `?` and subset routes like `13` / `234`, weighted or balanced selector draws, and Sequencer/Distributor stepping contracts).
  - **Effects**: **`Resonant SVF Filter`** (zero-delay feedback Cytomic TPT filter with simultaneous LP/BP/HP/Notch outputs, 1V/Oct Cutoff CV, Resonance CV, Drive, and live curve visualizer), `5-Band CV Equalizer` (live frequency response curve + `Spread CV` Pitch Separation, `Shift CV`, and `Band 1–5 Gain CV`), `Echo / Stereo Delay` (Cubic Hermite fractional delay, ping-pong, damping, Time/Feedback/Mix CV), `Stereo Reverb` (Freeverb + Pre-Delay, Freeze, Room/Mix CV).
  - **Utilities & Monitoring**: `Gain / Pan / VCA`, `4-Ch Stereo Mixer` (Mute/Solo/Pan/Faders), `Possibility Audio Router` (click-free 1-to-4 stereo audio router collapsing live audio across 4 parallel FX chains on every beat), `Meter & Scope` (stereo VU/Peak-Hold + triggered dual-trace Audio & CV oscilloscope).
  - **Outputs**: `Speaker Out` (WASAPI Pro Audio playback + soft limiter), `Disk Writer (FFmpeg)`.
- **Presets & Editing**: Save/load `.patch.json` files, 10 starter presets in `presets/`, and Undo/Redo (`Ctrl+Z` / `Ctrl+Y`).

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
