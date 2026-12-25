# Architecture

```
TorBox API ──list──▶ sync ──writes──▶ Movies/ Shows/ (.strm, subtitles) ──▶ Jellyfin library
                                              │
player ──▶ Jellyfin ──▶ /TorBoxfin/Stream/{kind}/{download}/{file}/{signature}/video.ext
                                              │ check signature, ask TorBox for a link
                                              ▼
                                         TorBox CDN
```

| Part | Job |
| --- | --- |
| `TorBoxClient` | Lists downloads and requests download links. |
| `LibraryPlanner`, `ReleaseName` | Turn release names into film and series paths. No network, unit tested. |
| `SyncService` | Writes and removes files. Keeps a manifest and only ever removes files it wrote. |
| `StreamLinks`, `StreamController` | Signed stable addresses. This server gets the bytes through the relay, everybody else a redirect to a fresh TorBox link. |
| `CloudStream`, `Relay` | Pass a range through, from the start cache where possible. Reconnect at the same byte with a fresh link when a connection breaks or stalls. |
| `StartCache` | Parts of films on disk, least recently used first out. Leaves at least 5 GB of the disk free. |
| `PrefetchService` | Fills the start cache: opened pages, the next episode, and in the background what is likely to be watched. Pauses while somebody is watching. |
| `MatroskaIndex`, `SeekIndexService` | Read the key frame index of an MKV file (usually below a megabyte) and store it in Jellyfin. |
| `PlaybackFilters` | Make players go through the server and serve static streams and downloads. |
| `MediaLibrary` | Reads media info a few files at a time. |
| `ReplacedFiles` | Remembers library files that stand for another video now, until their media info was read again. |
| `MountSwitcher` | Replaces links into a mount with `.strm` files, records every change. |

## Why `.strm` files with a local address

TorBox download links expire, so they cannot be stored. The `.strm` address is stable and the link behind it is requested when needed (and reused for 45 minutes).

The address ends in the real file extension, because Jellyfin uses a key frame index only for addresses that end in `.mkv`. Up to version 1.1 the signature was a query parameter. That form stays valid.

## Relay or direct

By default Jellyfin passes the bytes through, including range requests. TorBox sees one address and players need no special support. In direct mode the player gets a redirect to the TorBox CDN, and the link is requested for the player's public address.

## API use

One paged list request per sync, one link request per played file, and one per new file for media info and the start cache. This stays well inside TorBox's rate limits; `429` answers are waited out.
