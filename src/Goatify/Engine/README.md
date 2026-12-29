# Bundled audio engine

`librespot.exe` is the Goatify streaming engine: **librespot 0.8.0** for
Windows x64, built with the `pipe` and `subprocess` audio backends only.

- Upstream: <https://github.com/librespot-org/librespot>
- License: MIT (see `LICENSE-librespot.txt` in this folder)
- Binary source: `solace-assistant/librespot-builds`, release `v0.8.0-aleph1`
- Archive: `librespot-win.zip`
- SHA-256 of archive:
  `e4142e350b7e33b1feb657a1fc160665173cebcd8c3611400a33abf142348271`

Goatify starts the engine with an access token in the `LIBRESPOT_ACCESS_TOKEN`
Goatify gets that token from its Spotify pairing sign-in (you enter a code at
<https://spotify.com/pair> in the app) and refreshes it before each start.
Goatify starts the engine with these arguments:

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
