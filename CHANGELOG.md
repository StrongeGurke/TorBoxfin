# Changelog

All notable changes are listed here. The project follows [Semantic Versioning](https://semver.org).

## [1.3.2] - 2026-12-28

- Fixed: on Android TV, pressing play did nothing: no picture and no error message. Players now get every file that needs no repackaging the same way as a file on the server.

## [1.3.1] - 2026-12-25

- Fixed: when a download has another name than the folder in it, the file tree (`Files`) put that folder one level too deep, and Sonarr and Radarr did not find the files. The tree now uses the path TorBox reports. The film and series folders stay as they are, and so do watched marks.

## [1.3.0] - 2026-12-25

Less work in the background.

- **A check without news writes nothing.** Every check used to rewrite the plugin's file list and open every `.strm` file, even when nothing had changed.
- **Gentler on small servers.** Two new files are inspected at the same time instead of four.
- **New settings** under Settings, Resource use: fill the start cache in advance or only on demand, how often TorBox is checked while something downloads, and how many new files are inspected at the same time. The defaults are the recommended values.

## [1.2.1] - 2026-12-25

Bug fixes for playback, sync, titles and the plugin page.

**Before you update:** films and series whose title was cut off until now, and files with three or more episodes, move to a new folder once (see below). Jellyfin sees them as new, so their watched marks and resume points are lost. All others stay as they are.

- Fixed: a film could get wrong bytes, and stutter or stop, when a part of it was stored in the start cache while it played.
- Fixed: a better version of an episode kept the length, tracks and key frames of the old one.
- Fixed: titles with words such as "Complete", "English" or "German" were cut off, as in "A Complete Unknown (2024)".
- Fixed: files with three or more episodes were taken for films.
- Fixed: subtitles could end up at another film or episode of the same download.
- Fixed: one subtitle that did not finish loading stopped the whole sync.
- Fixed: switching off every kind of download, or hiding everything with a rule, left the library as it was.
- Fixed: long names in Cyrillic, Japanese and similar scripts could not be written.
- Fixed: media info of new files was skipped while an earlier run was still going.
- Plugin page: it keeps updating while a library name is typed and does not lose what was typed, old error messages go away, undo stays available after another preview, and more messages are in German.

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
