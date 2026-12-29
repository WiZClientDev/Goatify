# Goatify

**Your music. Your glass. Your rules.**

Goatify is a standalone Windows desktop music player for Spotify. You connect your own Spotify account and Goatify plays music with its own built-in audio engine, so the Spotify desktop app does not need to be installed, opened, or running in the background.

Built with C# / WPF on .NET 10. Goatify can stream with **Spotify Soloist** (Spotify's official headless player, downloaded from Spotify on demand) or with the open-source **librespot** engine (Rust), which is bundled as the fallback.

> **Status:** the app, UI, style packs, desktop widgets, and embedded engine integration are implemented and build cleanly. Demo mode, the redesigned UI, the Spotify device pairing request, the browser login loopback helper, and the engine error handling were tested on Windows 11. Completing a live browser login approval and streaming audio needs your own Spotify Premium account and could not be tested here.

---

## Features

- **Standalone playback** — no Spotify desktop app needed. Goatify starts **Spotify Soloist** (when an API key is saved) or the bundled librespot engine, which appears in Spotify Connect as `Goatify – <your PC name>` and plays through your normal Windows sound output.
- **Spotify sign-in in two short steps** — log in to your library once in the browser with your own free Spotify app Client ID, then choose how Goatify plays: **Spotify Soloist** (recommended, works when Spotify refuses librespot's audio key) or the built-in librespot engine with a short code at <https://spotify.com/pair>. After that, Goatify reads all your playlists and Liked Songs and plays with the Spotify desktop app closed. Tokens and keys are stored encrypted with Windows DPAPI and never written to logs or command lines.
- **Demo mode** — try every feature without an account: run `Goatify.exe --demo`.
- **Home** — now playing or pick-up hero with large cover art, recently played, top picks, and your playlists.
- **Search** — find tracks and play them inside Goatify.
- **Library** — your playlists, **all** of your Liked Songs, and recently played. Big lists load 50 songs per page in the background, and the list is virtualized so thousands of songs stay smooth. Play or Shuffle Liked Songs with one click.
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
  - **Control Wheel** — a radial desktop dial. Click the knob to expand it: center play/pause, previous/next, quick buttons (shuffle, like, repeat, hide, lock, pin, open Goatify, mute), a seek arc, and a volume arc. Choose from four shapes: **Wheel**, **Orb Dial**, **Command Ring**, or **Mini Deck**. Drag it anywhere; pin, lock, or hide it; optional large buttons and hover-to-expand.
  - **Pill**, **Compact Bar**, and **Album Card** widgets, also drag-to-place.
  - Tray menu to show/hide each widget, lock positions, or toggle all widgets at once.
- **Global hotkeys** that work while Goatify is in the tray.

## Requirements

- Windows 10 (19041+) or Windows 11, x64.
- A Spotify account with an active **Spotify Premium** subscription. Spotify requires Premium for both streaming through librespot and creating a free personal developer app.
- A free Spotify developer app for the library login (one minute to create; Goatify explains the steps).
- For Spotify Soloist: your own free Soloist API key from <https://developer.spotify.com/dashboard/soloist> (available to Premium accounts).
- An internet connection.

## Quick start (release build)

1. Get `dist/Goatify.exe` and keep the `Engine` folder next to it:

   ```
   Goatify.exe
   Engine\librespot.exe
   ```

2. Start `Goatify.exe`. To explore without an account, run `Goatify.exe --demo`.
3. To use your own music, open **Settings → Spotify account** and follow the two setup steps below. Close or remove the Spotify desktop app if you no longer need it.

## Connect your Spotify account

Goatify uses two free Spotify logins once. After setup it needs neither the Spotify desktop app nor any other app running.

**Step 1 — Your library (browser login)**

1. Open the Spotify developer dashboard (<https://developer.spotify.com/dashboard>) and create an app. Any name works. Open the app's settings and add this Redirect URI exactly: `http://127.0.0.1:8989/login`.
2. In Goatify, open **Settings → Spotify account**, paste the app's **Client ID** into step 1, and select **Log in with browser**. Your browser opens the Spotify login page; approve Goatify there. The tab shows "Goatify is connected" when it is done.
3. This login reads your profile, playlists, Liked Songs, and playback state, and sends play, pause, seek, and volume commands.

**Step 2 — In-app player: Spotify Soloist (recommended) or pairing code**

Spotify now refuses audio keys for librespot on many accounts: the engine connects, but every song fails with `error audio key 0 1` and is skipped. Goatify tells you when this happens: the main window shows a banner with **Open player settings**, and Settings shows the IN-APP PLAYER card (also after you sign in). Spotify Soloist uses Spotify's own player engine, so it plays on those accounts.

*Spotify Soloist:*

1. Open <https://developer.spotify.com/dashboard/soloist> (or select **Open Spotify Soloist key page** in Goatify), create a key, and copy it.
2. In Goatify, open **Settings → Spotify account → IN-APP PLAYER · SPOTIFY SOLOIST**, paste the key and select **Save key and use Spotify Soloist**. Goatify stores the key encrypted for your Windows user, downloads the current Soloist build from Spotify's CDN (`soloist-builds.spotifycdn.com`), and starts it.
3. First time only: open the Spotify app on your phone or PC (same network, same account), pick the `Goatify – <your PC name>` device from the device list, and start a song once. After that the device is paired, every Spotify app lists it, and you can keep the Spotify app closed.

*Built-in librespot player (pairing code, fallback):*

1. Select **Link player**. Goatify shows a short code such as `T7TJ8F` and opens <https://spotify.com/pair>.
2. Enter the code and approve Goatify. Goatify starts its audio engine and sets it as the playback device.

Notes:

- If you finish step 1 first, Goatify starts step 2 for you (the pairing code flow).
- Goatify never asks for your Spotify password. The Client ID is not a secret and is saved in `settings.json`. The Soloist API key is never written to `settings.json`, logs, or command lines.
- Spotify Premium is required for streaming.
- **Cancel** stops waiting. **Disconnect** stops the engine, deletes the librespot cache, removes the saved Soloist key and session, and deletes the saved login. To revoke access on Spotify's side, remove your app on your Spotify account's apps page and delete the key on the Soloist dashboard.
- **Change key** replaces the Soloist key. **Turn off Soloist** removes the Soloist key and session at once and returns to the built-in player (your account logins stay).
- Soloist builds expire 90 days after their build date. Goatify then downloads a fresh build from Spotify automatically (on the next start or when Soloist exits with code 10).
- Why two logins? Spotify blocks Web API calls from the desktop player identity, and it does not give the streaming permission to personal apps. Goatify uses the desktop identity for the player and your own free app for the library.
- If Spotify rejects the saved player login (for example after a password change), Goatify clears the engine cache and retries once. If that fails, select **Disconnect**, then link the player again.

## Using the Control Wheel

- The round knob shows cover art and a progress ring. **Click** it (or hover, if hover-to-expand is on) to open the wheel.
- **Center**: play / pause. **Left**: previous. **Right**: next.
- Quick buttons around the wheel: **Shuffle**, **Like**, **Repeat**, **Hide wheel**, **Lock widgets**, **Pin** (keep open), **Open** Goatify, and **Mute**.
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

Hotkeys can be disabled in Settings → Behaviour. Volume hotkeys need a connected Spotify account.

## Customization

Open **Settings → Appearance → Make it yours**. Pick a style pack as a starting point, then change colors, glass opacity, blur, corners, grain, density, background, sidebar, player layout, typeface, equalizer, and wheel style. Use **Use pack palette** to reset colors to the selected pack. All settings are saved to `%LOCALAPPDATA%\Goatify\settings.json` and applied live.

## Performance

- The first window opens with only the Home page. Search, Library, and Settings are built the first time you open them; leaving Settings releases it again, so hidden pages do not stay in memory.
- A tray start (`--minimized`) does not build the main window until you open it. On a test machine a tray start used about 120–135 MB working set (about 57 MB private memory), and a normal start with the window open at idle used about 160–167 MB working set (about 99 MB private memory).
- Desktop widgets start after the main window is shown. The control wheel skips updates while it is hidden, builds only the layers of its current wheel style, and rebuilds its arc shapes only when a value changes by more than a tenth of a degree.
- Cover art in memory is capped at 48 covers or 24 MB, and covers are decoded at the size they are shown.
- Liked Songs, playlists, and playlist tracks load page by page until the end: the first page appears at once and the rest fills in without blocking the UI. New songs are added to the same list, so it keeps your scroll position. All Spotify Web API requests go through one spacing gate (at least 350 ms apart), so background paging, polling and playback commands together stay inside the request budget of a personal Spotify app. If Spotify answers with a short rate limit anyway, Goatify waits the time Spotify asks for and continues the same page; if the app's daily quota is reached, it says so instead of retrying. Play requests start at the song you pick. When a 100-song window ends, Goatify continues with the next songs of the same list. **Play Liked Songs** waits until all liked songs have loaded. Playlists play in full through their Spotify context.
- Playback state refreshes every 3 seconds while a song plays (the progress bar moves on its own), so Goatify makes fewer Spotify requests. If Spotify says the app is rate-limited, Goatify pauses and backs off instead of retrying in a loop.
- Long track lists use virtualized rows: only visible songs are created.
- Settings sliders coalesce theme changes into about 14 updates per second while dragging, so the live preview stays smooth; the tray, autostart and hotkey checks only run when one of their own settings changes.
- The desktop Control Wheel uses soft accent glows, gradient arcs, a progress line on the Mini Deck and short fade/scale animations when it opens or closes. Reduced effects and reduced motion turn the animations off.
- Without a connected Spotify account, Goatify can control the Spotify desktop app through Windows media controls. When an account is connected, Goatify uses its own engine and the Spotify Web API instead and does not load the desktop app bridge, which saves memory.
- If the audio engine fails to start, Goatify retries with a growing delay (10 s up to 180 s) instead of restarting it in a tight loop.
- The release build ships as an uncompressed single-file exe. It is larger on disk than a compressed one, but it starts faster and uses about 135 MB less working memory.

## Data and privacy

- No Goatify account, telemetry, or backend server. Goatify talks directly to Spotify. Only while you complete the library login in the browser, Goatify listens on `127.0.0.1:8989` for Spotify's redirect (the address you add as Redirect URI) and closes that listener as soon as the login finishes or is canceled. At all other times Goatify runs no local web server.
- `%LOCALAPPDATA%\Goatify` contains:
  - `settings.json` — preferences and widget positions
  - `session.dat` — your Spotify session, encrypted with Windows DPAPI for your Windows user
  - `engine\` — librespot credentials cache (deleted on Disconnect)
  - `artcache\` — cover art cache
  - `logs\` — app and engine logs (tokens are redacted)

## Build from source

Requirements: Windows x64 and the **.NET 10 SDK**.

```bash
# Debug build (output in src/Goatify/bin/Debug/net10.0-windows10.0.19041.0/)
dotnet build src/Goatify/Goatify.csproj

# Release publish: self-contained single-file exe + engine folder in dist/
dotnet publish src/Goatify/Goatify.csproj -c Release -r win-x64 --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:EnableCompressionInSingleFile=false -p:DebugType=none -o dist
```

Run it:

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
  Models/                       AppSettings, Track, playlists, devices
  Resources/Design.xaml         Base styles, glass brushes, control templates
  Services/
    PlaybackService.cs          Playback orchestration (engine, Web API, demo)
    Playback/                   GoatifyEngineService (librespot/Soloist lifecycle), SoloistService, PcmAudioOutput (winmm)
    Spotify/                    Device pairing + browser PKCE sign-in, token storage, paged Web API client
    Platform/                   Tray, hotkeys, SMTC, widget native helpers
    ThemeService.cs             5 style packs + live customization resources
  ViewModels/                   MainViewModel, SettingsViewModel
  Views/
    MainWindow, HomeView, SearchView, LibraryView, SettingsView
    Shell/                      TrackRow, PlaylistCard, RoundedArt
    Widgets/                    ControlWheelWindow + Pill, CompactBar, AlbumCard, WidgetManager
scripts/build-locked.sh         Serialized local build helper
tools/                          Icon and screenshot helper scripts
```

## How playback works

1. Two logins are stored with DPAPI: the player link (desktop client ID, device pairing at spotify.com/pair) and the library grant (your own Spotify app Client ID, Authorization Code + PKCE in the browser with a loopback redirect at `http://127.0.0.1:8989/login`).
2. Goatify starts `Engine/librespot.exe` with `--backend pipe --format S16` and a short-lived player access token in the `LIBRESPOT_ACCESS_TOKEN` environment variable. librespot turns that into reusable credentials stored in its own cache. Library reads and player commands use the library grant through the Spotify Web API.
3. librespot registers as a Spotify Connect device named in Settings (default `Goatify – <your PC name>`) and writes raw PCM audio to stdout. Goatify plays it with the Windows `waveOut` API.
4. Goatify finds that device through the Spotify Web API and sends play, pause, next, previous, seek, shuffle, repeat, and volume commands there. Track metadata, progress, and artwork come from the Web API.
5. If Spotify rejects the cached player credentials, Goatify deletes the engine cache and retries once with a fresh token.

**Spotify Soloist mode** (used whenever a Soloist build and API key are present):

1. Goatify starts `soloist.exe` with `--device-name`, `--integrator-name Goatify`, its own `--data-dir`/`--cache-dir` under `%LOCALAPPDATA%\Goatify\soloist`, and `--initial-volume 70`. Soloist plays directly through WASAPI; Goatify does not touch the audio stream.
2. Soloist keeps its own Spotify session in its data folder. Goatify only stores the API key (DPAPI) and gives it to Soloist through `setup-api-key` on stdin.
3. The same Web API device lookup, transport, volume and progress polling control Soloist. If Soloist exits with code 10 (build expired), Goatify removes the build and the next start downloads a fresh one.

In both modes the Spotify desktop app is not used or required (Soloist needs it once for the first device pairing).

## Limitations

- Live browser login approval and audio streaming were not exercised during development because they need a real Spotify Premium account. The device pairing request, the browser login loopback helper, the unauthenticated start, and the UI paths in demo mode were tested on Windows 11. The token refresh path, the engine playback lifecycle (including joining the next 100 songs of long lists), and audio output were not verified end to end here.
- Personal Spotify apps follow Spotify's limits: apps are for the owner's own use (Spotify allows adding a few other users in the developer dashboard), and Spotify's rules decide whether a playlist you only follow can list its songs. Goatify shows a short message when Spotify refuses a request.
- Spotify Soloist is Spotify's software, not Goatify's. Goatify does not bundle or mirror it; it downloads the Windows build from Spotify's CDN when you save an API key. Pairing Soloist needs the Spotify app once on the same network (desktop app recommended; some phones do not list the device until it was chosen once from the desktop app). Soloist does not need the Spotify desktop app after pairing.
- The bundled librespot engine cannot play on accounts where Spotify refuses its audio key (`error audio key 0 1`, librespot issue #1649). Goatify shows a message and points to Spotify Soloist when that happens. Some accounts still play fine with librespot.
- Spotify streams use Soloist or librespot. Goatify does not download, cache, or decrypt Spotify tracks itself.
- There are no lyrics and no queue editor. Playback follows the track list you started, with shuffle and repeat.
- The Windows taskbar media controls (SMTC) remain a passive fallback when Goatify is not signed in; the Goatify window itself and the desktop widgets are the primary controls.
- Windows x64 only.

## Credits and license

- Goatify source: MIT License (see `LICENSE`).
- Audio engine: [librespot](https://github.com/librespot-org/librespot) 0.8.0, MIT License. Windows binary built from the `connect-web-api-uris-play` branch of [stefanbd/librespot](https://github.com/stefanbd/librespot) (upstream 0.8.0 plus PR #1870, which fixes Web API track-list playback). See `src/Goatify/Engine/README.md` and `THIRD-PARTY-NOTICES.md`.
- Optional player: [Spotify Soloist](https://developer.spotify.com/documentation/soloist), Spotify AB. Not bundled; downloaded at runtime from Spotify's CDN (`https://soloist-builds.spotifycdn.com/soloist_release_windows_x86_64.zip`) when the user saves a Soloist API key. Subject to Spotify's [Developer Terms](https://developer.spotify.com/terms).
- Icons: Segoe Fluent Icons / Segoe MDL2 Assets (included with Windows).
- Goatify is not affiliated with or endorsed by Spotify AB. Spotify is a trademark of Spotify AB.
