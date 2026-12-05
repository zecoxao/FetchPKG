# FetchPKG 1.1.0 — cross-platform

By Senaxx (original Windows app). An app that downloads PS5 packages from Sony's manifest
(`.json`) or PKG links and builds the final `.pkg` in one file. This release makes it run on
**Windows, Linux and macOS** (Intel and Apple Silicon) from one codebase, on
[Avalonia UI](https://avaloniaui.net/).

## New in 1.1.0

- **Linux and macOS support** alongside Windows, built from the same source.
- UI rebuilt in Avalonia, keeping the explorer-style layout, blue light/dark themes, the part
  list and part-map views, link history, and the PROSPEROPatches browser.
- The embedded browser now uses each platform's native web engine (WebView2 / WKWebView /
  WebKitGTK) instead of WebView2 only.
- Self-contained single-file builds for six runtimes via `publish.sh` / `publish.cmd`;
  no .NET install needed to run them.
- The download engine is unchanged in behaviour: the same parallel part downloading, live
  tuning, SHA-256 verification with automatic repair, and crash-safe resume.

## Download

- **Several part files at once:** "Files at once" sets how many parts download together.
- **Connections per file:** each part gets its own connections (up to 64 across all downloads together).
- **Change while running:** both settings apply to downloads that are already running.
- **Start all:** Start starts every selected download at the same time.
- **Network shares / any folder:** downloads straight to the folder you choose.
- **Resume:** close the app at any time. Add the same link to the same folder and it continues
  where it stopped. Parts are written at their place in the `.pkg`, so no renaming or merging.

## Hash check

- **Verify hashes:** checks every part against its SHA-256 from the manifest when the download
  is done, in parallel, with a visible per-part state and a progress bar.
- **Automatic repair:** parts that fail are downloaded again and checked again. A part that
  fails twice stops the download with an error naming it.

## Where it keeps things

- Settings and link history: `FetchPkg/settings.json` under the per-user config folder
  (`%LOCALAPPDATA%` on Windows, `~/.config` on Linux, `~/Library/Application Support` on macOS).
- Resume state: `<file>.fetchpkg.state.json` next to the `.pkg`, removed when the download is done.

## Known limits

- A restart repeats the hash check from the first part: verified parts are not remembered.
- The download list itself is not saved: after a restart, add the link again (it is in the history).
- On Linux the embedded PROSPEROPatches browser needs WebKitGTK (`libwebkit2gtk-4.1`) installed;
  the rest of the app works without it.
