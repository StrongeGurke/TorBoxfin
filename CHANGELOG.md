# Changelog

All notable changes are listed here. The project follows [Semantic Versioning](https://semver.org).

## [1.2.0] - 2026-12-25

Faster to start, exact to skip, and it does not mind a broken connection.

- **Instant start.** The beginning, the end and the place to resume from are kept on your server: what you are in the middle of first, then favorites and new arrivals. Opening the page of a film prepares it too, and the next episode is prepared while one plays. 2 GB by default, 0 switches it off. Stored unencrypted in Jellyfin's cache folder.
- **Skipping lands where you want it.** Browsers and some TVs get MKV films repackaged by Jellyfin, which used to guess where a segment may start. TorBoxfin now reads the key frame index of each film and hands it to Jellyfin, as if the file were local. Films already in your library are indexed in the background.
- **Broken connections are picked up.** When TorBox drops or stalls a connection, playback continues at the same byte with a fresh link, for players and for conversions.
- **Now streaming** on the plugin page: what plays, how fast, and how much came from the cache.
- **Downloads** get a readable name such as `Title (Year).mkv`.
- **German plugin page**, chosen automatically or under Settings.
- An alert in Jellyfin's activity log when TorBox cannot be reached several times in a row.
- Several requests for the same film at once ask TorBox for one link only.
- New `.strm` files have a slightly different address. Existing ones keep working and are not rewritten.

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
