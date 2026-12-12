# PulsePlayer 2.0 — Rust Edition

The Rust rewrite lives on `main`. The original C# / WPF application (1.0.x) is archived in `legacy/` and under the `v1.0.4` tag; it is no longer built or developed.

## Stack

- Rust + Tauri 2 desktop shell
- TypeScript + Vite frontend
- Rodio audio output with Symphonia-backed decoding
- Tauri dialog plugin for selecting local audio files

## Current preview scope

This first migration milestone provides a fresh desktop UI, multi-file local library import, local playback, pause/resume, stop, and volume control. It is an initial foundation, not a feature-complete replacement for the legacy app yet.

## Requirements

- Windows 10/11 x64
- Rust stable toolchain
- Node.js 20+
- Microsoft C++ Build Tools (Visual Studio Build Tools)

## Run

```powershell
npm install
npm run tauri dev
```

## Build

```powershell
npm run tauri build
```

The initial build creates standard Tauri Windows bundles. Portable packaging and the release/update pipeline will be added after the playback foundation is tested.

## Migration roadmap

1. Desktop shell and local playback foundation.
2. Playback queue, duration/seek, metadata and persistent library.
3. Audio DSP: equalizer, bass enhancement and crossfade.
4. YouTube Music and SoundCloud provider integration.
5. Spotify integration review against current provider terms and APIs.
6. Installer, portable distribution, updater and CI release workflow.
