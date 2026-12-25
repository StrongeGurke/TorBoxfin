<p align="center"><img src="assets/icon.svg" alt="TorBoxfin icon" width="112"></p>

# TorBoxfin

**Your TorBox library in Jellyfin. No mount, no rclone, no downloads.**

[![Build](https://github.com/StrongeGurke/TorBoxfin/actions/workflows/build.yml/badge.svg?branch=main)](https://github.com/StrongeGurke/TorBoxfin/actions/workflows/build.yml)
[![Release](https://img.shields.io/github/v/release/StrongeGurke/TorBoxfin)](https://github.com/StrongeGurke/TorBoxfin/releases/latest)
[![License: GPL v3](https://img.shields.io/badge/license-GPL--3.0-blue.svg)](LICENSE)
![Jellyfin 12.x and 10.11.x](https://img.shields.io/badge/Jellyfin-12.x%20%7C%2010.11.x-12a594.svg)

<p align="center"><img src="assets/screenshot.png" alt="The TorBoxfin page in Jellyfin" width="760"></p>

> **Unofficial project.** TorBoxfin is not affiliated with, endorsed by, or supported by TorBox or the Jellyfin project. It only shows what is already in **your own** TorBox account. It does not search for, find or add content.

## Setup

1. In Jellyfin open **Dashboard > Plugins > Repositories** and add
   `https://raw.githubusercontent.com/StrongeGurke/TorBoxfin/main/manifest.json`
2. Install **TorBoxfin** from the catalog and restart Jellyfin.
3. Open **TorBoxfin** in the dashboard menu. Click **Sign in with TorBox** and approve the code on torbox.app (or paste your API key).
4. Click **Add Movies** and **Add Shows**.

That is all. New downloads appear on their own, by default within 15 minutes, or at once with **Sync now**.

## Why not a mount?

A WebDAV mount has to ask TorBox for every folder and file, and every jump inside a film starts a new request chain through the file system. TorBoxfin keeps a small local list of your downloads and asks TorBox for a fresh download link only when something is played. Measured on one server with about 1,000 files:

| | rclone WebDAV mount | TorBoxfin |
| --- | --- | --- |
| Jumping to another position | 2.2 to 2.8 s | under 0.5 s |
| Listing the whole library | 53 s | local files, instant |

Your numbers depend on your server, your connection and the TorBox server nearest to you.

## Features

- **Films and series sorted for Jellyfin.** Release names become `Title (Year)` folders and `Season 01` structures. Several versions of a film show up as one entry with a version picker.
- **Original files.** Jellyfin gets your files byte for byte and only converts when a player cannot play the format.
- **Instant start.** The parts a player asks for first are kept on your server for what you are watching, your favorites and new arrivals. The next episode is prepared while one plays.
- **Exact skipping.** The key frame index of MKV films is handed to Jellyfin, so skipping in a browser is as precise as with local files.
- **Survives broken connections.** If TorBox drops a connection, playback goes on at the same byte.
- **Ready before you press play.** Duration, resolution and audio tracks are read after each sync.
- **Subtitles** that came with a download are copied next to the video.
- **Torrents, usenet and web downloads**, each can be switched off.
- **Keeps your history.** Coming from a mount? Links into it can be replaced with `.strm` files while watched marks, resume points, favorites and collections stay. With preview and undo.
- **Add from Jellyfin.** Paste a magnet, hoster or NZB link, or pick a `.torrent` or `.nzb` file, on the plugin page.
- **See what is going on.** What is playing and how fast, downloads in progress, failed ones and those TorBox is about to delete. While something downloads, the plugin checks every two minutes (adjustable).
- **English and German** plugin page.
- **Fix or hide titles** with one line per rule when a release name is read wrongly.
- **Guards your library.** If a large part vanishes from TorBox at once, it is kept for six hours unless you confirm.
- **For Sonarr and Radarr**, an optional folder tree that mirrors your TorBox downloads.
- **No FUSE, no extra containers, no privileges.** One plugin, works in the official Jellyfin images.

## How it works

For every video TorBoxfin writes a tiny `.strm` file that points to the plugin itself, with a signature. When it is played, the plugin asks TorBox for a short-lived download link and passes the video through (default), reconnecting when needed, or redirects the player to it. Your API key stays on your server and is never written into `.strm` files. See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).

TorBoxfin adds something to your TorBox account only when an administrator presses **Add**. It never changes or deletes anything there.

## Requirements

- Jellyfin 12.x or 10.11.x
- A TorBox plan with API access
- A connection to TorBox that is faster than the bitrate of your films

Automatically tested on Linux with the official Docker images. Other platforms should work but are untested.

## Good to know

- Each `.strm` file carries the server address. The default is `http://127.0.0.1:<port>`, so no port needs to be exposed. See the [FAQ](docs/FAQ.md) for reverse proxies and remote transcoding.
- Keep **trickplay images** and **chapter image extraction** off for these libraries: they would download whole films. The **Add** button does this for you.
- The start cache (2 GB by default) keeps parts of films unencrypted in Jellyfin's cache folder. Set it to 0 to switch it off.
- If TorBox returns an empty list, TorBoxfin keeps your library and shows a note instead of removing everything.
- The **Add** box has no search on purpose: you bring your own links, and only for content you are allowed to download.
- Disc images (`.iso`) and archives are not supported.

## Troubleshooting

| Problem | What to do |
| --- | --- |
| "Your token is invalid" | Disconnect and sign in again. |
| Something is missing | Videos below 50 MB and samples are ignored. Change the limit under **Settings**. TorBox must list the download as finished. |
| A film shows no duration | Run the scheduled task **Read media info of TorBox files**. |
| Playback stutters | Look at **Now streaming**, or click **Test speed**. If it is below the film's bitrate, the connection is the limit. |
| Wrong title or episode | File names decide. Add a rule under **Settings, Fix or hide titles**, or use Jellyfin's **Identify**. |

## Fair use of TorBox

Use TorBoxfin only with your own account, within your household, and follow the [TorBox terms](https://torbox.app/terms). Do not offer access to others for money, do not share your account or key, and only use content you are allowed to use. You are responsible for what is in your account.

## More

[FAQ](docs/FAQ.md) · [Architecture](docs/ARCHITECTURE.md) · [Privacy](docs/PRIVACY.md) · [Testing](docs/TESTING.md) · [Contributing](CONTRIBUTING.md) · [Changelog](CHANGELOG.md)

## License

[GNU General Public License v3.0](LICENSE). Provided "as is", without warranty. See [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md). "TorBox" and "Jellyfin" are names of their respective owners and are used only to describe compatibility.
