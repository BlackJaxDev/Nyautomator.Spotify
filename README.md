# Nyautomator.Spotify

First-party Spotify module for Nyautomator. Provides Spotify OAuth (PKCE), Now Playing state for overlays, song request queuing (`POST /v1/me/player/queue`), playback control reactions, and graph templates/step presets.

## Required Spotify Scopes

- `user-read-currently-playing`
- `user-read-playback-state`
- `user-modify-playback-state` (required for song requests and playback control)

## Build & Pack

```powershell
dotnet test Nyautomator.Spotify.slnx
./scripts/pack-module.ps1 -Configuration Release
```
