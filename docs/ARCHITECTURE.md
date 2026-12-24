# Architecture

```
TorBox API ──list──▶ sync ──writes──▶ Movies/ Shows/ (.strm, subtitles) ──▶ Jellyfin library
                                              │
player ──▶ Jellyfin ──▶ /TorBoxfin/Stream/{kind}/{download}/{file}/video.ext?sig=
                                              │ check signature, ask TorBox for a link
                                              ▼
                                         TorBox CDN
```

| Part | Job |
| --- | --- |
| `TorBoxClient` | Lists downloads and requests download links. |
| `LibraryPlanner`, `ReleaseName` | Turn release names into film and series paths. No network, unit tested. |
| `SyncService` | Writes and removes files. Keeps a manifest and only ever removes files it wrote. |
| `StreamLinks`, `StreamController` | Signed stable addresses that redirect to fresh TorBox links. |
| `PlaybackFilters` | Make players go through the server and serve static streams and downloads. |
| `MediaLibrary` | Reads media info one file at a time. |
| `MountSwitcher` | Replaces links into a mount with `.strm` files, records every change. |

## Why `.strm` files with a local address

TorBox download links expire, so they cannot be stored. The `.strm` address is stable and the link behind it is requested when needed (and reused for 45 minutes).

## Relay or direct

By default Jellyfin passes the bytes through, including range requests. TorBox sees one address and players need no special support. In direct mode the player gets a redirect to the TorBox CDN, and the link is requested for the player's public address.

## API use

One paged list request per sync, one link request per played file, and one per new file for media info. This stays well inside TorBox's rate limits; `429` answers are waited out.
