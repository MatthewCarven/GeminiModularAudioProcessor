# Gemini Modular Audio Router

[![Build, Test & Release Windows Executable](https://github.com/MatthewCarven/GeminiModularAudioProcessor/actions/workflows/build-and-release.yml/badge.svg)](https://github.com/MatthewCarven/GeminiModularAudioProcessor/actions/workflows/build-and-release.yml)

A native **.NET 10 (C#)** real-time **Modular Audio & Control Voltage (CV) Router** with an interactive visual patchbay canvas powered by [ImPatch](https://github.com/MatthewCarven/ImPatch) (`Hexa.NET.ImGui 2.2.9` + SDL3 + OpenGL3), Windows WASAPI I/O via `NAudio.Wasapi 3.3.0`, and audio-only media decoding & multi-format disk writing via **FFmpeg**.

## Download Pre-Built Windows `.exe` (No Dev Environment Needed)

Grab the latest portable Windows x64 zip directly from **[GitHub Releases](https://github.com/MatthewCarven/GeminiModularAudioProcessor/releases)**:
- **`GeminiModularAudioRouter-win-x64-standalone.zip`** (~35 MB) — **Recommended**: self-contained with .NET 10 bundled. Extract and double-click `ModularAudioRouter.App.exe`.
- **`GeminiModularAudioRouter-win-x64-lite.zip`** (~4.5 MB) — Tiny download for slow connections if you already have the .NET 10 Runtime installed.

## Features

- **Visual Patchbay Canvas (`ImPatch`)**:
  - Draggable modular nodes, click-click patching, hanging & swinging patch cables, bend points (double-click any cable), **`Shift+drag` junction cable branching**, loose dangling cables, overlap-safe node z-ordering, minimap, **`Tab` / `Ctrl+K` Quick-Add fuzzy search palette**, and **pin hover tooltips with live dBFS / Voltage readouts**.
  - **Audio vs CV Pin Grammar**: Circles = Stereo Audio, Triangles = Full Audio-Rate Control Voltage (CV). Multi-destination fan-out, automatic multi-cable input summing, cross-kind Audio↔CV patching, and deterministic **1-block feedback loops** labeled `"FB"`.
- **FFmpeg Audio-Only File Reader**:
  - Strips video, subtitles, and data streams (`-vn -sn -dn -map 0:a:<track>`) to extract **only audio** from any FFmpeg-readable container (MP4, MKV, MOV, WEBM, AVI, FLAC, MP3, WAV, OGG, Opus, M4A, etc.), with multi-track selection, seek bar, loop toggle, and window drag-and-drop.
- **Dual-Mode Disk Writer & Batch Folder Renderer**:
  - **Live Recording**: Capture real-time routed audio (including live knob tweaks) in parallel with Speaker Out via lock-free SPSC ring buffers.
  - **Offline Fast Render & Batch Folder Render**: Clones the current patch onto an isolated worker graph to export single files or an entire folder of audio/video files faster-than-realtime with Auto-EOF + Reverb/Echo tail or Fixed Duration to **WAV (24-bit / 32-bit Float), FLAC, MP3, OGG Vorbis, Opus, or M4A (AAC)**.
- **49 Built-In Modules**:
  - **Inputs, Synths & Drums**: `File Reader (FFmpeg)`, `Mic / System Input` (WASAPI Mic + Windows System Audio Loopback + PI-controlled ASRC crystal-drift lock), `Oscillator & Noise`, `Kick Drum`, `Snare Drum`, `Hi-Hat (808 Metal)`, `Hand Clap`, `Plucked String (K-S)` (4-voice Karplus-Strong physical-modeling harp/guitar), `Chord / SuperSaw Synth` (4-voice polyphonic chord & detuned SuperSaw with 10 chord qualities + Chord CV), `2-Op FM Bell / EP` (4-voice DX7-style phase-modulation bell/Rhodes electric piano).
  - **Control Voltage (CV), Playability & Possibility-Space**: `LFO`, `Env Follower & CV Math`, `Master Clock`, `Step Sequencer`, `ADSR Envelope`, `Scale Quantizer`, `Possibility Seq`, `Possibility Selector`, `Keyboard / MIDI CV` (playable 2-octave on-screen piano, QWERTY keyboard `Z..M` / `Q..I`, and native Windows USB MIDI input via `NAudio.WinMM`).
  - **Effects, Mastering, Tape & Live Performance**: `Resonant SVF Filter`, `5-Band CV Equalizer`, `Echo / Stereo Delay`, `Stereo Reverb`, `Sidechain Compressor`, `Chorus / Flanger`, `Saturation & Bitcrusher`, `16-Band Analog Vocoder`, `Pitch Shifter`, `Granular Cloud`, `Stereo Imager & Scope` (Mid/Side + Bass Mono + Lissajous Vectorscope & Phase Correlation), `Brickwall Limiter + LUFS` (look-ahead true-peak limiter + ITU-R BS.1770 LUFS), `12-Stage Analog Phaser`, `Ring Mod & Freq Shifter` (Hilbert Bode SSB), `Auto-Panner & Haas`, **`Stereo Audio Looper`** (30s live Record/Overdub/Undo/Reverse/Half-Speed + Clock Quantize), **`Studio Noise Gate`** (hysteresis, hold, sidechain key, Gate Open CV), **`DJ Kill-EQ & Filter`** (3-band `-∞ dB` kills + bipolar club filter), **`Tube Amp & Cab Sim`** (Clean/Crunch/Lead/Fuzz + Tone Stack + 1x12/4x12/2x10 cabs), **`Reel-to-Reel Tape Deck`** (Wow/Flutter/Bias/Head Bump/Hiss + spinning NAB reels + flywheel momentum **`Tape Stop CV`** power-cut!), **`Dub Spring Reverb`** (12-stage dispersive metallic drip + slapback).
  - **Utilities & Monitoring**: `Gain / Pan / VCA`, `A/B Crossfader`, `4-Ch Stereo Mixer`, `Possibility Audio Router`, `3-Band LR4 Splitter` (phase-coherent 24 dB/oct Low/Mid/High crossover), `Meter & Scope`, `FFT Spectrum Analyzer`.
  - **Outputs**: `Speaker Out` (per-node Windows WASAPI output device selector with simultaneous multi-device routing + soft limiter), `Disk Writer (FFmpeg)`.
- **Presets & Precision Editing**: Save/load `.patch.json` files, 23 starter presets in `presets/`, double-click numeric input on every slider (`440`, `1.5k`, `50%`, `A4`), and Undo/Redo (`Ctrl+Z` / `Ctrl+Y`).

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
