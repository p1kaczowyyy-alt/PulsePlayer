# PulsePlayer 2.0 — Rust Edition

A full rewrite of PulsePlayer using Rust, Tauri 2 and TypeScript.

> PulsePlayer 2.0 (Rust + Tauri 2) is the only actively developed version and lives on `main`. The original WPF / C# implementation (1.0.x) is archived in `legacy/` and under the `v1.0.4` tag.

## Current status

The first migration milestone is in place:

- Tauri 2 desktop application shell
- New dark, purple-accented interface
- Local audio file picker and library list
- Local playback, pause/resume, stop and volume control
- Rust audio layer using Rodio with Symphonia-backed format support

This is an early development preview, not yet a feature-complete replacement for the previous PulsePlayer.

## Planned features

- Playback queue, seeking, track duration and metadata
- Persistent library, settings and history
- Equalizer, bass enhancement and crossfade
- YouTube Music and SoundCloud integrations
- Spotify integration review against current provider terms and APIs
- Windows installer, portable distribution and automatic updates

## Requirements

- Windows 10/11 x64
- Rust stable toolchain
- Node.js 20+
- Microsoft C++ Build Tools (Visual Studio Build Tools)

## Development

```powershell
npm install
npm run tauri dev
```

## Production build

```powershell
npm run tauri build
```

Tauri currently targets standard Windows NSIS and MSI bundles. Portable packaging and the release/update pipeline will be configured after the new app's core features are tested.

## Project structure

- `src/` — TypeScript UI and styles
- `src-tauri/src/` — Rust application and audio engine
- `src-tauri/tauri.conf.json` — Tauri application configuration

## Legacy project and attribution

The previous PulsePlayer was a modified derivative of [GlassPlayer](https://github.com/Jonzu00/GlassPlayer) by Jonzu00. The existing GPL-3.0 license and attribution files are retained. See `LICENSE` and `NOTICE.md`.
