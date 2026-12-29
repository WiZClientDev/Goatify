# Bundled audio engine

`librespot.exe` is Goatify's built-in streaming engine: **librespot 0.8.0** for
Windows x64, built with the `pipe` and `subprocess` audio backends only.

> **When Spotify Soloist is set up, librespot is not used.** Spotify refuses
> audio keys for librespot on many accounts (librespot issue #1649: the engine
> connects and loads the track list, then every track fails with
> `error audio key 0 1`). Goatify then plays with Spotify's official headless
> player instead (`Services/Playback/SoloistService.cs`): `soloist.exe` is
> downloaded at runtime from `soloist-builds.spotifycdn.com` into
> `%LOCALAPPDATA%\Goatify\soloist\build`, with its own data/cache folders and
> the user's Soloist API key stored DPAPI-protected. librespot stays bundled as
> the fallback when no Soloist key is saved.

- Upstream: <https://github.com/librespot-org/librespot>
- License: MIT (see `LICENSE-librespot.txt` in this folder)
- Source: `stefanbd/librespot`, branch `connect-web-api-uris-play`
  (commit `afb2e6aa6ead6206089141b46e7b88134657e87d`). This is upstream `dev`
  plus PR #1870, which lets librespot play Web API track lists. Since
  November 2026 Spotify sends those plays as a `spotify:webapi:<id>` context
  that stock 0.8.0 fails to resolve, so the Web API answered
  `403 Player command failed: Restriction violated`.
- Built on 2026-12-29 with Rust 1.101.0 for `x86_64-pc-windows-msvc`:

  ```
  cargo build --release --no-default-features --features "with-libmdns native-tls"
  ```

- SHA-256 of `librespot.exe`:
  `65fdaa9d892a59d049c04e4038443ab91254966a0805d70820a30ecff4113529`
- Binary version line: `librespot 0.8.0 afb2e6a (Built on 2026-12-29)`.

Goatify gets the access token from its Spotify player pairing sign-in (you
enter a code at <https://spotify.com/pair> in the app) and refreshes it before
each start. Goatify starts the engine with these arguments:

```
--backend pipe --format S16 --bitrate <96|160|320>
--device-type computer --disable-discovery
--cache %LOCALAPPDATA%\Goatify\engine
--name <EngineDeviceName> --initial-volume 70 --volume-ctrl log
[--enable-volume-normalisation]
```

librespot registers a Spotify Connect device, decodes the stream, and writes
raw 16-bit little-endian stereo PCM at 44.1 kHz to stdout. Goatify plays that
stream through the Windows `waveOut` API (`Services/Playback/PcmAudioOutput.cs`).
Transport and library control happen through the Spotify Web API.

The engine credentials cache lives in `%LOCALAPPDATA%\Goatify\engine` and is
removed when you disconnect your Spotify account in Goatify.
