# Third-party notices

Goatify bundles or depends on the following third-party components.

## Spotify Soloist (optional, not bundled)

- Project: Spotify Soloist, Spotify AB — <https://developer.spotify.com/documentation/soloist>
- Goatify does not bundle or redistribute Soloist. When the user saves a Soloist
  API key, Goatify downloads the current Windows build directly from Spotify's
  CDN (`https://soloist-builds.spotifycdn.com/soloist_release_windows_x86_64.zip`)
  into `%LOCALAPPDATA%\Goatify\soloist\build`. The archive's own
  `THIRD_PARTY_LICENSES.txt` is unpacked next to `soloist.exe`.
- Use is subject to Spotify's Developer Terms (<https://developer.spotify.com/terms>)
  and Developer Policy. Soloist builds expire 90 days after their build date.

## librespot 0.8.0

- Project: <https://github.com/librespot-org/librespot>
- License: MIT
- Copyright: 2017 Paul Lietar and contributors
- Binary: `src/Goatify/Engine/librespot.exe`, Windows x64 build from
  `stefanbd/librespot`, branch `connect-web-api-uris-play` (commit
  `afb2e6aa6ead6206089141b46e7b88134657e87d`): upstream `dev` plus
  librespot-org/librespot PR #1870, which fixes Web API track-list playback.
  Built with `--no-default-features --features "with-libmdns native-tls"`.
  SHA-256 of `librespot.exe`:
  `65fdaa9d892a59d049c04e4038443ab91254966a0805d70820a30ecff4113529`.

```
MIT License

Copyright (c) 2017 Paul Lietar

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## .NET 10 runtime and Windows Desktop

- Project: <https://github.com/dotnet/runtime>
- License: MIT (see the .NET runtime license bundled with the SDK).
- Used by the self-contained release build.

## System.Security.Cryptography.ProtectedData 10.0.0

- Project: <https://github.com/dotnet/runtime>
- License: MIT.
- Used for Windows DPAPI encryption of the Spotify session.

## Fonts and icons

- Segoe UI Variable, Segoe UI, Bahnschrift, Cascadia Code, Segoe Fluent Icons,
  and Segoe MDL2 Assets are Windows system fonts and are not redistributed with
  Goatify.

## Trademarks

Spotify is a trademark of Spotify AB. Goatify is an independent client and is
not affiliated with, endorsed by, or sponsored by Spotify AB.
