<p align="center"><img src="docs/images/icone.png" alt="" width="128"></p>

# Strapontin

**Your video library on the Mac, Apple TV style, played without loss.**

Strapontin is a native macOS app (SwiftUI) to watch your films and series. Video is decoded by
[libmpv](https://mpv.io) straight from the file: no server, no transcoding, no recompression.
Metadata (posters, synopses, cast, episodes) comes from [TMDb](https://www.themoviedb.org).

*The app's interface is in French. [Version française de ce README](README.fr.md).*

![Home](docs/images/accueil.jpg)

| Films | Title page |
|---|---|
| ![Films](docs/images/films.jpg) | ![Film page](docs/images/fiche.jpg) |

| Series | Search |
|---|---|
| ![Series page](docs/images/serie.jpg) | ![Search](docs/images/recherche.jpg) |

<sub>Screenshots taken with a demo library: the open films of the
[Blender Foundation](https://studio.blender.org/films/) and the free series *Pioneer One*.</sub>

## Features

**Library**
- Watches `~/Documents/Films` and `~/Documents/Séries` (and any folder you add): a file dropped there shows up
  within seconds.
- Parses release names (`Film.2019.2160p.REMUX.HDR…`, `Series/Season 2/Series.S02E03…`) and fetches the TMDb
  entry: poster, backdrop, title logo, synopsis, genres, runtime, rating, IMDb link (IMDb rating through OMDb,
  optional).
- Wrong match: "Fix the entry", and the page follows the new one.

**Interface**
- Apple TV–style navigation: a translucent tab bar floating over the artwork (Home, For you, Films, Series,
  My list, Live, downloads in progress). A setup assistant guides the first launch. One search (magnifier or ⌘F)
  covers your library and the whole TMDb catalogue, section by section.
- Everything reacts at once: a download you start appears immediately, and a pause, a deletion or a fixed entry
  shows before the engine or the network answers (and rolls back if it fails).
- Full-bleed hero that scrolls with the title logo; rows for "Continue watching" (with progress), "Recently
  added" and by genre; immersive title pages, cast, details.
- Series episode by episode: still, air date, runtime and synopsis of each episode, one page per episode with
  previous / next.
- Netflix-style, personalised home: "Continue watching", For you, new episodes of your series, "Because you
  watched…", your genres, "With [actor]", available on streaming, hidden gems, short films, genre rows and
  "Browse by genre" (a filterable page: films or series, sort, era, rating, streaming). The order changes each
  time you open it. Simple title page: "Play ▾" (choice of source), "+" My list, "⋯", and "Similar titles" to
  move from page to page.
- **For you** (⌘4): a feed of picks based on your tastes (library, what you watch, My list, reactions), computed
  on your Mac; a new draw each time you open it, plus "New suggestions".
- **My preferences** (language: French dub, French subtitles or original; quality; maximum sizes) apply
  everywhere: downloads, My list, order of streaming versions, audio and subtitles. What you pick for a film or a
  series (source, version, tracks, language, quality) is remembered for it, next episodes included.
  **History** (⌘Y), **My list**, search by actor.

**One title, several sources**
- A film or an episode can play from a library file, by streaming or after a download: "Play · File ▾" takes
  the best source, the menu offers the others, and the player's "Source" column switches source mid-playback,
  at the same position.
- Progress, "watched", History and "Continue watching" belong to the title, whatever the source: you resume
  by streaming an episode you left in a file, and the next episode can come from another source.

**IPTV** (optional)
- M3U / M3U8 playlists (URL or file) and **Xtream** accounts (server, user name, password), stored on this
  Mac. Progressive loading: channels first, then the film and series index in the background.
- **Live**: channels grouped by country and theme, cleaned-up names ("FR| CANAL+ SPORT ᴴᴰ" → Canal+ Sport),
  HD / Full HD / 4K variants grouped with a quality choice, fuzzy search, favourites, zapping ↑ ↓, current
  programme and grid guide; a player that recovers by itself when the stream freezes or drops.
- **Watch on the TV** (DLNA cast, tested on Samsung TVs): TVs found by themselves, files sent as they are or
  converted by the Mac when the TV can't read them (DTS → AC3, H.264), live channels relayed; a remote with
  play/pause/seek/volume, next episode, subtitles (embedded, file or online), audio track and episode list.
- **Web app** (optional, off by default): any browser on the local network (phone, tablet, computer), paired by
  QR code or a 6-digit code, browses the library, plays on the device (HLS cut by the Mac as it plays, WebVTT
  subtitles) and remotes the Mac and the TV. Nothing is reachable from the Internet.
- The provider's films and series: "Watch by streaming" on the title's TMDb page, with a choice of version
  (French dub, French subtitles, 4K…).

**Playback**
- libmpv, VideoToolbox hardware decoding when it is reliable (`auto-safe`), software otherwise: you see the
  file's own picture. `gpu-next` renderer (Vulkan / MoltenVK), `high-quality` profile, `ewa_lanczossharp`
  scaling.
- Audio and subtitle tracks (`.srt` files next to the video are loaded), passthrough to an AV receiver
  (TrueHD/Atmos, DTS-HD), resume where you stopped.
- **Online subtitles** (OpenSubtitles.com): the best one in the chosen language, in one click from the player,
  with no setup, synced automatically (speed, offset) and kept for the next episode; or a `.srt` file.
- **Next episode** as soon as the end credits start, without ever cutting a post-credits scene.
- **Skip intro / recap**: from the file's chapters, otherwise by comparing the audio of the episodes of a
  season, computed on your Mac.
- **Thumbnails** when hovering the seek bar (HDR and Dolby Vision included).
- Playback speed, "Resume at … / From the start", press ? for all shortcuts.

**Downloads** (optional)
- Built-in engine (Transmission, headless) or qBittorrent. A `.torrent` or magnet link dropped on the window is
  attached to its title page; progress shows right on the poster.
- Searches **several sources at once**: Torznab indexers of your choice (Jackett, Prowlarr or any indexer that
  exposes the API) and public sites added from their Prowlarr / Jackett definition, read inside the app (no need
  to install Jackett or Prowlarr). If a source is down the others take over, and a log shows what each one
  answered. Versions ranked on the title page (language and tracks shown), download of one episode, a season or
  the missing episodes, automatic tracking of films and series.

**Built-in updates** (Sparkle 2): every release is checked against an EdDSA signature before it is installed.

> Strapontin provides no content. Only download what you have the right to download.

## Install

1. Download `Strapontin-x.y.z.dmg` from the [Releases](../../releases/latest) page.
2. Open it and drag **Strapontin** onto **Applications**.
3. The app is not signed with an Apple developer account: on first launch, right-click Strapontin ›
   **Open** › Open (or `xattr -dr com.apple.quarantine /Applications/Strapontin.app`).
4. Allow access to the Documents folder: that is where your videos are.

After that, Strapontin updates itself (Strapontin menu › Check for updates…).

Requirements: Apple Silicon Mac, macOS 14 or later.

## Configure

All keys are entered in Settings, or in a `.env` file if you build your own copy: see
**[README.env.md](README.env.md)** (French) for a step-by-step guide to getting a TMDb key and plugging in an
indexer.

| Setting | Where | |
|---|---|---|
| Language, quality, maximum sizes | Settings › Preferences | French dub, 1080p, 4 GB per film, 2 GB per episode by default; each title can have its own (its page's ⋯) |
| Library folders | Settings › Library | `~/Documents/Films` and `~/Documents/Séries` by default |
| TMDb key | Settings › Metadata | shipped with published releases; yours takes precedence ([free key](https://www.themoviedb.org/settings/api)) |
| OMDb key | Settings › Metadata | optional, for the IMDb rating |
| Download engine | Settings › Downloads | built-in, or qBittorrent |
| Sources (indexers, sites) | Settings › Indexer | several sources in fallback order: Torznab indexer (API URL, key, categories) or public site ("Add a public site…"); or `INDEXER_URL` / `INDEXER_API_KEY` in `.env` for your own copy |
| Updates | Settings › Library, or the Strapontin menu | automatic check, or on demand |

Keys stay on your Mac (the indexer key in a file only you can read).

## Build

```sh
brew install mpv dylibbundler pkg-config transmission-cli molten-vk
cp .env.example .env        # then fill it in (see README.env.md)
swift test
./scripts/bundle.sh         # build/Strapontin.app, build/Strapontin.dmg, build/Strapontin.zip
```

For development: `TMDB_API_KEY=… swift run Strapontin`.

`.env` is never committed. `scripts/bundle.sh` reads it without executing it and puts the TMDb key in the
app's Info.plist; without a key, each user enters their own in Settings. A copy built without an appcast URL
does not enable built-in updates.

## Code layout

```
Sources/
  StrapontinCore/     pure, tested logic: release names, TMDb, Torznab, Transmission / qBittorrent,
                      episodes, version ranking, intro and credits (audio fingerprint), next episode
  Strapontin/         the SwiftUI app
    Views/            home, films, series, title pages, settings
    Player/           libmpv player, controls, thumbnails, intro detection
    Tracker/          download engine, indexer, Discover
  Cmpv/               system module for libmpv (Homebrew)
Tests/StrapontinCoreTests
scripts/              bundle.sh (app, dmg, zip), appcast.sh (updates)
.github/workflows/    build.yml (tests and build), release.yml (release on tag)
docs/                 architecture, release process, screenshots
```

More in [docs/architecture.md](docs/architecture.md) (French).

## Playback shortcuts

| Key | Action |
|---|---|
| Space, click | pause / play |
| ← → | −5 s / +5 s (with ⇧: 1 min) |
| ↑ ↓ | volume |
| F, double-click | full screen |
| A / S | next audio / subtitle track |
| Return | skip intro or recap |
| N | next episode |
| I | technical info |
| Esc | leave full screen, then close |

## Contributing

See [CONTRIBUTING.md](CONTRIBUTING.md); the version history is in [CHANGELOG.md](CHANGELOG.md).

## Licence

[GPL-3.0](LICENSE). Strapontin bundles libmpv and FFmpeg as well as Transmission, distributed under the GPL: the
app that contains them must use a compatible licence.

## Credits

- [mpv / libmpv](https://mpv.io) and [FFmpeg](https://ffmpeg.org): playback and decoding.
- [libplacebo](https://code.videolan.org/videolan/libplacebo) and [MoltenVK](https://github.com/KhronosGroup/MoltenVK): rendering.
- [Transmission](https://transmissionbt.com): built-in download engine.
- [Sparkle](https://sparkle-project.org): updates (MIT licence).
- [hls.js](https://github.com/video-dev/hls.js) (Apache-2.0): playback in the web app outside Safari.
- [Fraunces](https://github.com/undercasetype/Fraunces) (SIL Open Font License): italic titles.
- [TMDb](https://www.themoviedb.org): metadata, posters and images.
  *This product uses TMDB and the TMDB APIs but is not endorsed, certified, or otherwise approved by TMDB.*
