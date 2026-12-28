# Goatify

**Your music. Your glass. Your rules.**

Goatify is a standalone Windows desktop music player for Spotify. It signs in with your own Spotify account and plays music with its own built-in audio engine, so the Spotify desktop app does not need to be installed, opened, or running in the background.

Built with C# / WPF on .NET 10, with the open-source **librespot** engine (Rust) bundled for streaming.

> **Status:** the app, UI, customization system, desktop widgets, and embedded engine integration are implemented and build cleanly. The demo mode and UI were tested on Windows 11. Live Spotify login and audio streaming could not be tested in the build environment because they need the user's own Spotify account and Spotify Developer app (see *Requirements*).

---

## Features

- **Standalone playback** — no Spotify desktop app needed. Goatify starts a bundled librespot engine, which appears as the Connect device `Goatify` and streams audio straight into Goatify's own player.
- **Real Spotify account** — OAuth 2.0 with PKCE against your own Spotify Developer app. Your session is stored encrypted with Windows DPAPI. The engine access token is passed through an environment variable, never written to logs or command lines.
- **Demo mode** — try every feature without an account: run `Goatify.exe --demo`.
- **Glass, Linux-inspired design system** with five starting packs, all mixable:
  - **Breeze Glass** — KDE, crisp ocean blue
  - **Adwaita Frost** — GNOME, calm system blue
  - **Hyprland Aurora** — tiling compositor, neon cyan and rounded blurs
  - **Liquid Quartz** — near-clear floating glass
  - **Retro Terminal** — phosphor-green CRT glass
- **Deep, live customization** (every change applies and saves immediately):
  - primary and secondary accent colors (presets or custom hex)
  - glass opacity, blur strength, corner roundness, grain
  - density (compact / comfortable / spacious)
  - stage background (Aurora / Mesh / Solid)
  - sidebar (expanded / compact icon strip)
  - player bar layout (floating capsule / three islands / docked)
  - typography (Segoe UI Variable, Segoe UI, Bahnschrift, Cascadia Code)
  - equalizer bars, vinyl sleeve, reduced effects, reduced motion
- **Desktop controls**
  - **Control Wheel** — a radial desktop dial. Click the knob to expand it: center play/pause, previous/next, quick actions (shuffle, repeat, like, lyrics, queue, settings), a seek arc, and a volume arc. Choose from four shapes: **Wheel**, **Orb Dial**, **Command Ring**, or **Mini Deck**. Drag it anywhere; pin, lock, or hide it; optional large buttons and hover-to-expand.
  - **Pill**, **Compact Bar**, and **Album Card** widgets, also drag-to-place.
  - Tray menu to show/hide each widget, lock positions, or toggle all widgets at once.
- **Command palette, search, library, playlists, liked songs, queue, lyrics, devices, and connect screen.**
- **Global hotkeys** that work while Goatify is in the tray.

## Requirements

- Windows 10 (19041+) or Windows 11, x64.
- A Spotify account with an active **Spotify Premium** subscription for playback. Spotify's third-party streaming (librespot) requires Premium; free accounts may sign in but cannot stream.
- A free **Spotify Developer app Client ID** (takes about two minutes to create).

## Quick start (release build)

1. Download `dist/Goatify.exe` and keep the `Engine` folder next to it:

   ```
   Goatify.exe
   Engine\librespot.exe
   ```

2. Start `Goatify.exe`. To explore without an account, run `Goatify.exe --demo`.
3. To use your own music, open **Settings → Spotify account** and follow the login steps below. Close or remove the Spotify desktop app if you no longer need it.

## Connect your Spotify account

Goatify uses **your own** Spotify Developer app, so there is no shared secret and no Goatify server involved.

1. Go to <https://developer.spotify.com/dashboard> and create an app (any name, e.g. "Goatify").
2. In the app settings, add this exact **Redirect URI**:

   ```
   http://127.0.0.1:5543/callback
   ```

3. Select **Web API** as the API you want to use, save the app, and copy its **Client ID**.
4. In Goatify, open **Settings → Spotify account**, paste the Client ID, and select **Connect with Spotify**. Your browser opens the Spotify login and consent page.
5. After approving, return to Goatify. It starts its audio engine and selects the **Goatify** Connect device automatically.

Notes:

- Goatify requests the `streaming` scope (plus library/playback scopes needed for browsing, search, and controls). Browsing and library requests work with the Web API; audio playback goes through the embedded librespot engine.
- Spotify Premium is required for streaming.
- **Disconnect** stops the engine and deletes its cached credentials. It does not revoke access on Spotify's side — remove the app from your Spotify account settings if you want to revoke it completely.

## Using the Control Wheel

- The round knob shows cover art and a progress ring. **Click** it (or hover, if hover-to-expand is on) to open the wheel.
- **Center**: play / pause. **Left**: previous. **Right**: next.
- Quick buttons around the wheel: shuffle, repeat, like, queue, lyrics, settings, and more.
- **Drag the outer arcs** to seek and to change volume.
- **Drag the wheel** to move it. Right-click for pin, lock, hide, and style options.
- Settings → Desktop widgets → **Wheel style** switches between **Wheel**, **Orb Dial**, **Command Ring**, and **Mini Deck**.

## Global hotkeys

