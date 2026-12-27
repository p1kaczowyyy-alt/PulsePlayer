# PulsePlayer

A Windows music player based on [GlassPlayer](https://github.com/Jonzu00/GlassPlayer), modified and renamed for personal use.

## Features

- Windows 11-inspired interface
- Search and playback providers: Spotify, SoundCloud and YouTube Music
- Import local audio files and supported song/playlist links
- Playback queue, seek, volume and autoplay
- Spotify account connection (Spotify Premium is required for full playback)
- Local cache and settings

## Lower-resource startup

PulsePlayer avoids warming up the Spotify WebView2 and VLC audio engine when the app opens. VLC is initialized only when a non-Spotify track is first requested; the Spotify WebView2 starts only when Spotify playback is requested. Ambient glow is off by default, Spotify auto-launch is off by default, and the UI progress polling interval is reduced.

Some features still need additional components:
- VLC for broad audio format support
- WebView2 for Spotify's embedded playback SDK
- yt-dlp for supported YouTube Music/SoundCloud link operations

Those components can increase memory use while their features are active. No precise RAM/CPU figures are claimed until the app is built and measured.

## Installer and updates

PulsePlayer is packaged with Velopack. Create a version tag such as `v1.0.0` to build a Windows installer (`Setup.exe`) and publish the update feed to GitHub Releases. Installed copies check for updates at startup and show an **Update available · Install** button; updates are downloaded only after the user clicks it. The release repository must be public for friends to download installers and receive updates without GitHub authentication.

## Build

Requirements:
- Windows 10/11 x64
- .NET 8 SDK
- Visual Studio 2022 with the .NET desktop development workload (or the .NET CLI)

Open `PulsePlayer.sln` and build Release, or run:

```powershell
dotnet restore
dotnet build PulsePlayer.sln -c Release
```

WebView2 Runtime may be required for Spotify. Windows media codecs and VLC are used for audio playback.

## Configuration

The optional `config.json` contains `SPOTIFY_CLIENT_ID`. Spotify integration requires a Spotify developer application and compliance with Spotify's current developer requirements.

## License and attribution

This is a modified derivative of GlassPlayer by Jonzu00 and is licensed under GPL-3.0. See [LICENSE](LICENSE) and [NOTICE.md](NOTICE.md). The upstream project is available at https://github.com/Jonzu00/GlassPlayer.
