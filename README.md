# FetchPKG

A cross-platform GUI reimplementation of the download workflow used by
[`ps5-payload-dev/fetchpkg`](https://github.com/ps5-payload-dev/fetchpkg).
It downloads official PlayStation package data referenced by Sony JSON manifests,
merges manifest pieces directly into the final PKG, and also supports direct
single-PKG URLs when no JSON manifest exists.

FetchPKG runs on **Windows, Linux and macOS** (Intel and Apple Silicon) from a
single codebase. It began as a Windows Forms application by **Senaxx**; this
repository is the cross-platform port, built on [Avalonia UI](https://avaloniaui.net/).
It ships as both a **desktop GUI** and a **command-line tool** (`fetchpkg`) that
shares the same download engine and shows an axel-style live progress display.

## Implemented features

- One interface for Windows, Linux and macOS, in a light and a dark theme.
- Package queue with pause, resume, cancel, retry status, speed and ETA.
- Several part files downloaded at once ("Files at once"), each with its own
  connections ("Connections per file") — up to 64 connections across all downloads.
- Parallel HTTP range downloading inside large manifest pieces.
- Both settings apply live to downloads that are already running.
- SHA-1 and SHA-256 verification of manifest pieces, in parallel, with a visible
  per-part state (Verifying / Verified / Hash failed) and automatic re-download of
  only the failed piece.
- Crash/cancel-safe resume state in `<file>.fetchpkg.state.json`. Close the app at
  any time; add the same link to the same folder and it continues where it stopped.
- Sparse output: setting the final logical length does not reserve the whole PKG on
  disk in advance (NTFS via `FSCTL_SET_SPARSE` on Windows; automatic on the common
  Linux and macOS file systems).
- Proxy support through `SocketsHttpHandler`.
- Optional **Ignore SSL errors (unsafe)** mode for package HTTP requests, off by default.
- List view and part-map view of every part.
- Link history: the last five links you added, under the URL box.
- Embedded **PROSPEROPatches** browser using each platform's native web engine
  (WebView2 on Windows, WKWebView on macOS, WebKitGTK on Linux):
  direct lookup by `PPSAxxxxx`, search by game name, selection of game updates and
  additional content, interception of selected official Sony `.json`/`.pkg` links,
  and a page scanner that collects multiple visible download links.
- Title version XML (`…-version.xml`): paste one and pick which game version and
  add-ons to download.
- Exact PS5 `_sc.pkg` → `.json` conversion that preserves the complete
  `/app/info/<revision>/f_<hash>/` path; raw `/app/pkg/` pieces and numbered pieces
  are rejected because their JSON path cannot be inferred.
- Legacy PS4 sibling-manifest conversion for `ppkgo` links.

## Requirements

### Running a released build
The published builds are **self-contained**: the .NET runtime is bundled, so nothing
extra is required to run the app itself. The embedded PROSPEROPatches browser uses the
operating system's web engine:

- **Windows 10/11** — the Microsoft Edge WebView2 Runtime (normally already present).
- **macOS** — WKWebView, part of the system.
- **Linux** — WebKitGTK (`libwebkit2gtk-4.1`) and GTK 3. Install it from your package
  manager if the in-app browser does not open, for example on Debian/Ubuntu:
  `sudo apt install libwebkit2gtk-4.1-0`. The rest of the app works without it.

### Building from source
- The [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0).
- No other tooling is required; NuGet restores Avalonia and the WebView package.

## Build

```sh
./build.sh          # Linux / macOS
build.cmd           # Windows
```

## Publish a self-contained app

`publish.sh` (Linux/macOS) and `publish.cmd` (Windows) produce a single, self-contained
executable under `publish/<runtime>/`:

```sh
./publish.sh                 # for the current machine
./publish.sh linux-x64       # one runtime
./publish.sh all             # win-x64, win-arm64, linux-x64, linux-arm64, osx-x64, osx-arm64
```

```bat
publish.cmd                  :: win-x64
publish.cmd win-arm64        :: another runtime
```

## Usage

1. Choose an output folder (the **Save to…** button).
2. Either paste a Sony manifest/PKG/version-XML URL and press **Enter** / **Add download**,
   or open **PROSPEROPatches**.
3. In the embedded site, search by title ID or game name and open the update or
   additional-content entry. Choose the JSON or SC link; **Find download links** can
   collect several usable links from the page at once.
4. Adjust **Files at once** and **Connections per file** as you like — they also apply to
   downloads already running. Four to eight connections per file is a sensible start;
   more can trigger CDN throttling.
5. Select queue entries and press **Start** (with nothing selected, Start starts them all).
   Existing completed files are not overwritten; a numbered name is used unless a matching
   resume-state file is present.

## Command line (`fetchpkg`)

For scripting or headless machines, the `fetchpkg` console tool downloads a
multi-part package straight from its manifest, merging the parts into one `.pkg`,
and shows a live axel-style progress display: an overall bar plus a bar for each
part file being fetched, with speed, ETA and the connection count. On a terminal
it redraws in place; when the output is redirected it prints periodic status lines.

```sh
# the JSON manifest is fed straight to the downloader
fetchpkg -j https://.../your-update.json

# concurrent connections per part (-c) and how many parts at once (-d)
fetchpkg -j https://.../your-update.json -c 8 -d 4 -o ~/Downloads

# the URL may also be given positionally
fetchpkg https://.../your-update_sc.pkg
```

| Option | Meaning | Default |
| --- | --- | --- |
| `-j, --json <url>` | Sony JSON manifest (or `_sc.pkg` / direct `.pkg`) URL. | — |
| `-c, --connections <n>` | Concurrent connections per part file. | 8 |
| `-d, --downloads <n>` | Part files downloaded at the same time. | 4 |
| `-o, --output <path>` | Output file, or a directory to save into. | manifest name, current folder |
| `--segment <MiB>` | Range size each connection pulls at a time. | 16 |
| `--no-verify` | Skip the SHA hash check after downloading. | off |
| `-k, --insecure` | Ignore TLS certificate errors (unsafe). | off |
| `--proxy <url>` | Route requests through an HTTP/HTTPS proxy. | — |

`connections × downloads` is capped at 64 across the whole run. Press **Ctrl+C**
at any time and re-run the same command to resume where it stopped. Run it from
source with `dotnet run --project src/FetchPkg.Cli -- -j <url>`, or publish a
self-contained `fetchpkg` binary with `./publish.sh` (it is built next to the GUI).

## Where it keeps things

- Settings and link history:
  - Windows: `%LOCALAPPDATA%\FetchPkg\settings.json`
  - Linux: `~/.config/FetchPkg/settings.json`
  - macOS: `~/Library/Application Support/FetchPkg/settings.json`
- Resume state: `<file>.fetchpkg.state.json` next to the `.pkg`, removed when the download
  is done.

## Project layout

- `src/FetchPkg.Core` — the platform-independent download engine (manifests, parallel range
  downloads, hashing, resume). Targets `net8.0` and has no UI dependency.
- `src/FetchPkg.App` — the Avalonia UI (Windows, Linux, macOS).
- `src/FetchPkg.Cli` — the `fetchpkg` console tool with the live progress display.

## Notes

- TLS certificate verification is enabled by default. The optional **Ignore SSL errors
  (unsafe)** option accepts expired, self-signed, hostname-mismatched and otherwise
  untrusted certificates for newly started downloads. Use it only on networks and servers
  you trust.
- Only public URLs selected by the user are downloaded. The program does not authenticate
  to PlayStation Network, decrypt packages, bypass licenses, or install content.
- The PROSPEROPatches site and the Sony CDN can change independently of this project. The
  web-view integration is isolated in `ProsperoBrowserWindow`.

## Credits

- Original Windows (FetchPKG) application by **Senaxx**.
- Download workflow based on [`ps5-payload-dev/fetchpkg`](https://github.com/ps5-payload-dev/fetchpkg).
- Cross-platform UI built with [Avalonia UI](https://avaloniaui.net/) and the MIT-licensed
  [`WebView.Avalonia`](https://github.com/manfromarce/WebView.Avalonia) native web-view control.

## License

GPL-3.0-or-later, matching the upstream fetchpkg licensing model. The native web-view
engines (WebView2, WKWebView, WebKitGTK) are provided by the operating system or their own
packages under their own licenses. PROSPEROPatches is not bundled and is only displayed as
an external website.
