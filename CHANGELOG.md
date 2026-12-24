# Changelog

All notable changes are listed here. The project follows [Semantic Versioning](https://semver.org).

## [1.1.0] - 2026-12-24

- Add magnet, hoster and NZB links or `.torrent` and `.nzb` files to TorBox from the plugin page.
- Downloads overview: in progress, failed, and leaving TorBox within seven days.
- Checks every two minutes while something is downloading.
- Title rules to rename or hide releases.
- Large removals are held back for six hours, with a button to apply them at once. Can be switched off.

## [1.0.1] - 2026-12-24

- Fixed: large libraries filled the Jellyfin log with network warnings during every sync.
- Fixed: the media info progress on the plugin page stayed at zero during background runs.

## [1.0.0] - 2026-12-24

First release.

- Sign in with a TorBox device code or an API key.
- Torrents, usenet and web downloads as film and series libraries made of `.strm` files.
- Playback relayed through Jellyfin, or redirected straight to TorBox.
- Media info read ahead of playback for every item that points to the plugin, subtitles copied next to the video.
- Switch from a mounted TorBox with preview, undo and kept watch history.
- Optional file tree for Sonarr, Radarr and scripts.
- Speed test.
- Jellyfin 12.x and 10.11.x.
