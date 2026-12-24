# Privacy

TorBoxfin collects nothing and has no telemetry.

| Connection | When | What is sent |
| --- | --- | --- |
| `api.torbox.app` | sign-in, sync, playback, speed test | your API key, the ids of the requested file, and in direct mode the player's public IP address |
| `api.torbox.app` | only when you press **Add** | your API key and the link, file or archive password you entered |
| TorBox download servers | playback, media info, speed test | the download link and byte ranges |

The API key and the signing secret are stored locally, readable only by the Jellyfin user. Jellyfin itself may contact metadata providers for your libraries, according to your Jellyfin settings. TorBox's handling of your data is described in its [privacy policy](https://torbox.app/privacy).
