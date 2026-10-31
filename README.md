# PulsePlayer

A small, local-first Windows music player for personal use.

## Current features
- Play local audio files supported by Windows Media Foundation.
- Add multiple files to a simple queue.
- Play, pause, stop, skip, and seek.
- Adjust playback volume.
- No analytics, telemetry, account system, or background network requests.

## Requirements
- Windows 10/11
- .NET 8 SDK (Windows)
- Visual Studio 2022 with the **.NET desktop development** workload, or the .NET 8 SDK

## Build
Open `PulsePlayer.sln` in Visual Studio and build the `PulsePlayer` project in Release mode.

Alternatively, from the project directory:
```powershell
dotnet build PulsePlayer.csproj -c Release
```

## Security notes
PulsePlayer is designed to play files selected by the user. It does not download music, collect usage data, or send playback information anywhere. The initial version uses WPF's built-in MediaElement and has no third-party NuGet dependencies.

Only open audio files from sources you trust. Windows codec support depends on the file format and installed system components.

## Project status
Early development. Spotify and SoundCloud are not included in this version.