| Shortcut | Action |
| --- | --- |
| `Ctrl + Alt + Space` | Play / pause |
| `Ctrl + Alt + Right` | Next track |
| `Ctrl + Alt + Left` | Previous track |
| `Ctrl + Alt + Up` | Volume up |
| `Ctrl + Alt + Down` | Volume down |
| `Ctrl + Alt + W` | Show / hide desktop widgets |

Hotkeys can be disabled in Settings → Behaviour. Volume hotkeys need a signed-in Spotify account.

## Customization

Open **Settings → Appearance → Make it yours**. Pick a style pack as a starting point, then change colors, glass opacity, blur, corners, grain, density, background, sidebar, player layout, typeface, equalizer, and wheel style. Use **Use pack palette** to reset colors to the selected pack. All settings are saved to `%LOCALAPPDATA%\Goatify\settings.json` and applied live.

## Data and privacy

- No Goatify account, telemetry, or backend server. Goatify talks directly to Spotify and runs a local loopback listener on `127.0.0.1:5543` for the OAuth redirect.
- `%LOCALAPPDATA%\Goatify` contains:
  - `settings.json` — preferences and widget positions
  - `engine\` — librespot credentials cache (deleted on Disconnect)
  - `artcache\` — cover art cache
  - `logs\` — app and engine logs (tokens are redacted)
- Your Spotify session token is encrypted with Windows DPAPI for your Windows user.

## Build from source

Requirements: Windows x64 and the **.NET 10 SDK**.

```bash
# Debug build (output in src/Goatify/bin/Debug/net10.0-windows10.0.19041.0/)
dotnet build src/Goatify/Goatify.csproj

# Release publish: self-contained single-file exe + engine folder in dist/
dotnet publish src/Goatify/Goatify.csproj -c Release -r win-x64 --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:EnableCompressionInSingleFile=true -o dist
```

Run tests manually:

```bash
Goatify.exe            # normal mode
Goatify.exe --demo     # built-in demo library, no Spotify account needed
```

`Engine/librespot.exe` is tracked in the repository and copied next to the built app automatically.

## Project layout

```
src/Goatify/
  App.xaml(.cs)                 App startup, single instance, tray, hotkeys
  Assets/                       App icon and demo artwork
  Engine/librespot.exe          Bundled audio engine binary (+ README, license)
  Infrastructure/               MVVM helpers, converters, logging
  Models/                       AppSettings, NowPlaying, Track, etc.
  Resources/Design.xaml         Base styles, glass brushes, control templates
  Services/
    PlaybackService.cs          Playback orchestration (engine, Web API, demo, fallback)
    Playback/                   GoatifyEngineService (librespot lifecycle), PcmAudioOutput (winmm)
    Spotify/                    OAuth PKCE, token storage, Web API client
    Platform/                   Tray, hotkeys, SMTC, widget native helpers
    ThemeService.cs             5 style packs + live customization resources
  ViewModels/                   MainViewModel, SettingsViewModel
  Views/
    MainWindow, HomeView, SearchView, LibraryView, SettingsView
    Shell/                      Glass sidebar, top bar, player bar
    Widgets/                    ControlWheelWindow + Pill, CompactBar, AlbumCard, WidgetManager
scripts/build-locked.sh         Serialized local build helper
tools/                          Icon and screenshot helper scripts
```

## How playback works

1. You sign in with Spotify (OAuth PKCE). Goatify stores the session with DPAPI and marks the login as ready for streaming.
2. Goatify starts `Engine/librespot.exe` with `--backend pipe --format S16` and a short-lived access token in the `LIBRESPOT_ACCESS_TOKEN` environment variable. librespot turns that into reusable credentials stored in its own cache.
3. librespot registers as the Spotify Connect device named in Settings (default `Goatify`) and writes raw PCM audio to stdout. Goatify plays it with the Windows `waveOut` API.
4. Goatify finds the `Goatify` device through the Spotify Web API and sends play, pause, next, previous, seek, shuffle, repeat, and volume commands there. Track metadata, progress, and artwork come from the Web API.
5. If you are signed in but no engine is running (for example on a machine without the engine), Goatify can still act as a passive Spotify Connect controller and read the current playback from Spotify.

The Spotify desktop app is not used or required in any of these steps.

## Limitations

- Live login and streaming were not exercised during development because they require a real Spotify Premium account and a Developer app Client ID. The OAuth flow, engine lifecycle, PCM output path, and UI paths were tested separately (PCM output with a test tone; UI with demo mode).
- Spotify streams use the embedded librespot engine. Goatify does not download, cache, or decrypt Spotify tracks itself; librespot handles Spotify's protocol.
- The Windows taskbar media controls (SMTC) remain a passive fallback when Goatify is not signed in; the Goatify window itself and the desktop widgets are the primary controls.
- Windows x64 only.

## Credits and license

- Goatify source: MIT License (see `LICENSE`).
- Audio engine: [librespot](https://github.com/librespot-org/librespot) 0.8.0, MIT License. Windows binary from the `v0.8.0-aleph1` build of `solace-assistant/librespot-builds`. See `src/Goatify/Engine/README.md` and `THIRD-PARTY-NOTICES.md`.
- Icons: Segoe Fluent Icons / Segoe MDL2 Assets (included with Windows).
- Goatify is not affiliated with or endorsed by Spotify AB. Spotify is a trademark of Spotify AB.
